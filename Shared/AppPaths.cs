using System;
using System.IO;

/// <summary>
/// Where SimpleLLMChat keeps per-user data (settings, chats, knowledge, index), so the
/// install folder can stay read-only. The CLI passes this folder to tools as the
/// "dataDirectory" config value.
/// </summary>
public static class AppPaths
{
    /// <summary>Set from --data-dir (see DataDirArgs); null for the default %APPDATA%\SimpleLLMChat.</summary>
    public static string DataDirectoryOverride { get; set; }

    /// <summary>
    /// <see cref="DataDirectoryOverride"/> when set, else %APPDATA%\SimpleLLMChat. Created on
    /// first use so callers can write files into it directly.
    /// </summary>
    public static string DataRoot
    {
        get
        {
            string root = !string.IsNullOrEmpty(DataDirectoryOverride)
                ? DataDirectoryOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleLLMChat");
            try { Directory.CreateDirectory(root); }
            catch { }   // Surfaces later as the caller's own read/write error.
            return root;
        }
    }

    /// <summary>The settings every mode shares (see SettingScope.Global); each mode has its own mode.ini.</summary>
    public static string GlobalSettingsPath
    {
        get { return Combine("globalsettings.ini"); }
    }

    /// <summary>A file or folder directly under <see cref="DataRoot"/>.</summary>
    public static string Combine(string name)
    {
        return Path.Combine(DataRoot, name);
    }
}
