using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Smaller behaviours of the packaged CLI: settings, arguments, tool-failure limits,
    /// approval text and decisions, tool results with images, chat file naming and claims.
    /// </summary>
    internal static class CoreTests
    {
        private static string Prompt(TempWorkspace ws, string flags = "--no-banners")
        {
            ProcessResult r = CliProcess.Run(Program.CliExe(ws), flags + " ping", ws.Path, null, 30000);
            TestAssert.Equal(0, r.ExitCode, "exit");
            return r.Stdout.Replace("\r\n", "\n");
        }

        public static void Run()
        {
            TestRunner.Run("core.config_values_sent", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    Prompt(ws);
                    TestAssert.Equal("Bearer test-key", server.LastAuthorization, "api key");
                    TestAssert.Equal("test-model", (string)JObject.Parse(server.LastBody)["model"], "model");
                    TestAssert.Contains(Program.SystemPromptOf(server.LastBody), "You are a test assistant.", "system prompt");
                }
            });

            TestRunner.Run("core.data_dir_argument", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    // A data folder with a space in its name; the flag and path are not prompt text.
                    string data = ws.Combine("data one");
                    Directory.CreateDirectory(data);
                    Program.WriteCliIni(data, server.BaseUrl + "/v1", "", "");
                    server.FixedReply = "data-dir-ok";
                    ProcessResult r = ProcessRunner.Run(Program.CliExe(ws),
                        "-o --data-dir \"" + data + "\" ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "data-dir-ok", "settings read from the data folder");
                    JArray messages = Program.MessagesOf(server.LastBody);
                    TestAssert.Equal("ping", (string)messages[messages.Count - 1]["content"], "flag and path removed");

                    r = ProcessRunner.Run(Program.CliExe(ws), "--data-dir", ws.Path, null, 20000);
                    TestAssert.ContainsIgnoreCase(r.Stderr + r.Stdout, "--data-dir", "missing path rejected");
                }
            });

            TestRunner.Run("core.image_mime", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    var cases = new[]
                    {
                        new[] { "photo.JPG", "image/jpeg" }, new[] { "x.jpeg", "image/jpeg" },
                        new[] { "shot.PNG", "image/png" }, new[] { "a.gif", "image/gif" },
                        new[] { "a.webp", "image/webp" }, new[] { "unknown.bin", "image/png" }
                    };
                    foreach (string[] c in cases)
                    {
                        string path = ws.Combine(c[0]);
                        File.WriteAllBytes(path, new byte[] { 0x41 });
                        ProcessResult r = CliProcess.Run(Program.CliExe(ws), "-o --no-banners --image \"" + path + "\" look", ws.Path, null, 20000);
                        TestAssert.Equal(0, r.ExitCode, c[0] + " exit");
                        // The one-byte fixture is intentionally invalid. GIF conversion
                        // must report it without losing the rest of the prompt.
                        if (c[1] == "image/gif")
                        {
                            TestAssert.Contains(server.LastBody, "[GIF could not be decoded]", c[0]);
                            TestAssert.Contains(server.LastBody, "look", "prompt preserved");
                        }
                        else
                            TestAssert.Contains(server.LastBody, "data:" + c[1] + ";base64,QQ==", c[0]);
                    }
                }
            });

            TestRunner.Run("core.consecutive_tool_failures", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_fail,fix_echo"))
                {
                    Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxconsecutivefailedtoolcalls=3\r\n");
                    Action<string[]> script = calls =>
                    {
                        for (int i = 0; i < calls.Length; i++)
                            server.EnqueueToolCall(calls[i], "call_" + i, "{\"text\":\"x\"}");
                        server.EnqueueContent("reached-the-reply");
                    };

                    script(new[] { "fix_fail", "fix_fail", "fix_fail" });
                    string output = Prompt(ws);
                    TestAssert.Contains(output, "3 consecutive tool calls failed", "stopped at the limit");
                    TestAssert.True(output.IndexOf("reached-the-reply", StringComparison.Ordinal) < 0, "no reply after the stop");
                    server.ClearScript();

                    script(new[] { "fix_fail", "fix_fail", "fix_echo", "fix_fail", "fix_fail" });
                    output = Prompt(ws);
                    TestAssert.True(output.IndexOf("consecutive tool calls failed", StringComparison.Ordinal) < 0, "success resets");
                    TestAssert.Contains(output, "reached-the-reply", "reply after a reset streak");

                    // A call that never ran (tool not enabled) neither counts nor resets.
                    script(new[] { "fix_fail", "fix_fail", "not_enabled", "fix_fail" });
                    TestAssert.Contains(Prompt(ws), "3 consecutive tool calls failed", "non-run leaves the streak");
                    server.ClearScript();

                    Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxconsecutivefailedtoolcalls=0\r\n");
                    script(new[] { "fix_fail", "fix_fail", "fix_fail", "fix_fail" });
                    output = Prompt(ws);
                    TestAssert.True(output.IndexOf("consecutive tool calls failed", StringComparison.Ordinal) < 0, "limit 0 never stops");
                    TestAssert.Contains(output, "reached-the-reply", "reply with no limit");
                }
            });

            TestRunner.Run("core.approval_message", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_echo", "fix_echo"))
                {
                    // Arguments the model sent with escaped quotes are shown unescaped.
                    server.EnqueueToolCall("fix_echo", "call_1", "{\\\"filename\\\":\\\"a.txt\\\"}");
                    ProcessResult r = CliProcess.Run(Program.CliExe(ws), "--no-banners", ws.Path, "go\nN\n", 20000);
                    TestAssert.Contains(r.Stdout.Replace("\r\n", "\n"), "Run tool: fix_echo\n{\"filename\":\"a.txt\"}", "message");
                }
            });

            TestRunner.Run("core.pipe_approval_roundtrip", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_echo", "fix_echo"))
                using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", ws.Path))
                using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                {
                    string args = "{\"command\":\"echo hi\\nnext\"}";
                    server.EnqueueToolCall("fix_echo", "call_1", args);
                    probe.Start();
                    TestAssert.True(probe.WaitForReady(15000), "ready");
                    cli.WriteLine("go");
                    string tool, parsed, confidence;
                    TestAssert.True(probe.WaitForApproval(20000, out tool, out parsed, out confidence), "approval published");
                    TestAssert.Equal("fix_echo", tool, "name");
                    TestAssert.Equal(args, parsed, "arguments round trip");
                    TestAssert.True(string.IsNullOrEmpty(confidence), "no confidence");
                    cli.WriteLine("N");
                }
            });

            TestRunner.Run("core.jev_decisions", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteFixtureTools(ws);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "fix_echo", "fix_echo", "fix_echo",
                        server.BaseUrl + "/v1/systemone", "jev-secret", "");

                    // Answers that carry no decision ask the user.
                    foreach (string body in new[] { "{\"model\":\"jev-latest\"}", "{\"error\":{\"message\":\"nope\"}}", "not json" })
                    {
                        server.SystemOneRawBody = body;
                        server.EnqueueToolCall("fix_echo", "call_1", "{\"text\":\"hi\"}");
                        ProcessResult r = CliProcess.Run(Program.CliExe(ws), "--no-banners", ws.Path, "go\nN\n", 20000);
                        TestAssert.Contains(r.Stdout, "Approve? (Y/N)", "asks for " + body);
                        server.ClearScript();
                    }

                    // The request: the tool's description and the last three messages, each capped.
                    server.SystemOneRawBody = null;
                    server.SystemOneChoice = "allow";
                    string chat = ws.Combine("context.json");
                    File.WriteAllText(chat, new JObject
                    {
                        ["title"] = "context",
                        ["messages"] = new JArray
                        {
                            new JObject { ["role"] = "user", ["content"] = "too old" },
                            new JObject { ["role"] = "assistant", ["content"] = new string('x', 600) + "TAIL" }
                        }
                    }.ToString(), Encoding.UTF8);
                    server.EnqueueToolCall("fix_echo", "call_2", "{\"text\":\"hi\"}");
                    server.EnqueueContent("done");
                    ProcessResult run = CliProcess.Run(Program.CliExe(ws), "--no-banners", ws.Path, "/load " + chat + "\nplease read\n", 20000);
                    TestAssert.Equal(0, run.ExitCode, "exit");
                    string request = server.SystemOneBody;
                    TestAssert.Contains(request, "\"allow\"", "allow criterion");
                    TestAssert.Contains(request, "\"confirm\"", "confirm criterion");
                    TestAssert.Contains(request, "Echo {config.maxlines} lines", "tool description");
                    TestAssert.Contains(request, "please read", "recent user message");
                    TestAssert.True(request.IndexOf("too old", StringComparison.Ordinal) < 0, "older than three dropped");
                    TestAssert.True(request.IndexOf("TAIL", StringComparison.Ordinal) < 0, "long message truncated");
                    TestAssert.Contains(request, "x...", "truncation mark");
                }
            });

            TestRunner.Run("core.tool_result_with_image", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server, "fix_image,fix_image_err"))
                {
                    int before = server.ChatBodies.Count;
                    server.EnqueueToolCall("fix_image", "call_1", "{}");
                    server.EnqueueContent("done");
                    Prompt(ws);
                    string followUp = server.ChatBodies[before + 1];
                    TestAssert.Contains(ToolMessage(followUp), "Output:\nhi", "text");
                    AssertImageAfterTool(followUp, "data:image/png;base64,QQ==");

                    before = server.ChatBodies.Count;
                    server.EnqueueToolCall("fix_image_err", "call_2", "{}");
                    server.EnqueueContent("done");
                    Prompt(ws);
                    followUp = server.ChatBodies[before + 1];
                    TestAssert.Contains(ToolMessage(followUp), "captured\ncurl: (23) Failed writing body", "stderr kept as text");
                    AssertImageAfterTool(followUp, "data:image/jpeg;base64,QQ==");
                }
            });

            TestRunner.Run("core.model_title_cleaning", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    string project = Program.UseProjectWorkspace(ws.Path, "project");
                    var cases = new[]
                    {
                        new[] { "\"Fixing the build.\"", "Fixing the build" },
                        new[] { "Title: Debugging the parser", "Debugging the parser" },
                        new[] { "<think>a\nb</think>\n\n**Plan**\nmore text", "Plan" },
                        // Blank: the first message names the chat.
                        new[] { "  \n ", "what to call this" }
                    };
                    foreach (string[] c in cases)
                    {
                        server.TitleReply = c[0];
                        TestAssert.Equal(c[1], SavedTitle(ws, project, "what to call this"), "title from " + c[0]);
                    }

                    server.TitleReply = new string('x', 200);
                    TestAssert.True(SavedTitle(ws, project, "long one").Length <= 63, "capped like a typed title");
                }
            });

            TestRunner.Run("core.chat_folders_by_workspace", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    string app = Program.UseProjectWorkspace(ws.Path, Path.Combine("Work", "App"));
                    string otherApp = Program.UseProjectWorkspace(ws.Path, Path.Combine("Other", "App"));
                    string spaced = Program.UseProjectWorkspace(ws.Path, "My Work");

                    string first = ChatFolder(ws, app);
                    TestAssert.True(Path.GetFileName(first).StartsWith("App-", StringComparison.Ordinal), "named after the folder: " + first);
                    // Windows treats these as the same folder.
                    TestAssert.True(string.Equals(first, ChatFolder(ws, app.ToLowerInvariant() + "\\"), StringComparison.OrdinalIgnoreCase),
                        "case and slash insensitive");
                    TestAssert.True(!string.Equals(first, ChatFolder(ws, otherApp), StringComparison.OrdinalIgnoreCase),
                        "same name, different folder");
                    TestAssert.True(Path.GetFileName(ChatFolder(ws, spaced)).StartsWith("My Work-", StringComparison.Ordinal), "spaces kept");

                    string root = Path.GetPathRoot(ws.Path);
                    TestAssert.True(Path.GetFileName(ChatFolder(ws, root)).StartsWith(root.Substring(0, 1) + "-", StringComparison.Ordinal),
                        "drive root named by its letter");
                }
            });

            // The GUI runs one CLI per open chat; each claims its session file.
            TestRunner.Run("core.chat_claims", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.FixtureCli(server))
                {
                    Program.SetSystemIniValue(ws.Path, "chathistorylimit=2");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");

                    using (CliProcess a = new CliProcess(Program.CliExe(ws), "--no-banners", project))
                    using (CliProcess b = new CliProcess(Program.CliExe(ws), "--no-banners", project))
                    using (ChatPipeProbe probeA = new ChatPipeProbe(a.Id))
                    using (ChatPipeProbe probeB = new ChatPipeProbe(b.Id))
                    {
                        probeA.Start();
                        probeB.Start();
                        TestAssert.True(probeA.WaitForReady(15000) && probeB.WaitForReady(15000), "both ready");

                        // Both start chats at once: the second gets its own file.
                        a.WriteLine("from a");
                        b.WriteLine("from b");
                        TestAssert.True(probeA.WaitForSessions(1, 20000) && probeB.WaitForSessions(1, 20000), "both saved");
                        string fileA = probeA.Sessions()[0];
                        string fileB = probeB.Sessions()[0];
                        TestAssert.True(!string.Equals(fileA, fileB, StringComparison.OrdinalIgnoreCase),
                            "different files: " + fileA + " / " + fileB);

                        // Older chats beyond the limit go; a chat another CLI has open stays.
                        string folder = Path.GetDirectoryName(fileA);
                        string old1 = Path.Combine(folder, "old1.json");
                        string old2 = Path.Combine(folder, "old2.json");
                        File.WriteAllText(old1, "{}");
                        File.WriteAllText(old2, "{}");
                        File.SetLastWriteTime(old1, new DateTime(2026, 1, 1));
                        File.SetLastWriteTime(old2, new DateTime(2026, 1, 2));
                        File.SetLastWriteTime(fileA, new DateTime(2026, 1, 3));

                        b.WriteLine("from b again");
                        TestAssert.True(probeB.WaitForSessions(2, 20000), "saved again");
                        TestAssert.True(File.Exists(fileB), "current kept");
                        TestAssert.True(File.Exists(fileA), "claimed kept");
                        TestAssert.True(!File.Exists(old1) && !File.Exists(old2), "unclaimed beyond the limit pruned");
                    }
                }
            });
        }

        /// <summary>
        /// The tool result is text only (OpenAI's schema); its image is in a user message
        /// right after it, and no two user messages are in a row.
        /// </summary>
        internal static void AssertImageAfterTool(string body, string dataUrl)
        {
            JArray messages = Program.MessagesOf(body);
            int tool = -1;
            for (int i = 0; i < messages.Count; i++)
            {
                if ((string)messages[i]["role"] == "tool")
                    tool = i;
                if (i > 0)
                    TestAssert.True((string)messages[i]["role"] != "user" || (string)messages[i - 1]["role"] != "user",
                        "no two user messages in a row");
            }
            TestAssert.True(tool >= 0 && tool + 1 < messages.Count, "a message after the tool result");
            TestAssert.True(messages[tool]["content"].Type == JTokenType.String, "tool result is plain text");
            JToken next = messages[tool + 1];
            TestAssert.Equal("user", (string)next["role"], "image in a user message");
            TestAssert.Contains(next.ToString(), dataUrl, "image sent");
            TestAssert.Contains(next.ToString(), "returned by the tool call", "labelled as tool output");
        }

        private static string ToolMessage(string body)
        {
            foreach (JToken m in Program.MessagesOf(body))
            {
                if ((string)m["role"] != "tool")
                    continue;
                // Plain text, or a list of parts when the result has an image.
                JToken content = m["content"];
                if (content.Type == JTokenType.String)
                    return ((string)content).Replace("\r\n", "\n");
                return string.Concat(content.Where(p => (string)p["type"] == "text").Select(p => (string)p["text"]))
                    .Replace("\r\n", "\n");
            }
            throw new TestFailureException("no tool message");
        }

        /// <summary>Starts a chat in <paramref name="project"/> and returns the title it was saved under.</summary>
        private static string SavedTitle(TempWorkspace ws, string project, string prompt)
        {
            using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", project))
            using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
            {
                probe.Start();
                TestAssert.True(probe.WaitForReady(15000), "ready");
                cli.WriteLine(prompt);
                TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                // The model's title is in place before the first save.
                string title = (string)Program.WaitForSavedChat(probe.Sessions()[0])["title"];
                cli.WriteLine("/exit");
                cli.WaitForExit(10000);
                return title;
            }
        }

        /// <summary>Starts the CLI in <paramref name="workspace"/>, sends a message, and returns the folder its chat was saved in.</summary>
        private static string ChatFolder(TempWorkspace ws, string workspace)
        {
            using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", workspace))
            using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
            {
                probe.Start();
                TestAssert.True(probe.WaitForReady(15000), "ready in " + workspace);
                cli.WriteLine("hello");
                TestAssert.True(probe.WaitForSessions(1, 20000), "saved from " + workspace);
                string folder = Path.GetDirectoryName(probe.Sessions()[0]);
                cli.WriteLine("/exit");
                cli.WaitForExit(10000);
                return folder;
            }
        }
    }
}
