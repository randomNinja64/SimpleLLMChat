using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using SimpleLLMChatCLI.RAG;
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
            // In-process code (RAG index, chats) uses the test folder, never %APPDATA%.
            AppPaths.DataDirectoryOverride = AppDomain.CurrentDomain.BaseDirectory;
            return SuiteMain.Run("SimpleLLMChatCLI", args, Run);
        }

        static void Run()
        {
            // In-process tests of the linked CLI sources.
            StreamingTests.Run();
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
            InputBarTests.Run();

            // More black-box tests against the packaged CLI.
            CliHttpTests.Run();
            ModeTests.RunCli();
            TaskTests.RunCli();
        }

        internal static TempWorkspace PackageCliWorkspace()
        {
            TempWorkspace ws = new TempWorkspace("cli-run");
            string srcExe = ToolClient.ProductExe("SimpleLLMChatCLI.exe");
            string srcJson = ToolClient.ProductExe("Newtonsoft.Json.dll");
            if (!File.Exists(srcExe))
                throw new TestFailureException("SimpleLLMChatCLI.exe not packaged: " + srcExe);
            File.Copy(srcExe, Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), true);
            if (File.Exists(srcJson))
                File.Copy(srcJson, Path.Combine(ws.Path, "Newtonsoft.Json.dll"), true);

            string toolsSrc = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools");
            if (Directory.Exists(toolsSrc))
                CopyDirectory(toolsSrc, Path.Combine(ws.Path, "tools"));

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
                "apikey=test-key\r\n" +
                "llmserver=" + llmServer + "\r\n" +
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
            var conversation = new List<LLMClient.ChatMessage>();
            string[][] turns =
            {
                new[] { "first-question", "old_call", "c1", oldOutput, "first-answer" },
                new[] { "second-question", "turn_call", "c2", turnOutput, "second-answer" }
            };
            foreach (string[] t in turns)
            {
                conversation.Add(new LLMClient.ChatMessage("user", t[0]));
                var call = new LLMClient.ChatMessage("assistant", "");
                call.ToolCalls.Add(new ToolRegistry.ToolCall { Id = t[2], Name = t[1], Arguments = "{}" });
                conversation.Add(call);
                conversation.Add(new LLMClient.ChatMessage("tool", ToolRegistry.FormatCommandResult(t[1], t[3], 0)) { ToolCallId = t[2] });
                conversation.Add(new LLMClient.ChatMessage("assistant", t[4]));
            }
            ChatTranscript.Save(path, "tool chat", workingDirectory, null, conversation);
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
