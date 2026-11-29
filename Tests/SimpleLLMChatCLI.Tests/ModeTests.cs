using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI.RAG;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>ModeRegistry (modes\&lt;name&gt;\mode.ini) and ConfigHandler's per-scope lookups.</summary>
    internal static class ModeTests
    {
        public static void Run()
        {
            TestRunner.Run("Modes.default_created", () =>
            {
                InDataDir(ws =>
                {
                    List<string> modes = ModeRegistry.List();
                    TestAssert.Equal(1, modes.Count, "only Default");
                    TestAssert.Equal("Default", modes[0], "Default listed");

                    string ini = File.ReadAllText(ModeRegistry.IniPathFor("Default"));
                    TestAssert.Contains(ini, "model=", "mode setting written");
                    TestAssert.Contains(ini, "tools=", "tools written");
                    TestAssert.True(!ini.Contains("llmserver="), "global setting not written");

                    File.Delete(ModeRegistry.IniPathFor("Default"));
                    TestAssert.True(ModeRegistry.Resolve("default") == "Default", "recreated when deleted");
                });
            });

            TestRunner.Run("Modes.create_copies_default_settings_only", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.EnsureDefault();
                    File.AppendAllText(ModeRegistry.IniPathFor("Default"), "\r\nsysprompt=be brief\r\n");
                    Directory.CreateDirectory(Path.Combine(ModeRegistry.DirectoryFor("Default"), "knowledge"));

                    ModeRegistry.Create("Research");
                    TestAssert.Contains(File.ReadAllText(ModeRegistry.IniPathFor("Research")), "sysprompt=be brief", "settings copied");
                    TestAssert.True(!Directory.Exists(Path.Combine(ModeRegistry.DirectoryFor("Research"), "knowledge")), "data not copied");

                    ModeRegistry.Create("alpha");
                    TestAssert.Equal("Default|alpha|Research", string.Join("|", ModeRegistry.List()), "Default first, rest by name");

                    Directory.CreateDirectory(Path.Combine(ModeRegistry.ModesRoot, "no-ini"));
                    TestAssert.True(ModeRegistry.Resolve("no-ini") == null, "folder without mode.ini ignored");
                });
            });

            TestRunner.Run("Modes.validate_name", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    TestAssert.True(ModeRegistry.ValidateName("Writer") == null, "plain name ok");
                    TestAssert.True(ModeRegistry.ValidateName("") != null, "empty");
                    TestAssert.True(ModeRegistry.ValidateName(" Writer") != null, "leading space");
                    TestAssert.True(ModeRegistry.ValidateName("a/b") != null, "slash");
                    TestAssert.True(ModeRegistry.ValidateName("a?") != null, "question mark");
                    TestAssert.True(ModeRegistry.ValidateName("Writer.") != null, "trailing period");
                    TestAssert.True(ModeRegistry.ValidateName("con") != null, "reserved");
                    TestAssert.True(ModeRegistry.ValidateName("LPT1.txt") != null, "reserved with extension");
                    TestAssert.True(ModeRegistry.ValidateName(new string('a', ModeRegistry.MaxNameLength + 1)) != null, "too long");
                    TestAssert.True(ModeRegistry.ValidateName("research") != null, "duplicate ignoring case");
                    TestAssert.True(ModeRegistry.ValidateName("default") != null, "Default taken");
                    TestAssert.True(ModeRegistry.ValidateName("research", "Research") == null, "own name when renaming");
                });
            });

            TestRunner.Run("Modes.rename", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    File.WriteAllText(Path.Combine(ModeRegistry.DirectoryFor("Research"), "memory.txt"), "kept");

                    ModeRegistry.Rename("Research", "Writer");
                    TestAssert.True(ModeRegistry.Resolve("Research") == null, "old name gone");
                    TestAssert.Equal("kept", File.ReadAllText(Path.Combine(ModeRegistry.DirectoryFor("Writer"), "memory.txt")), "data moved");

                    ModeRegistry.Rename("writer", "WRITER");
                    TestAssert.Equal("WRITER", ModeRegistry.Resolve("writer"), "case-only rename");
                    TestAssert.Equal(2, Directory.GetDirectories(ModeRegistry.ModesRoot).Length, "no temporary folder left");

                    TestAssert.True(Throws(() => ModeRegistry.Rename("Default", "Main")), "Default can't be renamed");
                    TestAssert.True(Throws(() => ModeRegistry.Rename("Missing", "Other")), "missing mode");
                    TestAssert.True(Throws(() => ModeRegistry.Rename("WRITER", "a|b")), "invalid new name");
                });
            });

            TestRunner.Run("Modes.delete", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    ModeRegistry.Delete("research");
                    TestAssert.True(!Directory.Exists(ModeRegistry.DirectoryFor("Research")), "folder removed");
                    TestAssert.True(Throws(() => ModeRegistry.Delete("Default")), "Default can't be deleted");
                });
            });

            TestRunner.Run("Modes.reasoning_effort_parse", () =>
            {
                TestAssert.Equal("high", ReasoningEfforts.Parse(" HIGH "), "valid, any case");
                TestAssert.Equal("", ReasoningEfforts.Parse(""), "blank: API default");
                TestAssert.Equal("", ReasoningEfforts.Parse("Default"), "default: API default");
                TestAssert.True(ReasoningEfforts.Parse("extreme") == null, "invalid");
                TestAssert.Equal("Extra High", ReasoningEfforts.LabelFor("xhigh"), "label");
                TestAssert.Equal("Default", ReasoningEfforts.LabelFor(""), "API default label");

                InDataDir(ws =>
                {
                    ModeRegistry.EnsureDefault();
                    TestAssert.Contains(File.ReadAllText(ModeRegistry.IniPathFor("Default")), "reasoningeffort=", "written to a new mode");
                    File.AppendAllText(ModeRegistry.IniPathFor("Default"), "\r\nreasoningeffort=bogus\r\n");
                    ConfigHandler cfg = new ConfigHandler(AppPaths.GlobalSettingsPath, ModeRegistry.IniPathFor("Default"));
                    TestAssert.Equal("", ReasoningEfforts.FromConfig(cfg), "unrecognized mode value: API default");
                });
            });

            TestRunner.Run("Config.scoped_lookups", () =>
            {
                using (TempWorkspace ws = new TempWorkspace("cli-scope"))
                {
                    string global = ws.Combine("globalsettings.ini");
                    string mode = ws.Combine("mode.ini");
                    File.WriteAllText(global,
                        "[System]\r\nllmserver=http://g\r\nmodel=global-model\r\n[Tools]\r\ntools=a\r\njevmodel=jev\r\nfiletool.limit=1\r\n",
                        Encoding.UTF8);
                    File.WriteAllText(mode,
                        "[System]\r\nllmserver=http://m\r\nmodel=mode-model\r\n[Tools]\r\ntools=b,c\r\njevmodel=wrong\r\nwebtool.key=k\r\n",
                        Encoding.UTF8);

                    ConfigHandler cfg = new ConfigHandler(global, mode);
                    TestAssert.Equal("http://g", cfg.Get(AppSettings.LlmServer), "global setting from globalsettings.ini");
                    TestAssert.Equal("jev", cfg.Get(AppSettings.JevModel), "Jev stays global");
                    TestAssert.Equal("mode-model", cfg.Get(AppSettings.Model), "model from mode.ini");
                    TestAssert.Equal("b,c", string.Join(",", cfg.GetList(AppSettings.EnabledTools)), "tools from mode.ini");
                    TestAssert.Equal("k", cfg.GetConfigValue("webtool.key"), "dynamic key from mode.ini");
                    TestAssert.Equal("", cfg.GetConfigValue("filetool.limit"), "dynamic key not read from globalsettings.ini");

                    Dictionary<string, string> all = cfg.GetAllValues();
                    TestAssert.Equal("http://g", all["llmserver"], "all: global wins over a copy in mode.ini");
                    TestAssert.Equal("mode-model", all["model"], "all: mode");
                    TestAssert.Equal("jev", all["jevmodel"], "all: Jev global");
                    TestAssert.True(all.ContainsKey("webtool.key") && !all.ContainsKey("filetool.limit"), "all: dynamic keys from mode");

                    TestAssert.True(Throws(() => cfg.LoadMode(null)), "a mode is required");
                }
            });
        }

        /// <summary>The CLI with modes: settings, data folders, /mode, --mode, and saved chats.</summary>
        public static void RunCli()
        {
            TestRunner.Run("Modes.data_directory_and_knowledge", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    ConfigHandler cfg = new ConfigHandler(AppPaths.GlobalSettingsPath, ModeRegistry.IniPathFor("Research"));
                    TestAssert.Equal(ModeRegistry.DirectoryFor("Research"), cfg.DataDirectory, "mode folder");
                    TestAssert.Equal(Path.Combine(ModeRegistry.DirectoryFor("Research"), "knowledge"),
                        DocumentIndex.ResolveKnowledgePath(cfg), "knowledge in the mode folder");
                });
            });

            TestRunner.Run("Modes.transcript_mode", () =>
            {
                InDataDir(ws =>
                {
                    string path = ws.Combine("chat.json");
                    var conversation = new List<LLMClient.ChatMessage> { new LLMClient.ChatMessage("user", "hi") };
                    ChatTranscript.Save(path, "t", ws.Path, "Research", conversation);
                    string title, workspace, mode;
                    ChatTranscript.Load(path, out title, out workspace, out mode);
                    TestAssert.Equal("Research", mode, "mode saved");

                    ChatTranscript.Save(path, "t", ws.Path, null, conversation);
                    ChatTranscript.Load(path, out title, out workspace, out mode);
                    TestAssert.True(mode == null, "no mode");
                });
            });

            TestRunner.Run("Modes.rename_updates_chats_and_index", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    string chats = Path.Combine(ChatWorkspace.ChatsRoot, "project-1234");
                    Directory.CreateDirectory(chats);
                    var conversation = new List<LLMClient.ChatMessage> { new LLMClient.ChatMessage("user", "Research notes") };
                    string mine = Path.Combine(chats, "mine.json");
                    string other = Path.Combine(chats, "other.json");
                    string none = Path.Combine(chats, "none.json");
                    ChatTranscript.Save(mine, "Research chat", ws.Path, "research", conversation);
                    ChatTranscript.Save(other, "Research elsewhere", ws.Path, "Other", conversation);
                    ChatTranscript.Save(none, "Research", ws.Path, null, conversation);
                    DateTime modified = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                    File.SetLastWriteTimeUtc(mine, modified);

                    string index = RagIndexPaths.DirectoryFor(Path.Combine(ModeRegistry.DirectoryFor("Research"), "knowledge"));
                    Directory.CreateDirectory(index);
                    File.WriteAllText(Path.Combine(index, "manifest.json"), "{}");

                    ModeRegistry.Rename("Research", "Writer");
                    TestAssert.Equal("Writer", ChatMode(mine), "chat renamed (matched ignoring case)");
                    TestAssert.True(File.GetLastWriteTimeUtc(mine) == modified, "modified time kept");
                    TestAssert.Equal("Other", ChatMode(other), "other mode's chat untouched");
                    TestAssert.True(ChatMode(none) == null, "chat without a mode untouched");
                    string writerIndex = RagIndexPaths.DirectoryFor(Path.Combine(ModeRegistry.DirectoryFor("Writer"), "knowledge"));
                    TestAssert.True(!Directory.Exists(index), "old index name gone");
                    TestAssert.True(File.Exists(Path.Combine(writerIndex, "manifest.json")), "index moved with the mode");

                    ModeRegistry.Rename("Writer", "WRITER");
                    TestAssert.True(File.Exists(Path.Combine(writerIndex, "manifest.json")), "case-only rename keeps the index");

                    ModeRegistry.Delete("Writer");
                    TestAssert.True(!Directory.Exists(writerIndex), "index removed on delete");
                });
            });

            TestRunner.Run("Index.relative_paths", () =>
            {
                InDataDir(ws =>
                {
                    string before = ws.Combine("modes", "A", "knowledge");
                    string after = ws.Combine("modes", "B", "knowledge");
                    Directory.CreateDirectory(Path.Combine(before, "sub"));
                    string file = Path.Combine(before, "sub", "notes.txt");
                    File.WriteAllText(file, "hello");

                    DocumentIndex index = DocumentIndex.LoadFor(before);
                    index.Manifest.Files[file] = new IndexFileEntry { Hash = "h", Mtime = 1 };
                    index.Vectors.Add(new ChunkVector { File = file, StartLine = 1, EndLine = 1, Hash = "c", Embedding = new[] { 1f, 0f } });
                    index.Save();

                    JObject stored = (JObject)JObject.Parse(File.ReadAllText(index.ManifestPath))["Files"];
                    TestAssert.Equal("sub\\notes.txt", string.Join("|", new List<string>(PropertyNames(stored))), "relative key stored");

                    // The folder and its index move together (as a mode rename does).
                    Directory.Move(ws.Combine("modes", "A"), ws.Combine("modes", "B"));
                    Directory.Move(index.IndexDir, RagIndexPaths.DirectoryFor(after));
                    DocumentIndex moved = DocumentIndex.LoadFor(after);
                    string movedFile = Path.Combine(after, "sub", "notes.txt");
                    TestAssert.True(moved.Manifest.Files.ContainsKey(movedFile), "manifest key under the new folder");
                    TestAssert.Equal(1, moved.GetFileVectors(movedFile).Count, "vectors under the new folder");

                    // An older index with full paths still loads.
                    string full = ws.Combine("elsewhere", "x.txt");
                    File.WriteAllText(moved.ManifestPath,
                        "{\"Files\":{\"" + full.Replace("\\", "\\\\") + "\":{\"Hash\":\"h\",\"Mtime\":1}}}");
                    TestAssert.True(DocumentIndex.LoadFor(after).Manifest.Files.ContainsKey(full), "full path kept");
                });
            });

            TestRunner.Run("cli.mode_flag", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("research-reply");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteResearchMode(ws.Path);
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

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
                    server.EnqueueContent("three");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteResearchMode(ws.Path, "high");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

                    CliProcess.Run(exe, "--no-banners --mode Research hello", ws.Path, null, 30000);
                    TestAssert.Equal("high", SentEffort(server, 0), "mode's effort");

                    CliProcess.Run(exe, "--no-banners --mode Research --reasoning-effort low hello", ws.Path, null, 30000);
                    TestAssert.Equal("low", SentEffort(server, 1), "flag overrides the mode");

                    CliProcess.Run(exe, "--no-banners --mode Research --reasoning-effort default hello", ws.Path, null, 30000);
                    TestAssert.Equal("high", SentEffort(server, 2), "default: the mode's effort");
                }
            });

            TestRunner.Run("cli.reasoning_override_resets", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    for (int i = 1; i <= 8; i++)
                        server.EnqueueContent("reply-" + i);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "\r\nchattitlesbymodel=0\r\nreasoningeffort=medium\r\n");
                    WriteResearchMode(ws.Path, "high");

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");

                        string[] steps =
                        {
                            null,                   // 1: Default's medium
                            "/reasoning high",      // 2: override
                            "/reasoning default",   // 3: back to the mode's
                            "/reasoning low|/reasoning",       // 4: bare: back to the mode's
                            "/reasoning low|/mode Research",   // 5: mode switch drops the override
                            "/reasoning low|/clear",           // 6: /clear drops it too
                            "/reasoning low|/reload",          // 7: and /reload
                        };
                        string[] expected = { "medium", "high", "medium", "medium", "high", "high", "high" };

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
                        cli.WriteLine("message 8");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-8", 20000), "reply 8");
                        TestAssert.Equal("low", SentEffort(server, 7), "reloaded mode's effort");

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

                    using (CliProcess cli = new CliProcess(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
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
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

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

        private static IEnumerable<string> PropertyNames(JObject obj)
        {
            foreach (JProperty property in obj.Properties())
                yield return property.Name;
        }

        private static string ChatMode(string path)
        {
            return (string)JObject.Parse(File.ReadAllText(path))["mode"];
        }

        /// <summary>Runs <paramref name="body"/> with the data folder pointed at a fresh temp folder.</summary>
        private static void InDataDir(Action<TempWorkspace> body)
        {
            string saved = AppPaths.DataDirectoryOverride;
            using (TempWorkspace ws = new TempWorkspace("cli-modes"))
            {
                AppPaths.DataDirectoryOverride = ws.Path;
                try { body(ws); }
                finally { AppPaths.DataDirectoryOverride = saved; }
            }
        }

        private static bool Throws(Action action)
        {
            try { action(); return false; }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
        }
    }
}
