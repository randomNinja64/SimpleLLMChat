using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// The input bar, through the packaged CLI in a console window of its own: keys are
    /// typed into the console and the screen is read back (ConsoleSession). Every other
    /// test runs the CLI with redirected stdin, where the bar stays off.
    /// </summary>
    internal static class InputBarTests
    {
        private const string Reply = "bar-reply";

        /// <summary>A packaged CLI in its own console, at its first prompt.</summary>
        private sealed class Rig : IDisposable
        {
            public readonly FakeOpenAiServer Server = new FakeOpenAiServer();
            public readonly TempWorkspace Ws = Program.PackageCliWorkspace();
            public ConsoleSession Console;

            public Rig(string tools = "", string approval = "")
            {
                Server.StreamDelayMs = 0;
                Server.FixedReply = Reply;
                Program.WriteFixtureTools(Ws);
                Program.WriteCliIni(Ws.Path, Server.BaseUrl + "/v1", tools, approval);
                Console = new ConsoleSession(Path.Combine(Ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", Ws.Path);
                Console.WaitFor(s => s.CaretRow == ">", "bar drawn");
            }

            /// <summary>Waits until the model has been asked <paramref name="count"/> times.</summary>
            public void WaitForRequests(int count)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                while (Server.ChatBodies.Count < count)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new TestFailureException("expected " + count + " requests, got " + Server.ChatBodies.Count);
                    Thread.Sleep(25);
                }
            }

            /// <summary>The last user message of request <paramref name="index"/>.</summary>
            public string Sent(int index)
            {
                JArray messages = Program.MessagesOf(Server.ChatBodies[index]);
                return (string)messages[messages.Count - 1]["content"];
            }

            /// <summary>Waits for <paramref name="count"/> replies on screen ("LLM:" each), with the bar back at the prompt.</summary>
            public ConsoleScreen WaitForReplies(int count)
            {
                return Console.WaitFor(s => Occurrences(s.Text, "LLM:") >= count && s.CaretRow.StartsWith(">", StringComparison.Ordinal),
                    count + " replies");
            }

            public void Dispose()
            {
                Console.Dispose();
                Ws.Dispose();
                Server.Dispose();
            }
        }

        private static int Occurrences(string text, string needle)
        {
            int count = 0;
            for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + 1, StringComparison.Ordinal))
                count++;
            return count;
        }

        private static int RowOf(ConsoleScreen screen, string text)
        {
            return screen.Rows.FindIndex(r => r.Contains(text));
        }

        public static void Run()
        {
            TestRunner.Run("inputbar.typing_and_sending", () =>
            {
                using (Rig rig = new Rig())
                {
                    ConsoleScreen idle = rig.Console.Screen();
                    TestAssert.Equal(idle.WindowBottom, idle.CursorY, "bar pinned to the bottom row\n" + idle);

                    rig.Console.Type("hello");
                    ConsoleScreen typed = rig.Console.WaitFor(s => s.CaretRow == "> hello", "typed into the bar");
                    TestAssert.Equal(7, typed.CursorX, "caret after the text");

                    rig.Console.Key("Enter");
                    ConsoleScreen sent = rig.WaitForReplies(1);
                    TestAssert.Equal("hello", rig.Sent(0), "sent");
                    TestAssert.True(RowOf(sent, "You: hello") >= 0, "sent line shown as You: \n" + sent);
                    TestAssert.True(RowOf(sent, "You: hello") < RowOf(sent, "LLM: " + Reply), "reply below it");
                    TestAssert.Equal(">", sent.CaretRow, "bar empty again");
                    TestAssert.Equal(sent.WindowBottom, sent.CursorY, "still at the bottom");
                }
            });

            TestRunner.Run("inputbar.editing_keys", () =>
            {
                using (Rig rig = new Rig())
                {
                    Action<string, string> expect = (bar, what) => rig.Console.WaitFor(s => s.CaretRow == bar, what);
                    rig.Console.Type("abcd");
                    rig.Console.Key("Left");
                    rig.Console.Key("Left");
                    rig.Console.Type("X");
                    expect("> abXcd", "insert mid-line");
                    rig.Console.Key("Backspace");
                    expect("> abcd", "backspace");
                    rig.Console.Key("Delete");
                    expect("> abd", "delete");
                    rig.Console.Key("Home");
                    rig.Console.Type("[");
                    expect("> [abd", "home");
                    rig.Console.Key("End");
                    rig.Console.Type("]");
                    expect("> [abd]", "end");
                    rig.Console.Key("Escape");
                    expect(">", "escape clears");
                    rig.Console.Key("Tab");
                    rig.Console.Type("x");
                    expect(">  x", "tab types a space");

                    rig.Console.Key("Enter");
                    rig.WaitForRequests(1);
                    TestAssert.Equal(" x", rig.Sent(0), "sent as edited");
                }
            });

            TestRunner.Run("inputbar.history", () =>
            {
                using (Rig rig = new Rig())
                {
                    rig.Console.Line("first");
                    rig.WaitForReplies(1);
                    rig.Console.Line("second");
                    rig.WaitForReplies(2);

                    rig.Console.Type("draft");
                    rig.Console.Key("Up");
                    rig.Console.WaitFor(s => s.CaretRow == "> second", "up once");
                    rig.Console.Key("Up");
                    rig.Console.WaitFor(s => s.CaretRow == "> first", "up twice");
                    rig.Console.Key("Up");
                    Thread.Sleep(200);
                    TestAssert.Equal("> first", rig.Console.Screen().CaretRow, "stops at the oldest");
                    rig.Console.Key("Down");
                    rig.Console.Key("Down");
                    rig.Console.WaitFor(s => s.CaretRow == "> draft", "down returns to the draft");
                }
            });

            TestRunner.Run("inputbar.steer_during_reply", () =>
            {
                using (Rig rig = new Rig())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    rig.Server.ReplyGate = gate;
                    rig.Console.Line("first");
                    rig.WaitForRequests(1);

                    // Typed while the reply is held back: queued to steer it, and the bar says so.
                    rig.Console.Line("second");
                    rig.Console.WaitFor(s => s.CaretRow == "[steering queued] >", "steering queued");
                    rig.Console.Line("third");
                    Thread.Sleep(200);
                    TestAssert.Equal("[steering queued] >", rig.Console.Screen().CaretRow, "no count: they go together");
                    TestAssert.Equal(1, rig.Server.ChatBodies.Count, "nothing sent while the reply runs");

                    gate.Set();
                    ConsoleScreen done = rig.WaitForReplies(2);
                    rig.WaitForRequests(2);
                    TestAssert.Equal("second\n\nthird", rig.Sent(1), "both in one message after the reply");
                    TestAssert.Equal(2, rig.Server.ChatBodies.Count, "one turn: no further request");
                    TestAssert.True(RowOf(done, "You: first") < RowOf(done, "You: second")
                        && RowOf(done, "You: second") < RowOf(done, "third"), "shown in order\n" + done);
                    TestAssert.Equal(">", done.CaretRow, "queue empty");
                }
            });

            TestRunner.Run("inputbar.output_streams_above_the_bar", () =>
            {
                using (Rig rig = new Rig())
                {
                    // A reply longer than the window, streamed a few characters at a time,
                    // while the user types.
                    StringBuilder reply = new StringBuilder();
                    for (int i = 1; i <= 80; i++)
                        reply.Append("OUT-" + i.ToString("000") + " " + new string('.', i % 30) + "\n");
                    rig.Server.FixedReply = reply.ToString();
                    rig.Server.StreamChunkChars = 3;
                    rig.Server.StreamDelayMs = 5;

                    rig.Console.Line("go");
                    rig.Console.WaitFor(s => s.Text.Contains("OUT-005"), "streaming");
                    rig.Console.Type("typed-during");
                    ConsoleScreen done = rig.Console.WaitFor(s => s.Text.Contains("OUT-080 " + new string('.', 20)) && s.CaretRow == "> typed-during",
                        "reply done, typing kept", 30000);

                    TestAssert.Equal(done.WindowBottom, done.CursorY, "bar at the bottom after scrolling");
                    int previous = -1;
                    for (int i = 1; i <= 80; i++)
                    {
                        string expected = "OUT-" + i.ToString("000") + " " + new string('.', i % 30);
                        int row = done.Rows.FindIndex(r => r.EndsWith(expected.TrimEnd(), StringComparison.Ordinal));
                        TestAssert.True(row > previous, "line " + i + " intact and in order\n" + done);
                        previous = row;
                    }
                    TestAssert.Equal(1, done.Rows.Count(r => r.Contains("typed-during")), "typing only in the bar");
                }
            });

            TestRunner.Run("inputbar.long_line_scrolls_in_the_bar", () =>
            {
                using (Rig rig = new Rig())
                {
                    string text = new string('a', 300) + "END";
                    rig.Console.Type(text);
                    ConsoleScreen screen = rig.Console.WaitFor(s => s.CaretRow.EndsWith("END", StringComparison.Ordinal), "tail shown");
                    TestAssert.True(screen.CaretRow.StartsWith("> a", StringComparison.Ordinal), "prompt kept");
                    TestAssert.True(screen.CaretRow.Length < screen.Width, "one row, no wrap");
                    TestAssert.Equal(1, screen.Rows.Count(r => r.Contains("aaaa")), "nothing spilled onto other rows");

                    rig.Console.Key("Enter");
                    rig.WaitForRequests(1);
                    TestAssert.Equal(text, rig.Sent(0), "the whole line sent");
                }
            });

            TestRunner.Run("inputbar.wide_characters", () =>
            {
                using (Rig rig = new Rig())
                {
                    string text = "\u4e2d\u6587 \U0001F600 ok";
                    rig.Console.Line(text);
                    rig.WaitForRequests(1);
                    TestAssert.Equal(text, rig.Sent(0), "sent as typed");
                }
            });

            TestRunner.Run("inputbar.approval_leaves_steer", () =>
            {
                using (Rig rig = new Rig("fix_echo", "fix_echo"))
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    rig.Server.EnqueueToolCall("fix_echo", "call_1", "{\"text\":\"hi\"}");
                    rig.Server.EnqueueContent("after-tool");
                    rig.Server.ReplyGate = gate;
                    rig.Console.Line("go");
                    rig.WaitForRequests(1);
                    rig.Console.Line("steer message");
                    rig.Console.WaitFor(s => s.CaretRow == "[steering queued] >", "queued before the approval");

                    gate.Set();
                    rig.Console.WaitFor(s => s.CaretRow.StartsWith("Approve? (Y/N):", StringComparison.Ordinal), "approval asked in the bar");
                    // A command is not an answer: it waits for the prompt loop.
                    rig.Console.Line("/reasoning high");
                    Thread.Sleep(300);
                    TestAssert.True(rig.Console.Screen().CaretRow.StartsWith("Approve? (Y/N):", StringComparison.Ordinal), "still asking");
                    rig.Console.Line("y");

                    rig.WaitForRequests(2);
                    TestAssert.Contains(rig.Server.ChatBodies[1], "echo-ok", "answered by the line typed after the prompt: tool ran");
                    TestAssert.Equal("steer message", rig.Sent(1), "steer sent right after the tool result");
                    ConsoleScreen screen = rig.WaitForReplies(2);
                    TestAssert.True(RowOf(screen, "Approve? (Y/N): y") >= 0, "answer kept on screen\n" + screen);
                    TestAssert.True(RowOf(screen, "You: steer message") < RowOf(screen, "LLM: after-tool"), "steer shown before the reply\n" + screen);

                    // The command ran after the turn.
                    rig.Console.Line("check");
                    rig.WaitForRequests(3);
                    TestAssert.Equal("high", (string)JObject.Parse(rig.Server.ChatBodies[2])["reasoning_effort"], "queued command ran");
                }
            });

            TestRunner.Run("inputbar.ctrl_c_during_approval", () =>
            {
                using (Rig rig = new Rig("fix_echo", "fix_echo"))
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    rig.Server.EnqueueToolCall("fix_echo", "call_1", "{\"text\":\"hi\"}");
                    rig.Server.ReplyGate = gate;
                    rig.Console.Line("go");
                    rig.WaitForRequests(1);
                    rig.Console.Line("later message");
                    gate.Set();
                    rig.Console.WaitFor(s => s.CaretRow.StartsWith("Approve? (Y/N):", StringComparison.Ordinal), "approval asked");

                    rig.Console.CtrlC();
                    rig.Console.WaitFor(s => s.Text.Contains("[Stopped]") && s.CaretRow == ">", "stopped, steer dropped");
                    Thread.Sleep(300);
                    TestAssert.Equal(1, rig.Server.ChatBodies.Count, "the dropped message started nothing");

                    rig.Console.Line("fresh");
                    rig.WaitForRequests(2);
                    TestAssert.Equal("fresh", rig.Sent(1), "next prompt sent");
                    TestAssert.True(rig.Server.ChatBodies.All(b => b.IndexOf("later message", StringComparison.Ordinal) < 0), "steer dropped by the stop");
                    TestAssert.True(rig.Server.ChatBodies.All(b => b.IndexOf("echo-ok", StringComparison.Ordinal) < 0), "tool never ran");
                }
            });

            TestRunner.Run("inputbar.exit", () =>
            {
                using (Rig rig = new Rig())
                {
                    rig.Console.Line("/exit");
                    TestAssert.True(rig.Console.WaitForExit(10000), "exited");
                }
            });
        }
    }
}
