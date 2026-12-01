using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Messages sent while a reply runs steer it: the CLI adds them to the conversation
    /// at the next safe point (after a tool batch, or after the reply) and the turn goes
    /// on. Driven over redirected stdin, as the GUI does.
    /// </summary>
    internal static class SteeringTests
    {
        public static void Run()
        {
            TestRunner.Run("steer.after_tool_batch", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall("fix_echo", "call_1", "{\"text\":\"hi\"}");
                    server.EnqueueContent("steered-final");
                    server.ReplyGate = gate;
                    Program.WriteFixtureTools(ws);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "fix_echo", "fix_echo");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        WaitForRequests(server, 1);

                        // Sent before the approval is asked (the GUI's encoding for a
                        // line break): it waits for the tool batch, it is not an answer.
                        cli.WriteLine("use caps<<NEWLINE>>please");
                        Thread.Sleep(300);
                        gate.Set();
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");
                        cli.WriteLine("Y");
                        TestAssert.True(Program.WaitStdoutContains(cli, "steered-final", 20000), "final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "one turn, two requests");
                        JArray messages = Program.MessagesOf(bodies[1]);
                        JToken last = messages[messages.Count - 1];
                        TestAssert.Equal("user", (string)last["role"], "steer is a user message");
                        TestAssert.Equal("use caps\nplease", (string)last["content"], "steer text, line break decoded");
                        TestAssert.Equal("tool", (string)messages[messages.Count - 2]["role"], "after the tool result");
                        TestAssert.Contains((string)messages[messages.Count - 2]["content"], "echo-ok", "tool ran");
                        TestAssert.True(cli.Stdout.IndexOf("Please enter Y or N", StringComparison.Ordinal) < 0, "steer not read as an answer");

                        TestAssert.Equal("go|use caps\nplease", string.Join("|", probe.Users()), "user events: prompt, then steer");
                        string events = probe.ChatEvents();
                        int steerAt = events.IndexOf("\nuser use caps\\nplease", StringComparison.Ordinal);
                        TestAssert.True(steerAt > events.IndexOf("block ToolOutput", StringComparison.Ordinal), "steer after the tool output\n" + events);
                        TestAssert.True(steerAt < events.IndexOf("steered-final", StringComparison.Ordinal), "reply after the steer\n" + events);
                        TestAssert.Contains(cli.Stdout, "You: use caps\nplease", "shown like a prompt");
                    }
                }
            });

            TestRunner.Run("steer.tool_image_joins_steer", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall("fix_image", "call_1", "{}");
                    server.EnqueueContent("image-steered");
                    server.ReplyGate = gate;
                    Program.WriteFixtureTools(ws);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "fix_image", "");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        WaitForRequests(server, 1);
                        cli.WriteLine("look closer");
                        Thread.Sleep(300);
                        gate.Set();
                        TestAssert.True(Program.WaitStdoutContains(cli, "image-steered", 20000), "final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "one turn, two requests");
                        // The image joins the steer's message instead of making a second user message.
                        CoreTests.AssertImageAfterTool(bodies[1], "data:image/png;base64,QQ==");
                        JArray messages = Program.MessagesOf(bodies[1]);
                        JToken last = messages[messages.Count - 1];
                        TestAssert.Equal("tool", (string)messages[messages.Count - 2]["role"], "steer right after the tool result");
                        TestAssert.Contains(last.ToString(), "look closer", "steer text kept");
                    }
                }
            });

            TestRunner.Run("steer.after_reply_joined", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.FixedReply = "plain-reply";
                    server.ReplyGate = gate;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        WaitForRequests(server, 1);
                        cli.WriteLine("first steer");
                        cli.WriteLine("second steer");
                        Thread.Sleep(300);
                        gate.Set();

                        WaitForRequests(server, 2);
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "both steers in one request");
                        JArray messages = Program.MessagesOf(bodies[1]);
                        TestAssert.Equal("first steer\n\nsecond steer", (string)messages[messages.Count - 1]["content"], "joined into one message");
                        TestAssert.Equal("assistant", (string)messages[messages.Count - 2]["role"], "after the reply");
                        TestAssert.Equal("go", (string)messages[messages.Count - 3]["content"], "the prompt before it");
                        TestAssert.Equal("go|first steer\n\nsecond steer", string.Join("|", probe.Users()), "user events: prompt, then one steer");
                    }
                }
            });

            TestRunner.Run("steer.dropped_on_stop", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.FixedReply = "fresh-reply";
                    server.ReplyGate = gate;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        WaitForRequests(server, 1);
                        cli.WriteLine("never sent");
                        Thread.Sleep(300);

                        // What the GUI's Stop button does.
                        using (EventWaitHandle stop = EventWaitHandle.OpenExisting(ChatPipe.GetCancelEventName(cli.Id)))
                            stop.Set();
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Stopped]", 10000), "stopped");
                        gate.Set();

                        cli.WriteLine("fresh");
                        WaitForRequests(server, 2);
                        TestAssert.True(Program.WaitStdoutContains(cli, "fresh-reply", 20000), "next turn");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "the dropped steer never started a turn");
                        JArray messages = Program.MessagesOf(bodies[1]);
                        TestAssert.Equal("fresh", (string)messages[messages.Count - 1]["content"], "next prompt sent");
                        TestAssert.True(bodies[1].IndexOf("never sent", StringComparison.Ordinal) < 0, "steer dropped");
                        TestAssert.Equal("go|fresh", string.Join("|", probe.Users()), "user events: the prompts only");
                    }
                }
            });

            TestRunner.Run("steer.waits_behind_command", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueContent("second-reply");
                    server.ReplyGate = gate;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        WaitForRequests(server, 1);

                        // Sent during the turn: the message after the command must not jump it.
                        cli.WriteLine("/reasoning high");
                        cli.WriteLine("after command");
                        Thread.Sleep(300);
                        gate.Set();

                        TestAssert.True(Program.WaitStdoutContains(cli, "second-reply", 20000), "second reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "two requests");
                        JObject second = JObject.Parse(bodies[1]);
                        TestAssert.Equal("high", (string)second["reasoning_effort"], "the command ran first");
                        JArray messages = (JArray)second["messages"];
                        TestAssert.Equal("after command", (string)messages[messages.Count - 1]["content"], "then the message");
                        TestAssert.Equal("go|after command", string.Join("|", probe.Users()), "two prompts, no steer");
                    }
                }
            });

            TestRunner.Run("steer.approval_takes_only_yes_no", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall("fix_echo", "call_1", "{\"text\":\"hi\"}");
                    server.EnqueueContent("yes-no-final");
                    Program.WriteFixtureTools(ws);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "fix_echo", "fix_echo");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");

                        // Sent while the approval waits: rejected, not kept as a steer.
                        cli.WriteLine("do it differently");
                        TestAssert.True(Program.WaitStdoutContains(cli, "Please enter Y or N.", 10000), "asked again");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "yes-no-final", 20000), "final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "no extra request");
                        TestAssert.True(bodies[1].IndexOf("do it differently", StringComparison.Ordinal) < 0, "not sent to the model");
                        TestAssert.Equal("go", string.Join("|", probe.Users()), "user events: the prompt only");
                    }
                }
            });
        }

        private static void WaitForRequests(FakeOpenAiServer server, int count)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (server.ChatBodies.Count < count)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TestFailureException("expected " + count + " requests, got " + server.ChatBodies.Count);
                Thread.Sleep(25);
            }
        }
    }
}
