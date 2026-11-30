using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// The input bar of an interactive console: a line at the bottom of the window
    /// where the user can type at any time, even while a reply streams. Lines sent
    /// during a turn wait in InputQueue for the prompt loop. Output is written through
    /// here so the bar can step out of its way: it is erased, the text written where
    /// the output left off, and the bar drawn again at the bottom (see Show).
    /// Only used when both stdin and stdout are a real console; the GUI's child
    /// process and piped runs read stdin on InputQueue's reader thread instead.
    /// </summary>
    internal static class ConsoleInput
    {
        // InputQueue's lock: Monitor.Wait on it here wakes when a line is added.
        private static readonly object _sync = InputQueue.Sync;
        private static readonly InputLine _line = new InputLine();

        private static volatile bool _active;

        // True from the first prompt until Stop: before that there is nothing to type into.
        private static bool _barOn;

        // A tool approval is waiting: the bar shows its prompt and the next line answers it.
        private static string _answerPrompt;
        private static string _answer;

        // Where the bar is drawn and where output continues, in buffer coordinates.
        private static bool _drawn;
        private static int _barTop;
        private static int _barColumns;
        private static int _drawnWidth;
        private static int _outLeft;
        private static int _outTop;

        // The caret's column in the bar.
        private static int _caretLeft;

        /// <summary>How a sent line is labelled in the output (and the prompt without the bar).</summary>
        public const string UserLabel = "You: ";
        private const string BarPrompt = "> ";

        /// <summary>True when the bar is in use (an interactive console session).</summary>
        public static bool Active { get { return _active; } }

        /// <summary>
        /// Turns the bar on when stdin and stdout are both a console. Returns whether it did.
        /// </summary>
        public static bool Start()
        {
            if (_active)
                return true;
            if (!IsInteractiveConsole())
                return false;

            _active = true;
            Thread reader = new Thread(ReadKeys);
            reader.IsBackground = true;
            reader.Name = "Console input";
            reader.Start();
            return true;
        }

        /// <summary>
        /// Whether keys can be read and the cursor moved: false when stdin or stdout is
        /// redirected (GUI child process, pipes, files) or there is no console.
        /// </summary>
        public static bool IsInteractiveConsole()
        {
            try
            {
                bool unused = Console.KeyAvailable;    // throws when stdin is redirected
                int left = Console.CursorLeft;         // throws when stdout is redirected
                return Console.BufferWidth > 4;
            }
            catch (InvalidOperationException) { return false; }
            catch (IOException) { return false; }
        }

        /// <summary>Removes the bar from the screen (on exit).</summary>
        public static void Stop()
        {
            if (!_active)
                return;
            lock (_sync)
            {
                Hide();
                _barOn = false;
            }
        }

        /// <summary>
        /// Waits for the next line for the prompt loop: one queued during the turn, or
        /// the next one typed.
        /// </summary>
        public static string ReadPrompt()
        {
            lock (_sync)
            {
                _barOn = true;
                Refresh();
                // Waits on _sync (the same lock), so key handling goes on meanwhile.
                string line = InputQueue.Take();
                Refresh();
                return line;
            }
        }

        /// <summary>
        /// Shows <paramref name="prompt"/> in the bar and waits for the next line typed,
        /// ignoring the queue (queued messages are never taken as an answer). Lines
        /// starting with "/" are queued as commands instead. Returns null when the turn
        /// is stopped.
        /// </summary>
        public static string ReadAnswer(string prompt)
        {
            lock (_sync)
            {
                _answerPrompt = prompt;
                _answer = null;
                Refresh();
                try
                {
                    while (_answer == null)
                    {
                        if (Cancel.Requested)
                            return null;
                        Monitor.Wait(_sync, 100);
                    }
                    return _answer;
                }
                finally
                {
                    _answerPrompt = null;
                    _answer = null;
                    Refresh();
                }
            }
        }

        /// <summary>
        /// Writes console output. With the bar on, the text goes where the output left
        /// off and the bar is kept below it.
        /// </summary>
        public static void Write(TextWriter writer, string text)
        {
            if (!_active)
            {
                writer.Write(text);
                writer.Flush();
                return;
            }

            lock (_sync)
            {
                if (_drawn && FitsOnOutputRow(text))
                {
                    // Common streaming case: a few characters on the output row, which
                    // is above the bar. Write them there and put the caret back.
                    try
                    {
                        Console.SetCursorPosition(_outLeft, _outTop);
                        writer.Write(text);
                        writer.Flush();
                        _outLeft = Console.CursorLeft;
                        PlaceCaret();
                        return;
                    }
                    catch (Exception)
                    {
                        // Fall through and redraw from wherever the cursor is.
                    }
                }

                Hide();
                writer.Write(text);
                writer.Flush();
                Show();
            }
        }

        private static bool FitsOnOutputRow(string text)
        {
            if (_barTop == _outTop)
                return false;
            if (Console.BufferWidth != _drawnWidth || _outLeft + text.Length >= _drawnWidth)
                return false;
            foreach (char c in text)
            {
                // Control, combining and wide characters move the cursor in ways not
                // worth predicting; text with those takes the redraw path.
                bool simple = (c >= ' ' && c < '\u007f') || (c >= '\u00a0' && c < '\u0300')
                    || (c >= '\u0370' && c < '\u1100') || (c >= '\u2010' && c <= '\u2027');
                if (!simple)
                    return false;
            }
            return true;
        }

        private static void ReadKeys()
        {
            while (true)
            {
                ConsoleKeyInfo key;
                try
                {
                    key = Console.ReadKey(true);
                }
                catch (Exception)
                {
                    return;
                }

                lock (_sync)
                {
                    Handle(key);
                    // A paste arrives as many keys: draw once they are all in.
                    bool more;
                    try { more = Console.KeyAvailable; }
                    catch (Exception) { more = false; }
                    while (more)
                    {
                        try
                        {
                            Handle(Console.ReadKey(true));
                            more = Console.KeyAvailable;
                        }
                        catch (Exception) { more = false; }
                    }
                    Refresh();
                }
            }
        }

        // Called with _sync held.
        private static void Handle(ConsoleKeyInfo key)
        {
            string line = _line.Apply(key);
            if (line == null || line.Trim().Length == 0)
                return;

            if (_answerPrompt != null && _answer == null && !line.TrimStart().StartsWith("/"))
                _answer = line;
            else
                InputQueue.Add(line);
            Monitor.PulseAll(_sync);
        }

        private static string CurrentPrompt()
        {
            if (_answerPrompt != null)
                return _answerPrompt;
            int queued = InputQueue.Count;
            return queued > 0 ? "[" + queued + " queued] " + BarPrompt : BarPrompt;
        }

        /// <summary>Draws the bar again in place after its text or state changed.</summary>
        private static void Refresh()
        {
            if (!_barOn)
                return;
            if (!_drawn)
            {
                Show();
                return;
            }
            try
            {
                if (Console.BufferWidth != _drawnWidth)
                {
                    Hide();
                    Show();
                    return;
                }
                Console.SetCursorPosition(0, _barTop);
                Draw();
            }
            catch (Exception)
            {
                _drawn = false;
            }
        }

        /// <summary>Erases the bar and moves the cursor back to where the output left off.</summary>
        private static void Hide()
        {
            if (!_drawn)
                return;
            _drawn = false;
            try
            {
                if (Console.BufferWidth != _drawnWidth)
                {
                    // The console rewrapped its text: the saved positions are stale. The
                    // cursor was left on the bar, so clear that row and resume output there.
                    _barTop = Console.CursorTop;
                    _outLeft = 0;
                    _outTop = _barTop;
                    Console.SetCursorPosition(0, _barTop);
                    Console.Out.Write(new string(' ', Console.BufferWidth - 1));
                }
                else
                {
                    Console.SetCursorPosition(0, _barTop);
                    Console.Out.Write(new string(' ', _barColumns));
                }
                Console.SetCursorPosition(_outLeft, _outTop);
                Console.Out.Flush();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Draws the bar on the bottom row of the window. Once the output reaches that
        /// row, the bar goes just below the output instead (on the output's row while
        /// that is still empty), which keeps it at the bottom as the window follows the
        /// output. Scrolls the buffer up a line when it is full.
        /// </summary>
        private static void Show()
        {
            if (!_barOn)
                return;
            try
            {
                _outLeft = Console.CursorLeft;
                _outTop = Console.CursorTop;
                int row = _outLeft == 0 ? _outTop : _outTop + 1;

                // The window's bottom row, when the output is in view (it normally is:
                // the console brings the cursor into view as text is written).
                int windowTop = Console.WindowTop;
                int windowBottom = windowTop + Console.WindowHeight - 1;
                if (_outTop >= windowTop && _outTop <= windowBottom)
                    row = Math.Max(row, Math.Min(windowBottom, Console.BufferHeight - 1));

                if (row >= Console.BufferHeight)
                {
                    // The output ends mid-line on the buffer's last row: a newline scrolls
                    // the buffer up one, output and all.
                    Console.Out.Write("\n");
                    Console.Out.Flush();
                    _outTop--;
                    row = Console.BufferHeight - 1;
                }
                _barTop = row;
                Console.SetCursorPosition(0, _barTop);
                _barColumns = 0;
                Draw();
            }
            catch (Exception)
            {
                _drawn = false;
            }
        }

        // Writes the bar at the start of row _barTop (cursor already there), blanks what
        // is left of the previous drawing, and puts the caret in place.
        private static void Draw()
        {
            int width = Console.BufferWidth;
            int room = width - 1;   // never write the last column: that would wrap
            string prompt = CurrentPrompt();
            if (prompt.Length > room - 1)
                prompt = prompt.Substring(0, Math.Max(0, room - 1));

            string text = _line.Text;
            int caretColumn;
            string visible = InputLine.View(text, _line.Caret, room - prompt.Length, out caretColumn);
            Console.Out.Write(prompt + visible);
            Console.Out.Flush();

            int columns = prompt.Length + InputLine.Columns(visible);
            if (columns < _barColumns)
                Console.Out.Write(new string(' ', _barColumns - columns));
            Console.Out.Flush();

            _barColumns = columns;
            _drawnWidth = width;
            _drawn = true;
            _caretLeft = prompt.Length + caretColumn;
            PlaceCaret();
        }

        private static void PlaceCaret()
        {
            Console.SetCursorPosition(Math.Min(_caretLeft, _drawnWidth - 1), _barTop);
        }
    }
}
