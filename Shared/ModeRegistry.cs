using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Modes (agents) live in modes\&lt;name&gt;\ under the data folder (see AppPaths). Each
/// folder holds the mode's mode.ini (its settings: see SettingScope.Mode) and its own
/// data (knowledge, skills, memory). A mode's name is its folder name: what the
/// dropdown shows and what --mode and /mode take, matched ignoring case. "Default"
/// always exists: it is recreated with default settings whenever it is missing.
/// </summary>
public static class ModeRegistry
{
    public const string DefaultName = "Default";
    public const int MaxNameLength = 64;

    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ModesRoot
    {
        get { return AppPaths.Combine("modes"); }
    }

    /// <summary>The mode's folder: its data directory.</summary>
    public static string DirectoryFor(string name)
    {
        return Path.Combine(ModesRoot, name);
    }

    public static string IniPathFor(string name)
    {
        return Path.Combine(DirectoryFor(name), "mode.ini");
    }

    public static bool IsDefault(string name)
    {
        return string.Equals(name, DefaultName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates Default with default settings if its mode.ini is missing.</summary>
    public static void EnsureDefault()
    {
        string ini = IniPathFor(DefaultName);
        if (File.Exists(ini))
            return;
        Directory.CreateDirectory(DirectoryFor(DefaultName));
        File.WriteAllLines(ini, DefaultIniLines());
    }

    /// <summary>Every mode: Default first, then the rest by name.</summary>
    public static List<string> List()
    {
        EnsureDefault();
        var others = new List<string>();
        foreach (string dir in Directory.GetDirectories(ModesRoot))
        {
            string name = Path.GetFileName(dir);
            if (!IsDefault(name) && File.Exists(IniPathFor(name)))
                others.Add(name);
        }
        others.Sort(StringComparer.OrdinalIgnoreCase);
        others.Insert(0, DefaultName);
        return others;
    }

    /// <summary>The mode's name as stored (its folder's case), or null when there is no such mode.</summary>
    public static string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        foreach (string mode in List())
        {
            if (string.Equals(mode, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return mode;
        }
        return null;
    }

    /// <summary>
    /// Why <paramref name="name"/> can't be used for a new mode, or for renaming
    /// <paramref name="renaming"/>; null when it can. Names are folder names, so they
    /// follow Windows' file-name rules, and must differ from every other mode ignoring case.
    /// </summary>
    public static string ValidateName(string name, string renaming = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Names cannot be blank.";
        if (name != name.Trim())
            return "Names cannot start or end with spaces.";
        if (name.Length > MaxNameLength)
            return "Names can be at most " + MaxNameLength + " characters.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "Names cannot contain any of the following characters: \\ / : * ? \" < > |";
        if (name.EndsWith(".", StringComparison.Ordinal))
            return "Names cannot end with a period.";

        string stem = name.Split('.')[0].Trim();
        foreach (string reserved in ReservedNames)
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
                return "\"" + name + "\" is reserved by Windows.";
        }

        string existing = Resolve(name);
        bool sameMode = renaming != null && string.Equals(existing, renaming, StringComparison.OrdinalIgnoreCase);
        if (existing != null && !sameMode)
            return "A mode named \"" + existing + "\" already exists.";
        return null;
    }

    /// <summary>Adds a mode with a copy of Default's settings (not its data).</summary>
    public static void Create(string name)
    {
        ThrowIfInvalid(ValidateName(name));
        EnsureDefault();
        Directory.CreateDirectory(DirectoryFor(name));
        File.Copy(IniPathFor(DefaultName), IniPathFor(name));
    }

    /// <summary>
    /// Renames a mode's folder, data and all. A change of case alone goes through a
    /// temporary name, since Directory.Move refuses paths that differ only in case.
    /// </summary>
    public static void Rename(string oldName, string newName)
    {
        string current = Resolve(oldName);
        if (current == null)
            throw new ArgumentException("There is no mode named \"" + oldName + "\".");
        if (IsDefault(current))
            throw new InvalidOperationException("Default can't be renamed.");
        ThrowIfInvalid(ValidateName(newName, current));
        if (string.Equals(current, newName, StringComparison.Ordinal))
            return;

        string from = DirectoryFor(current);
        string to = DirectoryFor(newName);
        if (!string.Equals(current, newName, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(from, to);
            return;
        }

        string temp = DirectoryFor(current + ".renaming-" + Guid.NewGuid().ToString("N"));
        Directory.Move(from, temp);
        try
        {
            Directory.Move(temp, to);
        }
        catch
        {
            Directory.Move(temp, from);   // Leave the mode as it was.
            throw;
        }
    }

    /// <summary>Deletes a mode and everything in its folder.</summary>
    public static void Delete(string name)
    {
        string current = Resolve(name);
        if (current == null)
            throw new ArgumentException("There is no mode named \"" + name + "\".");
        if (IsDefault(current))
            throw new InvalidOperationException("Default can't be deleted.");
        Directory.Delete(DirectoryFor(current), true);
    }

    /// <summary>A new mode.ini: every mode setting at its default, by section.</summary>
    private static List<string> DefaultIniLines()
    {
        var lines = new List<string>();
        foreach (string section in new[] { AppSettings.SectionAppearance, AppSettings.SectionRag, AppSettings.SectionSystem, AppSettings.SectionTools })
        {
            List<string> settings = AppSettings.DefaultLines(section, SettingScope.Mode);
            if (settings.Count == 0)
                continue;
            settings.Sort(StringComparer.OrdinalIgnoreCase);
            if (lines.Count > 0)
                lines.Add(string.Empty);
            lines.Add("[" + section + "]");
            lines.AddRange(settings);
        }
        return lines;
    }

    private static void ThrowIfInvalid(string error)
    {
        if (error != null)
            throw new ArgumentException(error);
    }
}
