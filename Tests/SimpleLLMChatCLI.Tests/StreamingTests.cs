using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Stream parsing and console output, through the packaged CLI: the fake server sends
    /// a hand-built event stream, and the test checks what the CLI prints and what it
    /// sends back on the next request (what it kept of the reply).
    /// </summary>
    internal static class StreamingTests
    {
        private const string Done = "data: [DONE]\n\n";

        public static void Run()
        {
            ParserTests();
            OutputTests();
        }

        // ---- SSE event builders ----

        private static string Line(JObject obj)
        {
            return "data: " + obj.ToString(Formatting.None) + "\n\n";
        }

        private static string Choice(JObject delta, string finishReason = null)
        {
            JObject choice = new JObject();
            choice["delta"] = delta;
            if (finishReason != null)
                choice["finish_reason"] = finishReason;
            JObject root = new JObject();
            root["choices"] = new JArray(choice);
            return Line(root);
        }

        private static string Text(string content)
        {
            JObject delta = new JObject();
            delta["content"] = content;
            return Choice(delta);
        }

        private static string Reasoning(string text, string field = "reasoning_content")
        {
            JObject delta = new JObject();
            delta[field] = text;
            return Choice(delta);
        }

        private static string Finish(string reason)
        {
            return Choice(new JObject(), reason);
        }

        private static string Tool(int? index, string id, string name, string arguments)
        {
            JObject call = new JObject();
            if (index.HasValue)
                call["index"] = index.Value;
            if (id != null)
                call["id"] = id;
            if (name != null || arguments != null)
            {
                JObject function = new JObject();
                if (name != null)
                    function["name"] = name;
                if (arguments != null)
                    function["arguments"] = arguments;
                call["function"] = function;
            }
            JObject delta = new JObject();
            delta["tool_calls"] = new JArray(call);
            return Choice(delta);
        }

        // ---- Running the CLI ----

        /// <summary>A packaged CLI and a fake server with no stream delay.</summary>
        private sealed class Rig : IDisposable
        {
            public readonly FakeOpenAiServer Server = new FakeOpenAiServer();
            public readonly TempWorkspace Ws = Program.PackageCliWorkspace();

            public Rig(string tools = "", string approval = "")
            {
                Server.StreamDelayMs = 0;
                Server.FixedReply = "follow-up";
                Program.WriteFixtureTools(Ws);
                Program.WriteCliIni(Ws.Path, Server.BaseUrl + "/v1", tools, approval);
            }

            public void Ini(string text)
            {
                Program.AppendCliIni(Ws.Path, text);
            }

            /// <summary>
            /// Sends one prompt from the command line with <paramref name="sse"/> as the
            /// reply. Returns stdout with line ends as \n.
            /// </summary>
            public string Prompt(string sse, string flags = "--no-banners")
            {
                Server.EnqueueRawSse(sse);
                ProcessResult r = CliProcess.Run(
                    Path.Combine(Ws.Path, "SimpleLLMChatCLI.exe"), flags + " ping", Ws.Path, null, 20000);
                TestAssert.Equal(0, r.ExitCode, "exit");
                return r.Stdout.Replace("\r\n", "\n");
            }

            /// <summary>
            /// Sends "ping" with <paramref name="sse"/> as the reply, then "again", and
            /// returns the assistant message the second request carried: what the CLI
            /// kept of the reply.
            /// </summary>
            public JObject Kept(string sse)
            {
                int before = Server.ChatBodies.Count;
                Server.EnqueueRawSse(sse);
                ProcessResult r = CliProcess.Run(
                    Path.Combine(Ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", Ws.Path, "ping\nagain\n", 20000);
                TestAssert.Equal(0, r.ExitCode, "exit");
                TestAssert.Equal(before + 2, Server.ChatBodies.Count, "two requests");
                JArray messages = Program.MessagesOf(Server.ChatBodies[before + 1]);
                JObject reply = (JObject)messages[messages.Count - 2];
                TestAssert.Equal("assistant", (string)reply["role"], "kept reply role");
                TestAssert.Equal("again", (string)messages[messages.Count - 1]["content"], "second prompt");
                return reply;
            }

            /// <summary>
            /// The assistant message with tool calls in the request that followed the
            /// tool round (the turn's second request, after the prompt at index before).
            /// </summary>
            public JObject ToolRound(int before)
            {
                JArray messages = Program.MessagesOf(Server.ChatBodies[before + 1]);
                foreach (JToken m in messages)
                {
                    if ((string)m["role"] == "assistant" && m["tool_calls"] != null)
                        return (JObject)m;
                }
                throw new TestFailureException("no assistant tool call in the follow-up request");
            }

            public void Dispose()
            {
                Ws.Dispose();
                Server.Dispose();
            }
        }

        // ---- Parsing ----

        private static void ParserTests()
        {
            TestRunner.Run("sse.content_chunks", () =>
            {
                using (Rig rig = new Rig())
                {
                    string sse = Text("\n\nHel") + Text("lo") + Finish("stop") + Done + Text("after-done");
                    string output = rig.Prompt(sse);
                    TestAssert.Contains(output, "LLM: Hello\n", "joined, leading breaks dropped");
                    TestAssert.True(output.IndexOf("after-done", StringComparison.Ordinal) < 0, "nothing after [DONE]");
                    TestAssert.Equal("Hello", (string)rig.Kept(sse)["content"], "kept");

                    // A first chunk that is only line breaks is dropped, and the next one still counts as first.
                    sse = Text("\n") + Text("\nA\n") + Text("\nB") + Done;
                    TestAssert.Contains(rig.Prompt(sse), "LLM: A\n\nB", "leading breaks trimmed once");
                    TestAssert.Equal("A\n\nB", (string)rig.Kept(sse)["content"], "inner breaks kept");
                }
            });

            TestRunner.Run("sse.line_framing", () =>
            {
                using (Rig rig = new Rig())
                {
                    string sse =
                        ": keep-alive\r\n" +
                        "event: message\r\n" +
                        "data:{\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\r\n" +
                        "\r\n" +
                        "data: this is not json\n" +
                        "data: {\"object\":\"chat.completion.chunk\"}\n" +
                        "data: {\"choices\":[{\"delta\":null}]}\n" +
                        "data: {\"choices\":[{\"delta\":{\"content\":\"b\"}}]}\n";
                    TestAssert.Contains(rig.Prompt(sse), "LLM: ab\n", "comments, bad lines and no [DONE]");
                    TestAssert.Equal("ab", (string)rig.Kept(sse)["content"], "kept");
                }
            });

            TestRunner.Run("sse.reasoning", () =>
            {
                using (Rig rig = new Rig())
                {
                    rig.Ini("[Appearance]\r\nthinkingdisplay=shown\r\n");

                    // Both field names; reasoning is not part of the reply text.
                    string sse = Reasoning("one") + Reasoning("two", "reasoning") + Text("answer") + Finish("stop") + Done;
                    TestAssert.Contains(rig.Prompt(sse), "[thinking]\nonetwo\n[/thinking]\n\nanswer\n", "both fields shown");
                    TestAssert.Equal("answer", (string)rig.Kept(sse)["content"], "reasoning not kept as content");

                    // Content after a shown thinking block starts a block of its own.
                    TestAssert.Contains(rig.Prompt(Text("a") + Reasoning("r") + Text("\nb") + Done),
                        "LLM: a\n\n[thinking]\nr\n[/thinking]\n\nb\n", "shown reasoning restarts content");

                    // Not shown (output only): content runs on.
                    TestAssert.Equal("ab", rig.Prompt(Text("a") + Reasoning("r") + Text("b") + Done, "-o --no-banners").Trim(),
                        "hidden reasoning continues content");

                    // Closed when the stream ends or a tool call follows.
                    TestAssert.Contains(rig.Prompt(Reasoning("r")), "[thinking]\nr\n[/thinking]", "closed at end of stream");
                    string beforeTool = rig.Prompt(Reasoning("r") + Tool(0, "call_1", "lookup", "") + Done);
                    TestAssert.Contains(beforeTool, "[thinking]\nr\n[/thinking]\n\n[tool call] lookup", "closed before tool call");
                }
            });

            TestRunner.Run("sse.tool_call_streaming", () =>
            {
                using (Rig rig = new Rig())
                {
                    int before = rig.Server.ChatBodies.Count;
                    string output = rig.Prompt(
                        Text("Let me check.") +
                        Tool(0, "call_1", "read_file", "") +
                        Tool(0, null, null, "{\"a\":") +
                        Tool(0, null, null, "1}") +
                        Finish("tool_calls") +
                        Done);
                    TestAssert.Contains(output, "LLM: Let me check.", "text");
                    TestAssert.Contains(output, "[tool call] read_file\n{\"a\":1}\n[/tool call]", "call streamed");

                    JObject call = rig.ToolRound(before);
                    TestAssert.Equal("Let me check.", (string)call["content"], "text beside the call kept");
                    JArray calls = (JArray)call["tool_calls"];
                    TestAssert.Equal(1, calls.Count, "one call");
                    TestAssert.Equal("call_1", (string)calls[0]["id"], "id");
                    TestAssert.Equal("read_file", (string)calls[0]["function"]["name"], "name");
                    TestAssert.Equal("{\"a\":1}", (string)calls[0]["function"]["arguments"], "arguments joined");
                }
            });

            TestRunner.Run("sse.tool_call_parallel", () =>
            {
                using (Rig rig = new Rig())
                {
                    int before = rig.Server.ChatBodies.Count;
                    rig.Prompt(
                        Tool(0, "call_a", "first", "") +
                        Tool(1, "call_b", "second", "") +
                        Tool(0, null, null, "{\"x\":1}") +
                        Tool(1, null, null, "{\"y\":2}") +
                        Done);
                    JArray calls = (JArray)rig.ToolRound(before)["tool_calls"];
                    TestAssert.Equal(2, calls.Count, "two calls");
                    TestAssert.Equal("call_a", (string)calls[0]["id"], "first id");
                    TestAssert.Equal("first", (string)calls[0]["function"]["name"], "first name");
                    TestAssert.Equal("{\"x\":1}", (string)calls[0]["function"]["arguments"], "first arguments");
                    TestAssert.Equal("call_b", (string)calls[1]["id"], "second id");
                    TestAssert.Equal("second", (string)calls[1]["function"]["name"], "second name");
                    TestAssert.Equal("{\"y\":2}", (string)calls[1]["function"]["arguments"], "second arguments");
                }
            });

            TestRunner.Run("sse.tool_call_edge_cases", () =>
            {
                using (Rig rig = new Rig())
                {
                    // Arguments that arrive before the name are held, then streamed whole.
                    int before = rig.Server.ChatBodies.Count;
                    string output = rig.Prompt(Tool(0, "call_late", null, "{\"q\":") + Tool(0, null, "late", "2}") + Done);
                    TestAssert.Contains(output, "[tool call] late\n{\"q\":2}\n[/tool call]", "late name");
                    JArray calls = (JArray)rig.ToolRound(before)["tool_calls"];
                    TestAssert.Equal("{\"q\":2}", (string)calls[0]["function"]["arguments"], "late name arguments");

                    // A server that repeats the name on every chunk announces the call once.
                    before = rig.Server.ChatBodies.Count;
                    output = rig.Prompt(Tool(0, "call_rep", "repeat", "{\"k\":") + Tool(0, "call_rep", "repeat", "3}") + Done);
                    TestAssert.Contains(output, "[tool call] repeat\n{\"k\":3}\n[/tool call]", "repeated name");
                    TestAssert.Equal(1, ((JArray)rig.ToolRound(before)["tool_calls"]).Count, "repeated name is one call");

                    // No index means index 0; an entry with no function is not a crash.
                    before = rig.Server.ChatBodies.Count;
                    output = rig.Prompt(Tool(null, "call_noidx", null, null) + Tool(null, null, "noindex", "{}") + Done);
                    TestAssert.Contains(output, "[tool call] noindex\n{}\n[/tool call]", "missing index");
                    calls = (JArray)rig.ToolRound(before)["tool_calls"];
                    TestAssert.Equal(1, calls.Count, "missing index is one call");
                    TestAssert.Equal("call_noidx", (string)calls[0]["id"], "id from the function-less entry");
                }
            });
        }

        // ---- Console output ----

        private static void OutputTests()
        {
            TestRunner.Run("output.blank_line_rules", () =>
            {
                using (Rig rig = new Rig())
                {
                    const string OutputOnly = "-o --no-banners";
                    TestAssert.Equal("a\n\nb", rig.Prompt(Text("a\n\n\n\nb") + Done, OutputOnly), "blank run capped at one");
                    TestAssert.Equal("a\n\nb", rig.Prompt(Text("a\n   \n\t\nb") + Done, OutputOnly), "whitespace-only lines are blank");
                    TestAssert.Equal("  indented\nnext", rig.Prompt(Text("  indented\r\nnext") + Done, OutputOnly), "indent kept, CRLF folded");
                }
            });

            TestRunner.Run("output.plain_reply", () =>
            {
                using (Rig rig = new Rig())
                {
                    TestAssert.Equal("LLM: hello there\n",
                        rig.Prompt(Text("hello ") + Text("there") + Finish("stop") + Done),
                        "name and reply on one line");
                }
            });

            TestRunner.Run("output.thinking", () =>
            {
                using (Rig rig = new Rig())
                {
                    string sse = Reasoning("mulling") + Text("answer") + Finish("stop") + Done;
                    rig.Ini("[Appearance]\r\nthinkingdisplay=shown\r\n");
                    TestAssert.Equal("LLM:\n\n[thinking]\nmulling\n[/thinking]\n\nanswer\n", rig.Prompt(sse), "shown");
                    rig.Ini("[Appearance]\r\nthinkingdisplay=hidden\r\n");
                    TestAssert.Equal("LLM:\n\n[thought for 1 second]\n\nanswer\n", rig.Prompt(sse), "hidden");
                }
            });

            TestRunner.Run("output.tool_blocks", () =>
            {
                using (Rig rig = new Rig("fix_echo"))
                {
                    rig.Ini("[Appearance]\r\ntoolcalldisplay=shown\r\ntooloutputdisplay=shown\r\n");
                    rig.Server.FixedReply = "final";
                    string output = rig.Prompt(
                        Tool(0, "call_1", "fix_echo", "") + Tool(0, null, null, "{\"text\":\"hi\"}") + Finish("tool_calls") + Done);
                    TestAssert.Equal(
                        "LLM:\n\n[tool call] fix_echo\n{\"text\":\"hi\"}\n[/tool call]\n\n" +
                        "[tool output]\nCommand: fix_echo\nExit Code: 0\nOutput:\necho-ok\n[/tool output]\n\nfinal\n",
                        output, "tool call, output, then reply");
                }
            });

            TestRunner.Run("output.tool_call_awaiting_approval", () =>
            {
                // The approval prompt shows the call, so the block is not also streamed.
                using (Rig rig = new Rig("fix_echo", "fix_echo"))
                {
                    rig.Ini("[Appearance]\r\ntoolcalldisplay=shown\r\n");
                    rig.Server.EnqueueRawSse(Tool(0, "call_1", "FIX_ECHO", "{\"text\":\"hi\"}") + Done);
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(rig.Ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", rig.Ws.Path, "go\nN\n", 20000);
                    TestAssert.Contains(r.Stdout, ToolApprovalPromptText, "approval asked");
                    TestAssert.True(r.Stdout.IndexOf("[tool call]", StringComparison.Ordinal) < 0, "call block not streamed");
                }
            });

            TestRunner.Run("output.hidden_display_modes", () =>
            {
                using (Rig rig = new Rig("fix_fail"))
                {
                    rig.Ini("[Appearance]\r\ntoolcalldisplay=hidden\r\ntooloutputdisplay=hidden\r\n");
                    string output = rig.Prompt(Tool(0, "call_1", "fix_fail", "{\"a\":1}") + Done);
                    TestAssert.Contains(output, "LLM:\n\n[tool call] fix_fail\n[/tool call]\n", "arguments hidden");
                    TestAssert.Contains(output, "[tool output]\nExit Code: 3\n[/tool output]\n", "output reduced to exit code");
                    TestAssert.True(output.IndexOf("boom", StringComparison.Ordinal) < 0, "tool text not shown");
                }
            });

            TestRunner.Run("output.output_only", () =>
            {
                using (Rig rig = new Rig("fix_echo"))
                {
                    rig.Server.FixedReply = "answer";
                    string output = rig.Prompt(
                        Reasoning("mulling") + Tool(0, "call_1", "fix_echo", "{\"text\":\"hi\"}") + Finish("tool_calls") + Done,
                        "-o --no-banners");
                    TestAssert.Equal("answer", output, "reply text and nothing else");

                    rig.Server.EnqueueHttpError(500, "it broke");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(rig.Ws.Path, "SimpleLLMChatCLI.exe"), "-o --no-banners ping", rig.Ws.Path, null, 20000);
                    TestAssert.Contains(r.Stdout + r.Stderr, "it broke", "errors are still shown");
                }
            });

            TestRunner.Run("output.inline_think_tags", () =>
            {
                using (Rig rig = new Rig())
                {
                    TestAssert.Equal("pre<THINK>hidden</think>post<think>open",
                        rig.Prompt(Text("pre<THINK>hidden</think>post<think>open") + Done, "-o --no-banners"),
                        "terminal shows tags as sent");
                }
            });
        }

        // The CLI's approval prompt (Shared/ToolApproval.cs).
        private const string ToolApprovalPromptText = "Approve? (Y/N)";
    }
}
