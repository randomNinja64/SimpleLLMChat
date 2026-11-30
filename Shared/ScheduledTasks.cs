using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

/// <summary>How often a scheduled task runs.</summary>
public enum TaskScheduleKind
{
    /// <summary>Every <see cref="ScheduledTask.Interval"/> <see cref="ScheduledTask.Unit"/>, from <see cref="ScheduledTask.Start"/>.</summary>
    Repeat,
    /// <summary>Once, at <see cref="ScheduledTask.Start"/>.</summary>
    Once,
    /// <summary>Whenever the user logs on.</summary>
    AtLogon
}

public enum TaskRepeatUnit
{
    Minutes,
    Hours,
    Days,
    Weeks,
    Months
}

/// <summary>
/// Scheduled tasks live in tasks\&lt;name&gt;\ under the data folder (see AppPaths): task.ini
/// (the task, see <see cref="ScheduledTask"/>), lastrun.ini (see <see cref="ScheduledTaskRun"/>)
/// and, by default, responses.txt. A task's name is its folder name. The GUI registers each
/// enabled task with Windows Task Scheduler, which runs SimpleLLMChatCLI.exe --run-task.
/// </summary>
public static class ScheduledTasks
{
    public const string RunTaskFlag = "--run-task";
    public const string SchedulerPrefix = "SimpleLLMChat-";

    public static string TasksRoot
    {
        get { return AppPaths.Combine("tasks"); }
    }

    public static string DirectoryFor(string name)
    {
        return Path.Combine(TasksRoot, name);
    }

    public static string IniPathFor(string name)
    {
        return Path.Combine(DirectoryFor(name), "task.ini");
    }

    /// <summary>
    /// The task's name in Windows Task Scheduler: SimpleLLMChat-&lt;name&gt;. With --data-dir, a
    /// short hash of the folder keeps two data folders' tasks of the same name apart.
    /// </summary>
    public static string SchedulerNameFor(string name)
    {
        string dataDir = AppPaths.DataDirectoryOverride;
        if (string.IsNullOrEmpty(dataDir))
            return SchedulerPrefix + name;

        byte[] hash;
        using (SHA1 sha = SHA1.Create())
            hash = sha.ComputeHash(Encoding.UTF8.GetBytes(ChatWorkspace.Normalize(dataDir).ToUpperInvariant()));
        StringBuilder suffix = new StringBuilder(8);
        for (int i = 0; i < 4; i++)
            suffix.Append(hash[i].ToString("x2"));
        return SchedulerPrefix + suffix + "-" + name;
    }

    /// <summary>Every task, by name.</summary>
    public static List<string> List()
    {
        var names = new List<string>();
        if (!Directory.Exists(TasksRoot))
            return names;
        foreach (string dir in Directory.GetDirectories(TasksRoot))
        {
            string name = Path.GetFileName(dir);
            if (File.Exists(IniPathFor(name)))
                names.Add(name);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>The task's name as stored (its folder's case), or null when there is no such task.</summary>
    public static string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        foreach (string task in List())
        {
            if (string.Equals(task, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return task;
        }
        return null;
    }

    /// <summary>Why <paramref name="name"/> can't name a new task (or <paramref name="renaming"/>), or null when it can.</summary>
    public static string ValidateName(string name, string renaming = null)
    {
        string problem = ModeRegistry.ValidateFolderName(name);
        if (problem != null)
            return problem;

        string existing = Resolve(name);
        bool sameTask = renaming != null && string.Equals(existing, renaming, StringComparison.OrdinalIgnoreCase);
        if (existing != null && !sameTask)
            return "A task named \"" + existing + "\" already exists.";
        return null;
    }

    /// <summary>Points tasks that run in <paramref name="oldName"/> at its new name (a mode was renamed).</summary>
    public static void RenameMode(string oldName, string newName)
    {
        foreach (string name in List())
        {
            try
            {
                ScheduledTask task = ScheduledTask.Load(name);
                if (!string.Equals(task.Mode, oldName, StringComparison.OrdinalIgnoreCase))
                    continue;
                task.Mode = newName;
                task.Save();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>One scheduled task: what it runs and when (task.ini).</summary>
public sealed class ScheduledTask
{
    public string Name;
    public bool Enabled = true;
    public TaskScheduleKind Schedule = TaskScheduleKind.Repeat;
    public int Interval = 1;
    public TaskRepeatUnit Unit = TaskRepeatUnit.Days;
    /// <summary>Local time, to the minute. Repeats are counted from it; weekly runs on its weekday.</summary>
    public DateTime Start;
    /// <summary>Monthly, with <see cref="MonthWeek"/> 0: the day of the month (1-31).</summary>
    public int MonthDay = 1;
    /// <summary>Monthly: 0 runs on <see cref="MonthDay"/>; 1-4 on the first to fourth <see cref="MonthWeekday"/>, 5 on the last.</summary>
    public int MonthWeek;
    public DayOfWeek MonthWeekday = DayOfWeek.Monday;
    public string Prompt = string.Empty;
    public string Mode = ModeRegistry.DefaultName;
    /// <summary>Blank: the user's profile folder. Environment variables are expanded.</summary>
    public string WorkingDirectory = string.Empty;
    /// <summary>Blank: responses.txt in the task's folder. Environment variables are expanded.</summary>
    public string OutputFile = string.Empty;
    /// <summary>Replace the output file each run instead of appending to it.</summary>
    public bool OverwriteOutput;

    /// <summary><see cref="MonthWeek"/> in words (and in task.ini).</summary>
    public static readonly string[] MonthWeekNames = { "", "first", "second", "third", "fourth", "last" };

    private const string StartFormat = "yyyy-MM-dd'T'HH':'mm";

    /// <summary>A new task: daily from the next hour, in Default. Monthly would run on the start date's day.</summary>
    public static ScheduledTask CreateDefault(string name)
    {
        DateTime now = DateTime.Now;
        DateTime start = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(1);
        return new ScheduledTask
        {
            Name = name,
            Start = start,
            MonthDay = start.Day,
            MonthWeekday = start.DayOfWeek
        };
    }

    public static ScheduledTask Load(string name)
    {
        Dictionary<string, string> ini = IniFileHandler.LoadIni(ScheduledTasks.IniPathFor(name));
        ScheduledTask task = CreateDefault(name);

        string value;
        int number;
        DateTime start;
        if (ini.TryGetValue("enabled", out value))
            task.Enabled = value.Trim() == "1";
        if (ini.TryGetValue("schedule", out value))
            Enum.TryParse(value.Trim(), true, out task.Schedule);
        if (ini.TryGetValue("interval", out value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            task.Interval = number;
        if (ini.TryGetValue("unit", out value))
            Enum.TryParse(value.Trim(), true, out task.Unit);
        if (ini.TryGetValue("start", out value)
            && DateTime.TryParseExact(value.Trim(), StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
            task.Start = start;
        task.MonthDay = task.Start.Day;
        task.MonthWeekday = task.Start.DayOfWeek;
        if (ini.TryGetValue("monthday", out value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            task.MonthDay = number;
        if (ini.TryGetValue("monthweek", out value))
            task.MonthWeek = Math.Max(0, Array.IndexOf(MonthWeekNames, value.Trim().ToLowerInvariant()));
        if (ini.TryGetValue("monthweekday", out value))
            Enum.TryParse(value.Trim(), true, out task.MonthWeekday);
        if (ini.TryGetValue("prompt", out value))
            task.Prompt = ConfigHandler.DecodeStoredPrompt(value);
        if (ini.TryGetValue("mode", out value) && value.Trim().Length > 0)
            task.Mode = value.Trim();
        if (ini.TryGetValue("workingdirectory", out value))
            task.WorkingDirectory = value.Trim();
        if (ini.TryGetValue("outputfile", out value))
            task.OutputFile = value.Trim();
        if (ini.TryGetValue("overwriteoutput", out value))
            task.OverwriteOutput = value.Trim() == "1";
        return task;
    }

    /// <summary>Writes task.ini, creating the task's folder.</summary>
    public void Save()
    {
        Directory.CreateDirectory(ScheduledTasks.DirectoryFor(Name));
        File.WriteAllLines(ScheduledTasks.IniPathFor(Name), new[]
        {
            "enabled=" + (Enabled ? "1" : "0"),
            "schedule=" + Schedule.ToString().ToLowerInvariant(),
            "interval=" + Interval.ToString(CultureInfo.InvariantCulture),
            "unit=" + Unit.ToString().ToLowerInvariant(),
            "start=" + Start.ToString(StartFormat, CultureInfo.InvariantCulture),
            "monthday=" + MonthDay.ToString(CultureInfo.InvariantCulture),
            "monthweek=" + MonthWeekNames[MonthWeek],
            "monthweekday=" + MonthWeekday.ToString().ToLowerInvariant(),
            "mode=" + Mode,
            "workingdirectory=" + WorkingDirectory,
            "outputfile=" + OutputFile,
            "overwriteoutput=" + (OverwriteOutput ? "1" : "0"),
            "prompt=" + ConfigHandler.EncodeStoredPrompt(Prompt)
        }, new UTF8Encoding(false));
    }

    /// <summary>The largest interval for <paramref name="unit"/> (Task Scheduler's limits).</summary>
    public static int MaxInterval(TaskRepeatUnit unit)
    {
        switch (unit)
        {
            case TaskRepeatUnit.Minutes: return 1439;
            case TaskRepeatUnit.Hours: return 23;
            case TaskRepeatUnit.Days: return 365;
            case TaskRepeatUnit.Weeks: return 52;
            default: return 12;
        }
    }

    /// <summary>
    /// Why the task can't be scheduled as it is, or null. Task Scheduler picks months by name,
    /// not by count, so "every N months" must divide the year evenly.
    /// </summary>
    public string Validate()
    {
        if (string.IsNullOrWhiteSpace(Prompt))
            return "Enter a prompt to run.";
        if (ModeRegistry.Resolve(Mode) == null)
            return "There is no mode named \"" + Mode + "\".";

        if (Schedule == TaskScheduleKind.Repeat)
        {
            int max = MaxInterval(Unit);
            if (Interval < 1 || Interval > max)
                return "Every " + Unit.ToString().ToLowerInvariant() + " can be 1 to " + max + ".";
            if (Unit == TaskRepeatUnit.Months && 12 % Interval != 0)
                return "Months can be 1, 2, 3, 4, 6 or 12.";
            if (Unit == TaskRepeatUnit.Months && MonthWeek == 0 && (MonthDay < 1 || MonthDay > 31))
                return "The day of the month can be 1 to 31.";
        }

        string dir = ResolvedWorkingDirectory();
        if (!Directory.Exists(dir))
            return "The working directory \"" + dir + "\" doesn't exist.";
        return null;
    }

    /// <summary>The folder the task runs in.</summary>
    public string ResolvedWorkingDirectory()
    {
        string dir = Environment.ExpandEnvironmentVariables(WorkingDirectory ?? string.Empty).Trim();
        return dir.Length > 0 ? dir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>The file the task's output goes to.</summary>
    public string ResolvedOutputFile()
    {
        string file = Environment.ExpandEnvironmentVariables(OutputFile ?? string.Empty).Trim();
        return file.Length > 0 ? file : Path.Combine(ScheduledTasks.DirectoryFor(Name), "responses.txt");
    }

    /// <summary>The months a monthly task runs in: every <see cref="Interval"/>th from the start date's month.</summary>
    public List<int> RunMonths()
    {
        var months = new List<int>();
        int step = Math.Max(1, Interval);
        for (int i = 0; i < 12; i += step)
            months.Add((Start.Month - 1 + i) % 12 + 1);
        months.Sort();
        return months;
    }
}

/// <summary>The last run of a task (lastrun.ini), written by the CLI and shown by the GUI.</summary>
public sealed class ScheduledTaskRun
{
    public DateTime Time;
    /// <summary>"Completed", or what went wrong.</summary>
    public string Result;

    private const string FileName = "lastrun.ini";
    private const string TimeFormat = "yyyy-MM-dd'T'HH':'mm':'ss";

    /// <summary>The task's last run, or null when it hasn't run.</summary>
    public static ScheduledTaskRun Load(string name)
    {
        Dictionary<string, string> ini = IniFileHandler.LoadIni(Path.Combine(ScheduledTasks.DirectoryFor(name), FileName));
        string time, result;
        DateTime parsed;
        if (!ini.TryGetValue("time", out time)
            || !DateTime.TryParseExact(time.Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            return null;
        ini.TryGetValue("result", out result);
        return new ScheduledTaskRun { Time = parsed, Result = result ?? string.Empty };
    }

    public static void Save(string name, DateTime time, string result)
    {
        string dir = ScheduledTasks.DirectoryFor(name);
        Directory.CreateDirectory(dir);
        // One line: a multi-line error's newlines become spaces.
        string line = (result ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        File.WriteAllLines(Path.Combine(dir, FileName), new[]
        {
            "time=" + time.ToString(TimeFormat, CultureInfo.InvariantCulture),
            "result=" + line
        }, new UTF8Encoding(false));
    }
}
