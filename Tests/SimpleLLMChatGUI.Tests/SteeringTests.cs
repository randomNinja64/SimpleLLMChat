using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// Typing while a reply runs: Send becomes Steer (Stop with nothing typed), and what is
    /// sent is shown as a "You:" turn once the CLI adds it to the reply.
    /// </summary>
    internal static class SteeringTests
    {
        public static void Run()
        {
            TestRunner.Run("gui.steer_during_reply", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.FixedReply = "steer-reply";
                    server.ReplyGate = gate;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.Submit("first");
                        WaitForRequests(server, 1);
                        TestAssert.True(gui.WaitForSendButton("Stop", 10000), "nothing typed: Stop, not " + gui.ReadSendButton());

                        gui.TypeInput("go left");
                        TestAssert.True(gui.WaitForSendButton("Steer", 10000), "text typed: Steer, not " + gui.ReadSendButton());
                        gui.Submit("go left");
                        TestAssert.Equal("", gui.ReadInput(), "input cleared");
                        TestAssert.True(gui.WaitForSendButton("Stop", 10000), "Stop again");
                        TestAssert.True(gui.ReadChatText().IndexOf("You: go left", StringComparison.Ordinal) < 0,
                            "not shown before the CLI takes it");

                        gate.Set();
                        gui.WaitForTurnComplete(60000);
                        TestAssert.True(gui.WaitForChatText("You: go left", 10000), "steer shown");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "one turn, two requests");
                        JArray messages = (JArray)JObject.Parse(bodies[1])["messages"];
                        TestAssert.Equal("go left", (string)messages[messages.Count - 1]["content"], "steer sent after the reply");

                        string chat = gui.ReadChatText();
                        int first = chat.IndexOf("steer-reply", StringComparison.Ordinal);
                        int steer = chat.IndexOf("You: go left", StringComparison.Ordinal);
                        int second = chat.IndexOf("steer-reply", first + 1, StringComparison.Ordinal);
                        TestAssert.True(chat.IndexOf("You: first", StringComparison.Ordinal) < first
                            && first < steer && steer < second, "first, reply, steer, reply:\n" + chat);
                        TestAssert.Equal("Send", gui.ReadSendButton(), "idle again");
                    }
                }
            });

            TestRunner.Run("gui.steer_dropped_on_stop", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.ReplyGate = gate;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    try
                    {
                        using (GuiDriver gui = new GuiDriver(ws.Path))
                        {
                            gui.WaitUntilReady(30000);
                            gui.Submit("first");
                            WaitForRequests(server, 1);
                            gui.Submit("never sent");
                            TestAssert.True(gui.WaitForSendButton("Stop", 10000), "Stop with the input empty");

                            gui.Submit("");   // nothing typed: Stop
                            gui.WaitForTurnComplete(30000);
                            Thread.Sleep(500);

                            TestAssert.Equal(1, server.ChatBodies.Count, "the dropped steer started nothing");
                            TestAssert.True(gui.ReadChatText().IndexOf("never sent", StringComparison.Ordinal) < 0, "not shown");
                            TestAssert.Equal("", gui.ReadInput(), "not put back");
                        }
                    }
                    finally
                    {
                        gate.Set();
                    }
                }
            });

            // A steer sent after the CLI's last look at the turn (here while it names the
            // chat) becomes its next prompt: shown and replied to all the same.
            TestRunner.Run("gui.steer_after_turn_end", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                using (ManualResetEventSlim titleGate = new ManualResetEventSlim(false))
                {
                    server.StreamDelayMs = 0;
                    server.FixedReply = "late-reply";
                    server.TitleReply = "Late Chat";
                    server.TitleGate = titleGate;
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    try
                    {
                        using (GuiDriver gui = new GuiDriver(ws.Path))
                        {
                            gui.WaitUntilReady(30000);
                            gui.Submit("first");

                            // The reply is done; the CLI waits on the title, still before its prompt.
                            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                            while (server.TitleBodies.Count == 0 && DateTime.UtcNow < deadline)
                                Thread.Sleep(25);
                            TestAssert.True(server.TitleBodies.Count > 0, "title requested");
                            TestAssert.True(gui.IsGenerating(), "still replying until the CLI is ready");

                            gui.Submit("late steer");
                            Thread.Sleep(300);
                            titleGate.Set();

                            WaitForRequests(server, 2);
                            TestAssert.True(gui.WaitForChatText("You: late steer", 10000), "shown");
                            gui.WaitForTurnComplete(60000);
                            TestAssert.True(gui.WaitForSendButton("Send", 10000), "idle again: " + gui.ReadSendButton());

                            List<string> bodies = server.ChatBodies;
                            TestAssert.Equal(2, bodies.Count, "sent as the next prompt");
                            JArray messages = (JArray)JObject.Parse(bodies[1])["messages"];
                            TestAssert.Equal("late steer", (string)messages[messages.Count - 1]["content"], "its text");

                            string chat = gui.ReadChatText();
                            int first = chat.IndexOf("late-reply", StringComparison.Ordinal);
                            int steer = chat.IndexOf("You: late steer", StringComparison.Ordinal);
                            int second = chat.IndexOf("late-reply", first + 1, StringComparison.Ordinal);
                            TestAssert.True(first < steer && steer < second, "reply, steer, reply:\n" + chat);
                        }
                    }
                    finally
                    {
                        titleGate.Set();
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
