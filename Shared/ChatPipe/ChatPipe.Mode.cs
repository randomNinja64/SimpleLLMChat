public static partial class ChatPipe
{
    public const string ModePrefix = "STATUS mode=";

    /// <summary>Sent when the CLI's mode changes (/mode, /load, /reload), naming the mode now in use.</summary>
    public static string FormatMode(string mode)
    {
        return ModePrefix + EncodePipeArg(mode);
    }

    public static bool TryParseModeLine(string line, out string mode)
    {
        mode = null;
        string rest;
        if (!TryStripPrefix(line, ModePrefix, out rest) || rest.Length == 0)
            return false;

        mode = DecodePipeArg(rest);
        return true;
    }
}
