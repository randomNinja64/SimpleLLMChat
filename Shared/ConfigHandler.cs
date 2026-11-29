using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

/// <summary>
/// Shared configuration handler for both CLI and GUI projects.
/// Wraps IniFileHandler with typed getters for common settings.
/// With a mode loaded (<see cref="LoadMode"/>), a typed Get reads the file its setting
/// lives in (see <see cref="SettingScope"/>), and a lookup by key name, used for the
/// dynamic tool keys, reads the mode's mode.ini. With no mode loaded, every lookup reads
/// the one file, as a single-file config always has.
/// </summary>
public class ConfigHandler
{
    private Dictionary<string, string> globalMap;
    private Dictionary<string, string> modeMap;

    public ConfigHandler(string filename)
    {
        LoadConfig(filename);
    }

    public ConfigHandler(string filename, string modeFilename)
    {
        LoadConfig(filename);
        LoadMode(modeFilename);
    }

    /// <summary>Loads LLMSettings.ini; a loaded mode file is kept.</summary>
    public void LoadConfig(string filename)
    {
        globalMap = IniFileHandler.LoadIni(filename);
    }

    /// <summary>Loads a mode's mode.ini, or with null goes back to reading only LLMSettings.ini.</summary>
    public void LoadMode(string modeFilename)
    {
        modeMap = modeFilename != null ? IniFileHandler.LoadIni(modeFilename) : null;
    }

    // Typed access to the core settings declared in AppSettings.
    public string Get(Setting<string> setting) { return Value(MapFor(setting), setting.Key, setting.Default); }
    public int Get(Setting<int> setting) { return Int(MapFor(setting), setting.Key, setting.Default); }
    public bool Get(Setting<bool> setting) { return Bool(MapFor(setting), setting.Key, setting.Default); }
    public ChatBlockDisplayMode Get(Setting<ChatBlockDisplayMode> setting) { return DisplayMode(MapFor(setting), setting.Key, setting.Default); }
    public List<string> GetList(Setting<string> setting) { return List(MapFor(setting), setting.Key); }

    // Access by key name, for the dynamic per-mode keys (tool options, tooltimeout.<tool>).
    // Read declared settings with Get, which knows their scope.
    public string GetConfigValue(string key, string defaultValue = "") { return Value(MapFor(key), key, defaultValue); }
    public int GetConfigInt(string key, int defaultValue) { return Int(MapFor(key), key, defaultValue); }
    public bool GetConfigBool(string key, bool defaultValue = false) { return Bool(MapFor(key), key, defaultValue); }
    public List<string> GetConfigList(string key) { return List(MapFor(key), key); }
    public ChatBlockDisplayMode GetChatBlockDisplayMode(string key, ChatBlockDisplayMode defaultValue) { return DisplayMode(MapFor(key), key, defaultValue); }

    private Dictionary<string, string> MapFor(Setting setting)
    {
        return modeMap != null && setting.Scope == SettingScope.Mode ? modeMap : globalMap;
    }

    private Dictionary<string, string> MapFor(string key)
    {
        return modeMap ?? globalMap;
    }

    private static string Value(Dictionary<string, string> map, string key, string defaultValue)
    {
        return key != null && map.TryGetValue(key, out string value) ? value : defaultValue;
    }

    private static int Int(Dictionary<string, string> map, string key, int defaultValue)
    {
        return int.TryParse(Value(map, key, null), out int result) ? result : defaultValue;
    }

    private static bool Bool(Dictionary<string, string> map, string key, bool defaultValue)
    {
        return int.TryParse(Value(map, key, null), out int result) ? result == 1 : defaultValue;
    }

    private static List<string> List(Dictionary<string, string> map, string key)
    {
        var list = new List<string>();
        string value = Value(map, key, null);
        if (value == null)
            return list;

        foreach (var token in value.Split(','))
        {
            string trimmed = token.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                list.Add(trimmed);
        }
        return list;
    }

    private static ChatBlockDisplayMode DisplayMode(Dictionary<string, string> map, string key, ChatBlockDisplayMode defaultValue)
    {
        string value = Value(map, key, null);
        return value != null && Enum.TryParse(value, true, out ChatBlockDisplayMode result) ? result : defaultValue;
    }

    /// <summary>
    /// Decodes stored prompts by removing outer wrapping quotes and unescaping all C-style escape sequences.
    /// Preserves inner/trailing quotes verbatim.
    /// </summary>
    public static string DecodeStoredPrompt(string storedPrompt)
    {
        if (storedPrompt == null)
            return string.Empty;

        // Remove only the outer wrapping quotes; preserve inner/trailing quotes verbatim.
        if (storedPrompt.Length >= 2 && storedPrompt[0] == '"' && storedPrompt[storedPrompt.Length - 1] == '"')
        {
            storedPrompt = storedPrompt.Substring(1, storedPrompt.Length - 2);
        }

        // Unescape all C-style escape sequences (\n, \t, \r, \\, etc.)
        return Regex.Unescape(storedPrompt);
    }

    /// <summary>
    /// Returns all config key-value pairs, each from the file it lives in. Used by
    /// ToolRegistry to forward config to tool processes.
    /// </summary>
    public Dictionary<string, string> GetAllValues()
    {
        if (modeMap == null)
            return new Dictionary<string, string>(globalMap, StringComparer.OrdinalIgnoreCase);

        // The mode's keys, then each global setting from LLMSettings.ini over them.
        var all = new Dictionary<string, string>(modeMap, StringComparer.OrdinalIgnoreCase);
        foreach (Setting setting in AppSettings.All)
        {
            if (setting.Scope != SettingScope.Global)
                continue;
            if (globalMap.TryGetValue(setting.Key, out string value))
                all[setting.Key] = value;
            else
                all.Remove(setting.Key);
        }
        return all;
    }
}
