using System;
using System.Collections.Generic;
using System.Threading;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// The lines the user has sent and the CLI hasn't acted on yet, in the order they
    /// arrived. Two readers feed it: the console input bar (ConsoleInput) and, when stdin
    /// is redirected (the GUI's child process, pipes), a thread that reads stdin line by
    /// line. The prompt and tool approvals take lines from here instead of reading stdin.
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
        private static bool _closed;
        private static bool _reading;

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

        /// <summary>Adds a line the user sent.</summary>
        public static void Add(string line)
        {
            lock (Sync)
            {
                _lines.Add(line);
                Monitor.PulseAll(Sync);
            }
        }

        /// <summary>The number of lines waiting.</summary>
        public static int Count
        {
            get { lock (Sync) { return _lines.Count; } }
        }

        /// <summary>
        /// Takes the first waiting line <paramref name="accept"/> allows (any line when it
        /// is null), waiting for one if needed; lines it skips stay in order. Returns null
        /// when no such line can arrive: stdin ended, or (without a reader) the console
        /// read returned none.
        /// </summary>
        public static string Take(Func<string, bool> accept = null)
        {
            Start();
            while (true)
            {
                lock (Sync)
                {
                    for (int i = 0; i < _lines.Count; i++)
                    {
                        if (accept == null || accept(_lines[i]))
                        {
                            string line = _lines[i];
                            _lines.RemoveAt(i);
                            return line;
                        }
                    }

                    if (_closed)
                        return null;
                    if (_reading || ConsoleInput.Active)
                    {
                        Monitor.Wait(Sync);
                        continue;
                    }
                }

                // No reader: read the console here, outside the lock. A null (Ctrl+C or
                // end of input) goes back to the caller as before, without closing.
                string read = Console.ReadLine();
                if (read == null)
                    return null;
                Add(read);
            }
        }

        private static void ReadStdin()
        {
            while (true)
            {
                string line;
                try
                {
                    line = Console.ReadLine();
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
