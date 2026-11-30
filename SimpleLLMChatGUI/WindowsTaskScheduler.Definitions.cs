using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// What WindowsTaskScheduler hands schtasks.exe, built from a task: the XML definition (Vista
    /// and later) and XP's /Create options. Kept apart from the rest (no WPF) so tests can use it.
    /// </summary>
    internal static partial class WindowsTaskScheduler
    {
        private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        // --- Vista and later: XML ---

        /// <summary>The task's Task Scheduler 2.0 definition: runs <paramref name="command"/> as <paramref name="user"/>, only while logged on.</summary>
        internal static XDocument BuildXml(ScheduledTask task, string command, string arguments, string user)
        {
            return new XDocument(
                new XElement(Ns + "Task", new XAttribute("version", "1.2"),
                    new XElement(Ns + "RegistrationInfo",
                        new XElement(Ns + "Description", "Runs the SimpleLLMChat scheduled task \"" + task.Name + "\". Change it in SimpleLLMChat.")),
                    new XElement(Ns + "Triggers", BuildTrigger(task, user)),
                    new XElement(Ns + "Principals",
                        new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                            new XElement(Ns + "UserId", user),
                            new XElement(Ns + "LogonType", "InteractiveToken"),
                            new XElement(Ns + "RunLevel", "LeastPrivilege"))),
                    new XElement(Ns + "Settings",
                        new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                        new XElement(Ns + "DisallowStartIfOnBatteries", false),
                        new XElement(Ns + "StopIfGoingOnBatteries", false),
                        new XElement(Ns + "StartWhenAvailable", true),
                        new XElement(Ns + "Enabled", true)),
                    new XElement(Ns + "Actions", new XAttribute("Context", "Author"),
                        new XElement(Ns + "Exec",
                            new XElement(Ns + "Command", command),
                            new XElement(Ns + "Arguments", arguments),
                            new XElement(Ns + "WorkingDirectory", task.ResolvedWorkingDirectory())))));
        }

        /// <summary>Writes the definition as schtasks /XML reads it: UTF-16 with a BOM, declared as such.</summary>
        internal static void SaveXml(XDocument xml, string path)
        {
            using (XmlWriter writer = XmlWriter.Create(path, new XmlWriterSettings { Encoding = Encoding.Unicode, Indent = true }))
                xml.Save(writer);
        }

        // Children keep the schema's order: Repetition, StartBoundary, Enabled, then the schedule.
        private static XElement BuildTrigger(ScheduledTask task, string user)
        {
            var start = new XElement(Ns + "StartBoundary", task.Start.ToString("yyyy-MM-dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture));
            var enabled = new XElement(Ns + "Enabled", true);

            if (task.Schedule == TaskScheduleKind.AtLogon)
                return new XElement(Ns + "LogonTrigger", enabled, new XElement(Ns + "UserId", user));

            if (task.Schedule == TaskScheduleKind.Once)
                return new XElement(Ns + "TimeTrigger", start, enabled);

            switch (task.Unit)
            {
                case TaskRepeatUnit.Minutes:
                case TaskRepeatUnit.Hours:
                    // Repeats from the start time with no end.
                    string interval = "PT" + task.Interval.ToString(CultureInfo.InvariantCulture) + (task.Unit == TaskRepeatUnit.Minutes ? "M" : "H");
                    return new XElement(Ns + "TimeTrigger",
                        new XElement(Ns + "Repetition",
                            new XElement(Ns + "Interval", interval),
                            new XElement(Ns + "StopAtDurationEnd", false)),
                        start, enabled);

                case TaskRepeatUnit.Days:
                    return new XElement(Ns + "CalendarTrigger", start, enabled,
                        new XElement(Ns + "ScheduleByDay",
                            new XElement(Ns + "DaysInterval", task.Interval)));

                case TaskRepeatUnit.Weeks:
                    return new XElement(Ns + "CalendarTrigger", start, enabled,
                        new XElement(Ns + "ScheduleByWeek",
                            new XElement(Ns + "DaysOfWeek", new XElement(Ns + task.Start.DayOfWeek.ToString())),
                            new XElement(Ns + "WeeksInterval", task.Interval)));

                default:
                    // Task Scheduler picks months by name: every Nth month from the start date's.
                    var months = new XElement(Ns + "Months",
                        task.RunMonths().Select(m => new XElement(Ns + CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(m))));
                    if (task.MonthWeek > 0)
                        return new XElement(Ns + "CalendarTrigger", start, enabled,
                            new XElement(Ns + "ScheduleByMonthDayOfWeek",
                                new XElement(Ns + "Weeks", new XElement(Ns + "Week", task.MonthWeek == 5 ? "Last" : task.MonthWeek.ToString(CultureInfo.InvariantCulture))),
                                new XElement(Ns + "DaysOfWeek", new XElement(Ns + task.MonthWeekday.ToString())),
                                months));
                    return new XElement(Ns + "CalendarTrigger", start, enabled,
                        new XElement(Ns + "ScheduleByMonth",
                            new XElement(Ns + "DaysOfMonth", new XElement(Ns + "Day", task.MonthDay)),
                            months));
            }
        }

        // --- XP: schtasks options ---

        /// <summary>XP's schtasks /Create options for the task (already quoted where needed).</summary>
        internal static List<string> BuildLegacyArgs(ScheduledTask task, string command, string user, string password)
        {
            var args = new List<string>
            {
                "/Create",
                "/TN", QuoteArg(ScheduledTasks.SchedulerNameFor(task.Name)),
                "/TR", QuoteArg(command)
            };

            string interval = task.Interval.ToString(CultureInfo.InvariantCulture);
            if (task.Schedule == TaskScheduleKind.AtLogon)
                args.AddRange(new[] { "/SC", "ONLOGON" });
            else if (task.Schedule == TaskScheduleKind.Once)
                args.AddRange(new[] { "/SC", "ONCE" });
            else
            {
                switch (task.Unit)
                {
                    case TaskRepeatUnit.Minutes: args.AddRange(new[] { "/SC", "MINUTE", "/MO", interval }); break;
                    case TaskRepeatUnit.Hours: args.AddRange(new[] { "/SC", "HOURLY", "/MO", interval }); break;
                    case TaskRepeatUnit.Days: args.AddRange(new[] { "/SC", "DAILY", "/MO", interval }); break;
                    case TaskRepeatUnit.Weeks:
                        args.AddRange(new[] { "/SC", "WEEKLY", "/MO", interval, "/D", LegacyDay(task.Start.DayOfWeek) });
                        break;
                    default:
                        if (task.MonthWeek > 0)
                        {
                            // e.g. /MO SECOND /D MON, in every Nth month by name.
                            var months = new List<string>();
                            foreach (int month in task.RunMonths())
                                months.Add(CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(month).ToUpperInvariant());
                            args.AddRange(new[] { "/SC", "MONTHLY", "/MO", ScheduledTask.MonthWeekNames[task.MonthWeek].ToUpperInvariant(),
                                "/D", LegacyDay(task.MonthWeekday), "/M", string.Join(",", months.ToArray()) });
                        }
                        else
                        {
                            args.AddRange(new[] { "/SC", "MONTHLY", "/MO", interval, "/D", task.MonthDay.ToString(CultureInfo.InvariantCulture) });
                        }
                        break;
                }
            }

            if (task.Schedule != TaskScheduleKind.AtLogon)
            {
                args.AddRange(new[] { "/ST", task.Start.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "/SD", LegacyDate(task.Start) });
            }

            args.AddRange(new[] { "/RU", QuoteArg(user), "/RP", QuoteArg(password) });
            return args;
        }

        /// <summary>
        /// Quotes <paramref name="value"/> as one command-line argument, whatever it holds: a quote
        /// becomes \", and backslashes before a quote (or the closing one) are doubled.
        /// </summary>
        internal static string QuoteArg(string value)
        {
            StringBuilder quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in value ?? string.Empty)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
                quoted.Append(c);
                backslashes = 0;
            }
            quoted.Append('\\', backslashes * 2).Append('"');
            return quoted.ToString();
        }

        private static string LegacyDay(DayOfWeek day)
        {
            return day.ToString().Substring(0, 3).ToUpperInvariant();
        }

        /// <summary>XP's /SD takes the date in the system's short date order, with numbers.</summary>
        internal static string LegacyDate(DateTime date)
        {
            string pattern = CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern;
            int day = pattern.IndexOf('d'), month = pattern.IndexOf('M'), year = pattern.IndexOf('y');
            string separator = CultureInfo.CurrentCulture.DateTimeFormat.DateSeparator;
            var parts = new SortedList<int, string>();
            parts[day < 0 ? 1 : day] = date.ToString("dd", CultureInfo.InvariantCulture);
            parts[month < 0 ? 0 : month] = date.ToString("MM", CultureInfo.InvariantCulture);
            parts[year < 0 ? 2 : year] = date.ToString("yyyy", CultureInfo.InvariantCulture);
            return string.Join(separator, new List<string>(parts.Values).ToArray());
        }


        /// <summary>One line of schtasks' CSV output.</summary>
        internal static List<string> ParseCsvLine(string line)
        {
            var fields = new List<string>();
            var field = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                        quoted = !quoted;
                }
                else if (c == ',' && !quoted)
                {
                    fields.Add(field.ToString());
                    field.Length = 0;
                }
                else
                    field.Append(c);
            }
            fields.Add(field.ToString());
            return fields;
        }
    }
}
