using System;

/// <summary>
/// What a block of chat output is; the name is what STARTBLOCK carries.
/// How it is shown (tags, collapsible sections) is up to each front end.
/// </summary>
public enum ChatBlockKind
{
    Thinking,
    ToolCall,
    ToolOutput
}

public static partial class ChatPipe
{
    public const string ImagePrefix = "IMAGE ";
    public const string TextPrefix = "TEXT ";
    public const string StartBlockPrefix = "STARTBLOCK ";
    public const string EndBlockLine = "ENDBLOCK";

    /// <summary>
    /// The CLI took a message the user sent: a prompt starting a turn, or steering added
    /// to the turn running. A reply follows. Carries the text as the model sees it.
    /// </summary>
    public const string UserPrefix = "USER ";

    /// <summary>
    /// The CLI started a turn itself, to give the model background jobs' results that
    /// finished while the chat was idle. The results (as tool output blocks) and a reply
    /// follow, then ready, as for a prompt.
    /// </summary>
    public const string BackgroundTurnLine = "BACKGROUNDTURN";

    public static bool IsBackgroundTurnLine(string line)
    {
        return line != null && string.Equals(line.Trim(), BackgroundTurnLine, StringComparison.Ordinal);
    }

    /// <summary>
    /// How many background jobs are running, sent whenever that changes. A chat with jobs
    /// running isn't closed to keep within the open chats limit.
    /// </summary>
    public const string JobsPrefix = "STATUS jobs=";

    public static bool TryParseJobsLine(string line, out int count)
    {
        count = 0;
        string value;
        return TryStripPrefix(line, JobsPrefix, out value)
            && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out count);
    }

    public static bool TryParseUserLine(string line, out string text)
    {
        text = null;
        if (line == null || !line.StartsWith(UserPrefix, StringComparison.Ordinal))
            return false;

        text = DecodePipeArg(line.Substring(UserPrefix.Length));
        return true;
    }

    public static bool TryParseTextLine(string line, out string text)
    {
        text = null;
        // No trimming: leading and trailing whitespace is chat content.
        if (line == null || !line.StartsWith(TextPrefix, StringComparison.Ordinal))
            return false;

        text = DecodePipeArg(line.Substring(TextPrefix.Length));
        return true;
    }

    /// <summary>False for a kind this build doesn't know; its text then shows as plain text.</summary>
    public static bool TryParseBlockLine(string line, out ChatBlockKind kind, out string name)
    {
        kind = ChatBlockKind.Thinking;
        name = null;

        string rest;
        if (!TryStripPrefix(line, StartBlockPrefix, out rest))
            return false;

        int space = rest.IndexOf(' ');
        name = space < 0 ? string.Empty : rest.Substring(space + 1).Trim();
        // IsDefined: TryParse alone also accepts numbers.
        return Enum.TryParse(space < 0 ? rest : rest.Substring(0, space), out kind)
            && Enum.IsDefined(typeof(ChatBlockKind), kind);
    }

    public static bool TryParseEndBlockLine(string line)
    {
        return line != null && string.Equals(line.Trim(), EndBlockLine, StringComparison.Ordinal);
    }
}
