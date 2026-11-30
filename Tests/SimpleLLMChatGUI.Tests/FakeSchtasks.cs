using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// Stands in for schtasks.exe, so the GUI's scheduling can be tested without touching
    /// this machine's Task Scheduler. The GUI starts schtasks.exe by name, and Windows looks
    /// in the program's own folder first: this test EXE, copied there as schtasks.exe, is
    /// what runs. It records each call (and the XML definition it was given) in
    /// schtasks-log.txt beside it, answers /Query with schtasks-query.txt when present,
    /// and reports success otherwise.
    /// </summary>
    internal static class FakeSchtasks
    {
        public const string ExeName = "schtasks.exe";
        private const string LogName = "schtasks-log.txt";
        private const string QueryName = "schtasks-query.txt";

        /// <summary>True when this process is the fake (the test EXE running as schtasks.exe).</summary>
        public static bool IsRunningAsFake()
        {
            return string.Equals(Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName), ExeName,
                StringComparison.OrdinalIgnoreCase);
        }

        public static int Run(string[] args)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            StringBuilder record = new StringBuilder();
            record.Append("CALL\t").Append(Encode(string.Join("\u001f", args)));
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], "/XML", StringComparison.OrdinalIgnoreCase) && File.Exists(args[i + 1]))
                    record.Append("\tXML\t").Append(Encode(File.ReadAllText(args[i + 1])));
            }
            File.AppendAllText(Path.Combine(dir, LogName), record.ToString() + Environment.NewLine);

            if (Array.Exists(args, a => string.Equals(a, "/Query", StringComparison.OrdinalIgnoreCase)))
            {
                string query = Path.Combine(dir, QueryName);
                if (!File.Exists(query))
                {
                    Console.Error.WriteLine("ERROR: The system cannot find the file specified.");
                    return 1;
                }
                Console.Write(File.ReadAllText(query));
                return 0;
            }

            Console.WriteLine("SUCCESS: done.");
            return 0;
        }

        private static string Encode(string text)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        }

        private static string Decode(string text)
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(text));
        }

        // ---- The test's side ----

        /// <summary>One call the GUI made.</summary>
        public sealed class Call
        {
            public string[] Args;
            /// <summary>The XML definition passed with /XML, or null.</summary>
            public string Xml;

            public string Text { get { return string.Join(" ", Args); } }
        }

        /// <summary>Puts the fake beside the GUI in <paramref name="guiDir"/>.</summary>
        public static void Install(string guiDir)
        {
            File.Copy(Process.GetCurrentProcess().MainModule.FileName, Path.Combine(guiDir, ExeName), true);
        }

        /// <summary>What /Query prints from now on (CSV rows, as schtasks /FO CSV /NH does).</summary>
        public static void SetQueryOutput(string guiDir, string csv)
        {
            File.WriteAllText(Path.Combine(guiDir, QueryName), csv);
        }

        public static List<Call> Calls(string guiDir)
        {
            List<Call> calls = new List<Call>();
            string log = Path.Combine(guiDir, LogName);
            if (!File.Exists(log))
                return calls;
            foreach (string line in File.ReadAllLines(log))
            {
                string[] parts = line.Split('\t');
                Call call = new Call { Args = Decode(parts[1]).Split('\u001f') };
                if (parts.Length >= 4 && parts[2] == "XML")
                    call.Xml = Decode(parts[3]);
                calls.Add(call);
            }
            return calls;
        }

        /// <summary>The XML of the latest /Create, waiting for it to arrive after <paramref name="before"/> calls.</summary>
        public static string WaitForCreateXml(string guiDir, int before, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                List<Call> calls = Calls(guiDir);
                for (int i = calls.Count - 1; i >= before; i--)
                {
                    if (calls[i].Xml != null)
                        return calls[i].Xml;
                }
                System.Threading.Thread.Sleep(100);
            }
            throw new TestFailureException("no schtasks /Create /XML call");
        }
    }
}
