using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// What the GUI hands schtasks.exe for a scheduled task: the XML definition (Vista and
    /// later) and XP's /Create options. scheduler.live_register also registers each kind of
    /// schedule with this machine's Task Scheduler (and removes it); it runs only when
    /// SLLMC_LIVE_SCHEDULER=1, since it changes the machine.
    /// </summary>
    internal static class SchedulerTests
    {
        private const string Command = @"C:\Apps\SimpleLLMChat\SimpleLLMChatCLI.exe";
        private const string User = @"PC\tester";

        public static void Run()
        {
            TestRunner.Run("scheduler.xml_triggers", () =>
            {
                // 7 December 2026 is a Monday.
                DateTime start = new DateTime(2026, 12, 7, 8, 30, 0);

                XmlDocument xml = Build(Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Days, start));
                TestAssert.Equal("2", Text(xml, "//t:CalendarTrigger/t:ScheduleByDay/t:DaysInterval"), "every 2 days");
                TestAssert.Equal("2026-12-07T08:30:00", Text(xml, "//t:CalendarTrigger/t:StartBoundary"), "start, local, fixed format");
                TestAssert.Equal(Command, Text(xml, "//t:Exec/t:Command"), "command");
                TestAssert.Equal("--run-task \"News & Notes\"", Text(xml, "//t:Exec/t:Arguments"), "arguments, escaped in the XML");
                TestAssert.Equal(@"C:\Work", Text(xml, "//t:Exec/t:WorkingDirectory"), "working directory");
                TestAssert.Equal("InteractiveToken", Text(xml, "//t:Principal/t:LogonType"), "only when logged on, no password");
                TestAssert.Equal(User, Text(xml, "//t:Principal/t:UserId"), "as the user");
                TestAssert.Equal("false", Text(xml, "//t:Settings/t:DisallowStartIfOnBatteries"), "runs on battery");
                TestAssert.Equal("true", Text(xml, "//t:Settings/t:StartWhenAvailable"), "catches up a missed run");

                xml = Build(Task(TaskScheduleKind.Repeat, 3, TaskRepeatUnit.Weeks, start));
                TestAssert.Equal("3", Text(xml, "//t:ScheduleByWeek/t:WeeksInterval"), "every 3 weeks");
                TestAssert.True(xml.SelectSingleNode("//t:ScheduleByWeek/t:DaysOfWeek/t:Monday", Ns(xml)) != null, "on the start date's weekday");

                xml = Build(Task(TaskScheduleKind.Repeat, 3, TaskRepeatUnit.Months, start));
                ScheduledTask monthly = Task(TaskScheduleKind.Repeat, 3, TaskRepeatUnit.Months, start);
                monthly.MonthDay = 15;
                xml = Build(monthly);
                TestAssert.Equal("15", Text(xml, "//t:ScheduleByMonth/t:DaysOfMonth/t:Day"), "on day 15");
                TestAssert.Equal("March,June,September,December", ChildNames(xml, "//t:ScheduleByMonth/t:Months"), "every 3rd month from December");

                ScheduledTask weekday = Task(TaskScheduleKind.Repeat, 1, TaskRepeatUnit.Months, start);
                weekday.MonthWeek = 2;
                weekday.MonthWeekday = DayOfWeek.Tuesday;
                xml = Build(weekday);
                TestAssert.Equal("2", Text(xml, "//t:ScheduleByMonthDayOfWeek/t:Weeks/t:Week"), "second week");
                TestAssert.Equal("Tuesday", ChildNames(xml, "//t:ScheduleByMonthDayOfWeek/t:DaysOfWeek"), "on Tuesday");
                TestAssert.Equal(12, xml.SelectSingleNode("//t:ScheduleByMonthDayOfWeek/t:Months", Ns(xml)).ChildNodes.Count, "every month");
                weekday.MonthWeek = 5;
                TestAssert.Equal("Last", Text(Build(weekday), "//t:ScheduleByMonthDayOfWeek/t:Weeks/t:Week"), "last week");

                xml = Build(Task(TaskScheduleKind.Repeat, 15, TaskRepeatUnit.Minutes, start));
                TestAssert.Equal("PT15M", Text(xml, "//t:TimeTrigger/t:Repetition/t:Interval"), "every 15 minutes");
                xml = Build(Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Hours, start));
                TestAssert.Equal("PT2H", Text(xml, "//t:TimeTrigger/t:Repetition/t:Interval"), "every 2 hours");

                xml = Build(Task(TaskScheduleKind.Once, 1, TaskRepeatUnit.Days, start));
                TestAssert.True(xml.SelectSingleNode("//t:TimeTrigger/t:Repetition", Ns(xml)) == null, "once: no repetition");
                TestAssert.Equal("2026-12-07T08:30:00", Text(xml, "//t:TimeTrigger/t:StartBoundary"), "once: at the start");

                xml = Build(Task(TaskScheduleKind.AtLogon, 1, TaskRepeatUnit.Days, start));
                TestAssert.Equal(User, Text(xml, "//t:LogonTrigger/t:UserId"), "at the user's logon");
            });

            TestRunner.Run("scheduler.legacy_args", () =>
            {
                DateTime start = new DateTime(2026, 12, 7, 8, 30, 0);
                string command = "\"" + Command + "\" --run-task \"Daily\"";

                string args = Legacy(Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Days, start), command);
                TestAssert.Contains(args, "/TN \"SimpleLLMChat-Daily\"", "task name");
                TestAssert.Contains(args, "/TR \"\\\"" + Command + "\\\" --run-task \\\"Daily\\\"\"", "command, inner quotes escaped");
                TestAssert.Contains(args, "/SC DAILY /MO 2", "every 2 days");
                TestAssert.Contains(args, "/ST 08:30:00", "time with seconds (XP)");
                TestAssert.Contains(args, "/RU \"" + User + "\" /RP \"secret\"", "as the user, with the password");

                TestAssert.Contains(Legacy(Task(TaskScheduleKind.Repeat, 1, TaskRepeatUnit.Weeks, start), command), "/SC WEEKLY /MO 1 /D MON", "weekly on Monday");
                TestAssert.Contains(Legacy(Task(TaskScheduleKind.Repeat, 1, TaskRepeatUnit.Months, start), command), "/SC MONTHLY /MO 1 /D 7", "monthly on day 7");
                ScheduledTask weekday = Task(TaskScheduleKind.Repeat, 3, TaskRepeatUnit.Months, start);
                weekday.MonthWeek = 5;
                weekday.MonthWeekday = DayOfWeek.Friday;
                TestAssert.Contains(Legacy(weekday, command), "/SC MONTHLY /MO LAST /D FRI /M MAR,JUN,SEP,DEC", "last Friday, months by name");
                TestAssert.Contains(Legacy(Task(TaskScheduleKind.Repeat, 30, TaskRepeatUnit.Minutes, start), command), "/SC MINUTE /MO 30", "minutes");
                TestAssert.Contains(Legacy(Task(TaskScheduleKind.Once, 1, TaskRepeatUnit.Days, start), command), "/SC ONCE", "once");
                string logon = Legacy(Task(TaskScheduleKind.AtLogon, 1, TaskRepeatUnit.Days, start), command);
                TestAssert.True(logon.Contains("/SC ONLOGON") && !logon.Contains("/ST"), "logon: no start time");

                foreach (string password in new[] { "", "secret", "pa\"ss", "back\\slash", "ends\\", "q\\\"x", "two words" })
                {
                    string[] parsed = ParseCommandLine("x.exe " + WindowsTaskScheduler.QuoteArg(password));
                    TestAssert.True(parsed.Length == 2 && parsed[1] == password, "password round trip: " + password);
                }

                string date = WindowsTaskScheduler.LegacyDate(start);
                TestAssert.True(date.Contains("2026") && date.Contains("12") && date.Contains("07"), "date in numbers: " + date);
            });

            TestRunner.Run("scheduler.parse_csv", () =>
            {
                List<string> fields = WindowsTaskScheduler.ParseCsvLine("\"\\SimpleLLMChat-Daily\",\"12/8/2026 9:00:00 AM\",\"Ready\"");
                TestAssert.Equal(3, fields.Count, "three fields");
                TestAssert.Equal("\\SimpleLLMChat-Daily", fields[0], "name");
                TestAssert.Equal("12/8/2026 9:00:00 AM", fields[1], "next run");
                TestAssert.Equal("a,\"b\"", WindowsTaskScheduler.ParseCsvLine("\"a,\"\"b\"\"\",c")[0], "comma and doubled quotes inside quotes");
            });

            TestRunner.Run("scheduler.live_register", () =>
            {
                if (Environment.GetEnvironmentVariable("SLLMC_LIVE_SCHEDULER") != "1")
                    TestRunner.Skip("set SLLMC_LIVE_SCHEDULER=1 to register test tasks with Task Scheduler");
                if (Environment.OSVersion.Version.Major < 6)
                    TestRunner.Skip("XML registration is Vista and later");

                // Far in the future: none of these runs before it is removed.
                DateTime start = new DateTime(2099, 3, 31, 9, 0, 0);
                ScheduledTask weekday = Task(TaskScheduleKind.Repeat, 1, TaskRepeatUnit.Months, start);
                weekday.MonthWeek = 5;
                weekday.MonthWeekday = DayOfWeek.Friday;
                var tasks = new Dictionary<string, ScheduledTask>
                {
                    { "minutes", Task(TaskScheduleKind.Repeat, 15, TaskRepeatUnit.Minutes, start) },
                    { "hours", Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Hours, start) },
                    { "days", Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Days, start) },
                    { "weeks", Task(TaskScheduleKind.Repeat, 2, TaskRepeatUnit.Weeks, start) },
                    { "months", Task(TaskScheduleKind.Repeat, 3, TaskRepeatUnit.Months, start) },
                    { "weekday", weekday },
                    { "once", Task(TaskScheduleKind.Once, 1, TaskRepeatUnit.Days, start) },
                    { "logon", Task(TaskScheduleKind.AtLogon, 1, TaskRepeatUnit.Days, start) }
                };

                string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                string prefix = "SimpleLLMChat-Test-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-";
                string xmlPath = Path.Combine(Path.GetTempPath(), prefix + "task.xml");
                try
                {
                    foreach (KeyValuePair<string, ScheduledTask> entry in tasks)
                    {
                        entry.Value.WorkingDirectory = Path.GetTempPath();
                        WindowsTaskScheduler.SaveXml(WindowsTaskScheduler.BuildXml(entry.Value,
                            Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\cmd.exe"), "/c exit", user), xmlPath);
                        string name = prefix + entry.Key;

                        string output;
                        int code = Schtasks("/Create /TN \"" + name + "\" /XML \"" + xmlPath + "\" /F", out output);
                        TestAssert.Equal(0, code, entry.Key + ": registered: " + output);
                        code = Schtasks("/Query /TN \"" + name + "\" /FO CSV /NH", out output);
                        TestAssert.Equal(0, code, entry.Key + ": listed: " + output);
                        List<string> fields = WindowsTaskScheduler.ParseCsvLine(output.Trim());
                        TestAssert.Equal("\\" + name, fields[0], entry.Key + ": name as queried");
                        TestLog.Info(entry.Key + ": next run " + (fields.Count > 1 ? fields[1] : "?"));
                    }
                }
                finally
                {
                    foreach (string kind in tasks.Keys)
                    {
                        string ignored;
                        Schtasks("/Delete /TN \"" + prefix + kind + "\" /F", out ignored);
                    }
                    try { File.Delete(xmlPath); }
                    catch (IOException) { }
                }
            });
        }

        private static ScheduledTask Task(TaskScheduleKind kind, int interval, TaskRepeatUnit unit, DateTime start)
        {
            return new ScheduledTask
            {
                Name = "Daily",
                Schedule = kind,
                Interval = interval,
                Unit = unit,
                Start = start,
                MonthDay = start.Day,
                WorkingDirectory = @"C:\Work",
                Prompt = "hi"
            };
        }

        private static XmlDocument Build(ScheduledTask task)
        {
            task.Name = "News & Notes";
            var xml = new XmlDocument();
            xml.LoadXml(WindowsTaskScheduler.BuildXml(task, Command, "--run-task \"News & Notes\"", User).ToString());
            return xml;
        }

        // Without --data-dir, as installed: the plain SimpleLLMChat-<name>.
        private static string Legacy(ScheduledTask task, string command)
        {
            string saved = AppPaths.DataDirectoryOverride;
            AppPaths.DataDirectoryOverride = null;
            try
            {
                return string.Join(" ", WindowsTaskScheduler.BuildLegacyArgs(task, command, User, "secret").ToArray());
            }
            finally
            {
                AppPaths.DataDirectoryOverride = saved;
            }
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>A command line split as Windows programs split it.</summary>
        private static string[] ParseCommandLine(string commandLine)
        {
            int count;
            IntPtr argv = CommandLineToArgvW(commandLine, out count);
            try
            {
                var args = new string[count];
                for (int i = 0; i < count; i++)
                    args[i] = System.Runtime.InteropServices.Marshal.PtrToStringUni(
                        System.Runtime.InteropServices.Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                return args;
            }
            finally
            {
                LocalFree(argv);
            }
        }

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
            var names = new List<string>();
            foreach (XmlNode child in xml.SelectSingleNode(xpath, Ns(xml)).ChildNodes)
                names.Add(child.LocalName);
            return string.Join(",", names.ToArray());
        }

        private static int Schtasks(string arguments, out string output)
        {
            var info = new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process process = Process.Start(info))
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();
                output = stdout + stderr;
                return process.ExitCode;
            }
        }
    }
}
