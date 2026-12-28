using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    internal static class Program
    {
        static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--mock-mcp") return McpTests.Serve();
            // Started by a ConsoleSession to type into and read another program's console.
            if (args.Length == 2 && args[0] == ConsoleDriver.Flag)
                return ConsoleDriver.Run(int.Parse(args[1]));

            // In-process code (RAG index, chats) uses the test folder, never %APPDATA%.
            AppPaths.DataDirectoryOverride = AppDomain.CurrentDomain.BaseDirectory;
            return SuiteMain.Run("SimpleLLMChatCLI", args, Run);
        }

        static void Run()
        {
            // Black-box tests: the packaged CLI, driven through its arguments, stdin, the
            // chat pipe and the GUI's stop event, against the fake OpenAI server.
            StreamingTests.Run();
            McpTests.Run();
            ToolRegistryTests.Run();
            RagTests.Run();
            ModeTests.Run();
            TaskTests.Run();
            CoreTests.Run();
            CliBasicTests.Run();
            ContextTests.Run();
            ChatHistoryTests.Run();
            RagCliTests.Run();
            PipeTests.Run();
            ApprovalTests.Run();
            SteeringTests.Run();
            BackgroundJobTests.Run();
            CliHttpTests.Run();
            ModeTests.RunCli();
            TaskTests.RunCli();
            // The input bar: the CLI in a console window of its own, typed into and read back.
            InputBarTests.Run();
        }

        internal static TempWorkspace PackageCliWorkspace()
        {
            TempWorkspace ws = new TempWorkspace("cli-run");
            string srcExe = ToolClient.ProductExe("SimpleLLMChatCLI.exe");
            string srcJson = ToolClient.ProductExe("Newtonsoft.Json.dll");
            if (!File.Exists(srcExe))
                throw new TestFailureException("SimpleLLMChatCLI.exe not packaged: " + srcExe);
            File.Copy(srcExe, Program.CliExe(ws), true);
            if (File.Exists(srcJson))
                File.Copy(srcJson, Path.Combine(ws.Path, "Newtonsoft.Json.dll"), true);

            string toolsSrc = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools");
            if (Directory.Exists(toolsSrc))
                CopyDirectory(toolsSrc, Path.Combine(ws.Path, "tools"));

            return ws;
        }

        /// <summary>The packaged CLI in <paramref name="ws"/>.</summary>
        internal static string CliExe(TempWorkspace ws)
        {
            return Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");
        }

        /// <summary>
        /// A packaged CLI with the fixture tools, talking to <paramref name="server"/> (which
        /// streams without delay), with <paramref name="tools"/> enabled and
        /// <paramref name="approval"/> needing approval.
        /// </summary>
        internal static TempWorkspace FixtureCli(FakeOpenAiServer server, string tools = "", string approval = "")
        {
            server.StreamDelayMs = 0;
            TempWorkspace ws = PackageCliWorkspace();
            WriteFixtureTools(ws);
            WriteCliIni(ws.Path, server.BaseUrl + "/v1", tools, approval);
            return ws;
        }

        // A package whose context injector returns SNAP-<n>, counting up on every call.
        internal static void WriteCounterInjectorPackage(TempWorkspace ws)
        {
            string dir = Path.Combine(ws.Path, "tools", "Snap");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "snap.cmd"), string.Join("\r\n", new[]
            {
                "@echo off",
                "if not \"%~1\"==\"inject\" goto noop",
                "set N=0",
                "if exist \"%~dp0count.txt\" set /p N=<\"%~dp0count.txt\"",
                "set /a N=N+1",
                ">\"%~dp0count.txt\" echo %N%",
                "echo {\"text\":\"SNAP-%N%\"}",
                "exit 0",
                ":noop",
                "echo {\"text\":\"ok\"}",
                "exit 0",
                ""
            }), Encoding.ASCII);

            JObject manifest = new JObject
            {
                ["executable"] = "snap.cmd",
                ["context_injector"] = "inject",
                ["tools"] = new JArray(new JObject { ["name"] = "snap_noop", ["description"] = "noop" })
            };
            File.WriteAllText(Path.Combine(dir, "Snap.json"), manifest.ToString(), Encoding.UTF8);
        }

        /// <summary>
        /// A tool package in the workspace's tools folder whose executable is a batch
        /// file: fix_echo prints {"text":"echo-ok"}, fix_fail writes "boom" to stderr and
        /// exits 3, fix_stdin echoes the JSON payload it was sent, fix_hang and fix_spin
        /// never finish, fix_cwd prints its working directory. Its context injector
        /// returns "  injected-context  ". fix_image returns text "hi" with a PNG image;
        /// fix_image_err returns text "captured" with a JPEG image and writes a curl error
        /// to stderr.
        /// </summary>
        internal static void WriteFixtureTools(TempWorkspace ws)
        {
            FixtureTools.Write(ws.Path);
        }

        /// <summary>The messages array of a chat request body.</summary>
        internal static JArray MessagesOf(string body)
        {
            return (JArray)JObject.Parse(body)["messages"];
        }

        internal static string SystemPromptOf(string body)
        {
            return (string)JObject.Parse(body)["messages"][0]["content"];
        }

        internal static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);
            foreach (string sub in Directory.GetDirectories(sourceDir))
                CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }

        internal static bool ShellToolsPackaged(TempWorkspace ws)
        {
            return File.Exists(Path.Combine(ws.Path, "tools", "ShellTools", "ShellTools.exe"));
        }

        internal static void WriteCliIni(string dir, string llmServer, string tools, string toolsRequiringApproval)
        {
            WriteCliIni(dir, llmServer, tools, toolsRequiringApproval, null, null, null, null, null);
        }

        internal static void WriteCliIni(
            string dir,
            string llmServer,
            string tools,
            string toolsRequiringApproval,
            string autoApprovalTools,
            string jevBaseUrl,
            string jevApiKey,
            string jevModel,
            bool? showJevConfidence = null,
            int contextWindowSize = 0)
        {
            string confidenceLine = showJevConfidence.HasValue
                ? "showjevconfidence=" + (showJevConfidence.Value ? "1" : "0") + "\r\n"
                : "";
            WriteBothInis(dir,
                "[System]\r\n" +
                "model=test-model\r\n" +
                "sysprompt=\"You are a test assistant.\"\r\n" +
                "contextWindowSize=" + contextWindowSize.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "[Tools]\r\n" +
                "tools=" + (tools ?? "") + "\r\n" +
                "toolsrequiringapproval=" + (toolsRequiringApproval ?? "") + "\r\n" +
                "autoapprovaltools=" + (autoApprovalTools ?? "") + "\r\n" +
                "jevbaseurl=" + (jevBaseUrl ?? "") + "\r\n" +
                "jevapikey=" + (jevApiKey ?? "") + "\r\n" +
                "jevmodel=" + (jevModel ?? "") + "\r\n" +
                confidenceLine +
                "[Appearance]\r\n" +
                "assistantname=LLM\r\n" +
                "markdownparsing=0\r\n" +
                "[RAG]\r\n" +
                "ragenabled=0\r\n");
            File.AppendAllText(Path.Combine(dir, "globalsettings.ini"),
                "[Providers]\r\nprovider.Local.apikey=test-key\r\nprovider.Local.llmserver=" + llmServer + "\r\n");
        }

        /// <summary>
        /// Writes the same settings to globalsettings.ini and Default's mode.ini: each lookup
        /// reads the file its setting lives in, so the test needn't split them.
        /// </summary>
        internal static void WriteBothInis(string dir, string text)
        {
            File.WriteAllText(Path.Combine(dir, "globalsettings.ini"), text, Encoding.UTF8);
            string mode = Path.Combine(dir, "modes", "Default");
            Directory.CreateDirectory(mode);
            File.WriteAllText(Path.Combine(mode, "mode.ini"), text, Encoding.UTF8);
        }

        /// <summary>Appends to both files <see cref="WriteBothInis"/> wrote: later keys win.</summary>
        internal static void AppendCliIni(string dir, string text)
        {
            File.AppendAllText(Path.Combine(dir, "globalsettings.ini"), text);
            File.AppendAllText(Path.Combine(dir, "modes", "Default", "mode.ini"), text);
        }

        internal static bool WaitStderrContains(CliProcess cli, string needle, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (cli.Stderr.IndexOf(needle, StringComparison.Ordinal) >= 0)
                    return true;
                System.Threading.Thread.Sleep(50);
            }
            return false;
        }

        /// <summary>
        /// Waits until the CLI is at its prompt (stdout ends with "You: "). A message sent
        /// before then, while the turn is still running, steers that turn instead of
        /// starting the next one, so wait for this rather than the reply's text.
        /// </summary>
        internal static bool WaitForPrompt(CliProcess cli, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (cli.Stdout.EndsWith("You: ", StringComparison.Ordinal))
                    return true;
                System.Threading.Thread.Sleep(25);
            }
            return false;
        }

        internal static bool WaitStdoutContains(CliProcess cli, string needle, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (cli.Stdout.IndexOf(needle, StringComparison.Ordinal) >= 0)
                    return true;
                System.Threading.Thread.Sleep(50);
            }
            return false;
        }

        /// <summary>Waits for the published token count to fall below <paramref name="tokens"/>.</summary>
        internal static bool WaitTokensBelow(ChatPipeProbe probe, int tokens, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                int last = probe.LastTokens();
                if (last > 0 && last < tokens)
                    return true;
                System.Threading.Thread.Sleep(25);
            }
            return false;
        }

        /// <summary>
        /// Saves a two-turn chat where each turn runs a tool: "old_call" (output
        /// <paramref name="oldOutput"/>) before the latest user message, and
        /// "turn_call" (output <paramref name="turnOutput"/>) after it.
        /// </summary>
        internal static void WriteToolChat(string path, string workingDirectory, string oldOutput, string turnOutput)
        {
            JArray messages = new JArray();
            string[][] turns =
            {
                new[] { "first-question", "old_call", "c1", oldOutput, "first-answer" },
                new[] { "second-question", "turn_call", "c2", turnOutput, "second-answer" }
            };
            foreach (string[] t in turns)
            {
                messages.Add(Message("user", t[0]));
                messages.Add(ToolCallMessage(t[2], t[1]));
                messages.Add(ToolResultMessage(t[2], t[1], t[3]));
                messages.Add(Message("assistant", t[4]));
            }
            SaveChat(path, "tool chat", workingDirectory, messages);
        }

        /// <summary>
        /// Writes a chat as the CLI saves one: question (with retrieved context when
        /// <paramref name="questionContext"/> is set), a tool call and its output when
        /// <paramref name="toolOutput"/> is set, answer, then an optional second exchange.
        /// </summary>
        internal static void WriteExchangeChat(string path, string title, string workingDirectory,
            string question, string toolOutput, string answer, string followUp, string followUpAnswer,
            string questionContext = null)
        {
            JArray messages = new JArray();
            JObject first = Message("user", question);
            if (questionContext != null)
                first["context"] = questionContext;
            messages.Add(first);
            if (toolOutput != null)
            {
                messages.Add(ToolCallMessage("c1", "run_shell_command"));
                messages.Add(ToolResultMessage("c1", "run_shell_command", toolOutput));
            }
            messages.Add(Message("assistant", answer));
            if (followUp != null)
            {
                messages.Add(Message("user", followUp));
                messages.Add(Message("assistant", followUpAnswer));
            }
            SaveChat(path, title, workingDirectory, messages);
        }

        internal static JObject Message(string role, string content)
        {
            return new JObject { ["role"] = role, ["content"] = content };
        }

        private static JObject ToolCallMessage(string id, string name)
        {
            JObject message = Message("assistant", "");
            message["tool_calls"] = new JArray(new JObject { ["id"] = id, ["name"] = name, ["arguments"] = "{}" });
            return message;
        }

        /// <summary>A tool result as the CLI records it: "Command / Exit Code / Output".</summary>
        private static JObject ToolResultMessage(string id, string name, string output)
        {
            JObject message = Message("tool", "Command: " + name + "\nExit Code: 0\nOutput:\n" + output);
            message["tool_call_id"] = id;
            return message;
        }

        /// <summary>Writes a chat file in the CLI's format: indented JSON, UTF-8 without a BOM.</summary>
        internal static void SaveChat(string path, string title, string workingDirectory, JArray messages, string mode = null)
        {
            JObject root = new JObject();
            if (!string.IsNullOrEmpty(title))
                root["title"] = title;
            if (!string.IsNullOrEmpty(workingDirectory))
                root["workingDirectory"] = workingDirectory;
            if (!string.IsNullOrEmpty(mode))
                root["mode"] = mode;
            root["messages"] = messages;
            File.WriteAllText(path, root.ToString(Newtonsoft.Json.Formatting.Indented) + "\n", new UTF8Encoding(false));
        }

        /// <summary>
        /// Creates a folder in the test workspace for the CLI to start in: the folder
        /// it starts in is its workspace (the app folder itself maps to the profile).
        /// </summary>
        internal static string UseProjectWorkspace(string dir, string name)
        {
            string project = Path.Combine(dir, name);
            Directory.CreateDirectory(project);
            return project;
        }

        internal static string WriteChatFile(string dir, string fileName, string title, string workingDirectory)
        {
            string path = Path.Combine(dir, fileName);
            File.WriteAllText(path, new JObject
            {
                ["title"] = title,
                ["workingDirectory"] = workingDirectory,
                ["messages"] = new JArray
                {
                    new JObject { ["role"] = "user", ["content"] = "earlier question" },
                    new JObject { ["role"] = "assistant", ["content"] = "earlier answer" }
                }
            }.ToString(), Encoding.UTF8);
            return path;
        }

        /// <summary>Adds a key=value line to the [System] section of both files <see cref="WriteBothInis"/> wrote.</summary>
        internal static void SetSystemIniValue(string dir, string line)
        {
            foreach (string path in new[] { Path.Combine(dir, "globalsettings.ini"), Path.Combine(dir, "modes", "Default", "mode.ini") })
                File.WriteAllText(path, File.ReadAllText(path).Replace("[System]\r\n", "[System]\r\n" + line + "\r\n"));
        }

        // Retries the parse: the CLI may still be writing the file.
        internal static JObject WaitForSavedChat(string path)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(10000);
            while (true)
            {
                try
                {
                    if (File.Exists(path))
                        return JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                }
                catch (Exception)
                {
                    if (DateTime.UtcNow >= deadline)
                        throw;
                }
                if (DateTime.UtcNow >= deadline)
                    throw new Exception("Saved chat not written: " + path);
                System.Threading.Thread.Sleep(50);
            }
        }
    }
}
