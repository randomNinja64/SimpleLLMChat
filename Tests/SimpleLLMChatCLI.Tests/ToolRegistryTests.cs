using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Tool packages and stopping, through the packaged CLI with the batch-file fixture
    /// package (Program.WriteFixtureTools): what the CLI offers the model, how it runs a
    /// call, and what it sends back as the result.
    /// </summary>
    internal static class ToolRegistryTests
    {
        public static void Run()
        {
            RegistryTests();
            StopTests();
        }

        private static string Exe(TempWorkspace ws)
        {
            return Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");
        }

        /// <summary>
        /// A packaged CLI with the fixture tools, the given ones enabled, and the fixture's
        /// settings: maxlines=50, fixopt2=fromini, and a 1 second timeout for fix_hang.
        /// </summary>
        private static TempWorkspace Setup(FakeOpenAiServer server, string tools)
        {
            server.StreamDelayMs = 0;
            TempWorkspace ws = Program.PackageCliWorkspace();
            Program.WriteFixtureTools(ws);
            Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", tools, "");
            Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxlines=50\r\nfixopt2=fromini\r\ntooltimeout.fix_hang=1\r\n");
            return ws;
        }

        /// <summary>
        /// Has the model call <paramref name="tool"/> with <paramref name="arguments"/> and
        /// returns the result the CLI sent back: the tool message of the next request.
        /// </summary>
        private static string CallTool(FakeOpenAiServer server, TempWorkspace ws, string tool, string arguments,
            string workingDirectory = null)
        {
            int before = server.ChatBodies.Count;
            server.EnqueueToolCall(tool, "call_t", arguments);
            server.EnqueueContent("done");
            ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners ping", workingDirectory ?? ws.Path, null, 30000);
            TestAssert.Equal(0, r.ExitCode, "exit");
            TestAssert.Equal(before + 2, server.ChatBodies.Count, "the result went back to the model");
            foreach (JToken m in Program.MessagesOf(server.ChatBodies[before + 1]))
            {
                if ((string)m["role"] == "tool")
                    return ((string)m["content"]).Replace("\r\n", "\n");
            }
            throw new TestFailureException("no tool message in the follow-up request");
        }

        private const string BackgroundArgument = "run_in_background";

        /// <summary>The "parameters" schema the request offered for <paramref name="tool"/>.</summary>
        private static JObject ToolSchema(string body, string tool)
        {
            foreach (JToken t in (JArray)JObject.Parse(body)["tools"])
            {
                if ((string)t["function"]["name"] == tool)
                    return (JObject)t["function"]["parameters"];
            }
            throw new TestFailureException("no " + tool + " in the request's tools");
        }

        private static string OutputOf(string result)
        {
            return result.Substring(result.IndexOf("Output:\n", StringComparison.Ordinal) + 8).Trim();
        }

        private static void RegistryTests()
        {
            TestRunner.Run("registry.tools_array_schema", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "FIX_FAIL,not_loaded,fix_echo"))
                {
                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");

                    JArray array = (JArray)JObject.Parse(server.LastBody)["tools"];
                    TestAssert.Equal(2, array.Count, "unknown names skipped");
                    TestAssert.Equal("fix_fail", (string)array[0]["function"]["name"], "order follows the enabled list");

                    JObject tool = (JObject)array[1];
                    TestAssert.Equal("function", (string)tool["type"], "type");
                    JObject function = (JObject)tool["function"];
                    TestAssert.Equal("fix_echo", (string)function["name"], "name");
                    TestAssert.Equal(
                        "Echo 50 lines, 100 max, {config.missing}",
                        (string)function["description"], "placeholders");

                    JObject parameters = (JObject)function["parameters"];
                    TestAssert.Equal("object", (string)parameters["type"], "parameters type");
                    TestAssert.Equal("[\"text\"]", parameters["required"].ToString(Newtonsoft.Json.Formatting.None), "required");
                    JObject properties = (JObject)parameters["properties"];
                    TestAssert.Equal("string", (string)properties["text"]["type"], "text type");
                    TestAssert.Equal("Up to 50", (string)properties["text"]["description"], "parameter placeholder");
                    TestAssert.Equal("array", (string)properties["tags"]["type"], "tags type");
                    TestAssert.Equal("string", (string)properties["tags"]["items"]["type"], "items kept");
                    TestAssert.True(properties["text"]["items"] == null, "no items on a scalar");
                    TestAssert.Equal("string", (string)properties["untyped"]["type"], "type defaults to string");
                }
            });

            TestRunner.Run("registry.bad_manifest_is_skipped", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_echo"))
                {
                    string toolsDir = ws.Combine("tools");
                    Directory.CreateDirectory(Path.Combine(toolsDir, "Broken"));
                    File.WriteAllText(Path.Combine(toolsDir, "Broken", "Broken.json"), "{ this is not json");
                    Directory.CreateDirectory(Path.Combine(toolsDir, "NoTools"));
                    File.WriteAllText(Path.Combine(toolsDir, "NoTools", "NoTools.json"), "{\"executable\":\"x.exe\"}");

                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stderr, "Skipping tool manifest", "reported");
                    TestAssert.Contains(r.Stderr, "Broken.json", "names the file");
                    JArray array = (JArray)JObject.Parse(server.LastBody)["tools"];
                    TestAssert.Equal(1, array.Count, "good package still loads");
                }
            });

            TestRunner.Run("registry.execute_success", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_echo"))
                {
                    TestAssert.Equal("Command: fix_echo\nExit Code: 0\nOutput:\necho-ok",
                        CallTool(server, ws, "fix_echo", "{\"text\":\"hi\"}"), "formatted result");
                }
            });

            TestRunner.Run("registry.execute_failures", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_echo,fix_fail,not_loaded"))
                {
                    TestAssert.Contains(CallTool(server, ws, "fix_fail", "{}"), "Exit Code: 3\nOutput:\nboom",
                        "stderr becomes the text");

                    string unknown = CallTool(server, ws, "not_loaded", "{}");
                    TestAssert.Contains(unknown, "Exit Code: 1", "unknown tool exit code");
                    TestAssert.Contains(unknown, "error: unknown tool 'not_loaded'", "unknown tool");

                    // Arguments the model cut off mid-JSON never reach the tool.
                    string bad = CallTool(server, ws, "fix_echo", "{\"text\":");
                    TestAssert.Contains(bad, "Exit Code: -1", "bad arguments exit code");
                    TestAssert.Contains(bad, "Output:\nerror: ", "bad arguments reported");
                    TestAssert.True(bad.IndexOf("echo-ok", StringComparison.Ordinal) < 0, "tool did not run");
                }
            });

            TestRunner.Run("registry.stdin_payload", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_stdin"))
                {
                    string content = CallTool(server, ws, "fix_stdin", "{\"text\":\"hi\",\"n\":2}");
                    TestAssert.Contains(content, "Exit Code: 0", "exit");
                    TestAssert.Contains(content, "STDIN:", "fixture ran");
                    JObject payload = JObject.Parse(content.Substring(content.IndexOf('{')));
                    TestAssert.Equal("hi", (string)payload["arguments"]["text"], "argument");
                    TestAssert.Equal(2, (int)payload["arguments"]["n"], "typed argument");
                    TestAssert.Equal("dflt", (string)payload["config"]["fixopt"], "manifest default");
                    TestAssert.Equal("fromini", (string)payload["config"]["fixopt2"], "setting beats the default");
                    TestAssert.Equal("50", (string)payload["config"]["maxlines"], "setting forwarded");
                    TestAssert.Equal(Path.Combine(ws.Path, "modes", "Default"),
                        ((string)payload["config"]["dataDirectory"]).TrimEnd('\\'), "mode folder forwarded");

                    // No arguments from the model is an empty object, not a failure.
                    content = CallTool(server, ws, "fix_stdin", "");
                    TestAssert.Contains(content, "Exit Code: 0", "empty arguments exit");
                    payload = JObject.Parse(content.Substring(content.IndexOf('{')));
                    TestAssert.Equal("{}", payload["arguments"].ToString(Newtonsoft.Json.Formatting.None), "empty arguments");
                }
            });

            TestRunner.Run("registry.background_argument_offered", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_stdin,fix_echo"))
                {
                    server.EnqueueContent("hello");
                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners", ws.Path, "ping\n", 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");

                    JObject stdin = ToolSchema(server.ChatBodies[0], "fix_stdin");
                    JObject arg = (JObject)stdin["properties"][BackgroundArgument];
                    TestAssert.True(arg != null, "backgroundable tool offers the argument");
                    TestAssert.Equal("boolean", (string)arg["type"], "boolean");
                    TestAssert.Contains((string)arg["description"], "background", "described");
                    TestAssert.Equal("[]", stdin["required"].ToString(Newtonsoft.Json.Formatting.None), "optional");

                    JObject echo = ToolSchema(server.ChatBodies[0], "fix_echo");
                    TestAssert.True(echo["properties"][BackgroundArgument] == null, "not on other tools");
                }
            });

            TestRunner.Run("registry.background_argument_withheld", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_stdin"))
                {
                    // A one-shot run ends with its turn: nowhere for a result to come back to.
                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "one-shot exit");
                    TestAssert.True(ToolSchema(server.LastBody, "fix_stdin")["properties"][BackgroundArgument] == null,
                        "not in a one-shot run");

                    // A limit of 0 turns it off for the mode.
                    Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxbackgroundjobs=0\r\n");
                    server.EnqueueContent("hello");
                    r = CliProcess.Run(Exe(ws), "--no-banners", ws.Path, "ping\n", 20000);
                    TestAssert.Equal(0, r.ExitCode, "chat exit");
                    TestAssert.True(ToolSchema(server.LastBody, "fix_stdin")["properties"][BackgroundArgument] == null,
                        "not with a limit of 0");
                }
            });

            // run_in_background is SimpleLLMChat's: a backgroundable tool never receives it.
            TestRunner.Run("registry.background_argument_stripped", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_stdin"))
                {
                    string content = CallTool(server, ws, "fix_stdin", "{\"text\":\"hi\",\"" + BackgroundArgument + "\":false}");
                    JObject payload = JObject.Parse(content.Substring(content.IndexOf('{')));
                    TestAssert.Equal("hi", (string)payload["arguments"]["text"], "its own argument kept");
                    TestAssert.True(payload["arguments"][BackgroundArgument] == null, "ours removed:\n" + content);
                }
            });

            // A tool declaring the name itself keeps it: not offered, not stripped, run in the foreground.
            TestRunner.Run("registry.background_argument_owned_by_tool", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_own_bg"))
                {
                    server.EnqueueToolCall("fix_own_bg", "call_own", "{\"" + BackgroundArgument + "\":\"true\"}");
                    server.EnqueueContent("done");
                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners", ws.Path, "ping\n", 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");

                    JObject arg = (JObject)ToolSchema(server.ChatBodies[0], "fix_own_bg")["properties"][BackgroundArgument];
                    TestAssert.Equal("its own", (string)arg["description"], "the tool's own parameter");

                    string content = null;
                    foreach (JToken m in Program.MessagesOf(server.ChatBodies[1]))
                    {
                        if ((string)m["role"] == "tool")
                            content = (string)m["content"];
                    }
                    TestAssert.True(content != null && content.IndexOf("STDIN:", StringComparison.Ordinal) >= 0,
                        "ran in the foreground:\n" + content);
                    JObject payload = JObject.Parse(content.Substring(content.IndexOf('{')));
                    TestAssert.Equal("true", (string)payload["arguments"][BackgroundArgument], "passed to the tool");
                }
            });

            TestRunner.Run("registry.timeout_kills_tool", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_hang"))
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    string content = CallTool(server, ws, "fix_hang", "{}");
                    sw.Stop();
                    TestAssert.Contains(content, "Exit Code: -1", "exit");
                    TestAssert.Contains(content, "timed out after 1 second(s)", "message");
                    TestAssert.True(sw.ElapsedMilliseconds < 10000, "returned promptly ms=" + sw.ElapsedMilliseconds);
                }
            });

            TestRunner.Run("registry.working_directory", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_cwd"))
                {
                    string work = ws.Combine("work");
                    Directory.CreateDirectory(work);
                    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                    // Started in its own folder (Explorer, default shortcut): the profile folder.
                    TestAssert.Equal(profile, OutputOf(CallTool(server, ws, "fix_cwd", "{}", ws.Path)), "app folder -> profile");
                    // Started anywhere else: that folder.
                    TestAssert.Equal(work, OutputOf(CallTool(server, ws, "fix_cwd", "{}", work)), "other folder kept");

                    // A loaded chat's workspace wins for that session; a missing one falls back.
                    TestAssert.Equal(work, CwdAfterLoad(server, ws, work), "loaded chat's workspace");
                    TestAssert.Equal(profile, CwdAfterLoad(server, ws, ws.Combine("no-such-dir")), "missing workspace falls back");
                }
            });

            TestRunner.Run("registry.context_injection", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_echo,fix_fail"))
                {
                    ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    string system = Program.SystemPromptOf(server.LastBody);
                    TestAssert.Contains(system, "injected-context", "injected");
                    TestAssert.True(system.IndexOf("  injected-context  ", StringComparison.Ordinal) < 0, "trimmed");
                    TestAssert.Equal(system.IndexOf("injected-context", StringComparison.Ordinal),
                        system.LastIndexOf("injected-context", StringComparison.Ordinal), "once per package");

                    // A package with no enabled tool is not asked.
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    r = CliProcess.Run(Exe(ws), "--no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit without tools");
                    TestAssert.True(Program.SystemPromptOf(server.LastBody).IndexOf("injected-context", StringComparison.Ordinal) < 0,
                        "not injected without its tools");
                }
            });
        }

        /// <summary>
        /// Starts the CLI in its own folder, loads a chat whose workspace is
        /// <paramref name="workspace"/>, has the model call fix_cwd, and returns the folder
        /// it ran in.
        /// </summary>
        private static string CwdAfterLoad(FakeOpenAiServer server, TempWorkspace ws, string workspace)
        {
            string chat = Program.WriteChatFile(ws.Path, "chat-" + Guid.NewGuid().ToString("N") + ".json", "loaded", workspace);
            int before = server.ChatBodies.Count;
            server.EnqueueToolCall("fix_cwd", "call_cwd", "{}");
            server.EnqueueContent("done");
            ProcessResult r = CliProcess.Run(Exe(ws), "--no-banners", ws.Path, "/load " + chat + "\nping\n", 30000);
            TestAssert.Equal(0, r.ExitCode, "exit");
            foreach (JToken m in Program.MessagesOf(server.ChatBodies[before + 1]))
            {
                if ((string)m["role"] == "tool")
                    return OutputOf(((string)m["content"]).Replace("\r\n", "\n"));
            }
            throw new TestFailureException("no tool message after /load");
        }

        // ---- Stopping (what the GUI's Stop button does: set the CLI's stop event) ----

        private static void SignalStop(CliProcess cli)
        {
            using (EventWaitHandle stop = EventWaitHandle.OpenExisting(ChatPipe.GetCancelEventName(cli.Id)))
                stop.Set();
        }

        private static void StopTests()
        {
            TestRunner.Run("stop.kills_running_tool", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, "fix_spin"))
                using (CliProcess cli = new CliProcess(Exe(ws), "--no-banners", ws.Path))
                using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                {
                    probe.Start();
                    TestAssert.True(probe.WaitForReady(15000), "ready");

                    // fix_spin has no timeout: only the stop can end it.
                    server.EnqueueToolCall("fix_spin", "call_spin", "{}");
                    cli.WriteLine("spin");
                    TestAssert.True(Program.WaitStdoutContains(cli, "[tool call] fix_spin", 15000), "tool started");
                    Thread.Sleep(500);
                    TestAssert.True(cli.Stdout.IndexOf("[Stopped]", StringComparison.Ordinal) < 0, "still running before the stop");

                    SignalStop(cli);
                    TestAssert.True(Program.WaitStdoutContains(cli, "[Stopped]", 8000), "stopped promptly");

                    server.EnqueueContent("after-stop-ok");
                    cli.WriteLine("next");
                    TestAssert.True(Program.WaitStdoutContains(cli, "after-stop-ok", 15000), "next turn works");
                }
            });

            TestRunner.Run("stop.ignored_outside_a_turn", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server, ""))
                using (CliProcess cli = new CliProcess(Exe(ws), "--no-banners", ws.Path))
                using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                {
                    probe.Start();
                    TestAssert.True(probe.WaitForReady(15000), "ready");

                    // A stop with no turn running must not carry over into the next turn.
                    SignalStop(cli);
                    Thread.Sleep(300);
                    server.FixedReply = "not-stopped-reply";
                    cli.WriteLine("ping");
                    TestAssert.True(Program.WaitStdoutContains(cli, "not-stopped-reply", 15000), "reply arrives");
                    TestAssert.True(cli.Stdout.IndexOf("[Stopped]", StringComparison.Ordinal) < 0, "not stopped");
                }
            });
        }
    }
}
