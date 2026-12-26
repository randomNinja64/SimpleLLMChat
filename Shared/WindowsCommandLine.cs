using System.Text;

internal static class WindowsCommandLine
{
    /// <summary>
    /// Quotes <paramref name="value"/> as one command-line argument, whatever it holds: a quote
    /// becomes \", and backslashes before a quote (or the closing one) are doubled.
    /// </summary>
    internal static string QuoteArg(string value)
    {
        StringBuilder quoted = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in value ?? string.Empty)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
            quoted.Append(c);
            backslashes = 0;
        }
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }
}
