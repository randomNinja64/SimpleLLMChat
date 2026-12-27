using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Packaged CLI: saving, loading, importing, and titling chats.</summary>
    internal static class ChatHistoryTests
    {
        public static void Run()
        {
            // An image with no text still names the chat, so the GUI can list it at once.
            TestRunner.Run("cli.image_only_title", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("seen");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    const string gif = "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==";
                    string imagePath = Path.Combine(ws.Path, "shot.gif");
                    File.WriteAllBytes(imagePath, Convert.FromBase64String(gif));

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/image \"" + imagePath + "\"");
                        TestAssert.True(probe.WaitForTitle("Image", 10000), "placeholder title reported");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        var saved = Program.WaitForSavedChat(probe.Sessions()[0]);
                        TestAssert.Equal("Image", (string)saved["title"], "saved under it");
                        string frame = (string)saved["messages"][0]["image"];
                        TestAssert.Equal("image/png", (string)saved["messages"][0]["image_mime"], "saved frame format");
                        TestAssert.True(!string.IsNullOrEmpty(frame), "saved frame");
                        TestAssert.Contains(probe.ChatEvents(), "image " + frame, "live image");
                        TestAssert.Contains(server.ChatBodies[0], "data:image/png;base64," + frame, "saved model image");
                        TestAssert.Contains(server.ChatBodies[0], "data:image/png;base64,iVBOR", "PNG first frame");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.save_json", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_save",
                        "{\"command\":\"echo hi\"}");
                    server.EnqueueContent("save-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string mdPath = Path.Combine(ws.Path, "my chat.json");
                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("hello save");
                        TestAssert.True(Program.WaitStdoutContains(cli, "save-reply-ok", 20000), "reply");
                        cli.WriteLine("/save \"" + mdPath + "\"");
                        string md = "";
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(10000);
                        while (DateTime.UtcNow < deadline)
                        {
                            if (File.Exists(mdPath))
                            {
                                md = File.ReadAllText(mdPath, Encoding.UTF8);
                                if (md.IndexOf("save-reply-ok", StringComparison.Ordinal) >= 0)
                                    break;
                            }
                            System.Threading.Thread.Sleep(50);
                        }
                        JObject saved = JObject.Parse(md);
                        TestAssert.Equal("hello save", (string)saved["title"], "title");
                        JArray messages = (JArray)saved["messages"];
                        TestAssert.Equal(4, messages.Count, "user, tool call, tool result, reply");

                        TestAssert.Equal("user", (string)messages[0]["role"], "user role");
                        TestAssert.Contains((string)messages[0]["content"], "hello save", "user text");

                        TestAssert.Equal("assistant", (string)messages[1]["role"], "call role");
                        JObject call = (JObject)messages[1]["tool_calls"][0];
                        TestAssert.Equal("call_save", (string)call["id"], "call id");
                        TestAssert.Equal("run_shell_command", (string)call["name"], "call name");
                        TestAssert.Equal("{\"command\":\"echo hi\"}", (string)call["arguments"], "call arguments");

                        TestAssert.Equal("tool", (string)messages[2]["role"], "tool role");
                        TestAssert.Equal("call_save", (string)messages[2]["tool_call_id"], "result links to call");

                        TestAssert.Equal("assistant", (string)messages[3]["role"], "reply role");
                        TestAssert.Equal("save-reply-ok", (string)messages[3]["content"], "reply");
                        TestAssert.True(messages[3]["tool_calls"] == null, "plain reply has no tool calls");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.load_json", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("after-load-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.SetSystemIniValue(ws.Path, "maxcontextimages=1");
                    string chatPath = Path.Combine(ws.Path, "saved chat.json");
                    string original;
                    using (var bitmap = new System.Drawing.Bitmap(1200, 2400))
                    using (var bytes = new MemoryStream())
                    {
                        bitmap.Save(bytes, System.Drawing.Imaging.ImageFormat.Png);
                        original = Convert.ToBase64String(bytes.ToArray());
                    }
                    File.WriteAllText(chatPath, new JObject
                    {
                        ["title"] = "loaded chat",
                        ["workingDirectory"] = ws.Path,
                        ["messages"] = new JArray
                        {
                            new JObject { ["role"] = "user", ["content"] = "loaded-question", ["image"] = "AQID", ["image_mime"] = "image/png" },
                            new JObject
                            {
                                ["role"] = "assistant",
                                ["content"] = "",
                                ["tool_calls"] = new JArray
                                {
                                    new JObject { ["id"] = "call_old", ["name"] = "run_shell_command", ["arguments"] = "{\"command\":\"echo old\"}" }
                                }
                            },
                            new JObject { ["role"] = "tool", ["content"] = "Command: run_shell_command\nExit Code: 0\nOutput:\nloaded-tool-output", ["tool_call_id"] = "call_old", ["image"] = original, ["image_mime"] = "image/png" },
                            new JObject { ["role"] = "assistant", ["content"] = "loaded-answer" }
                        }
                    }.ToString(), Encoding.UTF8);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/load \"" + chatPath + "\"");
                        TestAssert.True(Program.WaitStdoutContains(cli, "loaded-answer", 10000), "replayed reply");
                        TestAssert.Contains(cli.Stdout, "You: loaded-question", "replayed user");
                        // A turn that opens with a tool call prints the name on its own line.
                        TestAssert.Contains(cli.Stdout, "LLM:\n", "replayed assistant name");
                        TestAssert.Contains(cli.Stdout, "loaded-tool-output", "replayed tool output");

                        cli.WriteLine("next question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-load-ok", 20000), "reply");
                        JArray sent = (JArray)JObject.Parse(server.ChatBodies[0])["messages"];
                        string history = sent.ToString();
                        TestAssert.True(!probe.ChatEvents().Contains("image AQID"), "older upload skipped on restore");
                        TestAssert.True(!history.Contains("base64,AQID"), "older upload omitted from request");
                        TestAssert.Contains(history, "[Image removed]", "image placeholder");
                        var parts = (JArray)sent[sent.Count - 3]["content"];
                        TestAssert.Equal(2, parts.Count, "only the tool image label and image");
                        string url = (string)parts[1]["image_url"]["url"];
                        string resized = url.Substring(url.IndexOf(',') + 1);
                        TestAssert.Contains(probe.ChatEvents(), "image " + resized, "replayed model image");
                        using (var stream = new MemoryStream(Convert.FromBase64String(resized)))
                        using (var image = System.Drawing.Image.FromStream(stream))
                        {
                            TestAssert.Equal(1024, image.Width, "tool image width");
                            TestAssert.Equal(2048, image.Height, "tool image height");
                        }
                        TestAssert.True(!history.Contains(original), "original stays out of request");
                        TestAssert.Contains(history, "loaded-question", "history user");
                        TestAssert.Contains(history, "call_old", "history tool call");
                        TestAssert.Contains(history, "loaded-answer", "history reply");
                        TestAssert.Contains((string)sent[sent.Count - 1]["content"], "next question", "new message last");

                        string resavedPath = Path.Combine(ws.Path, "resaved.json");
                        cli.WriteLine("/save \"" + resavedPath + "\"");
                        var resaved = Program.WaitForSavedChat(resavedPath);
                        TestAssert.Equal("loaded chat", (string)resaved["title"], "title kept");
                        TestAssert.True(resaved["messages"][0]["image"] == null && resaved["messages"][0]["image_mime"] == null, "older upload discarded");
                        TestAssert.Contains((string)resaved["messages"][0]["content"], "loaded-question", "prompt saved");
                        TestAssert.Equal(resized, (string)resaved["messages"][2]["image"], "tool image kept");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.chat_title", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("title-reply-ok");
                    server.EnqueueContent("second-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string firstPath = Path.Combine(ws.Path, "first.json");
                    string titledPath = Path.Combine(ws.Path, "titled.json");
                    string resavedPath = Path.Combine(ws.Path, "resaved.json");
                    File.WriteAllText(titledPath, new JObject
                    {
                        ["title"] = "kept title",
                        ["messages"] = new JArray
                        {
                            new JObject { ["role"] = "user", ["content"] = "[Previous conversation summary]\nolder stuff" },
                            new JObject { ["role"] = "assistant", ["content"] = "titled-answer" }
                        }
                    }.ToString(), Encoding.UTF8);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");

                        // Whitespace collapses and a long prompt is cut at a word boundary.
                        cli.WriteLine("how   do I<<NEWLINE>>configure the knowledge index so that it skips the build folder entirely");
                        TestAssert.True(Program.WaitStdoutContains(cli, "title-reply-ok", 20000), "reply");
                        cli.WriteLine("/save \"" + firstPath + "\"");
                        TestAssert.Equal(
                            "how do I configure the knowledge index so that it skips the...",
                            (string)Program.WaitForSavedChat(firstPath)["title"],
                            "truncated title");

                        // A stored title survives load, later turns, and re-save.
                        cli.WriteLine("/load \"" + titledPath + "\"");
                        TestAssert.True(Program.WaitStdoutContains(cli, "titled-answer", 10000), "replayed");
                        cli.WriteLine("another question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-reply-ok", 20000), "second reply");
                        cli.WriteLine("/save \"" + resavedPath + "\"");
                        TestAssert.Equal("kept title", (string)Program.WaitForSavedChat(resavedPath)["title"], "kept title");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.autosave", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply-ok");
                    server.EnqueueContent("second-reply-ok");
                    server.EnqueueContent("third-reply-ok");
                    // No chathistorylimit key: the default keeps history on.
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");
                    string chats = Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(project));

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        TestAssert.Equal(project, probe.LastWorkspace(), "ready line names the workspace");

                        cli.WriteLine("first question");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved after first turn");
                        string session = probe.Sessions()[0];
                        TestAssert.Equal(chats, Path.GetDirectoryName(session), "in the workspace's chats folder");
                        JObject saved = Program.WaitForSavedChat(session);
                        TestAssert.Equal("first question", (string)saved["title"], "title");
                        TestAssert.Equal(project, (string)saved["workingDirectory"], "workspace recorded");
                        TestAssert.Equal(2, ((JArray)saved["messages"]).Count, "first turn");

                        // A reader holding the file open (as the sidebar does) must not block the save.
                        using (var reader = new FileStream(session, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            long firstLength = reader.Length;
                            cli.WriteLine("second question");
                            TestAssert.True(probe.WaitForSessions(2, 20000), "saved after second turn");
                            TestAssert.True(reader.Length > firstLength, "same open file grew in place");
                        }
                        TestAssert.Equal(session, probe.Sessions()[1], "same file");
                        TestAssert.Equal(4, ((JArray)Program.WaitForSavedChat(session)["messages"]).Count, "both turns");
                        TestAssert.Equal(0, Directory.GetFiles(chats, "*.tmp").Length, "no temp file left");

                        // Simulate a killed writer after staging bytes but before replacing the footer.
                        File.AppendAllText(session, "partial staged message");
                        TestAssert.Equal(4, ((JArray)JObject.Parse(ChatWorkspace.ReadTranscript(session))["messages"]).Count,
                            "interrupted append keeps both complete turns");
                        cli.WriteLine("/clear");
                        cli.WriteLine("third question");
                        TestAssert.True(probe.WaitForSessions(3, 20000), "saved after third turn");
                        string next = probe.Sessions()[2];
                        TestAssert.True(!string.Equals(session, next, StringComparison.OrdinalIgnoreCase), "new chat, new file");
                        TestAssert.Equal("third question", (string)Program.WaitForSavedChat(next)["title"], "new title");
                        TestAssert.Equal(2, Directory.GetFiles(chats, "*.json").Length, "two sessions");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.autosave_prune", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("prune-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.SetSystemIniValue(ws.Path, "chathistorylimit=2");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");

                    string chats = Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(project));
                    Directory.CreateDirectory(chats);
                    // The limit is per workspace: another workspace's old chats stay.
                    string otherChats = Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(Path.Combine(ws.Path, "other")));
                    Directory.CreateDirectory(otherChats);
                    string otherOld = Path.Combine(otherChats, "other-old.json");
                    File.WriteAllText(otherOld, "{\"title\":\"x\",\"messages\":[]}");
                    File.SetLastWriteTimeUtc(otherOld, DateTime.UtcNow.AddDays(-30));
                    string oldest = Path.Combine(chats, "oldest.json");
                    string older = Path.Combine(chats, "older.json");
                    string newer = Path.Combine(chats, "newer.json");
                    foreach (string path in new[] { oldest, older, newer })
                        File.WriteAllText(path, "{\"title\":\"x\",\"messages\":[]}");
                    File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-3));
                    File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-2));
                    File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddDays(-1));

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("prune me");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");

                        TestAssert.True(File.Exists(probe.Sessions()[0]), "current kept");
                        TestAssert.True(File.Exists(newer), "newest old session kept");
                        TestAssert.True(!File.Exists(older), "older pruned");
                        TestAssert.True(!File.Exists(oldest), "oldest pruned");
                        TestAssert.True(File.Exists(otherOld), "other workspace untouched");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.autosave_off", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("off-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.SetSystemIniValue(ws.Path, "chathistorylimit=0");

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("do not save");
                        TestAssert.True(Program.WaitStdoutContains(cli, "off-reply-ok", 20000), "reply");
                        // Not saved, but still titled: the GUI lists the running chat under it.
                        TestAssert.True(probe.WaitForTitle("do not save", 10000), "first-message title reported");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                        TestAssert.Equal(0, probe.Sessions().Count, "no session line");
                        TestAssert.True(!Directory.Exists(Path.Combine(ws.Path, "chats")), "no chats folder");
                        TestAssert.Equal(1, server.TitleBodies.Count, "model asked for a title with history off too");
                    }
                }
            });

            TestRunner.Run("cli.autosave_after_load", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("continued-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string external = Path.Combine(ws.Path, "elsewhere", "kept chat.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(external));
                    File.WriteAllText(external, new JObject
                    {
                        ["title"] = "kept chat",
                        ["workingDirectory"] = ws.Path,
                        ["messages"] = new JArray
                        {
                            new JObject { ["role"] = "user", ["content"] = "earlier question" },
                            new JObject { ["role"] = "assistant", ["content"] = "earlier answer" }
                        }
                    }.ToString(), Encoding.UTF8);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/load \"" + external + "\"");
                        TestAssert.True(Program.WaitStdoutContains(cli, "earlier answer", 10000), "replayed");
                        cli.WriteLine("follow-up question");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");

                        TestAssert.Equal(external, probe.Sessions()[0], "saves back to the loaded file");
                        JObject saved = Program.WaitForSavedChat(external);
                        TestAssert.Equal("kept chat", (string)saved["title"], "title kept");
                        TestAssert.Equal(4, ((JArray)saved["messages"]).Count, "turn appended");
                        string chats = Path.Combine(ws.Path, "chats");
                        TestAssert.True(!Directory.Exists(chats) || Directory.GetFiles(chats).Length == 0, "nothing new in chats");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.load_switches_workspace", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("in-other-workspace-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string current = Program.UseProjectWorkspace(ws.Path, "current");
                    string other = Path.Combine(ws.Path, "other");
                    Directory.CreateDirectory(other);
                    string chatPath = Program.WriteChatFile(ws.Path, "other chat.json", "other chat", other);
                    string gonePath = Program.WriteChatFile(ws.Path, "gone chat.json", "gone chat", Path.Combine(ws.Path, "deleted"));

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        current))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        TestAssert.Equal(current, probe.LastWorkspace(), "starts in the setting's workspace");

                        cli.WriteLine("/load \"" + chatPath + "\"");
                        TestAssert.True(probe.WaitForWorkspace(other, 10000), "switched to the chat's workspace");
                        cli.WriteLine("continue there");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        TestAssert.Equal(other, (string)Program.WaitForSavedChat(chatPath)["workingDirectory"], "workspace kept");

                        // A chat whose folder is gone is imported into the current workspace.
                        string goneText = File.ReadAllText(gonePath);
                        cli.WriteLine("/load \"" + gonePath + "\"");
                        TestAssert.True(Program.WaitStderrContains(cli, "imported into", 10000), "missing workspace reported");
                        TestAssert.True(probe.WaitForWorkspace(current, 10000), "falls back to the setting");
                        TestAssert.True(probe.WaitForSessions(2, 10000), "copy saved");
                        string copy = probe.Sessions()[1];
                        TestAssert.Equal(
                            Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(current)),
                            Path.GetDirectoryName(copy), "copied into the current workspace");
                        JObject imported = Program.WaitForSavedChat(copy);
                        TestAssert.Equal(current, (string)imported["workingDirectory"], "rewritten to this workspace");
                        TestAssert.Equal("gone chat", (string)imported["title"], "title kept");
                        TestAssert.Equal(goneText, File.ReadAllText(gonePath), "original untouched");

                        cli.WriteLine("/clear");
                        TestAssert.True(probe.WaitForWorkspace(current, 10000), "new chat back in the setting's workspace");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.import", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("after-import-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string current = Program.UseProjectWorkspace(ws.Path, "current");
                    string other = Path.Combine(ws.Path, "other");
                    Directory.CreateDirectory(other);
                    string original = Program.WriteChatFile(ws.Path, "shared chat.json", "shared chat", other);
                    string originalText = File.ReadAllText(original);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        current))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/import \"" + original + "\"");
                        TestAssert.True(probe.WaitForSessions(1, 10000), "copy saved on import");

                        string copy = probe.Sessions()[0];
                        TestAssert.Equal(
                            Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(current)),
                            Path.GetDirectoryName(copy), "copied into the current workspace");
                        JObject saved = Program.WaitForSavedChat(copy);
                        TestAssert.Equal("shared chat", (string)saved["title"], "title kept");
                        TestAssert.Equal(current, (string)saved["workingDirectory"], "moved to this workspace");
                        TestAssert.Equal(2, ((JArray)saved["messages"]).Count, "messages copied");
                        TestAssert.True(Program.WaitStdoutContains(cli, "earlier answer", 10000), "replayed");
                        TestAssert.Equal(current, probe.LastWorkspace(), "workspace not switched");

                        cli.WriteLine("next question");
                        TestAssert.True(probe.WaitForSessions(2, 20000), "saved again");
                        TestAssert.Equal(copy, probe.Sessions()[1], "continues in the copy");
                        TestAssert.Equal(originalText, File.ReadAllText(original), "original untouched");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.model_title", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply-ok");
                    server.EnqueueContent("second-reply-ok");
                    server.TitleReply = "<think>short</think>\"Planning the Garden.\"";
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("what should I plant in spring");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        string session = probe.Sessions()[0];
                        TestAssert.Equal("Planning the Garden", (string)Program.WaitForSavedChat(session)["title"], "model title, cleaned");

                        List<string> titleRequests = server.TitleBodies;
                        TestAssert.Equal(1, titleRequests.Count, "one title request");
                        TestAssert.Contains(titleRequests[0], "what should I plant in spring", "first prompt sent");
                        TestAssert.Contains(titleRequests[0], "first-reply-ok", "first reply sent");

                        cli.WriteLine("and in autumn");
                        TestAssert.True(probe.WaitForSessions(2, 20000), "saved again");
                        TestAssert.Equal(1, server.TitleBodies.Count, "only after the first reply");
                        TestAssert.Equal("Planning the Garden", (string)Program.WaitForSavedChat(session)["title"], "title kept");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.model_title_off", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("reply-ok");
                    server.TitleReply = "Should Not Be Used";
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.SetSystemIniValue(ws.Path, "chattitlesbymodel=0");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("typed title please");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        TestAssert.Equal("typed title please", (string)Program.WaitForSavedChat(probe.Sessions()[0])["title"], "first-message title");
                        TestAssert.Equal(0, server.TitleBodies.Count, "no title request");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });
        }
    }
}
