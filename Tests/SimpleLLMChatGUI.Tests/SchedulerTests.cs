using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// XP's schtasks /Create options. Task Scheduler 1.0 (XP) is the one schedule path the GUI
    /// can only take on XP, so it cannot be driven through the GUI here and stays in-process.
    /// Everything else about scheduling is tested through the Tasks window (GuiLogicTests).
    /// </summary>
    internal static class SchedulerTests
    {
        private const string Command = @"C:\Apps\SimpleLLMChat\SimpleLLMChatCLI.exe";
        private const string User = @"PC\tester";

        public static void Run()
        {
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




    }
}
