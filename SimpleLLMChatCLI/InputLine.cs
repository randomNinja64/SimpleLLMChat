using System;
using System.Collections.Generic;
using System.Text;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// The text being typed in the console input bar: editing keys, history, and the
    /// slice that fits on one screen row. No console access, so it can be tested alone.
    /// </summary>
    internal sealed class InputLine
    {
        private readonly StringBuilder _text = new StringBuilder();
        private int _caret;

        // Lines sent before, oldest first. _historyIndex == _history.Count when the
        // line being edited is new; _draft keeps it while browsing older ones.
        private readonly List<string> _history = new List<string>();
        private int _historyIndex;
        private string _draft = string.Empty;

        private const int HistoryLimit = 100;

        public string Text { get { return _text.ToString(); } }

        public int Caret { get { return _caret; } }

        /// <summary>
        /// Applies one key. Returns the line when Enter submits it (the bar is then
        /// empty again), otherwise null.
        /// </summary>
        public string Apply(ConsoleKeyInfo key)
        {
            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    return Submit();
                case ConsoleKey.Backspace:
                    if (_caret > 0)
                    {
                        int n = StepBack(_caret);
                        _text.Remove(_caret - n, n);
                        _caret -= n;
                    }
                    return null;
                case ConsoleKey.Delete:
                    if (_caret < _text.Length)
                        _text.Remove(_caret, StepForward(_caret));
                    return null;
                case ConsoleKey.LeftArrow:
                    if (_caret > 0)
                        _caret -= StepBack(_caret);
                    return null;
                case ConsoleKey.RightArrow:
                    if (_caret < _text.Length)
                        _caret += StepForward(_caret);
                    return null;
                case ConsoleKey.Home:
                    _caret = 0;
                    return null;
                case ConsoleKey.End:
                    _caret = _text.Length;
                    return null;
                case ConsoleKey.Escape:
                    SetText(string.Empty);
                    _historyIndex = _history.Count;
                    return null;
                case ConsoleKey.UpArrow:
                    BrowseHistory(-1);
                    return null;
                case ConsoleKey.DownArrow:
                    BrowseHistory(1);
                    return null;
            }

            char c = key.KeyChar;
            if (c == '\t')
                c = ' ';
            if (c >= ' ' && c != '\x7f')
            {
                _text.Insert(_caret, c);
                _caret++;
            }
            return null;
        }

        /// <summary>Returns the line and clears the bar; a non-blank line joins the history.</summary>
        public string Submit()
        {
            string line = _text.ToString();
            SetText(string.Empty);
            if (line.Trim().Length > 0 && (_history.Count == 0 || _history[_history.Count - 1] != line))
            {
                _history.Add(line);
                if (_history.Count > HistoryLimit)
                    _history.RemoveAt(0);
            }
            _historyIndex = _history.Count;
            _draft = string.Empty;
            return line;
        }

        private void BrowseHistory(int direction)
        {
            int target = _historyIndex + direction;
            if (target < 0 || target > _history.Count)
                return;
            if (_historyIndex == _history.Count)
                _draft = _text.ToString();
            _historyIndex = target;
            SetText(target == _history.Count ? _draft : _history[target]);
        }

        private void SetText(string text)
        {
            _text.Length = 0;
            _text.Append(text);
            _caret = _text.Length;
        }

        // Moves over a surrogate pair as one character.
        private int StepBack(int index)
        {
            return index >= 2 && char.IsLowSurrogate(_text[index - 1]) && char.IsHighSurrogate(_text[index - 2]) ? 2 : 1;
        }

        private int StepForward(int index)
        {
            return index + 1 < _text.Length && char.IsHighSurrogate(_text[index]) && char.IsLowSurrogate(_text[index + 1]) ? 2 : 1;
        }

        /// <summary>
        /// Screen columns a character takes: 2 for East Asian wide characters and
        /// characters outside the BMP (counted on the high surrogate), else 1.
        /// </summary>
        public static int CharWidth(char c)
        {
            if (char.IsLowSurrogate(c))
                return 0;
            if (char.IsHighSurrogate(c))
                return 2;
            if ((c >= '\u1100' && c <= '\u115f') || (c >= '\u2e80' && c <= '\ua4cf')
                || (c >= '\uac00' && c <= '\ud7a3') || (c >= '\uf900' && c <= '\ufaff')
                || (c >= '\ufe30' && c <= '\ufe4f') || (c >= '\uff00' && c <= '\uff60')
                || (c >= '\uffe0' && c <= '\uffe6'))
                return 2;
            return 1;
        }

        /// <summary>
        /// The part of <paramref name="text"/> to show after <paramref name="prefixColumns"/>
        /// columns of prefix, on a row of <paramref name="available"/> columns, keeping
        /// the caret on screen. <paramref name="caretColumn"/> is the caret's column
        /// within the returned text.
        /// </summary>
        public static string View(string text, int caret, int available, out int caretColumn)
        {
            caretColumn = 0;
            if (available < 1)
                return string.Empty;

            // Show as much as fits before the caret, leaving a cell for the caret itself.
            int start = caret;
            int before = 0;
            while (start > 0 && before + CharWidth(text[start - 1]) <= available - 1)
            {
                before += CharWidth(text[start - 1]);
                start--;
            }
            if (start < text.Length && char.IsLowSurrogate(text[start]))
            {
                start++;
                before = 0;
                for (int i = start; i < caret; i++)
                    before += CharWidth(text[i]);
            }
            caretColumn = before;

            int end = start;
            int used = 0;
            while (end < text.Length)
            {
                int w = CharWidth(text[end]);
                if (char.IsHighSurrogate(text[end]) && end + 1 < text.Length)
                {
                    if (used + w > available)
                        break;
                    used += w;
                    end += 2;
                    continue;
                }
                if (used + w > available)
                    break;
                used += w;
                end++;
            }
            return text.Substring(start, end - start);
        }

        /// <summary>Columns a string takes on screen.</summary>
        public static int Columns(string s)
        {
            int n = 0;
            foreach (char c in s)
                n += CharWidth(c);
            return n;
        }
    }
}
