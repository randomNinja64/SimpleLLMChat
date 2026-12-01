using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Automation;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// Background tool calls in the GUI: a chat with a job running isn't closed for the
    /// open chats limit, and the turn its CLI starts for the result replies like any other.
    /// </summary>
    internal static class BackgroundJobTests
    {
        public static void Run()
        {
            TestRunner.Run("gui.background_job_turn", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall("fix_wait", "call_bg", "{\"run_in_background\":true}");
                    server.EnqueueContent("one-reply");
                    server.EnqueueContent("two-reply");
                    server.EnqueueContent("bg-reply");
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1", new Dictionary<string, string> { { "maxsessions", "2" } });
                    FixtureTools.Write(ws.Path);
                    File.AppendAllText(Program.DefaultModeIni(ws.Path), "\r\ntools=fix_wait\r\n");
                    string fixture = Path.Combine(ws.Path, "tools", "Fixture");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        // "one" starts a job and finishes its turn; the job keeps running.
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        gui.SendTurn("one", 60000);
                        TestAssert.True(gui.WaitForChatText("one-reply", 10000), "one replied");
                        TestAssert.True(gui.WaitForHistory("one*", 10000), "one saved: " + gui.ReadHistory());

                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("one", 10000), "new chat: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("two", 60000);
                        TestAssert.True(gui.WaitForHistory("two*|one", 10000), "two saved: " + gui.ReadHistory());

                        // A third chat: "one" was shown longest ago, but its job keeps it; "two" closes.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForCliCount(2, 10000), "back to two CLIs: " + gui.CountCliProcesses());
                        TestAssert.True(!File.Exists(Path.Combine(fixture, "waited.log")), "job still running");

                        // The job finishes: "one" replies to it out of sight, marked until shown.
                        File.WriteAllText(Path.Combine(fixture, "fix_wait.flag"), "");
                        TestAssert.True(gui.WaitForHistoryStatus("one", "New reply", 30000),
                            "one replied to the result: " + gui.ReadHistoryStatus("one"));

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(4, bodies.Count, "the result started a request of its own");
                        JArray messages = (JArray)JObject.Parse(bodies[3])["messages"];
                        TestAssert.Contains((string)messages[messages.Count - 1]["content"],
                            "[Background job 1 (fix_wait) finished]", "result sent");

                        gui.OpenHistory("one");
                        TestAssert.True(gui.WaitForChatText("bg-reply", 20000), "reply shown");
                        TestAssert.Contains(gui.ReadChatText(), "released", "result shown");
                        TestAssert.True(gui.WaitForHistoryStatus("one", "", 10000), "seen: " + gui.ReadHistoryStatus("one"));
                    }
                }
            });

            TestRunner.Run("gui.options_max_background_jobs", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageGuiWorkspace())
                {
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        AutomationElement options = gui.OpenOptions(10000);
                        GuiDriver.SelectTreeItem(options, "Tools");
                        TestAssert.Equal("4", GuiDriver.GetValue(options, "MaxBackgroundJobsTextBox"), "a missing setting shows its default");
                        GuiDriver.SetText(options, "MaxBackgroundJobsTextBox", "0");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, 10000), "Options closed");

                        string mode = File.ReadAllText(Program.DefaultModeIni(ws.Path));
                        TestAssert.Contains(mode, "maxbackgroundjobs=0", "saved to the mode");
                    }
                }
            });
        }
    }
}
