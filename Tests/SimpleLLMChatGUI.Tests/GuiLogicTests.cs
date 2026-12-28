using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Xml;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// Modes, scheduled tasks, settings, the chat sidebar, the approval dialog and the model
    /// list, driven through the GUI's windows. Scheduling goes to a fake schtasks.exe beside
    /// the GUI (FakeSchtasks), so this machine's Task Scheduler is never touched, except by
    /// gui.live_task_scheduler, which only runs with SLLMC_LIVE_SCHEDULER=1.
    /// </summary>
    internal static class GuiLogicTests
    {
        private const int Wait = 10000;

        public static void Run()
        {
            ModeTests();
            TaskTests();
            SchedulerTests();
            OtherTests();
        }

        private static string ModesDir(TempWorkspace ws)
        {
            return Path.Combine(ws.Path, "modes");
        }

        private static AutomationElement WaitForPrompt(GuiDriver gui, string title)
        {
            return gui.WaitForDialog(title, Wait);
        }

        /// <summary>Types a name into a name prompt; returns whether OK allows it and, if not, the reason shown.</summary>
        private static bool TryName(AutomationElement prompt, string name, out string reason)
        {
            GuiDriver.SetText(prompt, "modeNameBox", name);
            Thread.Sleep(100);
            // What the prompt says besides its label and buttons.
            reason = string.Join(" ", GuiDriver.ReadAllText(prompt).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l != "Name:" && l != "OK" && l != "Cancel").ToArray()).Trim();
            return GuiDriver.IsEnabled(prompt, "modeNameOk");
        }

        private static void AssertRefused(AutomationElement prompt, string name, string what)
        {
            string reason;
            TestAssert.True(!TryName(prompt, name, out reason), what + ": OK disabled for \"" + name + "\"");
            TestAssert.True(reason.Length > 0, what + ": says why");
        }

        private static void AssertAllowed(AutomationElement prompt, string name, string what)
        {
            string reason;
            TestAssert.True(TryName(prompt, name, out reason), what + ": \"" + name + "\" allowed (" + reason + ")");
        }

        // ---- Modes (Options) ----

        private static void ModeTests()
        {
            TestRunner.Run("gui.mode_names_and_create", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    File.AppendAllText(Program.DefaultModeIni(ws.Path), "sysprompt=be brief\r\n");
                    Directory.CreateDirectory(Path.Combine(ModesDir(ws), "Default", "knowledge"));
                    Program.WriteResearchMode(ws.Path);
                    // A folder without mode.ini is not a mode.
                    Directory.CreateDirectory(Path.Combine(ModesDir(ws), "no-ini"));

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        TestAssert.Equal("Default|Research", gui.ReadModes(), "folder without mode.ini ignored");

                        AutomationElement options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Default");
                        TestAssert.True(!GuiDriver.IsShown(options, "modeRename") && !GuiDriver.IsShown(options, "modeDelete"),
                            "Default can't be renamed or deleted");

                        GuiDriver.Click(options, "AddModeButton");
                        AutomationElement prompt = WaitForPrompt(gui, "Add Mode");
                        string reason;
                        TestAssert.True(!TryName(prompt, "", out reason) && reason.Length == 0, "blank: OK disabled, nothing said yet");
                        AssertRefused(prompt, "a/b", "slash");
                        AssertRefused(prompt, "a?", "question mark");
                        AssertRefused(prompt, "Writer.", "trailing period");
                        AssertRefused(prompt, "con", "reserved");
                        AssertRefused(prompt, "LPT1.txt", "reserved with extension");
                        AssertRefused(prompt, new string('a', 65), "too long");
                        AssertRefused(prompt, "research", "duplicate ignoring case");
                        AssertRefused(prompt, "default", "Default taken");
                        AssertAllowed(prompt, "Writer", "plain name");

                        // Created at once, from Default's settings but none of its data.
                        AssertAllowed(prompt, "alpha", "plain name");
                        GuiDriver.Click(prompt, "modeNameOk");
                        string alpha = Path.Combine(ModesDir(ws), "alpha", "mode.ini");
                        TestAssert.True(Program.WaitForFileContains(alpha, "sysprompt=be brief", Wait), "settings copied");
                        TestAssert.True(!Directory.Exists(Path.Combine(ModesDir(ws), "alpha", "knowledge")), "data not copied");

                        // Its own name in other letter case: a case-only rename.
                        GuiDriver.SelectTreeItem(options, "Research");
                        File.WriteAllText(Path.Combine(ModesDir(ws), "Research", "memory.txt"), "kept");
                        GuiDriver.Click(options, "modeRename");
                        prompt = WaitForPrompt(gui, "Rename Mode");
                        AssertAllowed(prompt, "research", "own name when renaming");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(GuiDriver.WaitForClosed(prompt, Wait), "renamed");
                        string[] folders = Directory.GetDirectories(ModesDir(ws)).Select(Path.GetFileName).OrderBy(n => n).ToArray();
                        TestAssert.Equal("alpha,Default,no-ini,research", string.Join(",", folders), "case-only rename, no temporary folder left");
                        TestAssert.Equal("kept", File.ReadAllText(Path.Combine(ModesDir(ws), "research", "memory.txt")), "data kept");

                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "Options closed");
                        TestAssert.Equal("Default|alpha|research", gui.ReadModes(), "Default first, the rest by name");
                    }
                }
            });

            TestRunner.Run("gui.mode_rename_carries_chats_index_and_tasks", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1",
                        new Dictionary<string, string> { { "embeddingsmodel", "test-embed" } });
                    Program.WriteResearchMode(ws.Path);
                    string research = Path.Combine(ModesDir(ws), "Research");
                    File.AppendAllText(Path.Combine(research, "mode.ini"), "ragenabled=1\r\n");
                    Directory.CreateDirectory(Path.Combine(research, "knowledge"));
                    File.WriteAllText(Path.Combine(research, "knowledge", "notes.txt"), "RESEARCH-NOTE\r\n");
                    File.WriteAllText(Path.Combine(research, "memory.txt"), "kept");

                    // Chats saved in Research (any letter case), in another mode, and in none.
                    string chats = Path.Combine(ws.Path, "chats", "project-1234");
                    Directory.CreateDirectory(chats);
                    string mine = WriteChat(chats, "mine.json", "research");
                    string other = WriteChat(chats, "other.json", "Other");
                    string none = WriteChat(chats, "none.json", null);
                    DateTime modified = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                    File.SetLastWriteTimeUtc(mine, modified);
                    WriteTaskIni(ws, "Mine", "enabled=0\r\nmode=research\r\nprompt=hi\r\n");
                    WriteTaskIni(ws, "Other", "enabled=0\r\nmode=Default\r\nprompt=hi\r\n");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SelectMode("Research");
                        // Indexed and saved (the manifest is written last).
                        string indexRoot = Path.Combine(ws.Path, "rag-index");
                        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                        while (!Directory.Exists(indexRoot)
                            || Directory.GetFiles(indexRoot, "manifest.json", SearchOption.AllDirectories).Length == 0)
                        {
                            TestAssert.True(DateTime.UtcNow < deadline, "Research's knowledge indexed");
                            Thread.Sleep(100);
                        }
                        TestAssert.Equal(1, Directory.GetDirectories(indexRoot).Length, "one index");
                        gui.WaitUntilReady(30000);

                        AutomationElement options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Research");
                        GuiDriver.Click(options, "modeRename");
                        AutomationElement prompt = WaitForPrompt(gui, "Rename Mode");
                        GuiDriver.SetText(prompt, "modeNameBox", "Writer");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(GuiDriver.WaitForClosed(prompt, Wait), "renamed");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "Options closed");

                        TestAssert.Equal("kept", File.ReadAllText(Path.Combine(ModesDir(ws), "Writer", "memory.txt")), "data moved");
                        TestAssert.Equal("Writer", ChatMode(mine), "chat follows (matched ignoring case)");
                        TestAssert.True(File.GetLastWriteTimeUtc(mine) == modified, "its modified time kept");
                        TestAssert.Equal("Other", ChatMode(other), "other mode's chat untouched");
                        TestAssert.True(ChatMode(none) == null, "chat without a mode untouched");
                        TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Mine", "task.ini")), "mode=Writer", "task follows");
                        TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Other", "task.ini")), "mode=Default", "other task untouched");

                        // The index moved with the mode: nothing embedded again but the question.
                        TestAssert.True(gui.WaitForMode("Writer", Wait), "still in the renamed mode");
                        int inputs = server.EmbeddingsInputs.Count;
                        gui.SendTurn("what do my notes say", 60000);
                        TestAssert.Contains(server.LastBody, "RESEARCH-NOTE", "retrieved after the rename");
                        TestAssert.Equal(1, server.EmbeddingsInputs.Count - inputs, "index kept, not rebuilt");

                        options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Writer");
                        GuiDriver.Click(options, "modeDelete");
                        GuiDriver.Click(gui.WaitForDialog("Delete Mode", Wait), "Yes");
                        TestAssert.True(Program.WaitForGone(Path.Combine(ModesDir(ws), "Writer"), Wait), "deleted");
                        GuiDriver.Click(options, "Cancel");
                        TestAssert.Equal(0, Directory.GetDirectories(Path.Combine(ws.Path, "rag-index")).Length, "index removed with the mode");
                    }
                }
            });
        }

        private static string WriteChat(string dir, string name, string mode)
        {
            JObject chat = new JObject { ["title"] = "Research notes" };
            if (mode != null)
                chat["mode"] = mode;
            chat["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "Research notes" });
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, chat.ToString(), new UTF8Encoding(false));
            return path;
        }

        private static string ChatMode(string path)
        {
            return (string)JObject.Parse(File.ReadAllText(path))["mode"];
        }

        private static void WriteTaskIni(TempWorkspace ws, string name, string text)
        {
            string dir = Path.Combine(ws.Path, "tasks", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "task.ini"), text, new UTF8Encoding(false));
        }

        // ---- Tasks ----

        /// <summary>New Task with this name; returns the Tasks window, showing it.</summary>
        private static AutomationElement NewTask(GuiDriver gui, AutomationElement window, string name)
        {
            GuiDriver.Click(window, "NewTaskButton");
            AutomationElement prompt = WaitForPrompt(gui, "New Task");
            GuiDriver.SetText(prompt, "modeNameBox", name);
            GuiDriver.Click(prompt, "modeNameOk");
            TestAssert.True(GuiDriver.WaitForClosed(prompt, Wait), "task created");
            return window;
        }

        /// <summary>Presses Save and returns the error it reported, or null when it saved.</summary>
        private static string SaveError(GuiDriver gui, AutomationElement window)
        {
            GuiDriver.Click(window, "taskSave");
            try
            {
                return gui.AnswerMessageBox("Error", "OK", 1500);
            }
            catch (TestFailureException)
            {
                return null;   // No error box: saved.
            }
        }

        private static string StartDateText(DateTime date)
        {
            return date.ToString("d", CultureInfo.CurrentCulture);
        }

        private static void TaskTests()
        {
            TestRunner.Run("gui.task_settings_round_trip", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    Program.WriteResearchMode(ws.Path);
                    FakeSchtasks.Install(ws.Path);
                    string prompt = "Line one\r\nC:\\path\\to\tfile \"quoted\"";

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement window = NewTask(gui, gui.OpenTasks(Wait), "Morning News");
                        GuiDriver.SetChecked(window, "taskEnabled", false);
                        GuiDriver.SelectRadio(window, "RepeatRadio");
                        GuiDriver.SetText(window, "taskInterval", "2");
                        GuiDriver.SelectComboItem(window, "taskUnit", "months");
                        GuiDriver.SetText(window, "taskStartDate", StartDateText(new DateTime(2026, 12, 7)));
                        GuiDriver.SetText(window, "taskStartTime", "8:30");
                        GuiDriver.SelectRadio(window, "MonthWeekRadio");
                        GuiDriver.SelectComboItem(window, "taskMonthWeek", "last");
                        GuiDriver.SelectComboItem(window, "taskMonthWeekday", CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(DayOfWeek.Friday));
                        GuiDriver.SetText(window, "taskPrompt", prompt);
                        GuiDriver.SelectComboItem(window, "taskMode", "Research");
                        GuiDriver.SetText(window, "taskWorkingDirectory", "%TEMP%");
                        GuiDriver.SetText(window, "taskOutputFile", "C:\\out\\news.txt");
                        GuiDriver.SelectRadio(window, "taskReplaceOutput");
                        TestAssert.True(SaveError(gui, window) == null, "saved");
                        GuiDriver.CloseWindow(window);
                        TestAssert.True(GuiDriver.WaitForClosed(window, Wait), "closed");

                        // A new window reads it back from the task's file.
                        window = gui.OpenTasks(Wait);
                        GuiDriver.SelectListItem(window, "taskList", "Morning News");
                        Thread.Sleep(300);
                        TestAssert.True(!GuiDriver.IsSelected(window, "taskEnabled"), "enabled");
                        TestAssert.True(GuiDriver.IsSelected(window, "RepeatRadio"), "repeat");
                        TestAssert.Equal("2", GuiDriver.GetValue(window, "taskInterval"), "interval");
                        TestAssert.Equal("months", GuiDriver.ComboSelection(window, "taskUnit"), "unit");
                        TestAssert.True(DateTime.Parse(GuiDriver.GetValue(window, "taskStartDate"), CultureInfo.CurrentCulture).Date == new DateTime(2026, 12, 7),
                            "start date: " + GuiDriver.GetValue(window, "taskStartDate"));
                        TestAssert.True(GuiDriver.GetValue(window, "taskStartTime").EndsWith("8:30", StringComparison.Ordinal), "start time");
                        TestAssert.True(GuiDriver.IsSelected(window, "MonthWeekRadio"), "monthly by weekday");
                        TestAssert.Equal("last", GuiDriver.ComboSelection(window, "taskMonthWeek"), "week");
                        TestAssert.Equal(CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(DayOfWeek.Friday),
                            GuiDriver.ComboSelection(window, "taskMonthWeekday"), "weekday");
                        TestAssert.Equal(prompt.Replace("\r\n", "\n"), GuiDriver.GetValue(window, "taskPrompt").Replace("\r\n", "\n"),
                            "prompt with line breaks, backslashes, tabs, quotes");
                        TestAssert.Equal("Research", GuiDriver.ComboSelection(window, "taskMode"), "mode");
                        TestAssert.Equal("%TEMP%", GuiDriver.GetValue(window, "taskWorkingDirectory"), "working directory kept unexpanded");
                        TestAssert.Equal("C:\\out\\news.txt", GuiDriver.GetValue(window, "taskOutputFile"), "output file");
                        TestAssert.True(GuiDriver.IsSelected(window, "taskReplaceOutput"), "replace output");
                    }
                }
            });

            TestRunner.Run("gui.task_validation", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    FakeSchtasks.Install(ws.Path);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement window = NewTask(gui, gui.OpenTasks(Wait), "Check");
                        GuiDriver.SetChecked(window, "taskEnabled", true);
                        GuiDriver.SelectRadio(window, "RepeatRadio");

                        TestAssert.Contains(SaveError(gui, window) ?? "", "prompt", "needs a prompt");
                        GuiDriver.SetText(window, "taskPrompt", "hi");
                        TestAssert.True(SaveError(gui, window) == null, "valid");

                        Func<string, string, string> schedule = (unit, interval) =>
                        {
                            GuiDriver.SelectComboItem(window, "taskUnit", unit);
                            GuiDriver.SetText(window, "taskInterval", interval);
                            return SaveError(gui, window) ?? "";
                        };
                        TestAssert.Contains(schedule("minutes", "1440"), "1 to 1439", "minutes limit");
                        TestAssert.Contains(schedule("hours", "24"), "1 to 23", "hours limit");
                        TestAssert.Contains(schedule("months", "5"), "1, 2, 3, 4, 6 or 12", "months must divide the year");
                        TestAssert.Equal("", schedule("months", "6"), "6 months");
                        TestAssert.True(schedule("months", "0").Length > 0, "zero");
                        GuiDriver.SetText(window, "taskInterval", "1");

                        GuiDriver.SelectRadio(window, "MonthDayRadio");
                        GuiDriver.SetText(window, "taskMonthDay", "32");
                        TestAssert.Contains(SaveError(gui, window) ?? "", "1 to 31", "day of the month");
                        GuiDriver.SelectRadio(window, "MonthWeekRadio");
                        TestAssert.True(SaveError(gui, window) == null, "the day is unused by weekday");

                        GuiDriver.SetText(window, "taskWorkingDirectory", ws.Combine("missing"));
                        TestAssert.Contains(SaveError(gui, window) ?? "", "doesn't exist", "working directory must exist");
                        GuiDriver.SetText(window, "taskWorkingDirectory", "");
                        TestAssert.True(SaveError(gui, window) == null, "saved again");

                        // Names follow folder-name rules; one per name, ignoring case.
                        GuiDriver.Click(window, "NewTaskButton");
                        AutomationElement prompt = WaitForPrompt(gui, "New Task");
                        AssertRefused(prompt, "a:b", "folder-name rules");
                        AssertRefused(prompt, "CHECK", "duplicate ignoring case");
                        GuiDriver.Click(prompt, "Cancel");
                        TestAssert.True(GuiDriver.WaitForClosed(prompt, Wait), "cancelled");
                        GuiDriver.Click(window, "taskRename");
                        prompt = WaitForPrompt(gui, "Rename Task");
                        AssertAllowed(prompt, "check", "own name when renaming");
                        GuiDriver.Click(prompt, "Cancel");
                    }
                }
            });
        }

        // ---- What goes to Task Scheduler ----

        private static XmlNamespaceManager Ns(XmlDocument xml)
        {
            var ns = new XmlNamespaceManager(xml.NameTable);
            ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
            return ns;
        }

        private static string Text(XmlDocument xml, string xpath)
        {
            XmlNode node = xml.SelectSingleNode(xpath, Ns(xml));
            return node != null ? node.InnerText : "(missing " + xpath + ")";
        }

        private static string ChildNames(XmlDocument xml, string xpath)
        {
            XmlNode parent = xml.SelectSingleNode(xpath, Ns(xml));
            if (parent == null)
                return "(missing " + xpath + ")";
            return string.Join(",", parent.ChildNodes.Cast<XmlNode>().Select(n => n.LocalName).ToArray());
        }

        /// <summary>Sets a schedule in the open task, saves it, and returns the XML the GUI registered.</summary>
        private static XmlDocument Register(GuiDriver gui, AutomationElement window, TempWorkspace ws, Action<AutomationElement> set)
        {
            int before = FakeSchtasks.Calls(ws.Path).Count;
            set(window);
            string error = SaveError(gui, window);
            TestAssert.True(error == null, "saved: " + error);
            XmlDocument xml = new XmlDocument();
            xml.LoadXml(FakeSchtasks.WaitForCreateXml(ws.Path, before, Wait));
            return xml;
        }

        private static Action<AutomationElement> Every(int interval, string unit, DateTime start)
        {
            return w =>
            {
                GuiDriver.SelectRadio(w, "RepeatRadio");
                GuiDriver.SelectComboItem(w, "taskUnit", unit);
                GuiDriver.SetText(w, "taskInterval", interval.ToString(CultureInfo.InvariantCulture));
                GuiDriver.SetText(w, "taskStartDate", StartDateText(start));
                GuiDriver.SetText(w, "taskStartTime", start.ToString("H:mm", CultureInfo.InvariantCulture));
            };
        }

        private static void SchedulerTests()
        {
            TestRunner.Run("gui.task_scheduler_definitions", () =>
            {
                if (Environment.OSVersion.Version.Major < 6)
                    TestRunner.Skip("XP uses schtasks arguments covered by scheduler.legacy_args, without /XML");

                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    FakeSchtasks.Install(ws.Path);
                    string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                    // 7 December 2026 is a Monday.
                    DateTime start = new DateTime(2026, 12, 7, 8, 30, 0);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement window = NewTask(gui, gui.OpenTasks(Wait), "News & Notes");
                        GuiDriver.SetChecked(window, "taskEnabled", true);
                        GuiDriver.SetText(window, "taskPrompt", "hi");
                        GuiDriver.SetText(window, "taskWorkingDirectory", ws.Path);

                        XmlDocument xml = Register(gui, window, ws, Every(2, "days", start));
                        TestAssert.Equal("2", Text(xml, "//t:CalendarTrigger/t:ScheduleByDay/t:DaysInterval"), "every 2 days");
                        TestAssert.Equal("2026-12-07T08:30:00", Text(xml, "//t:CalendarTrigger/t:StartBoundary"), "start, local, fixed format");
                        TestAssert.Equal(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), Text(xml, "//t:Exec/t:Command"), "the CLI beside the GUI");
                        TestAssert.Contains(Text(xml, "//t:Exec/t:Arguments"), "--run-task \"News & Notes\"", "arguments");
                        TestAssert.Contains(Text(xml, "//t:Exec/t:Arguments"), "--data-dir", "the GUI's data folder passed on");
                        TestAssert.Equal(ws.Path, Text(xml, "//t:Exec/t:WorkingDirectory"), "working directory");
                        TestAssert.Equal("InteractiveToken", Text(xml, "//t:Principal/t:LogonType"), "only when logged on, no password");
                        TestAssert.Equal(user, Text(xml, "//t:Principal/t:UserId"), "as the user");
                        TestAssert.Equal("false", Text(xml, "//t:Settings/t:DisallowStartIfOnBatteries"), "runs on battery");
                        TestAssert.Equal("true", Text(xml, "//t:Settings/t:StartWhenAvailable"), "catches up a missed run");

                        FakeSchtasks.Call create = FakeSchtasks.Calls(ws.Path).Last(c => c.Xml != null);
                        string taskName = create.Args[Array.IndexOf(create.Args, "/TN") + 1];
                        TestAssert.True(taskName.StartsWith("SimpleLLMChat-", StringComparison.Ordinal) && taskName.EndsWith("-News & Notes", StringComparison.Ordinal),
                            "named for the app, the data folder and the task: " + taskName);

                        xml = Register(gui, window, ws, Every(3, "weeks", start));
                        TestAssert.Equal("3", Text(xml, "//t:ScheduleByWeek/t:WeeksInterval"), "every 3 weeks");
                        TestAssert.True(xml.SelectSingleNode("//t:ScheduleByWeek/t:DaysOfWeek/t:Monday", Ns(xml)) != null, "on the start date's weekday");

                        xml = Register(gui, window, ws, w =>
                        {
                            Every(3, "months", start)(w);
                            GuiDriver.SelectRadio(w, "MonthDayRadio");
                            GuiDriver.SetText(w, "taskMonthDay", "15");
                        });
                        TestAssert.Equal("15", Text(xml, "//t:ScheduleByMonth/t:DaysOfMonth/t:Day"), "on day 15");
                        TestAssert.Equal("March,June,September,December", ChildNames(xml, "//t:ScheduleByMonth/t:Months"), "every 3rd month from December");

                        xml = Register(gui, window, ws, Every(3, "months", new DateTime(2026, 2, 10, 9, 0, 0)));
                        TestAssert.Equal("February,May,August,November", ChildNames(xml, "//t:ScheduleByMonth/t:Months"), "every 3 from February");

                        xml = Register(gui, window, ws, w =>
                        {
                            Every(1, "months", start)(w);
                            GuiDriver.SelectRadio(w, "MonthWeekRadio");
                            GuiDriver.SelectComboItem(w, "taskMonthWeek", "second");
                            GuiDriver.SelectComboItem(w, "taskMonthWeekday", CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(DayOfWeek.Tuesday));
                        });
                        TestAssert.Equal("2", Text(xml, "//t:ScheduleByMonthDayOfWeek/t:Weeks/t:Week"), "second week");
                        TestAssert.Equal("Tuesday", ChildNames(xml, "//t:ScheduleByMonthDayOfWeek/t:DaysOfWeek"), "on Tuesday");
                        TestAssert.Equal(12, xml.SelectSingleNode("//t:ScheduleByMonthDayOfWeek/t:Months", Ns(xml)).ChildNodes.Count, "every month");

                        xml = Register(gui, window, ws, w => GuiDriver.SelectComboItem(w, "taskMonthWeek", "last"));
                        TestAssert.Equal("Last", Text(xml, "//t:ScheduleByMonthDayOfWeek/t:Weeks/t:Week"), "last week");

                        xml = Register(gui, window, ws, Every(15, "minutes", start));
                        TestAssert.Equal("PT15M", Text(xml, "//t:TimeTrigger/t:Repetition/t:Interval"), "every 15 minutes");
                        xml = Register(gui, window, ws, Every(2, "hours", start));
                        TestAssert.Equal("PT2H", Text(xml, "//t:TimeTrigger/t:Repetition/t:Interval"), "every 2 hours");

                        xml = Register(gui, window, ws, w => GuiDriver.SelectRadio(w, "OnceRadio"));
                        TestAssert.True(xml.SelectSingleNode("//t:TimeTrigger/t:Repetition", Ns(xml)) == null, "once: no repetition");
                        TestAssert.Equal("2026-12-07T08:30:00", Text(xml, "//t:TimeTrigger/t:StartBoundary"), "once: at the start");

                        xml = Register(gui, window, ws, w => GuiDriver.SelectRadio(w, "LogonRadio"));
                        TestAssert.Equal(user, Text(xml, "//t:LogonTrigger/t:UserId"), "at the user's logon");

                        // Disabling removes it from Task Scheduler (once Task Scheduler says it has it).
                        FakeSchtasks.SetQueryOutput(ws.Path, "\"\\" + taskName + "\",\"N/A\",\"Ready\"\r\n");
                        int before = FakeSchtasks.Calls(ws.Path).Count;
                        GuiDriver.SetChecked(window, "taskEnabled", false);
                        TestAssert.True(SaveError(gui, window) == null, "saved disabled");
                        TestAssert.True(FakeSchtasks.Calls(ws.Path).Skip(before).Any(c => c.Args.Contains("/Delete") && c.Args.Contains(taskName)),
                            "unregistered");
                    }

                    // Another data folder schedules under another name.
                    using (TempWorkspace other = Program.PackageGuiWorkspace())
                    {
                        Program.WriteGuiIni(other.Path, server.BaseUrl + "/v1");
                        FakeSchtasks.Install(other.Path);
                        using (GuiDriver gui = new GuiDriver(other.Path))
                        {
                            gui.WaitUntilReady(30000);
                            AutomationElement window = NewTask(gui, gui.OpenTasks(Wait), "News & Notes");
                            GuiDriver.SetChecked(window, "taskEnabled", true);
                            GuiDriver.SetText(window, "taskPrompt", "hi");
                            Register(gui, window, other, Every(1, "days", start));
                            FakeSchtasks.Call first = FakeSchtasks.Calls(ws.Path).First(c => c.Xml != null);
                            FakeSchtasks.Call second = FakeSchtasks.Calls(other.Path).First(c => c.Xml != null);
                            TestAssert.True(first.Args[Array.IndexOf(first.Args, "/TN") + 1] != second.Args[Array.IndexOf(second.Args, "/TN") + 1],
                                "--data-dir folders kept apart");
                        }
                    }
                }
            });

            TestRunner.Run("gui.task_next_run_from_scheduler", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    FakeSchtasks.Install(ws.Path);
                    // Query an existing task without registering it (XP may prompt for a password).
                    WriteTaskIni(ws, "Daily", "enabled=1\r\nprompt=hi\r\n");
                    string name;
                    string previous = AppPaths.DataDirectoryOverride;
                    try
                    {
                        AppPaths.DataDirectoryOverride = ws.Path;
                        name = ScheduledTasks.SchedulerNameFor("Daily");
                    }
                    finally { AppPaths.DataDirectoryOverride = previous; }

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);

                        // As schtasks /Query /FO CSV prints it: quoted fields, quotes doubled inside.
                        FakeSchtasks.SetQueryOutput(ws.Path, "\"Other\",\"N/A\",\"Ready\"\r\n\"\\" + name + "\",\"12/8/2026 9:00:00 AM, \"\"soon\"\"\",\"Ready\"\r\n");
                        AutomationElement window = gui.OpenTasks(Wait);
                        GuiDriver.SelectListItem(window, "taskList", "Daily");
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(Wait);
                        string next;
                        while ((next = GuiDriver.GetValue(window, "taskNextRun")).Contains("checking") && DateTime.UtcNow < deadline)
                            Thread.Sleep(100);
                        TestAssert.Equal("Next run: 12/8/2026 9:00:00 AM, \"soon\"", next, "next run read from Task Scheduler");

                        FakeSchtasks.SetQueryOutput(ws.Path, "\"\\" + name + "\",\"N/A\",\"Ready\"\r\n");
                        GuiDriver.CloseWindow(window);
                        GuiDriver.WaitForClosed(window, Wait);
                        window = gui.OpenTasks(Wait);
                        GuiDriver.SelectListItem(window, "taskList", "Daily");
                        deadline = DateTime.UtcNow.AddMilliseconds(Wait);
                        while ((next = GuiDriver.GetValue(window, "taskNextRun")).Contains("checking") && DateTime.UtcNow < deadline)
                            Thread.Sleep(100);
                        TestAssert.Equal("Next run: none", next, "no next run");
                    }
                }
            });

            TestRunner.Run("gui.live_task_scheduler", () =>
            {
                if (Environment.GetEnvironmentVariable("SLLMC_LIVE_SCHEDULER") != "1")
                    TestRunner.Skip("set SLLMC_LIVE_SCHEDULER=1 to register test tasks with Task Scheduler");

                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    // Far in the future: none of these runs before it is removed.
                    DateTime start = new DateTime(2099, 3, 31, 9, 0, 0);
                    var schedules = new List<KeyValuePair<string, Action<AutomationElement>>>
                    {
                        new KeyValuePair<string, Action<AutomationElement>>("minutes", Every(15, "minutes", start)),
                        new KeyValuePair<string, Action<AutomationElement>>("hours", Every(2, "hours", start)),
                        new KeyValuePair<string, Action<AutomationElement>>("days", Every(2, "days", start)),
                        new KeyValuePair<string, Action<AutomationElement>>("weeks", Every(2, "weeks", start)),
                        new KeyValuePair<string, Action<AutomationElement>>("months", Every(3, "months", start)),
                        new KeyValuePair<string, Action<AutomationElement>>("weekday", w =>
                        {
                            Every(1, "months", start)(w);
                            GuiDriver.SelectRadio(w, "MonthWeekRadio");
                            GuiDriver.SelectComboItem(w, "taskMonthWeek", "last");
                        }),
                        new KeyValuePair<string, Action<AutomationElement>>("once", w => { Every(1, "days", start)(w); GuiDriver.SelectRadio(w, "OnceRadio"); }),
                        new KeyValuePair<string, Action<AutomationElement>>("logon", w => GuiDriver.SelectRadio(w, "LogonRadio"))
                    };

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement window = NewTask(gui, gui.OpenTasks(Wait), "Live Test " + Guid.NewGuid().ToString("N").Substring(0, 8));
                        try
                        {
                            GuiDriver.SetChecked(window, "taskEnabled", true);
                            GuiDriver.SetText(window, "taskPrompt", "hi");
                            foreach (KeyValuePair<string, Action<AutomationElement>> schedule in schedules)
                            {
                                schedule.Value(window);
                                string error = SaveError(gui, window);
                                TestAssert.True(error == null, schedule.Key + ": saved: " + error);
                                // Registered: Task Scheduler reports the task back.
                                DateTime deadline = DateTime.UtcNow.AddMilliseconds(Wait);
                                string next;
                                while (((next = GuiDriver.GetValue(window, "taskNextRun")).Contains("checking")
                                    || next.Contains("not scheduled")) && DateTime.UtcNow < deadline)
                                    Thread.Sleep(200);
                                TestAssert.True(!next.Contains("not scheduled") && !next.Contains("checking"), schedule.Key + ": registered: " + next);
                                TestLog.Info(schedule.Key + ": " + next);
                            }
                        }
                        finally
                        {
                            // Deleting the task removes it from Task Scheduler too.
                            GuiDriver.Click(window, "taskDelete");
                            GuiDriver.Click(gui.WaitForDialog("Delete Task", Wait), "Yes");
                        }
                    }
                }
            });
        }

        // ---- Settings, the sidebar, approvals, models ----

        private static void OtherTests()
        {
            TestRunner.Run("gui.mcp_authentication", () =>
            {
                using (var model = new FakeOpenAiServer())
                using (var ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, model.BaseUrl + "/v1");
                    using (var gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        var options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "MCP");
                        GuiDriver.Click(options, "Add");
                        TestAssert.Equal("Streamable HTTP", GuiDriver.ComboSelection(options, "McpTransport"), "new server transport");
                        GuiDriver.SetText(options, "McpUrl", "https://example.org/mcp");
                        TestAssert.Equal("None", GuiDriver.ComboSelection(options, "McpAuth"), "default authentication");
                        TestAssert.Equal("Idle", GuiDriver.GetValue(options, "McpStatus"), "persistent idle status");
                        var refresh = options.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.NameProperty, "Test/Refresh Tools"));
                        var list = options.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.AutomationIdProperty, "McpList"));
                        TestAssert.True(!refresh.Current.IsOffscreen &&
                            refresh.Current.BoundingRectangle.Bottom <= list.Current.BoundingRectangle.Bottom + 1,
                            "refresh button visible in server row without scrolling");
                        GuiDriver.SelectComboItem(options, "McpAuth", "Bearer token");
                        TestAssert.True(GuiDriver.IsShown(options, "McpBearer"), "bearer field");
                        GuiDriver.SelectComboItem(options, "McpAuth", "OAuth");
                        TestAssert.True(!GuiDriver.IsShown(options, "McpBearer"), "bearer hidden");
                        TestAssert.True(!GuiDriver.IsEnabled(options, "McpSignOut"), "no credentials to clear");
                        // Leave discovery pending so the button can cancel without launching a browser.
                        string url;
                        using (var pending = TestHttpListener.StartLoopback(out url))
                        {
                            GuiDriver.SetText(options, "McpUrl", url + "/mcp");
                            var button = options.FindFirst(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.AutomationIdProperty, "McpAuthenticate"));
                            GuiDriver.Click(options, "McpAuthenticate");
                            TestAssert.True(SpinWait.SpinUntil(() => button.Current.Name == "Cancel", 5000), "cancel available");
                            GuiDriver.Click(options, "McpAuthenticate");
                            TestAssert.True(SpinWait.SpinUntil(() => button.Current.Name == "Authenticate", 5000), "canceled");
                        }
                        GuiDriver.SetText(options, "McpUrl", "https://example.org/mcp");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "saved");
                        options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "MCP");
                        TestAssert.Equal("OAuth", GuiDriver.ComboSelection(options, "McpAuth"), "OAuth restored");
                        GuiDriver.Click(options, "Cancel");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "closed before loading tokens");
                        var file = new McpSettings(ws.Path);
                        var server = file.Servers[0];
                        server.ClientId = "registered-client";
                        server.ClientSecret = "test-secret";
                        server.Scope = "read";
                        server.CallbackPort = 8765;
                        file.Save();
                        var tokens = new JObject {
                            [server.Name] = new JObject {
                                ["identity"] = server.Identity, ["client_id"] = "registered-client",
                                ["endpoint"] = "https://example.org/token", ["resource"] = server.Url,
                                ["expires_at"] = DateTime.UtcNow.AddHours(1).ToString("o"),
                                ["access_token"] = "sample-access", ["refresh_token"] = "sample-refresh"
                            }
                        };
                        File.WriteAllText(ws.Combine("mcp-oauth-tokens.json"), tokens.ToString());
                        options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "MCP");
                        TestAssert.True(GuiDriver.IsEnabled(options, "McpSignOut"), "saved credentials recognized");
                        GuiDriver.SetText(options, "McpName", "Renamed");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "saved after rename");
                        var saved = new McpConfig(ws.Path).Servers[0];
                        TestAssert.Equal("registered-client", saved.ClientId, "preserved client ID");
                        TestAssert.Equal("test-secret", saved.ClientSecret, "preserved client secret");
                        TestAssert.Equal("read", saved.Scope, "preserved scope");
                        TestAssert.Equal(8765, saved.CallbackPort, "preserved callback port");
                    }
                }
            });

            TestRunner.Run("gui.mcp_settings", () =>
            {
                using (var model = new FakeOpenAiServer())
                using (var ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, model.BaseUrl + "/v1");
                    using (var gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        var options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "MCP");
                        TestAssert.Equal("(none)", GuiDriver.ComboSelection(options, "McpList"), "empty server list");
                        TestAssert.True(!GuiDriver.IsShown(options, "McpStatus"), "status hidden without servers");
                        GuiDriver.Click(options, "Add");
                        GuiDriver.SelectComboItem(options, "McpTransport", "stdio");
                        GuiDriver.SetText(options, "McpName", "Demo");
                        GuiDriver.SetText(options, "McpCommand", "example.exe");
                        GuiDriver.SetText(options, "McpArgs", "--folder\r\nC:\\My Files");
                        GuiDriver.SetText(options, "McpEnv", "LEVEL=debug\r\nTOKEN=x=y");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "MCP settings saved");
                        var config = new ConfigHandler(Path.Combine(ws.Path, "globalsettings.ini"), Program.DefaultModeIni(ws.Path));
                        TestAssert.True(File.Exists(Path.Combine(ws.Path, "mcp.json")), "separate MCP file");
                        TestAssert.True(!File.ReadAllText(Path.Combine(ws.Path, "globalsettings.ini")).Contains("mcpservers="), "no embedded servers");
                        var server = new McpConfig(ws.Path).Servers[0];
                        TestAssert.Equal("Demo", server.Name, "server");
                        TestAssert.Equal("example.exe", server.Command, "command");
                        TestAssert.Equal(@"C:\My Files", server.Arguments[1], "one argument with spaces");
                        TestAssert.Equal("x=y", server.Environment["TOKEN"], "split at first equals");
                        TestAssert.True(!config.GetAllValues().ContainsKey("mcpservers"), "private to MCP");
                        AtomicFile.WriteAllBytes(server.CachePath, Encoding.UTF8.GetBytes("{\"name\":\"Demo\",\"tools\":[{\"name\":\"search\",\"inputSchema\":{\"type\":\"object\"}}]}"));
                        options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Tools");
                        var name = options.FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.NameProperty, "Demo/search"));
                        TestAssert.True(name != null, "server/tool row");
                        var row = TreeWalker.RawViewWalker.GetParent(name);
                        var off = row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Off"));
                        TestAssert.True(((SelectionItemPattern)off.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected, "off by default");
                        var ask = row.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Ask Me"));
                        ((SelectionItemPattern)ask.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "mode saved");
                        config.LoadMode(Program.DefaultModeIni(ws.Path));
                        TestAssert.True(config.GetList(AppSettings.EnabledTools).Contains("Demo__search"), "prefixed identifier");
                        TestAssert.True(config.GetList(AppSettings.ToolsRequiringApproval).Contains("Demo__search"), "approval");
                        options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "MCP");
                        TestAssert.Equal("Demo", GuiDriver.GetValue(options, "McpName"), "reload");
                        TestAssert.Equal("stdio", GuiDriver.ComboSelection(options, "McpTransport"), "saved transport");
                        GuiDriver.Click(options, "Remove");
                        TestAssert.Equal("(none)", GuiDriver.ComboSelection(options, "McpList"), "empty server list");
                        TestAssert.True(!GuiDriver.IsShown(options, "McpStatus"), "status hidden after removal");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "removal saved");
                        TestAssert.Equal(0, new McpConfig(ws.Path).Servers.Count, "removed");
                    }
                }
            });

            TestRunner.Run("gui.settings_written_by_scope", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    File.AppendAllText(Program.DefaultModeIni(ws.Path), "[Tools]\r\ntooltimeout.x=5\r\n");
                    string prompt = "Hello\r\nthere C:\\temp\\x and\ttab";

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Chats");
                        TestAssert.Equal("4", GuiDriver.GetValue(options, "MaxContextImagesTextBox"), "default image limit");
                        GuiDriver.SetText(options, "MaxContextImagesTextBox", "2");
                        TestAssert.Equal("50", GuiDriver.GetValue(options, "ChatHistoryLimitTextBox"), "a missing setting shows its default");
                        GuiDriver.SelectTreeItem(options, "Default");
                        GuiDriver.SetText(options, "modeSysPrompt", prompt);
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, Wait), "Options closed");

                        string mode = File.ReadAllText(Program.DefaultModeIni(ws.Path));
                        TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "globalsettings.ini")), "maxcontextimages=2", "global image limit");
                        TestAssert.Equal(1, mode.Split(new[] { "[Tools]" }, StringSplitOptions.None).Length - 1, "extra lines join their section");
                        TestAssert.Contains(mode, "tooltimeout.x=5", "extra line kept");
                        TestAssert.True(!System.Text.RegularExpressions.Regex.IsMatch(mode, @"\[[^\]]+\]\s*(\[|$)"),
                            "no empty sections:\n" + mode);

                        // The prompt reaches the model exactly as typed.
                        gui.SendTurn("hi", 60000);
                        string system = (string)JObject.Parse(server.LastBody)["messages"][0]["content"];
                        TestAssert.Contains(system.Replace("\r\n", "\n"), prompt.Replace("\r\n", "\n"), "prompt round trip");
                    }
                }
            });

            TestRunner.Run("gui.sidebar_lists_chat_files", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    // Find the folder this window's chats are saved in by saving one.
                    string folder;
                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("find the folder", 60000);
                        TestAssert.True(Program.WaitForChatFile(ws.Path, "find the folder", Wait), "saved");
                        string saved = Directory.GetFiles(Path.Combine(ws.Path, "chats"), "*.json", SearchOption.AllDirectories).Single();
                        folder = Path.GetDirectoryName(saved);
                        gui.RequestClose();
                        gui.GuiProcess.WaitForExit(Wait);
                        File.Delete(saved);
                    }

                    string titled = Path.Combine(folder, "titled.json");
                    File.WriteAllText(titled, "{\"title\":\"Fix the build\",\"messages\":[{\"role\":\"user\",\"content\":\"x\"}]}");
                    string legacy = Path.Combine(folder, "legacy chat.json");
                    File.WriteAllText(legacy, "[{\"role\":\"user\",\"content\":\"old\"}]");
                    string broken = Path.Combine(folder, "broken.json");
                    File.WriteAllText(broken, "{\"title\":");
                    File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a chat");
                    File.SetLastWriteTime(legacy, new DateTime(2026, 1, 1));
                    File.SetLastWriteTime(broken, new DateTime(2026, 2, 1));
                    File.SetLastWriteTime(titled, new DateTime(2026, 3, 1));

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        TestAssert.True(gui.WaitForHistory("Fix the build|broken|legacy chat", Wait),
                            "newest first; stored title, else the file name; .json files only: " + gui.ReadHistory());
                    }
                }
            });

            TestRunner.Run("gui.approval_shows_arguments", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    FixtureTools.Write(ws.Path);
                    File.AppendAllText(Program.DefaultModeIni(ws.Path), "[Tools]\r\ntools=fix_echo\r\ntoolsrequiringapproval=fix_echo\r\n");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        Func<string, string> shown = arguments =>
                        {
                            server.EnqueueToolCall("fix_echo", "call_1", arguments);
                            gui.Submit("call it");
                            string text = gui.AnswerApproval(false, 30000).Arguments;
                            gui.WaitForTurnComplete(60000);
                            return text;
                        };

                        string text1 = shown("{\"path\":\"C:\\\\temp\\\\new.cs\",\"content\":\"line one\\nline two\",\"overwrite\":true,\"count\":3}");
                        TestAssert.Contains(text1, "path: C:\\temp\\new.cs", "single-line field, backslashes kept");
                        TestAssert.Contains(text1, "content:\r\n    line one\r\n    line two", "multi-line field indented as a block");
                        TestAssert.Contains(text1, "overwrite: true", "boolean");
                        TestAssert.Contains(text1, "count: 3", "number");

                        string text2 = shown("{\"path\":\"a.txt\",\"edits\":[{\"old_string\":\"x\",\"new_string\":\"y\\nz\"}]}");
                        TestAssert.Contains(text2, "edits:\r\n    [1]:\r\n        old_string: x", "array items numbered and indented");
                        TestAssert.Contains(text2, "        new_string:\r\n            y\r\n            z", "nested block");

                        TestAssert.Equal("(no arguments)", shown("{}"), "empty object");
                        TestAssert.Equal("{\"command\": \"echo\n", shown("{\"command\": \"echo\\n"), "invalid JSON shown raw, unescaped");
                    }
                }
            });

            TestRunner.Run("gui.model_list", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement options = gui.OpenOptions(Wait);
                        GuiDriver.SelectTreeItem(options, "Default");
                        GuiDriver.Click(options, "ModelListButton");
                        AutomationElement chooser = gui.WaitForDialog("Select Model", Wait);
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(Wait);
                        while (GuiDriver.GetValue(chooser, "StatusText") != "1 model found" && DateTime.UtcNow < deadline)
                            Thread.Sleep(100);
                        TestAssert.Equal("1 model found", GuiDriver.GetValue(chooser, "StatusText"), "listed from the server");
                        GuiDriver.SelectListItem(chooser, "ModelsListBox", "test-model");
                        GuiDriver.CloseWindow(chooser);
                        GuiDriver.WaitForClosed(chooser, Wait);

                        // No server: says so instead of asking.
                        GuiDriver.SelectTreeItem(options, "Providers");
                        GuiDriver.SetText(options, "ServerTextBox", "");
                        GuiDriver.SelectTreeItem(options, "Default");
                        GuiDriver.Click(options, "ModelListButton");
                        TestAssert.Contains(gui.AnswerMessageBox("Model List", "OK", Wait), "Select a provider with a valid server URL", "empty URL");
                        GuiDriver.Click(options, "Cancel");
                    }
                }
            });
        }
    }
}
