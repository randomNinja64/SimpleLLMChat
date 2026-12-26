using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SimpleLLMChatCLI
{
    // Track delimiters across tokens without waiting for a complete line.
    internal sealed class MarkdownColors : TextWriter
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetStdHandle(int handle);

        [DllImport("kernel32.dll")]
        private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

        public static MarkdownColors ForConsole()
        {
            uint mode;
            return GetConsoleMode(GetStdHandle(-11), out mode) ? new MarkdownColors() : null;
        }

        // Resolve a possible list marker before ConsoleInput measures the output row.
        private static MarkdownColors pendingWriter;
        private char pending;

        public static void WriteConsole(string text, MarkdownColors colors)
        {
            if (pendingWriter != null)
            {
                if (pendingWriter == colors)
                {
                    text = colors.pending + text;
                    pendingWriter = null;
                }
                else pendingWriter.FlushPending();
            }

            if (colors != null && colors.EndsWithPossibleBullet(text))
            {
                pendingWriter = colors;
                colors.pending = text[text.Length - 1];
                text = text.Substring(0, text.Length - 1);
            }
            if (text.Length != 0)
                ConsoleInput.Write(colors ?? Console.Out, text);
        }

        private bool EndsWithPossibleBullet(string text)
        {
            int end = text.Length - 1;
            if (end < 0 || !IsBullet(text[end])) return false;
            for (int i = end - 1; i >= 0; i--)
            {
                if (text[i] == '\n') return true;
                if (!char.IsWhiteSpace(text[i])) return false;
            }
            return leading && !fenced;
        }

        public void FlushPending()
        {
            if (pendingWriter != this) return;
            pendingWriter = null;
            ConsoleInput.Write(this, pending.ToString());
        }

        private static bool IsBullet(char c)
        {
            return c == '-' || c == '+' || c == '*';
        }

        public override System.Text.Encoding Encoding { get { return Console.Out.Encoding; } }
        public override void Flush() { Console.Out.Flush(); }

        public override void Write(string text)
        {
            TextWriter writer = Console.Out;
            ConsoleColor original = Console.ForegroundColor;
            ConsoleColor current = original;
            int start = 0;
            try
            {
                for (int i = 0; i < text.Length; i++)
                {
                    bool beforeSpace = i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]);
                    ConsoleColor color = Next(text[i], beforeSpace) ?? original;
                    if (color == current) continue;
                    if (i > start) writer.Write(text.Substring(start, i - start));
                    writer.Flush();
                    Console.ForegroundColor = current = color;
                    start = i;
                }
                writer.Write(start == 0 ? text : text.Substring(start));
            }
            finally
            {
                if (current != original)
                {
                    try { writer.Flush(); }
                    finally { Console.ForegroundColor = original; }
                }
            }
        }

        // Pi Dark, using white and cyan in place of bold and italic.
        private ConsoleColor? line, emphasis, link;
        private bool leading = true, fenced, inline;
        private char previous = ' ', marker;
        private int prefix;

        private ConsoleColor? Next(char c, bool beforeSpace)
        {
            if (c == '\n')
            {
                leading = true;
                inline = false;
                line = emphasis = link = null;
                marker = '\0';
                prefix = 0;
                previous = ' ';
                return null;
            }

            char last = previous;
            previous = c;
            if (leading && char.IsWhiteSpace(c)) return null;
            bool first = leading;
            leading = false;
            prefix = first ? 1 : c == last && prefix > 0 ? prefix + 1 : 0;

            if (prefix == 3 && c == '`')
            {
                fenced = !fenced;
                line = ConsoleColor.DarkGray;
            }
            if (line.HasValue) return line;
            if (c == '`')
            {
                if (!fenced) inline = !inline;
                return ConsoleColor.DarkGray;
            }
            if (fenced || inline) return ConsoleColor.Green;
            if (first && c == '#') return line = ConsoleColor.Cyan;
            if (first && c == '>') return line = ConsoleColor.DarkGray;
            if (first && beforeSpace && IsBullet(c))
                return ConsoleColor.Magenta;
            if (c == '-' && prefix > 0)
                return ConsoleColor.DarkGray;

            if (c == '[') link = ConsoleColor.Cyan;
            if (last == ']' && c == '(') link = ConsoleColor.DarkGray;
            if (link.HasValue)
            {
                ConsoleColor? color = link;
                if (c == ']' || c == ')') link = null;
                return color;
            }

            if (marker != 0 && last == marker && char.IsWhiteSpace(c))
                marker = '\0'; // A list bullet or a standalone asterisk.
            if (c == '*' || c == '_')
            {
                if (last == c && marker == c)
                    emphasis = ConsoleColor.White;
                else if (marker == c)
                    marker = '\0';
                else if (char.IsWhiteSpace(last) || last == '(')
                {
                    marker = c;
                    emphasis = ConsoleColor.Cyan;
                }
                else if (last != c) return null;
                return ConsoleColor.DarkGray;
            }
            return marker == 0 ? null : emphasis;
        }
    }
}
