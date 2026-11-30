using System;
using System.Globalization;

/// <summary>
/// Named-pipe channel for everything the CLI sends its front end: CLI hosts SimpleLLMChat.Chat.{pid}; GUI connects by child PID.
/// Wire format lines (UTF-8, one per message):
///   STATUS tokens=1234
///   STATUS ready workspace=C:\path\tools\run\in
///   STATUS approval name=tool_name [confidence=0.91] args=...
///   STATUS indexing=start total=42
///   STATUS indexing=progress current=7 total=42 file=notes.md
///   STATUS indexing=done files=5
///   STATUS indexing=cleared
///   STATUS indexing=waiting   (another CLI is indexing the same folder)
///   STATUS indexing=error message=...
///   STATUS session=C:\path\to\chats\20261123-221530.json   (after each auto-save)
///   STATUS title=Fix the login bug   (when the title changes; empty for none)
/// Chat output, in order (what the terminal shows, minus input prompts and block tags):
///   TEXT escaped-chunk                 (\n, \r and \\ escaped)
///   STARTBLOCK Thinking|ToolCall|ToolOutput [name]
///   ENDBLOCK
/// </summary>
public static partial class ChatPipe
{
    public const string PipeNamePrefix = "SimpleLLMChat.Chat.";

    public static string GetPipeName(int processId)
    {
        return PipeNamePrefix + processId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Named event the GUI sets to stop the CLI's turn in progress.</summary>
    public static string GetCancelEventName(int processId)
    {
        return "SimpleLLMChat.Cancel." + processId.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryStripPrefix(string line, string prefix, out string rest)
    {
        rest = null;
        if (string.IsNullOrEmpty(line))
            return false;

        line = line.Trim();
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        rest = line.Substring(prefix.Length).Trim();
        return true;
    }

    internal static string SanitizeToken(string value)
    {
        if (value == null)
            return string.Empty;
        return value.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static int ParseIntArg(string args, string key)
    {
        string raw = ParseStringArg(args, key);
        int value;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return value;
        return 0;
    }

    private static string ParseStringArg(string args, string key)
    {
        if (string.IsNullOrEmpty(args))
            return string.Empty;

        string needle = key + "=";
        int start = args.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return string.Empty;

        start += needle.Length;

        // Error messages and approval args may contain spaces; take the rest of the line.
        if (string.Equals(key, "message", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "args", StringComparison.OrdinalIgnoreCase))
            return args.Substring(start).Trim();

        int end = start;
        while (end < args.Length && args[end] != ' ')
            end++;
        return args.Substring(start, end - start);
    }
}
