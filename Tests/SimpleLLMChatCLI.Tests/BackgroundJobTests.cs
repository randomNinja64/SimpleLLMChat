using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// Tool calls run in the background (run_in_background): the call's result says the job
    /// started, and the job's own result comes later as a user message at the next safe
    /// point, as steering does. The fixture's fix_wait (backgroundable) and fix_hold
    /// (foreground) finish when the test creates their flag file, so each test decides
    /// when a job ends.
    /// </summary>
    internal static class BackgroundJobTests
    {
        private const string Background = "{\"run_in_background\":true}";

        public static void Run()
        {
            TestRunner.Run("bg.results_after_tool_batch", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                {
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueToolCall("fix_wait", "call_2", Background);
                    server.EnqueueToolCall("fix_hold", "call_3", "{}");
                    server.EnqueueContent("bg-final");

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        // fix_hold holds the turn while both jobs finish.
                        server.WaitForChatRequests(3);
                        Release(ws, "fix_wait");
                        WaitForWaited(ws, "fix_wait", 2);
                        Thread.Sleep(300);
                        Release(ws, "fix_hold");

                        TestAssert.True(Program.WaitStdoutContains(cli, "bg-final", 20000), "final reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(4, bodies.Count, "one turn, four requests");
                    TestAssert.Contains(LastToolContent(bodies[1]),
                        "Started in the background as job 1. Output will be sent when it finishes.", "job 1 started");
                    TestAssert.Contains(LastToolContent(bodies[2]), "job 2.", "job 2 started");

                    JArray messages = Program.MessagesOf(bodies[3]);
                    JToken last = messages[messages.Count - 1];
                    TestAssert.Equal("user", (string)last["role"], "results come as a user message");
                    TestAssert.Equal("tool", (string)messages[messages.Count - 2]["role"], "after the batch's result");
                    string text = ((string)last["content"]).Replace("\r\n", "\n");
                    TestAssert.Contains(text, "[Background job 1 (fix_wait) finished]\nCommand: fix_wait\nExit Code: 0\nOutput:\nreleased",
                        "job 1's result");
                    TestAssert.Contains(text, "[Background job 2 (fix_wait) finished]", "job 2's result, same message");
                }
            });

            TestRunner.Run("bg.limit_refused", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                {
                    Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxbackgroundjobs=1\r\n");
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueToolCall("fix_wait", "call_2", Background);
                    server.EnqueueContent("limit-final");

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        TestAssert.True(Program.WaitStdoutContains(cli, "limit-final", 20000), "final reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(3, bodies.Count, "three requests");
                    TestAssert.Contains(LastToolContent(bodies[1]), "job 1.", "first started");
                    TestAssert.Contains(LastToolContent(bodies[2]),
                        "Exit Code: -1\nOutput:\nerror: background job limit (1) reached.", "second refused");

                    // Exiting killed the job: released now, it never finishes.
                    Release(ws, "fix_wait");
                    Thread.Sleep(2500);
                    TestAssert.Equal(0, WaitedCount(ws, "fix_wait"), "job killed on exit");
                }
            });

            TestRunner.Run("bg.stop_kills_and_notes", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueToolCall("fix_hold", "call_2", "{}");
                    server.FixedReply = "after-stop";

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        // While fix_hold runs, hold the next reply so the turn can be stopped
                        // mid-request. Its call shown means the reply that asked for it is done.
                        TestAssert.True(Program.WaitStdoutContains(cli, "[tool call] fix_hold", 20000), "fix_hold called");
                        server.ReplyGate = gate;
                        Release(ws, "fix_hold");
                        server.WaitForChatRequests(3);

                        using (EventWaitHandle stop = EventWaitHandle.OpenExisting(ChatPipe.GetCancelEventName(cli.Id)))
                            stop.Set();
                        bool stopped = Program.WaitStdoutContains(cli, "[Stopped]", 10000);
                        gate.Set();
                        if (!stopped)
                        {
                            bool afterReply = Program.WaitStdoutContains(cli, "[Stopped]", 2000);
                            throw new TestFailureException("Stop timed out with the reply held. Stopped after release: "
                                + afterReply + "\nstdout: " + cli.Stdout + "\nstderr: " + cli.Stderr);
                        }

                        cli.WriteLine("again");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-stop", 20000), "next turn");

                        // Stop killed the job: released now, it never finishes.
                        Release(ws, "fix_wait");
                        Thread.Sleep(2500);
                        TestAssert.Equal(0, WaitedCount(ws, "fix_wait"), "job killed by Stop");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(4, bodies.Count, "four requests");
                    string started = null;
                    foreach (JToken m in Program.MessagesOf(bodies[3]))
                    {
                        string content = (string)m["content"] ?? "";
                        if ((string)m["role"] == "tool" && content.Contains("job 1."))
                            started = content;
                    }
                    TestAssert.True(started != null, "the started result is still there");
                    TestAssert.True(started.EndsWith("Output will be sent when it finishes. [Job stopped.]"),
                        "noted as stopped: " + started);
                    TestAssert.True(bodies[3].IndexOf("[Background job ", StringComparison.Ordinal) < 0, "no result delivered");
                }
            });

            // A result that finished but wasn't delivered yet is dropped by Stop: no turn starts for it.
            TestRunner.Run("bg.stop_drops_finished_result", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueToolCall("fix_hold", "call_2", "{}");
                    server.FixedReply = "after-stop";

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        TestAssert.True(Program.WaitStdoutContains(cli, "[tool call] fix_hold", 20000), "fix_hold called");
                        server.ReplyGate = gate;
                        Release(ws, "fix_hold");
                        server.WaitForChatRequests(3);

                        // The job finishes while the reply is held: its result waits for the turn.
                        Release(ws, "fix_wait");
                        WaitForWaited(ws, "fix_wait", 1);
                        Thread.Sleep(500);

                        using (EventWaitHandle stop = EventWaitHandle.OpenExisting(ChatPipe.GetCancelEventName(cli.Id)))
                            stop.Set();
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Stopped]", 10000), "stopped");
                        gate.Set();

                        Thread.Sleep(2500);
                        TestAssert.Equal(3, server.ChatBodies.Count, "no turn started for the dropped result");

                        cli.WriteLine("again");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-stop", 20000), "next turn");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(4, bodies.Count, "four requests");
                    TestAssert.True(bodies[3].IndexOf("[Background job ", StringComparison.Ordinal) < 0, "result never delivered");
                    TestAssert.True(bodies[3].IndexOf("Output will be sent when it finishes. [Job stopped.]", StringComparison.Ordinal) >= 0,
                        "its job noted as stopped");
                }
            });

            TestRunner.Run("bg.clear_restarts_jobs", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                {
                    Program.AppendCliIni(ws.Path, "[Tools]\r\nmaxbackgroundjobs=1\r\n");
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueContent("first-done");
                    server.EnqueueToolCall("fix_wait", "call_2", Background);
                    server.EnqueueContent("second-done");

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        TestAssert.True(Program.WaitStdoutContains(cli, "first-done", 20000), "first chat");
                        cli.WriteLine("/clear");
                        cli.WriteLine("again");
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-done", 20000), "second chat");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(4, bodies.Count, "four requests");
                    // The first job was killed, so the limit of 1 has room, and numbering starts over.
                    TestAssert.Contains(LastToolContent(bodies[3]), "Started in the background as job 1.", "new chat's job");
                }
            });

            TestRunner.Run("bg.idle_result_starts_turn", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                {
                    server.EnqueueToolCall("fix_wait", "call_1", Background);
                    server.EnqueueContent("waiting");
                    server.EnqueueContent("idle-reply");

                    using (CliProcess cli = Start(ws))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("go");
                        TestAssert.True(Program.WaitStdoutContains(cli, "waiting", 20000), "first turn done");
                        Thread.Sleep(300);

                        // The chat is idle: the job finishing starts a turn by itself.
                        Release(ws, "fix_wait");
                        TestAssert.True(Program.WaitStdoutContains(cli, "idle-reply", 20000), "the result started a turn");
                        TestAssert.True(probe.WaitForSessions(2, 10000), "saved after it");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(3, bodies.Count, "three requests");
                        JArray messages = Program.MessagesOf(bodies[2]);
                        TestAssert.Equal("assistant", (string)messages[messages.Count - 2]["role"], "after the first reply");
                        JToken last = messages[messages.Count - 1];
                        TestAssert.Equal("user", (string)last["role"], "the results are the turn's message");
                        TestAssert.Contains(((string)last["content"]).Replace("\r\n", "\n"),
                            "[Background job 1 (fix_wait) finished]\nCommand: fix_wait\nExit Code: 0\nOutput:\nreleased", "job 1's result");

                        // Front ends hear of the turn first, then see the result and the reply.
                        string events = probe.ChatEvents();
                        int turn = events.IndexOf("\nbackgroundturn", StringComparison.Ordinal);
                        TestAssert.True(turn > 0, "backgroundturn event: " + events);
                        TestAssert.True(events.IndexOf("[Background job 1", turn, StringComparison.Ordinal) > turn, "result after it");
                        TestAssert.True(events.IndexOf("idle-reply", turn, StringComparison.Ordinal) > turn, "reply after it");
                        TestAssert.Equal("go", string.Join("|", probe.Users()), "no user event for the results");

                        List<string> sessions = probe.Sessions();
                        TestAssert.Contains(File.ReadAllText(sessions[sessions.Count - 1]), "idle-reply", "saved with the reply");
                    }
                }
            });

            TestRunner.Run("bg.one_image_per_delivery", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Setup(server))
                {
                    server.EnqueueToolCall("fix_wait_image", "call_1", Background);
                    server.EnqueueToolCall("fix_wait_image", "call_2", Background);
                    server.EnqueueToolCall("fix_hold", "call_3", "{}");
                    server.EnqueueContent("image-one");
                    server.EnqueueContent("image-two");

                    using (CliProcess cli = Start(ws))
                    {
                        cli.WriteLine("go");
                        server.WaitForChatRequests(3);
                        Release(ws, "fix_wait_image");
                        WaitForWaited(ws, "fix_wait_image", 2);
                        Thread.Sleep(300);
                        Release(ws, "fix_hold");

                        TestAssert.True(Program.WaitStdoutContains(cli, "image-two", 20000), "final reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }

                    List<string> bodies = server.ChatBodies;
                    TestAssert.Equal(5, bodies.Count, "the second image needed its own delivery");

                    // Both jobs share a release signal. Either can finish first.
                    var pending = new List<int> { 1, 2 };
                    for (int i = 3; i <= 4; i++)
                    {
                        JToken delivery = LastMessage(bodies[i]);
                        TestAssert.Equal("user", (string)delivery["role"], "delivery " + i);
                        var parts = (JArray)delivery["content"];
                        TestAssert.Equal(2, parts.Count, "one result and one image");
                        string message = (string)parts[0]["text"];
                        int job = message.Contains("[Background job 1 ") ? 1 : 2;
                        TestAssert.Contains(message, "[Background job " + job + " (fix_wait_image) finished]", "completion");
                        TestAssert.True(!message.Contains("[Background job " + (3 - job) + " "), message);
                        TestAssert.True(pending.Remove(job), "duplicate delivery " + job);
                        TestAssert.Equal("data:image/png;base64,QQ==", (string)parts[1]["image_url"]["url"], "image");
                    }
                }
            });
        }

        private static JToken LastMessage(string body)
        {
            JArray messages = Program.MessagesOf(body);
            return messages[messages.Count - 1];
        }

        private static TempWorkspace Setup(FakeOpenAiServer server)
        {
            return Program.FixtureCli(server, "fix_wait,fix_hold,fix_wait_image");
        }

        private static CliProcess Start(TempWorkspace ws)
        {
            return new CliProcess(Program.CliExe(ws), "--no-banners", ws.Path);
        }

        private static string FixtureDir(TempWorkspace ws)
        {
            return Path.Combine(ws.Path, "tools", "Fixture");
        }

        /// <summary>Lets every running call of <paramref name="tool"/> finish.</summary>
        private static void Release(TempWorkspace ws, string tool)
        {
            File.WriteAllText(Path.Combine(FixtureDir(ws), tool + ".flag"), "");
        }

        /// <summary>How many calls of <paramref name="tool"/> have finished.</summary>
        private static int WaitedCount(TempWorkspace ws, string tool)
        {
            string log = Path.Combine(FixtureDir(ws), "waited.log");
            if (!File.Exists(log))
                return 0;
            int count = 0;
            foreach (string line in File.ReadAllLines(log))
            {
                if (line.Trim() == tool)
                    count++;
            }
            return count;
        }

        /// <summary><see cref="WaitedCount"/>, or -1 while a fixture call is appending to the log.</summary>
        private static int WaitedCountWhenReadable(TempWorkspace ws, string tool)
        {
            try
            {
                return WaitedCount(ws, tool);
            }
            catch (IOException)
            {
                return -1;
            }
        }

        private static void WaitForWaited(TempWorkspace ws, string tool, int count)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (WaitedCountWhenReadable(ws, tool) < count)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TestFailureException("expected " + count + " finished " + tool + " calls");
                Thread.Sleep(50);
            }
        }

        /// <summary>The newest tool message in a request, with line breaks as \n.</summary>
        private static string LastToolContent(string body)
        {
            string found = null;
            foreach (JToken m in Program.MessagesOf(body))
            {
                if ((string)m["role"] == "tool")
                    found = ((string)m["content"]).Replace("\r\n", "\n");
            }
            if (found == null)
                throw new TestFailureException("no tool message in the request");
            return found;
        }
    }
}
