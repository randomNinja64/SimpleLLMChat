using System.Collections.Generic;
using System.Globalization;

/// <summary>Which file a setting lives in.</summary>
public enum SettingScope
{
    /// <summary>globalsettings.ini: shared by every mode.</summary>
    Global,
    /// <summary>modes\&lt;name&gt;\mode.ini: each mode has its own.</summary>
    Mode,
    // Named connections in globalsettings.ini, selected per mode.
    Provider
}

/// <summary>One core setting: its key, INI section, scope, and default.</summary>
public abstract class Setting
{
    public readonly string Section;
    public readonly string Key;
    public readonly SettingScope Scope;

    /// <summary>The default as written to a new settings file.</summary>
    public readonly string DefaultText;

    protected Setting(string section, string key, SettingScope scope, string defaultText)
    {
        Section = section;
        Key = key;
        Scope = scope;
        DefaultText = defaultText;
    }

    /// <summary>Formats this setting's INI line for the given value.</summary>
    public string Line(object value)
    {
        return Key + "=" + value;
    }
}

public sealed class Setting<T> : Setting
{
    /// <summary>The value read when the key is missing (or unparsable).</summary>
    public readonly T Default;

    public Setting(string section, string key, SettingScope scope, T defaultValue, string defaultText)
        : base(section, key, scope, defaultText)
    {
        Default = defaultValue;
    }
}

/// <summary>
/// Every core setting, declared once with the file it lives in (see <see cref="SettingScope"/>).
/// Read them with <see cref="ConfigHandler.Get(Setting{string})"/> and its overloads.
/// Tool options and <c>tooltimeout.&lt;tool&gt;</c> keys are dynamic and not listed here;
/// they are per mode.
/// </summary>
public static class AppSettings
{
    public const string SectionAppearance = "Appearance";
    public const string SectionRag = "RAG";
    public const string SectionSystem = "System";
    public const string SectionTools = "Tools";

    // Must be declared before the settings below: static fields initialize in order.
    private static readonly List<Setting> all = new List<Setting>();

    // Global: shared by every mode (connection, appearance, chat history, the shared RAG
    // index's build parameters, the Jev endpoint). Mode: each mode's own (model, prompt,
    // tools, RAG use).
    private const SettingScope Global = SettingScope.Global;
    private const SettingScope Mode = SettingScope.Mode;

    public static readonly Setting<string> AssistantName = Def(SectionAppearance, "assistantname", Mode, AppConstants.DefaultAssistantName);
    public static readonly Setting<string> CodeBlockFontFamily = Def(SectionAppearance, "codeblockfontfamily", Global, "");
    public static readonly Setting<string> CustomFontFamily = Def(SectionAppearance, "customfontfamily", Global, "");
    public static readonly Setting<int> FontSize = Def(SectionAppearance, "fontsize", Global, AppConstants.DefaultChatFontSize);
    public static readonly Setting<bool> MarkdownParsing = Def(SectionAppearance, "markdownparsing", Global, true);
    public static readonly Setting<bool> MermaidDiagrams = Def(SectionAppearance, "mermaiddiagrams", Global, true);
    public static readonly Setting<bool> ShowDocStatus = Def(SectionAppearance, "showdocstatus", Global, true);
    public static readonly Setting<bool> ShowJevConfidence = Def(SectionAppearance, "showjevconfidence", Global, true);
    public static readonly Setting<bool> AlwaysOnTop = Def(SectionAppearance, "alwaysontop", Global, false);
    public static readonly Setting<bool> ShowChatStatus = Def(SectionAppearance, "showchatstatus", Global, true);
    public static readonly Setting<ChatBlockDisplayMode> ThinkingDisplay = Def(SectionAppearance, "thinkingdisplay", Global, ChatBlockDisplayMode.Collapsed);
    public static readonly Setting<ChatBlockDisplayMode> ToolCallDisplay = Def(SectionAppearance, "toolcalldisplay", Global, ChatBlockDisplayMode.Collapsed);
    public static readonly Setting<ChatBlockDisplayMode> ToolOutputDisplay = Def(SectionAppearance, "tooloutputdisplay", Global, ChatBlockDisplayMode.Shown);

    public static readonly Setting<bool> RagEnabled = Def(SectionRag, "ragenabled", Mode, false);
    public static readonly Setting<bool> RagChatHistory = Def(SectionRag, "ragchathistory", Mode, false);
    public static readonly Setting<string> RagAllowedExtensions = Def(SectionRag, "ragallowedextensions", Mode, AppConstants.DefaultRagAllowedExtensions);
    public static readonly Setting<int> IndexChunkOverlap = Def(SectionRag, "indexchunkoverlap", Global, 10);
    public static readonly Setting<int> IndexChunkLines = Def(SectionRag, "indexchunklines", Global, 60);
    public static readonly Setting<string> EmbeddingsApiKey = Def(SectionRag, "embeddingsapikey", Global, "");
    public static readonly Setting<string> EmbeddingsEndpoint = Def(SectionRag, "embeddingsendpoint", Global, "");
    public static readonly Setting<string> EmbeddingsModel = Def(SectionRag, "embeddingsmodel", Global, "");
    public static readonly Setting<string> RagKnowledgePath = Def(SectionRag, "ragknowledgepath", Mode, "");
    public static readonly Setting<int> RagMaxSnippetLength = Def(SectionRag, "ragmaxsnippetlength", Global, 2000);
    public static readonly Setting<int> RagMaxResults = Def(SectionRag, "ragmaxresults", Mode, 5);
    public static readonly Setting<string> RagRetrieveMode = Def(SectionRag, "ragretrievemode", Mode, "newchat");

    public static readonly Setting<string> ApiKey = Def(SectionSystem, "apikey", SettingScope.Provider, "");
    // Sessions kept in the chats folder beside the program; 0 turns auto-save off.
    public static readonly Setting<int> ChatHistoryLimit = Def(SectionSystem, "chathistorylimit", Global, 50);
    public static readonly Setting<int> MaxContextImages = Def(SectionSystem, "maxcontextimages", Global, 4);
    // Most chats the GUI keeps running at once; idle ones beyond it are closed (at least 1).
    public static readonly Setting<int> MaxSessions = Def(SectionSystem, "maxsessions", Global, 4);
    // After a new chat's first reply, ask the model for its title (else the first message names it).
    public static readonly Setting<bool> ChatTitlesByModel = Def(SectionSystem, "chattitlesbymodel", Global, true);
    public static readonly Setting<int> ContextWindowSize = Def(SectionSystem, "contextWindowSize", Mode, 0);
    public static readonly Setting<string> LlmServer = Def(SectionSystem, "llmserver", SettingScope.Provider, "");
    public static readonly Setting<string> Provider = Def(SectionSystem, "provider", Mode, "");
    public static readonly Setting<string> Model = Def(SectionSystem, "model", Mode, "");
    public static readonly Setting<string> ReasoningEffort = Def(SectionSystem, "reasoningeffort", Mode, "");
    public static readonly Setting<string> SysPrompt = Def(SectionSystem, "sysprompt", Mode, "");

    public static readonly Setting<string> EnabledTools = Def(SectionTools, "tools", Mode, "");
    public static readonly Setting<string> ToolsRequiringApproval = Def(SectionTools, "toolsrequiringapproval", Mode, "");
    public static readonly Setting<string> AutoApprovalTools = Def(SectionTools, "autoapprovaltools", Mode, "");
    public static readonly Setting<string> JevBaseUrl = Def(SectionTools, "jevbaseurl", Global, "");
    public static readonly Setting<string> JevApiKey = Def(SectionTools, "jevapikey", Global, "");
    public static readonly Setting<string> JevModel = Def(SectionTools, "jevmodel", Global, "");
    public static readonly Setting<int> MaxConsecutiveFailedToolCalls = Def(SectionTools, "maxconsecutivefailedtoolcalls", Mode, 10);
    public static readonly Setting<int> MaxBackgroundJobs = Def(SectionTools, "maxbackgroundjobs", Mode, 4);

    /// <summary>The <c>key=default</c> lines of one section and scope, for a new settings file.</summary>
    public static List<string> DefaultLines(string section, SettingScope scope)
    {
        var lines = new List<string>();
        foreach (Setting setting in all)
        {
            if (setting.Section == section && setting.Scope == scope)
                lines.Add(setting.Line(setting.DefaultText));
        }
        return lines;
    }

    /// <summary>Every declared setting.</summary>
    public static IEnumerable<Setting> All
    {
        get { return all; }
    }

    private static Setting<T> Def<T>(string section, string key, SettingScope scope, T defaultValue)
    {
        var setting = new Setting<T>(section, key, scope, defaultValue, Format(defaultValue));
        all.Add(setting);
        return setting;
    }

    private static string Format(object value)
    {
        if (value is bool)
            return (bool)value ? "1" : "0";
        if (value is ChatBlockDisplayMode)
            return value.ToString().ToLowerInvariant();
        return System.Convert.ToString(value, CultureInfo.InvariantCulture);
    }
}
