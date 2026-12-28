using Newtonsoft.Json.Linq;
using SimpleLLMChatGUI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SimpleLLMChatGUI.Tests
{
    internal static class Program
    {
        static int Main(string[] args)
        {
            // Copied beside the GUI as schtasks.exe: stand in for Task Scheduler.
            if (FakeSchtasks.IsRunningAsFake())
                return FakeSchtasks.Run(args);

            // In-process code uses the test folder, never %APPDATA%.
            AppPaths.DataDirectoryOverride = AppDomain.CurrentDomain.BaseDirectory;
            return SuiteMain.Run("SimpleLLMChatGUI", args, Run);
        }

        static void Run()
        {
            // Only the XP schtasks options stay in-process (see SchedulerTests).
            SchedulerTests.Run();
            // Markdown rendering, in-process.
            MarkdownTests.Run();
            // Options, Tasks, the sidebar, the approval dialog and the model list, driven through the GUI.
            GuiLogicTests.Run();
            ImageViewerTests.Run();
            SteeringTests.Run();
            BackgroundJobTests.Run();

            TestRunner.Run("gui.model_you_line_kept", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("dialogue:\n\nYou: from-model");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("hello", 60000);

                        TestAssert.True(gui.WaitForChatText("from-model", 10000), "reply shown");
                        string chat = gui.ReadChatText();
                        TestAssert.Contains(chat, "You: hello", "user turn");
                        TestAssert.Contains(chat, "You: from-model", "model's You: line kept");
                    }
                }
            });

            TestRunner.Run("gui.history_sidebar", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueContent("second-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        TestAssert.True(gui.WaitForHistory("", 10000), "a new chat isn't listed before a message");

                        // Saved after the turn; the open chat is listed and marked.
                        gui.SendTurn("first chat", 60000);
                        TestAssert.True(gui.WaitForHistory("first chat*", 10000),
                            "first chat listed as current: " + gui.ReadHistory());

                        // New Chat: not listed until a message is sent; the first chat keeps running.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("first chat", 10000),
                            "first chat no longer current: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);

                        // New Chat on a new chat does nothing.
                        gui.NewChat();
                        System.Threading.Thread.Sleep(500);
                        TestAssert.Equal("first chat", gui.ReadHistory(), "still listed alone");
                        TestAssert.Equal(2, gui.CountCliProcesses(), "no third chat");

                        gui.SendTurn("second chat", 60000);
                        TestAssert.True(gui.WaitForHistory("second chat*|first chat", 10000),
                            "newest first, new chat current: " + gui.ReadHistory());

                        // Back to the first chat: still running, shown as it was.
                        gui.OpenHistory("first chat");
                        TestAssert.True(gui.WaitForHistory("second chat|first chat*", 10000),
                            "first chat current: " + gui.ReadHistory());
                        string chat = gui.ReadChatText();
                        TestAssert.Contains(chat, "first-reply", "its turns");
                        TestAssert.True(chat.IndexOf("second-reply", StringComparison.Ordinal) < 0, "not the other chat's");
                        TestAssert.Equal(2, gui.CountCliProcesses(), "one CLI per chat");
                    }

                    // A new window lists the chats saved before it, none of them running: read from
                    // the folder the CLI saves in (started in the app folder, the profile's workspace).
                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        TestAssert.True(gui.WaitForHistory("second chat|first chat", 10000),
                            "saved chats listed: " + gui.ReadHistory());
                        gui.OpenHistory("first chat");
                        TestAssert.True(gui.WaitForChatText("first-reply", 20000), "opened from its file");
                    }
                }
            });

            // A reply keeps going while another chat is shown; each chat keeps its own draft.
            TestRunner.Run("gui.switch_while_replying", () =>
            {
                using (var gate = new System.Threading.ManualResetEventSlim(false))
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    string reply = new string('x', 480);
                    server.ReplyGate = gate;
                    server.EnqueueContent(reply);
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        gui.Submit("long one");
                        Stopwatch sw = Stopwatch.StartNew();
                        while (!gui.IsGenerating() && sw.ElapsedMilliseconds < 10000)
                            System.Threading.Thread.Sleep(50);
                        TestAssert.True(gui.IsGenerating(), "generating");

                        // New Chat mid-reply: the replying chat is listed under the title its CLI reported;
                        // the new one isn't, until a message is sent.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("long one", 10000), "replying chat listed: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        TestAssert.True(!gui.IsGenerating(), "the new chat isn't replying");
                        gui.TypeInput("draft in new chat");

                        // The file can be saved before the sidebar has processed the reply.
                        gate.Set();
                        TestAssert.True(WaitForChatFile(ws.Path, reply, 30000), "reply saved in the background");
                        TestAssert.True(gui.WaitForHistoryStatus("long one", "New reply", 10000),
                            "background reply ready: " + gui.ReadHistoryStatus("long one"));

                        gui.OpenHistory("long one");
                        TestAssert.True(gui.WaitForHistory("long one*", 10000), "long one current: " + gui.ReadHistory());
                        TestAssert.True(gui.WaitForChatText(reply, 10000), "its whole reply shown");
                        TestAssert.Equal("", gui.ReadInput(), "its own input");

                        // New Chat goes back to the unlisted new chat, draft and all.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("long one", 10000), "long one no longer current: " + gui.ReadHistory());
                        TestAssert.Equal("draft in new chat", gui.ReadInput(), "draft kept");
                        TestAssert.Equal(2, gui.CountCliProcesses(), "the same new chat, not another");
                    }
                }
            });

            // With history off nothing is saved, but running chats are listed under the
            // titles their CLIs report: the model's, else the first message.
            TestRunner.Run("gui.history_off_titles", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("one-reply");
                    server.EnqueueContent("two-reply");
                    server.TitleReply = "Model Title";
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1", new Dictionary<string, string> { { "chathistorylimit", "0" } });

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        TestAssert.True(gui.WaitForHistory("", 10000), "a new chat isn't listed: " + gui.ReadHistory());

                        gui.SendTurn("first question", 60000);
                        TestAssert.True(gui.WaitForHistory("Model Title*", 10000), "the model's title: " + gui.ReadHistory());

                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("Model Title", 10000), "new chat not listed yet: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        server.TitleReply = null;   // An empty answer: the first message stays the title.
                        gui.SendTurn("second question", 60000);
                        TestAssert.True(gui.WaitForHistory("second question*|Model Title", 10000),
                            "the first-message title: " + gui.ReadHistory());
                        TestAssert.True(!Directory.Exists(Path.Combine(ws.Path, "chats")), "nothing saved");
                    }
                }
            });

            // Beyond the concurrent sessions limit, idle chats close: a hidden new chat first, then
            // the least recently shown; never one replying. A closed chat's unseen reply stays marked.
            TestRunner.Run("gui.session_limit", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("one-reply");
                    server.EnqueueContent("two-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1", new Dictionary<string, string> { { "maxsessions", "2" } });

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        gui.SendTurn("one", 60000);
                        TestAssert.True(gui.WaitForHistory("one*", 10000), "one saved: " + gui.ReadHistory());

                        // "two" replies, held back.
                        System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
                        server.ReplyGate = gate;
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("one", 10000), "new chat: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        gui.Submit("two");
                        TestAssert.True(gui.WaitForHistoryStatus("two", "Replying", 10000), "two replying: " + gui.ReadHistory());

                        // A third chat: the idle "one" closes, the replying "two" doesn't.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("two|one", 10000), "both listed: " + gui.ReadHistory());
                        TestAssert.True(gui.WaitForCliCount(2, 10000), "back to two CLIs: " + gui.CountCliProcesses());
                        TestAssert.Equal("Replying", gui.ReadHistoryStatus("two"), "two still running");

                        // Opening "one" again closes the hidden new chat first.
                        gui.OpenHistory("one");
                        TestAssert.True(gui.WaitForHistory("two|one*", 10000), "one open: " + gui.ReadHistory());
                        TestAssert.True(gui.WaitForChatText("one-reply", 20000), "one loaded");
                        TestAssert.True(gui.WaitForCliCount(2, 10000), "new chat closed: " + gui.CountCliProcesses());

                        // "two" finishes unseen; a new chat then closes it (shown longest ago), still marked.
                        gate.Set();
                        TestAssert.True(gui.WaitForHistoryStatus("two", "New reply", 20000), "two unseen: " + gui.ReadHistoryStatus("two"));
                        gui.NewChat();
                        TestAssert.True(gui.WaitForCliCount(2, 10000), "two closed: " + gui.CountCliProcesses());
                        TestAssert.True(gui.WaitForHistoryStatus("two", "New reply", 10000), "still marked once closed: " + gui.ReadHistoryStatus("two"));

                        gui.OpenHistory("two");
                        TestAssert.True(gui.WaitForChatText("two-reply", 20000), "two reopened from its file");
                        TestAssert.True(gui.WaitForHistoryStatus("two", "", 10000), "seen: " + gui.ReadHistoryStatus("two"));
                    }
                }
            });

            // Closing while a chat replies asks first; No keeps the window open.
            TestRunner.Run("gui.close_warning", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
                    server.StreamDelayMs = 0;
                    server.ReplyGate = gate;
                    server.EnqueueContent("late-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    try
                    {
                        using (GuiDriver gui = new GuiDriver(ws.Path))
                        {
                            gui.WaitUntilReady(30000);
                            gui.Submit("still going");
                            Stopwatch sw = Stopwatch.StartNew();
                            while (!gui.IsGenerating() && sw.ElapsedMilliseconds < 10000)
                                System.Threading.Thread.Sleep(50);
                            TestAssert.True(gui.IsGenerating(), "replying");

                            gui.RequestClose();
                            GuiDriver.Click(gui.WaitForDialog("Generation in Progress", 10000), "No");
                            TestAssert.True(!gui.GuiProcess.WaitForExit(1000), "No keeps it open");

                            gui.RequestClose();
                            GuiDriver.Click(gui.WaitForDialog("Generation in Progress", 10000), "Yes");
                            TestAssert.True(gui.GuiProcess.WaitForExit(10000), "Yes closes it");
                        }
                    }
                    finally
                    {
                        gate.Set();
                    }
                }
            });

            // A CLI that exits mid-reply ends the reply: the sidebar stops showing it replying,
            // the chat says so, Send restarts it, and closing doesn't warn.
            TestRunner.Run("gui.cli_exit_mid_reply", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
                    server.StreamDelayMs = 0;
                    server.ReplyGate = gate;
                    // One for the killed CLI's request (still held), one for the restarted CLI's.
                    server.EnqueueContent("after-restart");
                    server.EnqueueContent("after-restart");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    try
                    {
                        using (GuiDriver gui = new GuiDriver(ws.Path))
                        {
                            gui.WaitUntilReady(30000);
                            gui.ToggleHistory();
                            gui.Submit("doomed");
                            TestAssert.True(gui.WaitForHistoryStatus("doomed", "Replying", 10000), "replying: " + gui.ReadHistory());

                            gui.FindCliProcess().Kill();
                            TestAssert.True(gui.WaitForHistoryStatus("doomed", "", 10000), "not replying: " + gui.ReadHistoryStatus("doomed"));
                            TestAssert.True(!gui.IsGenerating(), "input back");
                            TestAssert.True(gui.WaitForChatText("stopped unexpectedly", 10000), "told: " + gui.ReadChatText());

                            // Send restarts it, keeping what was typed; the next Send sends it.
                            gate.Set();
                            gui.Submit("again");
                            TestAssert.True(gui.WaitForCliCount(1, 10000), "restarted: " + gui.CountCliProcesses());
                            gui.WaitUntilReady(30000);
                            TestAssert.Equal("again", gui.ReadInput(), "draft kept");
                            gui.SendTurn("again", 60000);
                            TestAssert.True(gui.WaitForChatText("after-restart", 20000), "replied: " + gui.ReadChatText());

                            gui.RequestClose();
                            TestAssert.True(gui.GuiProcess.WaitForExit(10000), "closes without asking");
                        }
                    }
                    finally
                    {
                        gate.Set();
                    }
                }
            });

            TestRunner.Run("gui.mode_dropdown_and_last_used", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("research-reply");
                    server.EnqueueContent("default-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    WriteResearchMode(ws.Path);
                    // Last used, as typed by hand: matched ignoring case.
                    File.WriteAllText(Path.Combine(ws.Path, "layout.ini"), "mode=research\r\n");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        TestAssert.Equal("Default|Research", gui.ReadModes(), "Default first");
                        TestAssert.Equal("Research", gui.ReadMode(), "starts in the mode last used");

                        gui.SendTurn("one", 60000);
                        TestAssert.Equal("research-model", RequestModel(server, 0), "CLI started in it");

                        gui.SelectMode("Default");
                        gui.SendTurn("two", 60000);
                        TestAssert.Equal("test-model", RequestModel(server, 1), "switched when idle");
                        TestAssert.True(WaitForFileContains(Path.Combine(ws.Path, "layout.ini"), "mode=Default", 10000),
                            "last used saved");
                    }
                }
            });

            TestRunner.Run("gui.mode_switch_held_until_reply_ends", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 100;   // 30 chunks: about 3 seconds of generating.
                    server.EnqueueContent(new string('x', 480));
                    server.EnqueueContent("after-switch");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    WriteResearchMode(ws.Path);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        TestAssert.Equal("Default", gui.ReadMode(), "Default without a last-used mode");

                        gui.Submit("long one");
                        Stopwatch sw = Stopwatch.StartNew();
                        while (!gui.IsGenerating() && sw.ElapsedMilliseconds < 10000)
                            System.Threading.Thread.Sleep(50);
                        TestAssert.True(gui.IsGenerating(), "generating");

                        gui.SelectMode("Research");
                        TestAssert.Equal("Research", gui.ReadMode(), "the pick is shown right away");
                        gui.WaitForTurnComplete(60000);
                        TestAssert.Equal("test-model", RequestModel(server, 0), "the reply in progress kept its mode");

                        server.StreamDelayMs = 0;
                        gui.SendTurn("next", 60000);
                        TestAssert.Equal("research-model", RequestModel(server, 1), "applied once the reply ended");
                        TestAssert.Equal("Research", gui.ReadMode(), "still shown");
                    }
                }
            });

            // Saved disabled, so nothing is registered with Task Scheduler.
            TestRunner.Run("gui.scheduled_tasks_window", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("nightly-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    string tasks = Path.Combine(ws.Path, "tasks");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        System.Windows.Automation.AutomationElement window = gui.OpenTasks(10000);

                        GuiDriver.Click(window, "NewTaskButton");
                        System.Windows.Automation.AutomationElement prompt = gui.WaitForDialog("New Task", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Nightly");
                        GuiDriver.Click(prompt, "modeNameOk");
                        string ini = Path.Combine(tasks, "Nightly", "task.ini");
                        TestAssert.True(WaitForFileContains(ini, "mode=Default", 10000), "created in Default");

                        GuiDriver.SetChecked(window, "taskEnabled", false);
                        GuiDriver.SetText(window, "taskPrompt", "Summarize the day");
                        GuiDriver.SetText(window, "taskInterval", "2");
                        GuiDriver.Click(window, "taskSave");
                        TestAssert.True(WaitForFileContains(ini, "prompt=\"Summarize the day\"", 10000), "saved");
                        string saved = File.ReadAllText(ini);
                        TestAssert.True(saved.Contains("enabled=0") && saved.Contains("interval=2"), "settings saved: " + saved);

                        GuiDriver.Click(window, "taskRunNow");
                        TestAssert.True(WaitForFileContains(Path.Combine(tasks, "Nightly", "lastrun.ini"), "result=Completed", 30000),
                            "Run Now ran it");
                        TestAssert.Contains(File.ReadAllText(Path.Combine(tasks, "Nightly", "responses.txt")), "nightly-reply", "output written");

                        GuiDriver.Click(window, "taskRename");
                        prompt = gui.WaitForDialog("Rename Task", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Weekly");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(WaitForFileContains(Path.Combine(tasks, "Weekly", "task.ini"), "Summarize the day", 10000), "renamed");
                        TestAssert.True(!Directory.Exists(Path.Combine(tasks, "Nightly")), "old folder gone");

                        GuiDriver.Click(window, "taskDelete");
                        GuiDriver.Click(gui.WaitForDialog("Delete Task", 10000), "Yes");
                        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                        while (Directory.Exists(Path.Combine(tasks, "Weekly")) && DateTime.UtcNow < deadline)
                            System.Threading.Thread.Sleep(100);
                        TestAssert.True(!Directory.Exists(Path.Combine(tasks, "Weekly")), "deleted");
                    }
                }
            });

            TestRunner.Run("gui.options_provider_setup_chatgpt", () =>
            {
                using (TempWorkspace ws = PackageGuiWorkspace())
                using (GuiDriver gui = new GuiDriver(ws.Path))
                {
                    var setup = gui.WaitForDialog("SimpleLLMChat Setup", 10000);
                    GuiDriver.SetText(setup, "ProviderNameBox", "Personal");
                    GuiDriver.SelectComboItem(setup, "ProviderKind", "ChatGPT Account (Plus/Pro)");
                    for (int i = 0; i < 4; i++)
                        GuiDriver.Click(setup, "NextButton");
                    TestAssert.True(GuiDriver.ComboSelection(setup, "EmbeddingsProviderBox") == null,
                        "ChatGPT account must not be selected for embeddings");
                }
            });

            TestRunner.Run("gui.options_provider_setup", () =>
            {
                using (TempWorkspace ws = PackageGuiWorkspace())
                using (GuiDriver gui = new GuiDriver(ws.Path))
                {
                    var setup = gui.WaitForDialog("SimpleLLMChat Setup", 10000);
                    GuiDriver.SetText(setup, "ProviderNameBox", "First");
                    GuiDriver.SetText(setup, "ServerTextBox", "http://127.0.0.1:1/v1");
                    GuiDriver.Click(setup, "NextButton");
                    TestAssert.Equal("First", GuiDriver.ComboSelection(setup, "ProviderBox"), "Default uses first provider");
                    // Default, Chats, Appearance, RAG, then Default's RAG page (no tools installed).
                    for (int i = 0; i < 5; i++)
                        GuiDriver.Click(setup, "NextButton");
                    TestAssert.True(GuiDriver.WaitForClosed(setup, 10000), "setup finished");
                    TestAssert.Contains(File.ReadAllText(ws.Combine("globalsettings.ini")), "provider.First.llmserver=http://127.0.0.1:1/v1", "provider saved");
                    TestAssert.Contains(File.ReadAllText(DefaultModeIni(ws.Path)), "provider=First", "selection saved");
                }
            });

            TestRunner.Run("gui.options_provider_saved_chatgpt", () =>
            {
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    WriteGuiIni(ws.Path, OAuthChatGPT.Resource, new Dictionary<string, string> { { "provider.Local.type", "chatgpt" } });
                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        var options = gui.OpenOptions(10000);
                        GuiDriver.SelectTreeItem(options, "Providers");
                        TestAssert.True(GuiDriver.IsShown(options, "AccountButton"), "saved account controls visible");
                        TestAssert.True(!GuiDriver.IsShown(options, "ServerTextBox") && !GuiDriver.IsShown(options, "ApiKeyPasswordBox"), "endpoint fields hidden");
                        GuiDriver.SelectComboItem(options, "ProviderKind", "OpenAI-compatible Responses");
                        TestAssert.True(GuiDriver.IsShown(options, "ServerTextBox"), "endpoint restored");
                        GuiDriver.SelectComboItem(options, "ProviderKind", "ChatGPT Account (Plus/Pro)");
                        TestAssert.True(GuiDriver.IsShown(options, "AccountButton"), "account restored");
                    }
                }
            });

            TestRunner.Run("gui.options_providers", () =>
            {
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    WriteGuiIni(ws.Path, "http://127.0.0.1:1/v1");
                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        var options = gui.OpenOptions(10000);
                        GuiDriver.SelectTreeItem(options, "Providers");
                        GuiDriver.Click(options, "ProviderAdd");
                        var prompt = gui.WaitForDialog("Add Provider", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Second");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(GuiDriver.WaitForClosed(prompt, 10000), "provider added");
                        GuiDriver.SetText(options, "ServerTextBox", "http://127.0.0.1:2/v1");
                        GuiDriver.SelectTreeItem(options, "Default");
                        GuiDriver.SelectComboItem(options, "ProviderBox", "Second");
                        GuiDriver.Click(options, "AddModeButton");
                        prompt = gui.WaitForDialog("Add Mode", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Writer");
                        GuiDriver.Click(prompt, "modeNameOk");
                        string writer = ws.Combine("modes", "Writer", "mode.ini");
                        TestAssert.True(WaitForFileContains(writer, "provider=Second", 10000), "copied current Default");
                        GuiDriver.SelectTreeItem(options, "Default");
                        GuiDriver.SelectComboItem(options, "ProviderBox", "Local");
                        GuiDriver.Click(options, "ApplyButton");
                        string global = ws.Combine("globalsettings.ini");
                        TestAssert.True(WaitForFileContains(global, "provider.Second.llmserver=http://127.0.0.1:2/v1", 10000), "saved second");
                        TestAssert.Contains(File.ReadAllText(global), "provider.Local.apikey=test-key", "first key preserved");
                        GuiDriver.SelectTreeItem(options, "Providers");
                        GuiDriver.Click(options, "ProviderDelete");
                        TestAssert.Contains(gui.AnswerMessageBox("Delete Provider", "Yes", 10000), "Writer", "warn about affected mode");
                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, 10000), "saved");
                        TestAssert.True(!File.ReadAllText(global).Contains("provider.Second."), "deleted");
                        TestAssert.Contains(File.ReadAllText(writer), "provider=Second", "missing reference kept");
                        TestAssert.Contains(File.ReadAllText(DefaultModeIni(ws.Path)), "provider=Local", "Default reassigned");
                    }
                }
            });

            TestRunner.Run("gui.options_modes", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("renamed-reply");
                    server.EnqueueContent("default-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    WriteResearchMode(ws.Path);
                    string modes = Path.Combine(ws.Path, "modes");
                    File.AppendAllText(Path.Combine(modes, "Research", "mode.ini"), "handadded=keepme\r\n");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SelectMode("Research");
                        TestAssert.True(WaitForFileContains(Path.Combine(ws.Path, "layout.ini"), "mode=Research", 10000),
                            "the CLI is in Research");

                        // Add: created at once, from Default's settings.
                        System.Windows.Automation.AutomationElement options = gui.OpenOptions(10000);
                        GuiDriver.Click(options, "AddModeButton");
                        System.Windows.Automation.AutomationElement prompt = gui.WaitForDialog("Add Mode", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Writer");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(WaitForFileContains(Path.Combine(modes, "Writer", "mode.ini"), "model=test-model", 10000),
                            "added with Default's settings");

                        // Rename the mode in use: its folder, data and all, and the CLI follow.
                        GuiDriver.SelectTreeItem(options, "Research");
                        GuiDriver.Click(options, "modeRename");
                        prompt = gui.WaitForDialog("Rename Mode", 10000);
                        GuiDriver.SetText(prompt, "modeNameBox", "Study");
                        GuiDriver.Click(prompt, "modeNameOk");
                        TestAssert.True(GuiDriver.WaitForClosed(prompt, 10000), "rename prompt closed");
                        TestAssert.True(File.Exists(Path.Combine(modes, "Study", "mode.ini")), "folder renamed");
                        TestAssert.True(!Directory.Exists(Path.Combine(modes, "Research")), "old folder gone");

                        // Apply writes each file only its own settings, and keeps keys Options doesn't show.
                        GuiDriver.Click(options, "ApplyButton");
                        TestAssert.True(WaitForFileContains(Path.Combine(modes, "Study", "mode.ini"), "[Other]", 10000), "applied");
                        string study = File.ReadAllText(Path.Combine(modes, "Study", "mode.ini"));
                        string global = File.ReadAllText(Path.Combine(ws.Path, "globalsettings.ini"));
                        TestAssert.Contains(study, "model=research-model", "mode setting kept");
                        TestAssert.Contains(study, "handadded=keepme", "unknown key kept");
                        TestAssert.True(!HasKey(study, "llmserver"), "no global settings in mode.ini");
                        TestAssert.Contains(global, "provider.Local.llmserver=" + server.BaseUrl, "provider kept");
                        TestAssert.Contains(study, "provider=Local", "sole provider selected");
                        TestAssert.True(!HasKey(global, "model"), "no mode settings in globalsettings.ini");

                        GuiDriver.Click(options, "OK");
                        TestAssert.True(GuiDriver.WaitForClosed(options, 10000), "Options closed");
                        TestAssert.True(gui.WaitForMode("Study", 10000), "the dropdown follows the rename");
                        TestAssert.Equal("Default|Study|Writer", gui.ReadModes(), "added mode listed");
                        gui.SendTurn("one", 60000);
                        TestAssert.Equal("research-model", RequestModel(server, 0), "the CLI reads the renamed folder");

                        // Delete the mode in use: confirmed, and the chat goes on in Default.
                        options = gui.OpenOptions(10000);
                        GuiDriver.SelectTreeItem(options, "Study");
                        GuiDriver.Click(options, "modeDelete");
                        GuiDriver.Click(gui.WaitForDialog("Delete Mode", 10000), "Yes");
                        TestAssert.True(WaitForGone(Path.Combine(modes, "Study"), 10000), "folder deleted");
                        GuiDriver.Click(options, "Cancel");
                        TestAssert.True(GuiDriver.WaitForClosed(options, 10000), "Options closed");

                        TestAssert.True(gui.WaitForMode("Default", 10000), "back in Default");
                        TestAssert.Equal("Default|Writer", gui.ReadModes(), "deleted mode gone");
                        gui.SendTurn("two", 60000);
                        TestAssert.Equal("test-model", RequestModel(server, 1), "the CLI switched to Default");
                    }
                }
            });

            // Opening a chat from the sidebar switches to its mode; one whose mode was deleted
            // opens in Default, and the next reply saves it as Default.
            TestRunner.Run("gui.chat_mode_restored_and_fallback_saved", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("research-reply");
                    server.EnqueueContent("default-reply");
                    server.EnqueueContent("fallback-reply");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    WriteResearchMode(ws.Path);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        gui.SelectMode("Research");
                        TestAssert.True(WaitForFileContains(Path.Combine(ws.Path, "layout.ini"), "mode=Research", 10000), "in Research");
                        gui.SendTurn("research chat", 60000);
                        TestAssert.True(gui.WaitForHistory("research chat*", 10000), "saved: " + gui.ReadHistory());

                        // Another chat, in Default.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory("research chat", 10000), "new chat started: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        gui.SelectMode("Default");
                        TestAssert.True(WaitForFileContains(Path.Combine(ws.Path, "layout.ini"), "mode=Default", 10000), "in Default");
                        gui.SendTurn("default chat", 60000);
                        TestAssert.True(gui.WaitForHistory("default chat*|research chat", 10000), "both listed: " + gui.ReadHistory());

                        // Opening the Research chat switches the dropdown to Research.
                        gui.OpenHistory("research chat");
                        TestAssert.True(gui.WaitForMode("Research", 20000), "opened in its mode");
                        gui.WaitUntilReady(30000);

                        // Delete Research while it is in use, then open the chat again from Default's.
                        System.Windows.Automation.AutomationElement options = gui.OpenOptions(10000);
                        GuiDriver.SelectTreeItem(options, "Research");
                        GuiDriver.Click(options, "modeDelete");
                        GuiDriver.Click(gui.WaitForDialog("Delete Mode", 10000), "Yes");
                        GuiDriver.Click(options, "Cancel");
                        TestAssert.True(GuiDriver.WaitForClosed(options, 10000), "Options closed");
                        TestAssert.True(gui.WaitForMode("Default", 10000), "back in Default");

                        gui.OpenHistory("default chat");
                        TestAssert.True(gui.WaitForHistory("default chat*|research chat", 20000), "default chat open");
                        gui.WaitUntilReady(30000);
                        gui.OpenHistory("research chat");
                        TestAssert.True(gui.WaitForHistory("default chat|research chat*", 20000),
                            "research chat open: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        TestAssert.Equal("Default", gui.ReadMode(), "its mode is gone: Default");

                        gui.SendTurn("after fallback", 60000);
                        TestAssert.True(gui.WaitForChatText("fallback-reply", 10000), "replied");
                        string chats = Path.Combine(ws.Path, "chats");
                        string researchChat = null;
                        foreach (string file in Directory.GetFiles(chats, "*.json", SearchOption.AllDirectories))
                        {
                            if (File.ReadAllText(file).Contains("research chat"))
                                researchChat = file;
                        }
                        TestAssert.True(researchChat != null, "research chat file found");
                        TestAssert.True(WaitForFileContains(researchChat, "after fallback", 10000), "saved after the reply");
                        TestAssert.Equal("Default", (string)JObject.Parse(File.ReadAllText(researchChat))["mode"], "saved as Default");
                    }
                }
            });

            TestRunner.Run("gui.model_tag_text_kept", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    // Tag-like text from the model is content, not block structure.
                    server.EnqueueContent("before [tool output] middle [/tool output] [thinking] after");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("show [/thinking] tags", 60000);

                        TestAssert.True(gui.WaitForChatText("after", 10000), "reply shown");
                        string chat = gui.ReadChatText();
                        TestAssert.Contains(chat, "You: show [/thinking] tags", "user tags kept");
                        TestAssert.Contains(
                            chat, "before [tool output] middle [/tool output] [thinking] after", "model tags kept");
                    }
                }
            });

            TestRunner.Run("gui.reasoning_field_thinking_block", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueReasoningThenContent("mulling it over", "reasoned-answer");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("hello", 60000);

                        TestAssert.True(gui.WaitForChatText("reasoned-answer", 10000), "reply shown");
                        string chat = gui.ReadChatText();
                        TestLog.Detail("chat text: " + chat);
                        // Collapsed by default: the finished block's header reads "thought for N seconds".
                        TestAssert.Contains(chat, "thought for ", "thinking block header");
                        TestAssert.True(chat.IndexOf("thinking]", StringComparison.Ordinal) < 0, "no tags shown");
                    }
                }
            });

            TestRunner.Run("gui.approval_dialog_runs_tool", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    InstallShellToolsRequiringApproval(ws);

                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_gui_approve",
                        "{\"command\":\"echo GUI_APPROVE_OK\"}");
                    server.EnqueueContent("gui-approve-final");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    RequireApprovalForShell(ws);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.Submit("please run the command");

                        GuiDriver.ApprovalPrompt dialog = gui.AnswerApproval(true, 30000);
                        TestAssert.Contains(dialog.Header, "run_shell_command", "dialog names tool");
                        TestAssert.Contains(dialog.Arguments, "command: echo GUI_APPROVE_OK", "dialog shows arguments");

                        gui.WaitForTurnComplete(60000);
                        TestAssert.True(gui.WaitForChatText("gui-approve-final", 10000), "final reply shown");
                        TestAssert.ContainsIgnoreCase(server.LastBody, "GUI_APPROVE_OK", "approved tool ran");
                        TestAssert.True(
                            server.LastBody.IndexOf("cancelled by the user", StringComparison.Ordinal) < 0,
                            "not cancelled");
                        TestAssert.True(
                            gui.ReadChatText().IndexOf("Approve?", StringComparison.Ordinal) < 0,
                            "no approval prompt in transcript");
                    }
                }
            });

            // A tool call in a chat not shown waits, marked in the sidebar, for that chat to be
            // shown; a reply finishing out of sight is marked until the chat is shown.
            TestRunner.Run("gui.background_approval", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    InstallShellToolsRequiringApproval(ws);

                    System.Threading.ManualResetEventSlim gate = new System.Threading.ManualResetEventSlim(false);
                    server.StreamDelayMs = 0;
                    server.ReplyGate = gate;
                    server.EnqueueToolCall("run_shell_command", "call_bg", "{\"command\":\"echo BG_APPROVE_OK\"}");
                    server.EnqueueContent("bg-approve-final");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    RequireApprovalForShell(ws);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        const string chat = "please run the command";
                        gui.WaitUntilReady(30000);
                        gui.ToggleHistory();
                        gui.Submit(chat);
                        TestAssert.True(gui.WaitForHistoryStatus(chat, "Replying", 10000), "replying: " + gui.ReadHistoryStatus(chat));

                        // Away to a new chat; then the tool call arrives.
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory(chat, 10000), "not current: " + gui.ReadHistory());
                        gui.WaitUntilReady(30000);
                        gate.Set();
                        TestAssert.True(gui.WaitForHistoryStatus(chat, "Waiting for approval", 20000),
                            "marked: " + gui.ReadHistoryStatus(chat));
                        TestAssert.True(!gui.IsApprovalDialogOpen(), "no dialog over another chat");

                        // Shown: asked now. Hold the final reply back, and go away again.
                        gate.Reset();
                        gui.OpenHistory(chat);
                        GuiDriver.ApprovalPrompt dialog = gui.AnswerApproval(true, 10000);
                        TestAssert.Contains(dialog.Arguments, "command: echo BG_APPROVE_OK", "its tool call");
                        TestAssert.True(gui.WaitForHistoryStatus(chat, "Replying", 10000), "replying again: " + gui.ReadHistoryStatus(chat));
                        gui.NewChat();
                        TestAssert.True(gui.WaitForHistory(chat, 10000), "not current: " + gui.ReadHistory());

                        gate.Set();
                        TestAssert.True(gui.WaitForHistoryStatus(chat, "New reply", 20000), "unseen reply: " + gui.ReadHistoryStatus(chat));
                        TestAssert.ContainsIgnoreCase(server.LastBody, "BG_APPROVE_OK", "approved tool ran");

                        gui.OpenHistory(chat);
                        TestAssert.True(gui.WaitForHistoryStatus(chat, "", 10000), "seen: " + gui.ReadHistoryStatus(chat));
                        TestAssert.True(gui.WaitForChatText("bg-approve-final", 10000), "final reply shown");
                    }
                }
            });

            TestRunner.Run("gui.approval_dialog_large_call_fits_screen", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    InstallShellToolsRequiringApproval(ws);

                    // Far taller and wider than any screen: 400 lines, one of them 3,000 characters.
                    StringBuilder command = new StringBuilder();
                    for (int i = 1; i <= 400; i++)
                        command.Append("echo LINE_").Append(i).Append('\n');
                    command.Append("echo ").Append(new string('W', 3000)).Append(" WIDE_END");

                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_gui_large",
                        new Newtonsoft.Json.Linq.JObject { ["command"] = command.ToString() }
                            .ToString(Newtonsoft.Json.Formatting.None));
                    server.EnqueueContent("gui-large-final");
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    RequireApprovalForShell(ws);

                    using (GuiDriver gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.Submit("please run the long command");

                        GuiDriver.ApprovalPrompt dialog = gui.AnswerApproval(false, 30000);
                        System.Windows.Rect screen = GuiDriver.PrimaryWorkArea();
                        TestLog.Detail("work area " + screen + ", dialog " + dialog.Dialog
                            + ", yes " + dialog.ApproveButton + ", no " + dialog.DenyButton);

                        TestAssert.Contains(dialog.Arguments, "    echo LINE_1\r\n", "first line, as a block");
                        TestAssert.Contains(dialog.Arguments, "echo LINE_400", "last line: nothing cut");
                        TestAssert.Contains(dialog.Arguments, "WIDE_END", "long line not cut");
                        TestAssert.True(!dialog.ButtonsOffscreen, "buttons reported on screen");
                        TestAssert.True(screen.Contains(dialog.ApproveButton), "Yes inside the work area");
                        TestAssert.True(screen.Contains(dialog.DenyButton), "No inside the work area");
                        TestAssert.True(dialog.Dialog.Height <= screen.Height, "dialog no taller than the screen");
                        TestAssert.True(dialog.Dialog.Width <= screen.Width, "dialog no wider than the screen");

                        gui.WaitForTurnComplete(60000);
                        TestAssert.True(gui.WaitForChatText("gui-large-final", 10000), "final reply shown");
                        TestAssert.Contains(server.LastBody, "cancelled by the user", "No denied the call");
                    }
                }
            });

            TestRunner.Run("gui.window_and_long_chat", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = PackageGuiWorkspace())
                {
                    server.LongMarkdownReplies = true;
                    // Keep incremental rendering coverage. Opt into the server's
                    // normal 30 ms cadence for comparisons with older runs.
                    if (Environment.GetEnvironmentVariable("SLLMC_LONG_CHAT_BENCHMARK") != "1")
                        server.StreamDelayMs = 5;
                    TestLog.Info("Long chat stream delay (ms)=" + server.StreamDelayMs);
                    WriteGuiIni(ws.Path, server.BaseUrl + "/v1");

                    string sessionPerf = Path.Combine(
                        Path.GetDirectoryName(TestLog.LogPath) ?? ".",
                        "gui-session.perf.tsv");
                    using (StreamWriter perf = new StreamWriter(sessionPerf, false, Encoding.UTF8))
                    {
                        perf.WriteLine("turn\twait_ms\tgui_workingset_mb\tcli_workingset_mb");

                        using (GuiDriver gui = new GuiDriver(ws.Path))
                        {
                            gui.WaitUntilReady(30000);

                            Process cli = null;
                            Stopwatch ready = Stopwatch.StartNew();
                            while (ready.ElapsedMilliseconds < 15000 && cli == null)
                            {
                                cli = gui.FindCliProcess();
                                if (cli == null)
                                    System.Threading.Thread.Sleep(100);
                            }
                            TestAssert.True(cli != null, "CLI process started under work dir");

                            const int turns = 20;
                            for (int i = 1; i <= turns; i++)
                            {
                                Stopwatch turnSw = Stopwatch.StartNew();
                                gui.SendTurn("turn " + i, 60000);
                                turnSw.Stop();

                                long guiMb = WorkingSetMb(gui.GuiProcess);
                                Process cliProc = gui.FindCliProcess() ?? cli;
                                long cliMb = WorkingSetMb(cliProc);
                                perf.WriteLine(string.Format("{0}\t{1}\t{2}\t{3}",
                                    i, turnSw.ElapsedMilliseconds, guiMb, cliMb));
                                perf.Flush();
                                TestLog.Detail(string.Format(
                                    "turn {0} wait_ms={1} gui_mb={2} cli_mb={3}",
                                    i, turnSw.ElapsedMilliseconds, guiMb, cliMb));
                            }
                        }
                    }
                    TestLog.Info("gui-session.perf.tsv=" + sessionPerf);
                }
            });
        }

        static long WorkingSetMb(Process p)
        {
            try
            {
                if (p == null || p.HasExited) return 0;
                p.Refresh();
                return p.WorkingSet64 / (1024 * 1024);
            }
            catch
            {
                return 0;
            }
        }

        internal static TempWorkspace PackageGuiWorkspace()
        {
            TempWorkspace ws = new TempWorkspace("gui-run");
            string[] files = { "SimpleLLMChatGUI.exe", "SimpleLLMChatCLI.exe", "Newtonsoft.Json.dll" };
            foreach (string f in files)
            {
                string src = ToolClient.ProductExe(f);
                if (!File.Exists(src) && f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new TestFailureException("Missing packaged file: " + src);
                if (File.Exists(src))
                    File.Copy(src, Path.Combine(ws.Path, f), true);
            }
            return ws;
        }

        /// <summary>
        /// The GUI test host has no tools of its own; borrow the CLI suite's ShellTools.
        /// Skips the test when that copy is missing.
        /// </summary>
        static void InstallShellToolsRequiringApproval(TempWorkspace ws)
        {
            string shellTools = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "..", "SimpleLLMChatCLI.Tests", "tools", "ShellTools");
            if (!File.Exists(Path.Combine(shellTools, "ShellTools.exe")))
                TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");
            string toolsDst = Path.Combine(ws.Path, "tools", "ShellTools");
            Directory.CreateDirectory(toolsDst);
            foreach (string file in Directory.GetFiles(shellTools))
                File.Copy(file, Path.Combine(toolsDst, Path.GetFileName(file)), true);
        }

        /// <summary>Call after <see cref="WriteGuiIni"/>: later keys win over its empty defaults.</summary>
        static void RequireApprovalForShell(TempWorkspace ws)
        {
            File.AppendAllText(
                DefaultModeIni(ws.Path),
                "\r\ntools=run_shell_command\r\ntoolsrequiringapproval=run_shell_command\r\n");
        }

        internal static void WriteGuiIni(string dir, string llmServer, Dictionary<string, string> moreGlobal = null)
        {
            // Settings are looked up by key, whatever section they are in.
            Dictionary<string, string> global = new Dictionary<string, string> { { "provider.Local.apikey", "test-key" }, { "provider.Local.llmserver", llmServer } };
            if (moreGlobal != null)
            {
                foreach (KeyValuePair<string, string> setting in moreGlobal)
                    global[setting.Key] = setting.Value;
            }
            StringBuilder text = new StringBuilder("[System]\r\n");
            foreach (KeyValuePair<string, string> setting in global)
                text.Append(setting.Key + "=" + setting.Value + "\r\n");
            File.WriteAllText(Path.Combine(dir, "globalsettings.ini"), text.ToString(), new UTF8Encoding(false));
            Directory.CreateDirectory(Path.GetDirectoryName(DefaultModeIni(dir)));
            File.WriteAllText(DefaultModeIni(dir),
                "[System]\r\nmodel=test-model\r\nsysprompt=" + ConfigHandler.EncodeStoredPrompt("You are a test assistant.") +
                "\r\ncontextWindowSize=8192\r\n", new UTF8Encoding(false));
        }

        /// <summary>Whether the INI text has a <c>key=</c> line (not just a key ending in <paramref name="key"/>).</summary>
        internal static bool HasKey(string iniText, string key)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(iniText, "(?m)^" + key + "=");
        }

        internal static bool WaitForGone(string directory, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (Directory.Exists(directory) && sw.ElapsedMilliseconds < timeoutMs)
                System.Threading.Thread.Sleep(100);
            return !Directory.Exists(directory);
        }

        /// <summary>A Research mode: Default's settings with its own model.</summary>
        internal static void WriteResearchMode(string dir)
        {
            string research = Path.Combine(dir, "modes", "Research");
            Directory.CreateDirectory(research);
            File.WriteAllText(Path.Combine(research, "mode.ini"),
                File.ReadAllText(DefaultModeIni(dir)) + "\r\nmodel=research-model\r\n");
        }

        /// <summary>The model the <paramref name="index"/>th chat request asked for.</summary>
        internal static string RequestModel(FakeOpenAiServer server, int index)
        {
            List<string> bodies = server.ChatBodies;
            if (bodies.Count <= index)
                throw new TestFailureException("Only " + bodies.Count + " chat requests");
            return (string)JObject.Parse(bodies[index])["model"];
        }

        /// <summary>Waits for a saved chat in the workspace's history that contains <paramref name="needle"/>.</summary>
        internal static bool WaitForChatFile(string workDir, string needle, int timeoutMs)
        {
            string chats = Path.Combine(workDir, "chats");
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    if (Directory.Exists(chats))
                    {
                        foreach (string file in Directory.GetFiles(chats, "*.json", SearchOption.AllDirectories))
                        {
                            if (ReadShared(file).Contains(needle))
                                return true;
                        }
                    }
                }
                catch (IOException) { }
                System.Threading.Thread.Sleep(100);
            }
            return false;
        }

        internal static bool WaitForFileContains(string path, string needle, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    if (File.Exists(path) && ReadShared(path).Contains(needle))
                        return true;
                }
                catch (IOException) { }
                System.Threading.Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>
        /// Reads a file the app may be writing at the same time, without blocking its write:
        /// a plain read makes the GUI's save of layout.ini, or the CLI's swap of a chat
        /// file, fail while it is open.
        /// </summary>
        internal static string ReadShared(string path)
        {
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(file))
                return reader.ReadToEnd();
        }

        internal static string DefaultModeIni(string dir)
        {
            return Path.Combine(dir, "modes", "Default", "mode.ini");
        }
    }
}
