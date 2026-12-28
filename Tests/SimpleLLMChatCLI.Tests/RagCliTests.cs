using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Packaged CLI: retrieved context and chat recall in a turn.</summary>
    internal static class RagCliTests
    {
        public static void Run()
        {
            TestRunner.Run("cli.rag_injects_whole_chunk", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (FakeOpenAiServer vectors = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("rag-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.AppendCliIni(ws.Path, "provider=Local\r\nragenabled=1\r\nembeddingsmodel=test-embed\r\n" +
                        "provider.Store.apikey=store-key\r\nprovider.Store.llmserver=" + vectors.BaseUrl + "/v1\r\nembeddingsprovider=Store\r\n");

                    // One 30-line file is a single chunk under the default 60-line chunk size.
                    StringBuilder notes = new StringBuilder();
                    for (int i = 1; i <= 30; i++)
                        notes.Append("RAGLINE-" + i.ToString("00", CultureInfo.InvariantCulture) + "\r\n");
                    string knowledge = Path.Combine(ws.Path, "modes", "Default", "knowledge");
                    Directory.CreateDirectory(knowledge);
                    File.WriteAllText(Path.Combine(knowledge, "notes.txt"), notes.ToString(), Encoding.UTF8);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("what do the notes say");
                        TestAssert.True(Program.WaitStdoutContains(cli, "rag-reply-ok", 30000), "reply");
                        TestAssert.Contains(cli.Stdout, "[reading notes.txt]", "status line");
                        TestAssert.True(server.EmbeddingsRequestCount == 0, "chat server received no embeddings");
                        TestAssert.True(vectors.EmbeddingsRequestCount >= 2, "index and query embedded");

                        TestAssert.Equal("Bearer store-key", vectors.LastAuthorization, "dedicated provider credentials");

                        // The chat request carries the whole chunk, not just its opening lines.
                        string chatBody = server.LastBody;
                        TestAssert.Contains(chatBody, "Retrieved Context", "context block");
                        TestAssert.Contains(chatBody, "RAGLINE-01", "first line");
                        TestAssert.Contains(chatBody, "RAGLINE-11", "line past the old 10-line cut");
                        TestAssert.Contains(chatBody, "RAGLINE-30", "last line");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.rag_status_hidden", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("quiet-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    // Both sources on (appended: later keys win over the ini's ragenabled=0);
                    // only the chat recall line hidden.
                    Program.AppendCliIni(ws.Path,
                        "ragenabled=1\r\nragchathistory=1\r\nembeddingsmodel=test-embed\r\nshowchatstatus=0\r\n");
                    string knowledge = Path.Combine(ws.Path, "modes", "Default", "knowledge");
                    Directory.CreateDirectory(knowledge);
                    File.WriteAllText(Path.Combine(knowledge, "notes.txt"), "DOC-LINE\r\n", Encoding.UTF8);
                    string project = Program.UseProjectWorkspace(ws.Path, "project");
                    string chats = Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(project));
                    Directory.CreateDirectory(chats);
                    Program.WriteExchangeChat(Path.Combine(chats, "earlier.json"), "Earlier chat", project,
                        "EARLIER-QUESTION", null, "EARLIER-ANSWER", null, null);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("quiet question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "quiet-reply-ok", 20000), "reply");
                        TestAssert.Contains(server.ChatBodies[0], "EARLIER-ANSWER", "chats still recalled");
                        TestAssert.Contains(server.ChatBodies[0], "DOC-LINE", "documents still retrieved");
                        TestAssert.True(cli.Stdout.IndexOf("[recalling", StringComparison.Ordinal) < 0, "chat line hidden");
                        TestAssert.Contains(cli.Stdout, "[reading notes.txt]", "document line still shown");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.chat_recall", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply-ok");
                    server.EnqueueContent("second-reply-ok");
                    server.EnqueueContent("third-reply-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    Program.SetSystemIniValue(ws.Path, "ragchathistory=1\r\nembeddingsmodel=test-embed\r\nragretrievemode=everyturn");
                    string project = Program.UseProjectWorkspace(ws.Path, "project");
                    string chats = Path.Combine(ws.Path, "chats", ChatWorkspace.FolderName(project));
                    Directory.CreateDirectory(chats);
                    string earlier = Path.Combine(chats, "earlier.json");
                    Program.WriteExchangeChat(earlier, "Earlier chat", project, "EARLIER-QUESTION", null, "EARLIER-ANSWER", null, null);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        project))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("new question");
                        TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                        TestAssert.Contains(cli.Stdout, "[recalling 1 earlier chat]", "status line");
                        string first = server.ChatBodies[0];
                        TestAssert.Contains(first, earlier.Replace("\\", "\\\\") + ":", "earlier chat's file and lines");
                        TestAssert.Contains(first, "EARLIER-ANSWER", "earlier exchange");

                        // Saved apart: the user's words in content, the retrieval in context.
                        string open = probe.Sessions()[0];
                        JObject question = (JObject)((JArray)Program.WaitForSavedChat(open)["messages"])[0];
                        TestAssert.Equal("new question", (string)question["content"], "content is what was typed");
                        TestAssert.Contains((string)question["context"], "EARLIER-ANSWER", "retrieval kept in context");

                        // Every turn: the open chat (saved after the first turn) is not recalled.
                        cli.WriteLine("second question");
                        TestAssert.True(probe.WaitForSessions(2, 20000), "saved again");
                        string second = server.ChatBodies[1];
                        TestAssert.Contains(second, "EARLIER-ANSWER", "earlier chat recalled again");
                        TestAssert.True(second.IndexOf(Path.GetFileName(open), StringComparison.Ordinal) < 0, "open chat not recalled");

                        // Loading the chat replays what was typed; the model still gets the context.
                        cli.WriteLine("/load \"" + open + "\"");
                        cli.WriteLine("third question");
                        TestAssert.True(probe.WaitForSessions(3, 20000), "saved after load");
                        TestAssert.True(Program.WaitStdoutContains(cli, "third-reply-ok", 10000), "third reply shown");
                        TestAssert.True(cli.Stdout.IndexOf("Retrieved Context", StringComparison.Ordinal) < 0,
                            "context never shown, live or in the replay");
                        JArray sent = (JArray)JObject.Parse(server.ChatBodies[2])["messages"];
                        TestAssert.Contains((string)sent[1]["content"], "Retrieved Context", "first question sent with its context");
                        TestAssert.True(((string)sent[1]["content"]).EndsWith("new question", StringComparison.Ordinal), "then the question");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });
        }
    }
}
