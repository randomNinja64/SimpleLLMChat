using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

public sealed class LlmProvider
{
    public string Name { get; set; }
    internal OAuthChatGPT ChatGPT { get; set; } = new OAuthChatGPT();
    public string Type { get; set; } = "chat-completions";
    private string _serverUrl = "";
    public string ServerUrl
    {
        get => IsChatGPT ? OAuthChatGPT.Resource : _serverUrl;
        set => _serverUrl = value ?? "";
    }
    public string ApiKey { get; set; } = "";

    public bool IsChatGPT => string.Equals(Type?.Trim(), "chatgpt", StringComparison.OrdinalIgnoreCase);
    public string Prefix => "provider." + Name + ".";

    public void AddLines(List<string> lines)
    {
        lines.Add(Prefix + "type=" + Type);
        lines.Add(Prefix + AppSettings.LlmServer.Line(ServerUrl.Trim()));
        if (IsChatGPT) lines.Add(Prefix + "accountid=" + ChatGPT.Id);
        else lines.Add(Prefix + AppSettings.ApiKey.Line(ApiKey.Trim()));
    }
}

/// <summary>
/// Shared configuration handler for both CLI and GUI projects.
/// Wraps IniFileHandler with typed getters for common settings.
/// A config is always globalsettings.ini plus one mode's mode.ini: a typed Get reads the file
/// its setting lives in (see <see cref="SettingScope"/>), and a lookup by key name, used
/// for the dynamic tool keys, reads the mode's.
/// </summary>
public class ConfigHandler
{
    private Dictionary<string, string> globalMap;
    private Dictionary<string, string> modeMap;
    private string modeDirectory;
    private List<LlmProvider> providers;

    /// <summary>The folder for this config's own data (knowledge, skills, memory): the mode's folder.</summary>
    public string DataDirectory
    {
        get { return modeDirectory; }
    }

    public ConfigHandler(string filename, string modeFilename)
    {
        LoadConfig(filename);
        LoadMode(modeFilename);
    }

    /// <summary>Loads globalsettings.ini; a loaded mode file is kept.</summary>
    public void LoadConfig(string filename)
    {
        globalMap = IniFileHandler.LoadIni(filename);
        providers = ReadProviders().ToList();
    }

    /// <summary>Loads a mode's mode.ini in place of the current one; globalsettings.ini is kept.</summary>
    public void LoadMode(string modeFilename)
    {
        if (modeFilename == null)
            throw new ArgumentNullException("modeFilename");
        modeMap = IniFileHandler.LoadIni(modeFilename);
        modeDirectory = Path.GetDirectoryName(Path.GetFullPath(modeFilename));
    }

    // Return editable copies so Cancel in Options leaves the running config alone.
    public IEnumerable<LlmProvider> ReadProviders()
    {
        const string prefix = "provider.";
        string suffix = "." + AppSettings.LlmServer.Key;
        foreach (string key in globalMap.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || key.Length <= prefix.Length + suffix.Length)
                continue;
            var provider = new LlmProvider { Name = key.Substring(prefix.Length, key.Length - prefix.Length - suffix.Length) };
            provider.ServerUrl = globalMap[key];
            provider.ApiKey = Value(globalMap, provider.Prefix + AppSettings.ApiKey.Key, "");
            provider.Type = Value(globalMap, provider.Prefix + "type", provider.Type);
            if (provider.IsChatGPT) provider.ChatGPT = new OAuthChatGPT(Value(globalMap, provider.Prefix + "accountid", ""));
            yield return provider;
        }
    }

    public LlmProvider CurrentProvider => FindProvider(Get(AppSettings.Provider));
    public LlmProvider EmbeddingsProvider
    {
        get
        {
            var provider = FindProvider(Get(AppSettings.EmbeddingsProvider));
            return provider?.IsChatGPT == true ? null : provider;
        }
    }

    private LlmProvider FindProvider(string name)
    {
        if (string.IsNullOrEmpty(name))
            return providers.Count == 1 ? providers[0] : null;
        return providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    // Typed access to the core settings declared in AppSettings.
    public string Get(Setting<string> setting)
    {
        if (setting == AppSettings.LlmServer) return CurrentProvider?.ServerUrl ?? "";
        if (setting == AppSettings.ApiKey) return CurrentProvider?.ApiKey ?? "";
        return Value(MapFor(setting), setting.Key, setting.Default);
    }
    public int Get(Setting<int> setting) { return Int(MapFor(setting), setting.Key, setting.Default); }
    public bool Get(Setting<bool> setting) { return Bool(MapFor(setting), setting.Key, setting.Default); }
    public ChatBlockDisplayMode Get(Setting<ChatBlockDisplayMode> setting) { return DisplayMode(MapFor(setting), setting.Key, setting.Default); }
    public List<string> GetList(Setting<string> setting) { return List(MapFor(setting), setting.Key); }

    // Access by key name, for the dynamic per-mode keys (tool options, tooltimeout.<tool>).
    // Read declared settings with Get, which knows their scope.
    public string GetConfigValue(string key, string defaultValue = "") { return Value(modeMap, key, defaultValue); }

    private Dictionary<string, string> MapFor(Setting setting)
    {
        return setting.Scope == SettingScope.Mode ? modeMap : globalMap;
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

    /// <summary>A prompt as stored: escaped (backslash, newlines, tabs) and quoted; read back with <see cref="DecodeStoredPrompt"/>.</summary>
    public static string EncodeStoredPrompt(string prompt)
    {
        string escaped = (prompt ?? string.Empty)
            .Replace("\\", "\\\\")
            .Replace("\r\n", "\\n")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");
        return "\"" + escaped + "\"";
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
        // The mode's keys, then each global setting from globalsettings.ini over them.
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
        // Only forward the selected connection, never the provider catalog.
        all[AppSettings.LlmServer.Key] = Get(AppSettings.LlmServer);
        all[AppSettings.ApiKey.Key] = Get(AppSettings.ApiKey);
        return all;
    }
}
