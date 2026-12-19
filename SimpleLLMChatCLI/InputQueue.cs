using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SimpleLLMChatCLI
{
    /// <summary>What the prompt took next (see <see cref="InputQueue.Take"/>).</summary>
    internal enum PromptInput
    {
        /// <summary>A line the user sent.</summary>
        Line,
        /// <summary>Background jobs finished and no line was waiting.</summary>
        BackgroundResults,
        /// <summary>No more input can arrive.</summary>
        Ended
    }

    /// <summary>
    /// The lines the user has sent and the CLI hasn't acted on yet, in the order they
    /// arrived. Two readers feed it: the console input bar (ConsoleInput) and, when stdin
    /// is redirected (the GUI's child process, pipes), a thread that reads stdin line by
    /// line. The prompt takes lines from here instead of reading stdin, and a running turn
    /// takes the messages waiting here as steering (TakeSteers). While a tool approval
    /// waits (BeginAnswer), messages sent are its answers instead; commands always queue.
    /// With a console stdin but no input bar (stdout redirected), there is no reader:
    /// lines are read from the console when they are taken.
    /// </summary>
    internal static class InputQueue
    {
        /// <summary>
        /// Guards the lines. ConsoleInput uses it as its own lock, so it can wait for a
        /// line while it owns the bar.
        /// </summary>
        public static readonly object Sync = new object();

        private static readonly List<string> _lines = new List<string>();
        private static readonly Queue<string> _answers = new Queue<string>();
        private static bool _answering;
        private static bool _closed;
        private static bool _reading;
        private static bool _resultsReady;

        /// <summary>
        /// A background job finished: wakes the prompt, so its result can start a turn
        /// while the chat is idle. Lines sent go first.
        /// </summary>
        public static void SignalResults()
        {
            lock (Sync)
            {
                _resultsReady = true;
                Monitor.PulseAll(Sync);
            }
        }

        /// <summary>
        /// Starts the stdin reader when stdin is redirected and the console input bar is
        /// not in use. Safe to call more than once.
        /// </summary>
        public static void Start()
        {
            lock (Sync)
            {
                if (_reading || ConsoleInput.Active || !IsStdinRedirected())
                    return;
                _reading = true;
            }

            Thread reader = new Thread(ReadStdin);
            reader.IsBackground = true;
            reader.Name = "Stdin reader";
            reader.Start();
        }

        /// <summary>
        /// Adds a line the user sent: an answer while an approval waits (unless it is a
        /// command), else a line for the prompt or to steer the turn.
        /// </summary>
        public static void Add(string line)
        {
            lock (Sync)
            {
                if (_answering && !IsCommand(line))
                    _answers.Enqueue(line);
                else
                    _lines.Add(line);
                Monitor.PulseAll(Sync);
            }
        }

        /// <summary>True for a command line ("/..."), which is never a message.</summary>
        public static bool IsCommand(string line)
        {
            return line != null && line.TrimStart().StartsWith("/", StringComparison.Ordinal);
        }

        /// <summary>
        /// True when a message waits ahead of any command: it will steer the turn. Messages
        /// after a command wait for it, as later prompts.
        /// </summary>
        public static bool HasSteer
        {
            get
            {
                lock (Sync)
                {
                    foreach (string line in _lines)
                    {
                        if (IsCommand(line))
                            return false;
                        if (IsSteer(line))
                            return true;
                    }
                    return false;
                }
            }
        }

        /// <summary>
        /// Takes the next line for the prompt, waiting for one if needed. Ended when none
        /// can arrive: stdin ended, or (without a reader) the console read returned none.
        /// BackgroundResults when a background job finished and no line is waiting.
        /// Without a reader the console read can't be woken, so results wait for the next turn.
        /// <paramref name="line"/> is set only for Line.
        /// </summary>
        public static PromptInput Take(out string line)
        {
            line = null;
            Start();
            while (true)
            {
                lock (Sync)
                {
                    if (_lines.Count > 0)
                    {
                        line = _lines[0];
                        _lines.RemoveAt(0);
                        return PromptInput.Line;
                    }
                    if (_resultsReady)
                    {
                        _resultsReady = false;
                        return PromptInput.BackgroundResults;
                    }
                    if (!WaitForInput(null))
                        return PromptInput.Ended;
                    if (HasReader)
                        continue;
                }
                if (!ReadConsoleLine())
                    return PromptInput.Ended;
            }
        }

        /// <summary>
        /// A tool approval is about to be asked: from now on, messages sent are its
        /// answers. Call before the approval is shown anywhere, so no answer can arrive
        /// first and be taken as a steer. Messages already waiting stay steers.
        /// </summary>
        public static void BeginAnswer()
        {
            lock (Sync)
            {
                _answering = true;
                _answers.Clear();
            }
        }

        /// <summary>The approval is settled: messages steer the turn again.</summary>
        public static void EndAnswer()
        {
            lock (Sync)
            {
                _answering = false;
                _answers.Clear();
            }
        }

        /// <summary>
        /// Takes the next answer sent since BeginAnswer, waiting for one if needed.
        /// Returns null when none can arrive (stdin ended, or without a reader the
        /// console read returned none) or when <paramref name="stop"/> says to give up.
        /// </summary>
        public static string TakeAnswer(Func<bool> stop)
        {
            Start();
            while (true)
            {
                lock (Sync)
                {
                    if (_answers.Count > 0)
                        return _answers.Dequeue();
                    if (stop != null && stop())
                        return null;
                    if (!WaitForInput(stop))
                        return null;
                    if (HasReader)
                        continue;
                }
                if (!ReadConsoleLine())
                    return null;
            }
        }

        /// <summary>
        /// Takes the messages waiting ahead of any command as one steering message, joined
        /// by blank lines, since some chat templates reject two user messages in a row.
        /// The GUI's line encoding is undone. Null when none is waiting.
        /// </summary>
        public static string TakeSteers()
        {
            lock (Sync)
            {
                StringBuilder joined = new StringBuilder();
                for (int i = 0; i < _lines.Count; i++)
                {
                    string text = _lines[i];
                    // Lines after a command wait for it: they run after it, in the order sent.
                    if (IsCommand(text))
                        break;

                    _lines.RemoveAt(i--);
                    if (text.Trim().Length == 0)
                        continue;
                    if (joined.Length > 0)
                        joined.Append("\n\n");
                    joined.Append(text.Replace("<<NEWLINE>>", "\n"));
                }
                return joined.Length > 0 ? joined.ToString() : null;
            }
        }

        /// <summary>
        /// The turn was stopped: drops the messages that would have steered it (those ahead
        /// of any command). Commands, and the prompts queued after them, stay.
        /// </summary>
        public static void DropSteers()
        {
            lock (Sync)
            {
                while (_lines.Count > 0 && !IsCommand(_lines[0]))
                    _lines.RemoveAt(0);
            }
        }

        private static bool IsSteer(string line)
        {
            return !IsCommand(line) && line.Trim().Length > 0;
        }

        private static bool HasReader
        {
            get { return _reading || ConsoleInput.Active; }
        }

        // Called with Sync held, when nothing is there to take. With a reader, waits for
        // it to add a line (in slices when there is a stop to check); without one, returns
        // at once so the caller reads the console itself. False when input has ended.
        private static bool WaitForInput(Func<bool> stop)
        {
            if (_closed)
                return false;
            if (HasReader)
            {
                if (stop != null)
                    Monitor.Wait(Sync, 100);
                else
                    Monitor.Wait(Sync);
            }
            return true;
        }

        // No reader: read one console line, outside the lock, and add it. A null (Ctrl+C
        // or end of input) goes back to the caller as before, without closing.
        private static bool ReadConsoleLine()
        {
            string read = Console.ReadLine();
            if (read == null)
                return false;
            Add(read);
            return true;
        }

        [DllImport("kernel32.dll")]
        private static extern bool SetStdHandle(int stdHandle, IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string name, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);

        // Takes redirected stdin (the GUI's pipe) for this reader and points the process's
        // stdin at NUL. On Windows XP a read waiting on a pipe blocks other calls on that
        // handle, such as the GetFileType a DLL's C runtime makes on stdin as it loads (the
        // first proxy lookup hung on it) and that child processes inheriting stdin make (curl).
        private static TextReader TakeStdin()
        {
            Stream stdin = Console.OpenStandardInput();
            IntPtr nul = CreateFile("NUL", 0x80000000 /* GENERIC_READ */, 3 /* share read, write */,
                IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (nul != new IntPtr(-1))
                SetStdHandle(-10 /* STD_INPUT_HANDLE */, nul);
            return new StreamReader(stdin, new UTF8Encoding(false));
        }

        private static void ReadStdin()
        {
            TextReader input = TakeStdin();
            while (true)
            {
                string line;
                try
                {
                    line = input.ReadLine();
                }
                catch (Exception)
                {
                    line = null;
                }

                if (line == null)
                {
                    lock (Sync)
                    {
                        _closed = true;
                        Monitor.PulseAll(Sync);
                    }
                    return;
                }
                Add(line);
            }
        }

        // .NET 4.0 has no Console.IsInputRedirected: KeyAvailable throws when stdin is
        // not a console. With no console at all, reading on a thread is just as right.
        private static bool IsStdinRedirected()
        {
            try
            {
                bool unused = Console.KeyAvailable;
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
