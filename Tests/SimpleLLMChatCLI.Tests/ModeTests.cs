using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Modes and settings scopes, through the packaged CLI.</summary>
    internal static class ModeTests
    {
        /// <summary>Has the model call fix_stdin and returns the "config" the tool was sent: every setting, resolved.</summary>
        private static JObject ToolConfig(FakeOpenAiServer server, TempWorkspace ws, string flags = "")
        {
            int before = server.ChatBodies.Count;
            server.EnqueueToolCall("fix_stdin", "call_cfg", "{}");
            server.EnqueueContent("done");
            ProcessResult r = CliProcess.Run(Program.CliExe(ws), flags + " --no-banners ping", ws.Path, null, 30000);
            TestAssert.Equal(0, r.ExitCode, "exit: " + r.Stderr);
            foreach (JToken m in Program.MessagesOf(server.ChatBodies[before + 1]))
            {
                if ((string)m["role"] != "tool")
                    continue;
                string content = (string)m["content"];
                return (JObject)JObject.Parse(content.Substring(content.IndexOf('{')))["config"];
            }
            throw new TestFailureException("no tool result");
        }

        public static void Run()
        {
            TestRunner.Run("modes.providers", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_stdin"))
                {
                    string local = "provider.Local.llmserver=" + server.BaseUrl + "/v1\r\nprovider.Local.apikey=local-key\r\n";
                    File.WriteAllText(ws.Combine("globalsettings.ini"), "[Providers]\r\n" + local +
                        "provider.Other.llmserver=http://127.0.0.1:1/v1\r\nprovider.Other.apikey=other-key\r\n");
                    string mode = ws.Combine("modes", "Default", "mode.ini");
                    File.AppendAllText(mode, "\r\nprovider=local\r\nmodel=local-model\r\n");
                    JObject config = ToolConfig(server, ws);
                    TestAssert.Equal("Bearer local-key", server.LastAuthorization, "selected key");
                    TestAssert.Equal("local-model", (string)JObject.Parse(server.LastBody)["model"], "mode model");
                    TestAssert.True(!config.ToString().Contains("other-key"), "other keys stay private");

                    File.WriteAllText(ws.Combine("globalsettings.ini"), local);
                    File.AppendAllText(mode, "provider=Other\r\n");
                    int sent = server.ChatBodies.Count;
                    ProcessResult result = CliProcess.Run(Program.CliExe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Contains(result.Stdout + result.Stderr, "Select a provider for this mode.", "missing provider error");
                    TestAssert.Equal(sent, server.ChatBodies.Count, "no fallback after deletion");

                    File.AppendAllText(mode, "provider=\r\n");
                    server.EnqueueContent("ok");
                    CliProcess.Run(Program.CliExe(ws), "-o ping", ws.Path, null, 20000);
                    TestAssert.Equal(sent + 1, server.ChatBodies.Count, "unassigned mode uses sole provider");
                }
            });

            TestRunner.Run("modes.default_created", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    // A first run: global settings only, no modes folder yet.
                    File.WriteAllText(ws.Combine("globalsettings.ini"),
                        "[Providers]\r\nprovider.Local.apikey=test-key\r\nprovider.Local.llmserver=" + server.BaseUrl + "/v1\r\n", Encoding.UTF8);
                    string ini = ws.Combine("modes", "Default", "mode.ini");
                    TestAssert.Equal(0, CliProcess.Run(Program.CliExe(ws), "-o ping", ws.Path, null, 20000).ExitCode, "exit");

                    string text = File.ReadAllText(ini);
                    TestAssert.Contains(text, "model=", "mode setting written");
                    TestAssert.Contains(text, "tools=", "tools written");
                    TestAssert.Contains(text, "reasoningeffort=", "reasoning effort written");
                    TestAssert.True(!text.Contains("llmserver="), "global setting not written");

                    File.Delete(ini);
                    TestAssert.Equal(0, CliProcess.Run(Program.CliExe(ws), "-o ping", ws.Path, null, 20000).ExitCode, "exit again");
                    TestAssert.True(File.Exists(ini), "recreated when deleted");
                }
            });

            TestRunner.Run("modes.reasoning_effort_values", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    TestAssert.Equal(0, CliProcess.Run(Program.CliExe(ws), "-o --reasoning-effort \" HIGH \" ping", ws.Path, null, 20000).ExitCode, "exit");
                    TestAssert.Equal("high", (string)JObject.Parse(server.LastBody)["reasoning_effort"], "valid, any case");

                    Program.AppendCliIni(ws.Path, "[System]\r\nreasoningeffort=\r\n");
                    CliProcess.Run(Program.CliExe(ws), "-o ping", ws.Path, null, 20000);
                    TestAssert.True(JObject.Parse(server.LastBody)["reasoning_effort"] == null, "blank: API default");

                    int sent = server.ChatBodies.Count;
                    ProcessResult r = CliProcess.Run(Program.CliExe(ws), "-o --reasoning-effort default ping", ws.Path, null, 20000);
                    TestAssert.ContainsIgnoreCase(r.Stderr + r.Stdout, "Invalid reasoning effort", "the word default is not a value");
                    TestAssert.Equal(sent, server.ChatBodies.Count, "nothing sent");

                    Program.AppendCliIni(ws.Path, "[System]\r\nreasoningeffort=bogus\r\n");
                    CliProcess.Run(Program.CliExe(ws), "-o ping", ws.Path, null, 20000);
                    TestAssert.True(JObject.Parse(server.LastBody)["reasoning_effort"] == null, "unrecognized mode value: API default");
                }
            });

            TestRunner.Run("config.scoped_lookups", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteFixtureTools(ws);
                    // Each file has its own value for everything; each setting is read from where it lives.
                    File.WriteAllText(ws.Combine("globalsettings.ini"),
                        "[Providers]\r\nprovider.Local.apikey=test-key\r\nprovider.Local.llmserver=" + server.BaseUrl + "/v1\r\nmodel=global-model\r\n" +
                        "[Tools]\r\ntools=fix_echo\r\njevmodel=jev\r\nfiletool.limit=1\r\n", Encoding.UTF8);
                    Directory.CreateDirectory(ws.Combine("modes", "Default"));
                    File.WriteAllText(ws.Combine("modes", "Default", "mode.ini"),
                        "[System]\r\nllmserver=http://127.0.0.1:1/v1\r\nmodel=mode-model\r\n" +
                        "[Tools]\r\ntools=fix_stdin\r\njevmodel=wrong\r\nwebtool.key=k\r\n", Encoding.UTF8);

                    JObject config = ToolConfig(server, ws);
                    TestAssert.Equal("mode-model", (string)JObject.Parse(server.ChatBodies[0])["model"], "model from mode.ini");
                    JArray tools = (JArray)JObject.Parse(server.ChatBodies[0])["tools"];
                    TestAssert.Equal("fix_stdin", string.Join(",", tools.Select(t => (string)t["function"]["name"]).ToArray()), "tools from mode.ini");
                    TestAssert.Equal(server.BaseUrl + "/v1", (string)config["llmserver"], "global setting from globalsettings.ini");
                    TestAssert.Equal("jev", (string)config["jevmodel"], "Jev stays global");
                    TestAssert.Equal("mode-model", (string)config["model"], "mode setting");
                    TestAssert.Equal("k", (string)config["webtool.key"], "dynamic key from mode.ini");
                    TestAssert.True(config["filetool.limit"] == null, "dynamic key not read from globalsettings.ini");
                }
            });

            TestRunner.Run("modes.data_folder_and_knowledge", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_stdin"))
                {
                    // The embeddings model is a global setting; RAG itself is turned on per mode.
                    File.AppendAllText(ws.Combine("globalsettings.ini"), "[RAG]\r\nembeddingsmodel=test-embed\r\n");
                    WriteResearchMode(ws.Path);
                    File.AppendAllText(ws.Combine("modes", "Research", "mode.ini"),
                        "[Tools]\r\ntools=fix_stdin\r\n[RAG]\r\nragenabled=1\r\n");

                    JObject config = ToolConfig(server, ws, "--mode Research");
                    TestAssert.Equal(ws.Combine("modes", "Research"), ((string)config["dataDirectory"]).TrimEnd('\\'), "the mode's folder");

                    // Its knowledge folder is in the mode's folder.
                    string knowledge = ws.Combine("modes", "Research", "knowledge");
                    Directory.CreateDirectory(knowledge);
                    File.WriteAllText(Path.Combine(knowledge, "notes.txt"), "RESEARCH-NOTE\r\n");
                    server.EnqueueContent("answered");
                    ProcessResult r = CliProcess.Run(Program.CliExe(ws), "--mode Research --no-banners what do my notes say", ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(server.LastBody, "RESEARCH-NOTE", "retrieved from the mode's knowledge folder");
                }
            });

            TestRunner.Run("index.survives_data_folder_move", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (TempWorkspace moved = new TempWorkspace("cli-moved"))
                {
                    server.StreamDelayMs = 0;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "[RAG]\r\nragenabled=1\r\nembeddingsmodel=test-embed\r\n");
                    string knowledge = ws.Combine("modes", "Default", "knowledge", "sub");
                    Directory.CreateDirectory(knowledge);
                    File.WriteAllText(Path.Combine(knowledge, "notes.txt"), "MOVED-NOTE\r\n");

                    TestAssert.Equal(0, CliProcess.Run(Program.CliExe(ws), "--no-banners first", ws.Path, null, 30000).ExitCode, "indexed");
                    TestAssert.Contains(server.LastBody, "MOVED-NOTE", "retrieved before the move");

                    // The whole data folder moves (the CLI with it); the index is still good.
                    Program.CopyDirectory(ws.Path, moved.Path);
                    int inputs = server.EmbeddingsInputs.Count;
                    TestAssert.Equal(0, CliProcess.Run(Program.CliExe(moved), "--no-banners second",
                        moved.Path, null, 30000).ExitCode, "after the move");
                    TestAssert.Contains(server.LastBody, Path.Combine(moved.Path, "modes", "Default", "knowledge", "sub", "notes.txt").Replace("\\", "\\\\"),
                        "retrieved under the new folder");
                    TestAssert.Equal(1, server.EmbeddingsInputs.Count - inputs, "nothing re-embedded but the question");
                }
            });
        }

        /// <summary>The CLI with modes: settings, data folders, /mode, --mode, and saved chats.</summary>
        public static void RunCli()
        {
            TestRunner.Run("cli.mode_flag", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("research-reply");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteResearchMode(ws.Path);
                    string exe = Program.CliExe(ws);

                    ProcessResult r = CliProcess.Run(exe, "--no-banners --mode research hello", ws.Path, null, 30000);
                    TestAssert.Contains(r.Stdout, "research-reply", "reply");
                    JObject body = JObject.Parse(server.ChatBodies[0]);
                    TestAssert.Equal("research-model", (string)body["model"], "mode's model");
                    TestAssert.Contains((string)body["messages"][0]["content"], "You are the researcher.", "mode's prompt");
                    TestAssert.True(File.Exists(Path.Combine(ws.Path, "modes", "Default", "mode.ini")), "Default kept");

                    r = CliProcess.Run(exe, "--no-banners --mode Nope hello", ws.Path, null, 30000);
                    TestAssert.Contains(r.Stderr, "There is no mode named \"Nope\"", "unknown mode");
                    TestAssert.Equal(1, server.ChatBodies.Count, "nothing sent for an unknown mode");
                }
            });

            TestRunner.Run("cli.mode_reasoning_effort_flag", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("one");
                    server.EnqueueContent("two");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteResearchMode(ws.Path, "high");
                    string exe = Program.CliExe(ws);

                    CliProcess.Run(exe, "--no-banners --mode Research hello", ws.Path, null, 30000);
                    TestAssert.Equal("high", SentEffort(server, 0), "mode's effort");

                    CliProcess.Run(exe, "--no-banners --mode Research --reasoning-effort low hello", ws.Path, null, 30000);
                    TestAssert.Equal("low", SentEffort(server, 1), "flag overrides the mode");
                }
            });

            TestRunner.Run("cli.reasoning_override_resets", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    for (int i = 1; i <= 7; i++)
                        server.EnqueueContent("reply-" + i);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "\r\nchattitlesbymodel=0\r\nreasoningeffort=medium\r\n");
                    WriteResearchMode(ws.Path, "high");

                    using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");

                        string[] steps =
                        {
                            null,                   // 1: Default's medium
                            "/reasoning high",      // 2: override
                            "/reasoning",           // 3: bare: API default
                            "/reasoning low|/mode Research",   // 4: mode switch drops the override
                            "/reasoning low|/clear",           // 5: /clear drops it too
                            "/reasoning low|/reload",          // 6: and /reload
                        };
                        string[] expected = { "medium", "high", null, "high", "high", "high" };

                        for (int i = 0; i < steps.Length; i++)
                        {
                            if (steps[i] != null)
                                foreach (string command in steps[i].Split('|'))
                                    cli.WriteLine(command);
                            cli.WriteLine("message " + (i + 1));
                            TestAssert.True(Program.WaitStdoutContains(cli, "reply-" + (i + 1), 20000), "reply " + (i + 1));
                            TestAssert.True(SentEffort(server, i) == expected[i],
                                "step " + (i + 1) + ": expected " + (expected[i] ?? "none") + ", got " + (SentEffort(server, i) ?? "none"));
                        }

                        // Options saved a new effort for the mode in use: /reload picks it up.
                        WriteResearchMode(ws.Path, "low");
                        cli.WriteLine("/reload");
                        cli.WriteLine("message 7");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-7", 20000), "reply 7");
                        TestAssert.Equal("low", SentEffort(server, 6), "reloaded mode's effort");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.mode_command_and_chats", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("reply-one");
                    server.EnqueueContent("reply-two");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "\r\nchattitlesbymodel=0\r\n");
                    WriteResearchMode(ws.Path);

                    using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");

                        cli.WriteLine("/mode research");
                        TestAssert.True(probe.WaitForMode("Research", 10000), "switched (name as stored)");
                        cli.WriteLine("first");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-one", 20000), "first reply");
                        TestAssert.Contains(cli.Stdout, "RES:", "mode's assistant name");
                        TestAssert.Equal("research-model", (string)JObject.Parse(server.ChatBodies[0])["model"], "mode's model");
                        TestAssert.True(probe.WaitForSessions(1, 10000), "saved");
                        string session = probe.Sessions()[0];
                        TestAssert.Equal("Research", (string)Program.WaitForSavedChat(session)["mode"], "mode saved");

                        cli.WriteLine("/mode bogus");
                        TestAssert.True(Program.WaitStderrContains(cli, "There is no mode named \"bogus\"", 10000), "unknown mode");

                        cli.WriteLine("/mode");
                        TestAssert.True(probe.WaitForMode("Default", 10000), "no name: Default");
                        cli.WriteLine("second");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-two", 20000), "second reply");
                        TestAssert.Equal("test-model", (string)JObject.Parse(server.ChatBodies[1])["model"], "Default's model");
                        TestAssert.True(probe.WaitForSessions(2, 10000), "saved again");
                        TestAssert.Equal("Default", (string)Program.WaitForSavedChat(session)["mode"], "switching mode updates the chat");

                        cli.WriteLine("/mode Research");
                        TestAssert.True(probe.WaitForMode("Research", 10000), "switched back");
                        cli.WriteLine("/load \"" + session + "\"");
                        TestAssert.True(probe.WaitForMode("Default", 10000), "loading switches to the chat's mode");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            // A chat whose mode was deleted opens in Default, and the next reply saves it
            // as Default, so it doesn't fall back (and say so) every time it is opened.
            TestRunner.Run("cli.mode_fallback_saved_after_reply", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("in-research");
                    server.EnqueueContent("after-fallback");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "\r\nchattitlesbymodel=0\r\n");
                    WriteResearchMode(ws.Path);
                    string exe = Program.CliExe(ws);

                    string session;
                    using (CliProcess cli = new CliProcess(exe, "--no-banners --mode Research", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("first");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        session = probe.Sessions()[0];
                        TestAssert.Equal("Research", (string)Program.WaitForSavedChat(session)["mode"], "saved in Research");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    Directory.Delete(Path.Combine(ws.Path, "modes", "Research"), true);

                    // As the GUI opens a chat: a new CLI, then /load.
                    using (CliProcess cli = new CliProcess(exe, "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready again");
                        cli.WriteLine("/load \"" + session + "\"");
                        TestAssert.True(Program.WaitStderrContains(cli, "Mode 'Research' not found", 10000), "fallback reported");
                        cli.WriteLine("second");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-fallback", 20000), "replied");
                        TestAssert.True(probe.WaitForSessions(1, 10000), "saved after the reply");
                        TestAssert.Equal(session, probe.Sessions()[0], "same file");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    TestAssert.Equal("Default", ChatMode(session), "saved as Default");
                }
            });
        }


        private static void WriteResearchMode(string dataDir, string reasoningEffort = null)
        {
            string dir = Path.Combine(dataDir, "modes", "Research");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mode.ini"),
                "[Appearance]\r\nassistantname=RES\r\n" +
                "[System]\r\nmodel=research-model\r\nsysprompt=\"You are the researcher.\"\r\n" +
                (reasoningEffort != null ? "reasoningeffort=" + reasoningEffort + "\r\n" : ""),
                Encoding.UTF8);
        }

        private static string SentEffort(FakeOpenAiServer server, int index)
        {
            return (string)JObject.Parse(server.ChatBodies[index])["reasoning_effort"];
        }

        private static string ChatMode(string path)
        {
            return (string)JObject.Parse(File.ReadAllText(path))["mode"];
        }
    }
}
