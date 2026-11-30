using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Scheduled tasks: task.ini (ScheduledTask), and the CLI's --run-task.</summary>
    internal static class TaskTests
    {
        public static void Run()
        {
            TestRunner.Run("Tasks.round_trip", () =>
            {
                InDataDir(ws =>
                {
                    var task = new ScheduledTask
                    {
                        Name = "Morning News",
                        Enabled = false,
                        Schedule = TaskScheduleKind.Repeat,
                        Interval = 2,
                        Unit = TaskRepeatUnit.Weeks,
                        Start = new DateTime(2026, 12, 7, 8, 30, 0),
                        MonthDay = 31,
                        MonthWeek = 5,
                        MonthWeekday = DayOfWeek.Friday,
                        Prompt = "Line one\nC:\\path\\to\tfile \"quoted\"",
                        Mode = "Research",
                        WorkingDirectory = "%TEMP%",
                        OutputFile = "C:\\out\\news.txt",
                        OverwriteOutput = true
                    };
                    task.Save();
                    TestAssert.Equal("Morning News", ScheduledTasks.Resolve("morning news"), "listed, matched ignoring case");

                    ScheduledTask loaded = ScheduledTask.Load("Morning News");
                    TestAssert.True(!loaded.Enabled, "enabled");
                    TestAssert.True(loaded.Schedule == TaskScheduleKind.Repeat && loaded.Interval == 2 && loaded.Unit == TaskRepeatUnit.Weeks, "schedule");
                    TestAssert.True(loaded.Start == task.Start, "start: " + loaded.Start);
                    TestAssert.True(loaded.MonthDay == 31 && loaded.MonthWeek == 5 && loaded.MonthWeekday == DayOfWeek.Friday,
                        "monthly: day " + loaded.MonthDay + ", week " + loaded.MonthWeek + ", " + loaded.MonthWeekday);
                    TestAssert.Equal(task.Prompt, loaded.Prompt, "prompt with newlines, backslashes, tabs, quotes");
                    TestAssert.Equal("Research", loaded.Mode, "mode");
                    TestAssert.Equal("%TEMP%", loaded.WorkingDirectory, "working directory kept unexpanded");
                    TestAssert.Equal(Environment.GetEnvironmentVariable("TEMP"), loaded.ResolvedWorkingDirectory(), "expanded when used");
                    TestAssert.Equal("C:\\out\\news.txt", loaded.ResolvedOutputFile(), "output file");
                    TestAssert.True(loaded.OverwriteOutput, "overwrite");

                    ScheduledTask blank = ScheduledTask.CreateDefault("Blank");
                    TestAssert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), blank.ResolvedWorkingDirectory(), "blank folder: profile");
                    TestAssert.Equal(Path.Combine(ScheduledTasks.DirectoryFor("Blank"), "responses.txt"), blank.ResolvedOutputFile(), "blank output: task folder");
                });
            });

            TestRunner.Run("Tasks.validate", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.EnsureDefault();
                    ScheduledTask task = ScheduledTask.CreateDefault("Check");
                    TestAssert.Contains(task.Validate() ?? "", "prompt", "needs a prompt");
                    task.Prompt = "hi";
                    TestAssert.True(task.Validate() == null, "valid: " + task.Validate());

                    task.Unit = TaskRepeatUnit.Minutes; task.Interval = 1440;
                    TestAssert.Contains(task.Validate() ?? "", "1 to 1439", "minutes limit");
                    task.Unit = TaskRepeatUnit.Hours; task.Interval = 24;
                    TestAssert.Contains(task.Validate() ?? "", "1 to 23", "hours limit");
                    task.Unit = TaskRepeatUnit.Months; task.Interval = 5;
                    TestAssert.Contains(task.Validate() ?? "", "1, 2, 3, 4, 6 or 12", "months must divide the year");
                    task.Interval = 6;
                    TestAssert.True(task.Validate() == null, "6 months");
                    task.Interval = 0;
                    TestAssert.True(task.Validate() != null, "zero");

                    task.Interval = 1;
                    task.MonthDay = 32;
                    TestAssert.Contains(task.Validate() ?? "", "1 to 31", "day of the month");
                    task.MonthWeek = 2;
                    TestAssert.True(task.Validate() == null, "the day is unused by weekday");
                    task.MonthDay = 1; task.MonthWeek = 0;
                    task.Mode = "Gone";
                    TestAssert.Contains(task.Validate() ?? "", "no mode named \"Gone\"", "mode must exist");
                    task.Mode = "default";
                    task.WorkingDirectory = ws.Combine("missing");
                    TestAssert.Contains(task.Validate() ?? "", "doesn't exist", "working directory must exist");

                    TestAssert.True(ScheduledTasks.ValidateName("a:b") != null, "folder-name rules");
                    task.WorkingDirectory = "";
                    task.Save();
                    TestAssert.True(ScheduledTasks.ValidateName("CHECK") != null, "duplicate ignoring case");
                    TestAssert.True(ScheduledTasks.ValidateName("check", "Check") == null, "own name when renaming");
                });
            });

            TestRunner.Run("Tasks.run_months_and_scheduler_name", () =>
            {
                var task = new ScheduledTask { Interval = 3, Start = new DateTime(2026, 2, 10) };
                TestAssert.Equal("2,5,8,11", string.Join(",", task.RunMonths().ConvertAll(m => m.ToString()).ToArray()), "every 3 from February");
                task.Interval = 6;
                task.Start = new DateTime(2026, 11, 30);
                TestAssert.Equal("5,11", string.Join(",", task.RunMonths().ConvertAll(m => m.ToString()).ToArray()), "every 6 from November, wrapping");
                task.Interval = 1;
                TestAssert.Equal(12, task.RunMonths().Count, "monthly: all twelve");

                string saved = AppPaths.DataDirectoryOverride;
                try
                {
                    AppPaths.DataDirectoryOverride = null;
                    TestAssert.Equal("SimpleLLMChat-Daily", ScheduledTasks.SchedulerNameFor("Daily"), "default data folder");
                    AppPaths.DataDirectoryOverride = "C:\\Data\\One";
                    string one = ScheduledTasks.SchedulerNameFor("Daily");
                    AppPaths.DataDirectoryOverride = "C:\\Data\\Two";
                    string two = ScheduledTasks.SchedulerNameFor("Daily");
                    TestAssert.True(one.StartsWith("SimpleLLMChat-") && one.EndsWith("-Daily") && one != two, "--data-dir folders kept apart: " + one + " / " + two);
                }
                finally
                {
                    AppPaths.DataDirectoryOverride = saved;
                }
            });

            TestRunner.Run("Tasks.mode_rename_updates_tasks", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    ScheduledTask mine = ScheduledTask.CreateDefault("Mine");
                    mine.Mode = "research";
                    mine.Save();
                    ScheduledTask other = ScheduledTask.CreateDefault("Other");
                    other.Save();

                    ModeRegistry.Rename("Research", "Writer");
                    TestAssert.Equal("Writer", ScheduledTask.Load("Mine").Mode, "task follows the renamed mode");
                    TestAssert.Equal("Default", ScheduledTask.Load("Other").Mode, "other task untouched");
                });
            });
        }

        public static void RunCli()
        {
            TestRunner.Run("cli.run_task", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-run-reply");
                    server.EnqueueContent("second-run-reply");
                    server.EnqueueContent("third-run-reply");
                    server.EnqueueContent("fourth-run-reply");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteMode(ws.Path, "Research", "research-model");
                    string workDir = ws.Combine("work");
                    Directory.CreateDirectory(workDir);
                    WriteTask(ws.Path, "Daily Summary", "mode=research\r\nworkingdirectory=" + workDir + "\r\n", "Summarize\nplease");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");
                    string output = Path.Combine(ws.Path, "tasks", "Daily Summary", "responses.txt");

                    ProcessResult r = CliProcess.Run(exe, "--run-task \"daily summary\"", ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "completed: " + r.Stderr);
                    TestAssert.Equal("", r.Stdout.Trim(), "nothing on the console");
                    string text = File.ReadAllText(output);
                    TestAssert.Contains(text, "| Daily Summary | Research ====", "header names the task and mode");
                    TestAssert.Contains(text, "first-run-reply", "reply in the file");
                    JObject body = JObject.Parse(server.ChatBodies[0]);
                    TestAssert.Equal("research-model", (string)body["model"], "the task's mode");
                    TestAssert.Contains(body["messages"].ToString(), "Summarize\\nplease", "the stored prompt, newline kept");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Daily Summary", "lastrun.ini")), "result=Completed", "run recorded");

                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    text = File.ReadAllText(output);
                    TestAssert.True(text.IndexOf("first-run-reply") >= 0 && text.IndexOf("second-run-reply") > text.IndexOf("first-run-reply"), "appended");

                    // Overwrite, to a file of the task's choosing.
                    string custom = ws.Combine("out", "summary.txt");
                    WriteTask(ws.Path, "Daily Summary", "mode=Research\r\noverwriteoutput=1\r\noutputfile=" + custom + "\r\n", "Summarize");
                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    TestAssert.Contains(File.ReadAllText(custom), "third-run-reply", "custom file, folder created");
                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    text = File.ReadAllText(custom);
                    TestAssert.True(text.Contains("fourth-run-reply") && !text.Contains("third-run-reply"), "replaced each run: " + text);
                    TestAssert.Equal(2, text.Split(new[] { "====" }, StringSplitOptions.None).Length - 1, "one header");
                }
            });

            TestRunner.Run("cli.run_task_failures", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

                    ProcessResult r = CliProcess.Run(exe, "--run-task Nope", ws.Path, null, 30000);
                    TestAssert.Equal(1, r.ExitCode, "unknown task");
                    TestAssert.Contains(r.Stderr, "There is no task named \"Nope\"", "said so");

                    WriteTask(ws.Path, "Orphan", "mode=Deleted\r\n", "hi");
                    r = CliProcess.Run(exe, "--run-task Orphan", ws.Path, null, 30000);
                    TestAssert.Equal(1, r.ExitCode, "missing mode fails");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Orphan", "lastrun.ini")),
                        "result=Failed: There is no mode named \"Deleted\".", "recorded");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Orphan", "responses.txt")),
                        "[Task failed: There is no mode named \"Deleted\".]", "noted in the output");
                    TestAssert.Equal(0, server.ChatBodies.Count, "nothing sent");

                    // The server refuses: the run fails with the reason.
                    WriteTask(ws.Path, "Offline", "", "hi");
                    Program.WriteCliIni(ws.Path, "http://127.0.0.1:1/v1", "", "");
                    r = CliProcess.Run(exe, "--run-task Offline", ws.Path, null, 60000);
                    TestAssert.Equal(1, r.ExitCode, "request failure fails the run");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Offline", "lastrun.ini")),
                        "result=Failed: Request to LLM Failed", "reason recorded");
                }
            });
        }

        private static void WriteMode(string dataDir, string name, string model)
        {
            string dir = Path.Combine(dataDir, "modes", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mode.ini"), "[System]\r\nmodel=" + model + "\r\n", Encoding.UTF8);
        }

        private static void WriteTask(string dataDir, string name, string extraLines, string prompt)
        {
            string dir = Path.Combine(dataDir, "tasks", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "task.ini"),
                "enabled=1\r\n" + extraLines + "prompt=" + ConfigHandler.EncodeStoredPrompt(prompt) + "\r\n",
                new UTF8Encoding(false));
        }

        /// <summary>Runs <paramref name="body"/> with the data folder pointed at a fresh temp folder.</summary>
        private static void InDataDir(Action<TempWorkspace> body)
        {
            string saved = AppPaths.DataDirectoryOverride;
            using (TempWorkspace ws = new TempWorkspace("cli-tasks"))
            {
                AppPaths.DataDirectoryOverride = ws.Path;
                try { body(ws); }
                finally { AppPaths.DataDirectoryOverride = saved; }
            }
        }
    }
}
