using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Drives a program in its own console window, as a person at the keyboard would:
    /// keys go into the console's input buffer and the screen buffer is read back.
    /// A process can only be attached to one console, so the attaching is done by a
    /// helper: this test EXE started again with --console-driver &lt;pid&gt;, talking to the
    /// test over its redirected stdin and stdout.
    /// </summary>
    internal static class ConsoleDriver
    {
        public const string Flag = "--console-driver";

        // ---- The helper process ----

        public static int Run(int pid)
        {
            // Bind stdin/stdout (the pipes from the test) before attaching to the console.
            StreamReader input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            StreamWriter output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

            FreeConsole();
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (!AttachConsole(pid))
            {
                if (DateTime.UtcNow > deadline)
                {
                    output.WriteLine("error attach " + Marshal.GetLastWin32Error());
                    return 1;
                }
                Thread.Sleep(50);
            }
            // Ctrl+C sent to the console reaches every process on it; this one stays.
            SetConsoleCtrlHandler(IntPtr.Zero, true);

            IntPtr conIn = CreateFile("CONIN$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            IntPtr conOut = CreateFile("CONOUT$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            output.WriteLine("ready");

            string line;
            while ((line = input.ReadLine()) != null)
            {
                int space = line.IndexOf(' ');
                string command = space < 0 ? line : line.Substring(0, space);
                string argument = space < 0 ? "" : line.Substring(space + 1);
                try
                {
                    switch (command)
                    {
                        case "text":
                            foreach (char c in Encoding.UTF8.GetString(Convert.FromBase64String(argument)))
                                SendKey(conIn, VirtualKeyFor(c), c);
                            break;
                        case "key":
                            ushort vk = NamedKeys[argument];
                            SendKey(conIn, vk, KeyChars.ContainsKey(argument) ? KeyChars[argument] : '\0');
                            break;
                        case "ctrlc":
                            // The signal a Ctrl+C keypress raises (a Ctrl+C written into the
                            // input buffer is only a character, not the signal).
                            if (!GenerateConsoleCtrlEvent(0, 0))
                                throw new IOException("GenerateConsoleCtrlEvent failed: " + Marshal.GetLastWin32Error());
                            break;
                        case "screen":
                            WriteScreen(conOut, output);
                            break;
                        case "quit":
                            return 0;
                    }
                    output.WriteLine("ok");
                }
                catch (Exception ex)
                {
                    output.WriteLine("error " + ex.Message.Replace('\n', ' '));
                }
            }
            return 0;
        }

        private static readonly Dictionary<string, ushort> NamedKeys = new Dictionary<string, ushort>
        {
            { "Enter", 0x0D }, { "Escape", 0x1B }, { "Backspace", 0x08 }, { "Tab", 0x09 }, { "Delete", 0x2E },
            { "Left", 0x25 }, { "Up", 0x26 }, { "Right", 0x27 }, { "Down", 0x28 }, { "Home", 0x24 }, { "End", 0x23 }
        };

        private static readonly Dictionary<string, char> KeyChars = new Dictionary<string, char>
        {
            { "Enter", '\r' }, { "Escape", '\x1b' }, { "Backspace", '\b' }, { "Tab", '\t' }
        };

        private static ushort VirtualKeyFor(char c)
        {
            switch (c)
            {
                case '\r': return 0x0D;
                case '\t': return 0x09;
                case '\b': return 0x08;
                default: return 0xE7;   // VK_PACKET: a character with no key of its own
            }
        }

        private static void SendKey(IntPtr conIn, ushort virtualKey, char c)
        {
            InputRecord[] records = new InputRecord[2];
            for (int i = 0; i < 2; i++)
            {
                records[i].EventType = 1;   // KEY_EVENT
                records[i].KeyDown = i == 0 ? 1 : 0;
                records[i].RepeatCount = 1;
                records[i].VirtualKeyCode = virtualKey;
                records[i].UnicodeChar = c;
            }
            uint written;
            if (!WriteConsoleInput(conIn, records, 2, out written))
                throw new IOException("WriteConsoleInput failed: " + Marshal.GetLastWin32Error());
        }

        /// <summary>
        /// "screen cursorX cursorY windowTop windowBottom width rows", then each row from the
        /// top of the buffer to the window's bottom (or the cursor, if lower), base64 UTF-8.
        /// </summary>
        private static void WriteScreen(IntPtr conOut, StreamWriter output)
        {
            ScreenBufferInfo info;
            if (!GetConsoleScreenBufferInfo(conOut, out info))
                throw new IOException("GetConsoleScreenBufferInfo failed: " + Marshal.GetLastWin32Error());
            int width = info.SizeX;
            int last = Math.Max(info.CursorY, info.WindowBottom);
            output.WriteLine("screen " + info.CursorX + " " + info.CursorY + " " + info.WindowTop + " " + info.WindowBottom + " " + width + " " + (last + 1));
            char[] buffer = new char[width];
            for (int row = 0; row <= last; row++)
            {
                uint read;
                ReadConsoleOutputCharacter(conOut, buffer, (uint)width, row << 16, out read);
                output.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(buffer, 0, (int)read).TrimEnd())));
            }
        }

        // ---- Win32 ----

        private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
        private const uint FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3;

        [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
        private struct InputRecord
        {
            [FieldOffset(0)] public ushort EventType;
            [FieldOffset(4)] public int KeyDown;
            [FieldOffset(8)] public ushort RepeatCount;
            [FieldOffset(10)] public ushort VirtualKeyCode;
            [FieldOffset(12)] public ushort VirtualScanCode;
            [FieldOffset(14)] public char UnicodeChar;
            [FieldOffset(16)] public uint ControlKeyState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenBufferInfo
        {
            public short SizeX, SizeY, CursorX, CursorY;
            public ushort Attributes;
            public short WindowLeft, WindowTop, WindowRight, WindowBottom;
            public short MaxX, MaxY;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WriteConsoleInputW")]
        private static extern bool WriteConsoleInput(IntPtr input, InputRecord[] records, uint count, out uint written);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleScreenBufferInfo(IntPtr output, out ScreenBufferInfo info);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ReadConsoleOutputCharacterW")]
        private static extern bool ReadConsoleOutputCharacter(IntPtr output, [Out] char[] buffer, uint length, int coord, out uint read);
    }

    /// <summary>What a console showed at one moment.</summary>
    internal sealed class ConsoleScreen
    {
        public int CursorX, CursorY, WindowTop, WindowBottom, Width;
        public List<string> Rows = new List<string>();

        /// <summary>The row the caret is on: the input bar's, while it is drawn.</summary>
        public string CaretRow { get { return Row(CursorY); } }

        public string Row(int index)
        {
            return index >= 0 && index < Rows.Count ? Rows[index] : "";
        }

        /// <summary>Every row, joined with newlines (trailing spaces trimmed).</summary>
        public string Text { get { return string.Join("\n", Rows.ToArray()); } }

        public override string ToString()
        {
            return "cursor " + CursorX + "," + CursorY + " window " + WindowTop + "-" + WindowBottom + "\n" + Text;
        }
    }

    /// <summary>A program in its own console window, typed into and read through a ConsoleDriver helper.</summary>
    internal sealed class ConsoleSession : IDisposable
    {
        private readonly Process _program;
        private readonly Process _driver;

        public int Id { get { return _program.Id; } }

        public ConsoleSession(string exePath, string arguments, string workingDirectory)
        {
            _program = StartInNewConsole(exePath, CliProcess.WithDataDir(exePath, arguments), workingDirectory);
            TestLog.Detail("ConsoleSession: " + exePath + " " + arguments + " pid=" + _program.Id);

            _driver = Process.Start(new ProcessStartInfo
            {
                FileName = Process.GetCurrentProcess().MainModule.FileName,
                Arguments = ConsoleDriver.Flag + " " + _program.Id,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            });
            _driver.StandardInput.AutoFlush = true;
            string first = _driver.StandardOutput.ReadLine();
            if (first != "ready")
                throw new TestFailureException("console driver: " + first);
        }

        /// <summary>
        /// Starts the program with a console of its own (CREATE_NEW_CONSOLE), as opening it
        /// in a window does. Not through shell execute: that also puts it in a new process
        /// group, where Ctrl+C is ignored.
        /// </summary>
        private static Process StartInNewConsole(string exePath, string arguments, string workingDirectory)
        {
            // "Ignore Ctrl+C" is inherited: clear it here (the test may have been started with
            // it set) so the program reacts to Ctrl+C as it would in a window of its own.
            SetConsoleCtrlHandler(IntPtr.Zero, false);

            StartupInfo startup = new StartupInfo();
            startup.cb = Marshal.SizeOf(typeof(StartupInfo));
            ProcessInformation info;
            string commandLine = "\"" + exePath + "\" " + arguments;
            if (!CreateProcess(exePath, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                0x00000010 /* CREATE_NEW_CONSOLE */, IntPtr.Zero, workingDirectory, ref startup, out info))
                throw new TestFailureException("CreateProcess failed: " + Marshal.GetLastWin32Error());
            try
            {
                return Process.GetProcessById(info.ProcessId);
            }
            finally
            {
                CloseHandle(info.Thread);
                CloseHandle(info.Process);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, Reserved2;
            public IntPtr Reserved3, StdInput, StdOutput, StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string currentDirectory,
            ref StartupInfo startup, out ProcessInformation info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

        private void Send(string command)
        {
            _driver.StandardInput.WriteLine(command);
            string reply = _driver.StandardOutput.ReadLine();
            if (reply != "ok")
                throw new TestFailureException("console driver: " + command + " -> " + reply);
        }

        /// <summary>Types text; "\r" is Enter.</summary>
        public void Type(string text)
        {
            Send("text " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
        }

        /// <summary>Types a line and presses Enter.</summary>
        public void Line(string text)
        {
            Type(text + "\r");
        }

        /// <summary>Enter, Escape, Backspace, Tab, Delete, Left, Up, Right, Down, Home or End.</summary>
        public void Key(string name)
        {
            Send("key " + name);
        }

        public void CtrlC()
        {
            Send("ctrlc");
        }

        public ConsoleScreen Screen()
        {
            _driver.StandardInput.WriteLine("screen");
            string[] header = _driver.StandardOutput.ReadLine().Split(' ');
            if (header[0] != "screen")
                throw new TestFailureException("console driver: screen -> " + string.Join(" ", header));
            ConsoleScreen screen = new ConsoleScreen
            {
                CursorX = int.Parse(header[1]),
                CursorY = int.Parse(header[2]),
                WindowTop = int.Parse(header[3]),
                WindowBottom = int.Parse(header[4]),
                Width = int.Parse(header[5])
            };
            int rows = int.Parse(header[6]);
            for (int i = 0; i < rows; i++)
                screen.Rows.Add(Encoding.UTF8.GetString(Convert.FromBase64String(_driver.StandardOutput.ReadLine())));
            string ok = _driver.StandardOutput.ReadLine();
            if (ok != "ok")
                throw new TestFailureException("console driver: screen -> " + ok);
            return screen;
        }

        /// <summary>Waits until <paramref name="condition"/> holds for the screen, and returns that screen.</summary>
        public ConsoleScreen WaitFor(Func<ConsoleScreen, bool> condition, string what, int timeoutMs = 15000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            ConsoleScreen screen;
            while (true)
            {
                screen = Screen();
                if (condition(screen))
                    return screen;
                if (DateTime.UtcNow > deadline)
                    throw new TestFailureException(what + " (timed out)\n" + screen);
                Thread.Sleep(50);
            }
        }

        public bool WaitForExit(int timeoutMs)
        {
            return _program.WaitForExit(timeoutMs);
        }

        public void Dispose()
        {
            try
            {
                _driver.StandardInput.WriteLine("quit");
                if (!_driver.WaitForExit(3000))
                    _driver.Kill();
            }
            catch { }
            try
            {
                if (!_program.HasExited)
                    _program.Kill();
                _program.WaitForExit(3000);
            }
            catch { }
            _driver.Dispose();
            _program.Dispose();
        }
    }
}
