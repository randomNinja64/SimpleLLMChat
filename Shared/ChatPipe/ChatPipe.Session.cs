public static partial class ChatPipe
{
    public const string SessionPrefix = "STATUS session=";

    /// <summary>Sent after each auto-save, naming the file the session is saved to.</summary>
    public static string FormatSession(string path)
    {
        return SessionPrefix + EncodePipeArg(path);
    }

    public static bool TryParseSessionLine(string line, out string path)
    {
        path = null;
        string rest;
        if (!TryStripPrefix(line, SessionPrefix, out rest) || rest.Length == 0)
            return false;

        path = DecodePipeArg(rest);
        return true;
    }

    public const string TitlePrefix = "STATUS title=";

    /// <summary>
    /// Sent when the session's title changes: from its first message, the model's title, a
    /// loaded chat's. Empty when it has none (a new or cleared chat, or a first prompt stopped).
    /// </summary>
    public static string FormatTitle(string title)
    {
        return TitlePrefix + EncodePipeArg(title);
    }

    public static bool TryParseTitleLine(string line, out string title)
    {
        title = null;
        string rest;
        if (!TryStripPrefix(line, TitlePrefix, out rest))
            return false;

        if (rest.Length > 0)
            title = DecodePipeArg(rest);
        return true;
    }
}
