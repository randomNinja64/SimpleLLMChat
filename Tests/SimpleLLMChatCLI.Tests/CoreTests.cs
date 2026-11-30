using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using SimpleLLMChatCLI.RAG;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>In-process tests of small CLI and shared units.</summary>
    internal static class CoreTests
    {
        public static void Run()
        {
            TestRunner.Run("TokenEstimator.basic", () =>
            {
                TestAssert.Equal(0, TokenEstimator.ApproximateTokens(0), "zero");
                TestAssert.Equal(3, TokenEstimator.ApproximateTokens(10), "10/3");
                TestAssert.True(TokenEstimator.ShouldSummarize(3000, 1000), "summarize");
                TestAssert.True(!TokenEstimator.ShouldSummarize(100, 1000), "no summarize");
            });

            TestRunner.Run("TokenEstimator.tool_clearing_threshold", () =>
            {
                // 60% of a 1000-token window is 600 tokens, 1800 characters.
                TestAssert.True(TokenEstimator.IsUnderClearTarget(1800, 1000), "at 60%");
                TestAssert.True(!TokenEstimator.IsUnderClearTarget(1803, 1000), "just over 60%");
                TestAssert.True(!TokenEstimator.IsUnderClearTarget(0, 0), "no window size");
            });

            TestRunner.Run("ConsecutiveToolFailures.streak", () =>
            {
                int streak = 0;

                ConsecutiveToolFailures.Record(ref streak, 0, true, 1);
                TestAssert.Equal(0, streak, "limit 0 ignores failure");

                ConsecutiveToolFailures.Record(ref streak, 3, true, 1);
                ConsecutiveToolFailures.Record(ref streak, 3, true, 1);
                TestAssert.Equal(2, streak, "two failures");

                ConsecutiveToolFailures.Record(ref streak, 3, false, 1);
                TestAssert.Equal(2, streak, "non-run leaves streak");

                ConsecutiveToolFailures.Record(ref streak, 3, true, 0);
                TestAssert.Equal(0, streak, "success resets");

                ConsecutiveToolFailures.Record(ref streak, 3, true, 1);
                ConsecutiveToolFailures.Record(ref streak, 3, true, 2);
                ConsecutiveToolFailures.Record(ref streak, 3, true, -1);
                TestAssert.Equal(3, streak, "three failures");

                ConsecutiveToolFailures.Record(ref streak, 3, true, 0);
                TestAssert.Equal(0, streak, "later success clears a reached limit");
            });

            TestRunner.Run("ToolApproval.format", () =>
            {
                TestAssert.Equal(
                    "Run tool: read_file\n{\"filename\":\"a.txt\"}",
                    ToolApproval.FormatApprovalMessage("read_file", "{\\\"filename\\\":\\\"a.txt\\\"}"),
                    "escaped arguments shown unescaped");
                TestAssert.Equal(
                    "Run tool: run_shell_command\nJev confidence: 0.91\n{\"command\":\"echo hi\"}",
                    ToolApproval.FormatApprovalMessage("run_shell_command", "{\"command\":\"echo hi\"}", "0.91"),
                    "confidence line");
            });

            TestRunner.Run("JevDecisionClient.parse", () =>
            {
                JevGateDecision allow = JevDecisionClient.ParseResponse(
                    "{\"answers\":{\"gate\":{\"type\":\"choice\",\"choice\":\"allow\",\"confidence\":0.91}}}");
                TestAssert.Equal("Allow", allow.Choice.ToString(), "allow");
                TestAssert.True(allow.Confidence.HasValue, "allow confidence present");
                TestAssert.Equal("0.91", allow.Confidence.Value.ToString("0.00", CultureInfo.InvariantCulture), "allow confidence");

                JevGateDecision confirm = JevDecisionClient.ParseResponse(
                    "{\"answers\":{\"gate\":{\"choice\":\"confirm\",\"confidence\":0.42}}}");
                TestAssert.Equal("Confirm", confirm.Choice.ToString(), "confirm");
                TestAssert.Equal("0.42", confirm.Confidence.Value.ToString("0.00", CultureInfo.InvariantCulture), "confirm confidence");

                JevGateDecision missing = JevDecisionClient.ParseResponse("{\"model\":\"jev-latest\"}");
                TestAssert.Equal("Confirm", missing.Choice.ToString(), "missing");
                TestAssert.True(!missing.Confidence.HasValue, "missing confidence");

                JevGateDecision error = JevDecisionClient.ParseResponse("{\"error\":{\"message\":\"nope\"}}");
                TestAssert.Equal("Confirm", error.Choice.ToString(), "error body");
                TestAssert.True(!error.Confidence.HasValue, "error confidence");

                var messages = new List<JevContextMessage>();
                messages.Add(new JevContextMessage { Role = "user", Text = "too old" });
                messages.Add(new JevContextMessage { Role = "user", Text = "please read" });
                messages.Add(new JevContextMessage { Role = "assistant", Text = "reading" });
                messages.Add(new JevContextMessage { Role = "tool", Text = new string('x', 600) + "TAIL" });
                string request = JevDecisionClient.BuildRequestJson(
                    "", "read_file", "{}", "Read a file from disk", messages);
                TestAssert.True(request.IndexOf("\"model\"", StringComparison.Ordinal) < 0, "model omitted");
                TestAssert.Contains(request, "\"allow\"", "allow criterion");
                TestAssert.Contains(request, "\"confirm\"", "confirm criterion");
                TestAssert.Contains(request, "Read a file from disk", "description");
                TestAssert.Contains(request, "please read", "recent user");
                TestAssert.True(request.IndexOf("too old", StringComparison.Ordinal) < 0, "older than 3 dropped");
                TestAssert.True(request.IndexOf("TAIL", StringComparison.Ordinal) < 0, "long message truncated");
                TestAssert.Contains(request, "...", "truncation mark");
            });

            TestRunner.Run("ToolResultParser.json", () =>
            {
                string text, image, mime;
                ToolResultParser.Parse("{\"text\":\"hi\",\"image\":{\"data\":\"QQ==\",\"mime\":\"image/png\"}}",
                    out text, out image, out mime);
                TestAssert.Equal("hi", text, "text");
                TestAssert.Equal("QQ==", image, "image");
                TestAssert.Equal("image/png", mime, "mime");

                ToolResultParser.Parse(
                    "{\"text\":\"captured\",\"image\":{\"data\":\"QQ==\",\"mime\":\"image/jpeg\"}}",
                    "curl: (23) Failed writing body\n",
                    out text, out image, out mime);
                TestAssert.Equal("captured\ncurl: (23) Failed writing body\n", text, "stderr kept as text");
                TestAssert.Equal("QQ==", image, "image kept");
                TestAssert.Equal("image/jpeg", mime, "mime kept");
            });

            TestRunner.Run("VectorStore.search", () =>
            {
                VectorStore store = new VectorStore();
                store.Add(new ChunkVector
                {
                    File = "a.txt",
                    StartLine = 1,
                    EndLine = 2,
                    Embedding = new float[] { 1f, 0f, 0f }
                });
                store.Add(new ChunkVector
                {
                    File = "b.txt",
                    StartLine = 1,
                    EndLine = 2,
                    Embedding = new float[] { 0f, 1f, 0f }
                });
                List<ChunkHit> hits = store.Search(new float[] { 1f, 0f, 0f }, 1);
                TestAssert.Equal(1, hits.Count, "count");
                TestAssert.Equal("a.txt", hits[0].Chunk.File, "top file");
            });

            TestRunner.Run("DataDirArgs.apply", () =>
            {
                string saved = AppPaths.DataDirectoryOverride;
                try
                {
                    string[] rest = DataDirArgs.Apply(new[] { "-o", "--data-dir", "C:\\data one", "ping" });
                    TestAssert.Equal("C:\\data one", AppPaths.DataDirectoryOverride, "path set");
                    TestAssert.Equal("-o ping", string.Join(" ", rest), "flag and path removed");
                    TestAssert.Equal("--data-dir \"C:\\data one\"", DataDirArgs.ToArgument(), "forwarded quoted");

                    DataDirArgs.Apply(new[] { "--data-dir", "C:\\" });
                    TestAssert.Equal("--data-dir \"C:\\\\\"", DataDirArgs.ToArgument(), "trailing backslash doubled");

                    bool threw = false;
                    try { DataDirArgs.Apply(new[] { "--data-dir" }); }
                    catch (ArgumentException) { threw = true; }
                    TestAssert.True(threw, "missing path rejected");
                }
                finally
                {
                    AppPaths.DataDirectoryOverride = saved;
                }
            });

            // The GUI runs one CLI per open chat; each claims its session file.
            TestRunner.Run("ChatHistory.claims", () =>
            {
                string saved = AppPaths.DataDirectoryOverride;
                using (TempWorkspace ws = new TempWorkspace("cli-claims"))
                {
                    try
                    {
                        AppPaths.DataDirectoryOverride = ws.Path;
                        string workspace = ws.Combine("project");

                        // Started in the same second: the first name is claimed, so the second gets another.
                        string first = ChatHistory.NewSessionPath(workspace);
                        string second = ChatHistory.NewSessionPath(workspace);
                        TestAssert.True(!string.Equals(first, second, StringComparison.OrdinalIgnoreCase),
                            "different names: " + first + " / " + second);

                        // Pruning skips a file another CLI has claimed.
                        ChatHistory.ReleaseClaim();
                        string folder = Path.GetDirectoryName(first);
                        Directory.CreateDirectory(folder);
                        string oldest = Path.Combine(folder, "a.json");
                        string claimed = Path.Combine(folder, "b.json");
                        string older = Path.Combine(folder, "c.json");
                        string current = Path.Combine(folder, "d.json");
                        string[] files = { oldest, claimed, older, current };
                        for (int i = 0; i < files.Length; i++)
                        {
                            File.WriteAllText(files[i], "{}");
                            File.SetLastWriteTime(files[i], new DateTime(2026, 1, 1 + i));
                        }
                        using (new System.Threading.Mutex(false, ChatHistory.ClaimName(claimed)))
                            ChatHistory.Prune(1, current);
                        TestAssert.True(File.Exists(current), "current kept");
                        TestAssert.True(File.Exists(claimed), "claimed kept");
                        TestAssert.True(!File.Exists(older) && !File.Exists(oldest), "unclaimed beyond the limit pruned");
                    }
                    finally
                    {
                        ChatHistory.ReleaseClaim();
                        AppPaths.DataDirectoryOverride = saved;
                    }
                }
            });

            // One indexer per index folder: a second waits, told so, until the first is done.
            TestRunner.Run("IndexLock.one_at_a_time", () =>
            {
                using (TempWorkspace ws = new TempWorkspace("cli-indexlock"))
                {
                    string dir = ws.Combine("index");
                    var entered = new System.Threading.ManualResetEventSlim(false);
                    var release = new System.Threading.ManualResetEventSlim(false);
                    var waited = new System.Threading.ManualResetEventSlim(false);
                    bool secondRan = false;

                    var first = new System.Threading.Thread(() =>
                        IndexLock.Run(dir, null, () => { entered.Set(); release.Wait(10000); }));
                    first.Start();
                    TestAssert.True(entered.Wait(5000), "first indexer running");

                    var second = new System.Threading.Thread(() =>
                        IndexLock.Run(dir, () => waited.Set(), () => { secondRan = true; }));
                    second.Start();
                    TestAssert.True(waited.Wait(5000), "second told to wait");
                    bool ranEarly = secondRan;

                    release.Set();
                    TestAssert.True(second.Join(5000), "second ran once the first was done");
                    first.Join(5000);
                    TestAssert.True(!ranEarly && secondRan, "one at a time");
                }
            });

            TestRunner.Run("Ini.ConfigHandler", () =>
            {
                using (TempWorkspace ws = new TempWorkspace("cli-ini"))
                {
                    string path = ws.Combine("globalsettings.ini");
                    File.WriteAllText(path,
                        "[System]\r\napikey=k\r\nllmserver=http://127.0.0.1\r\nmodel=m\r\n",
                        Encoding.UTF8);
                    ConfigHandler cfg = new ConfigHandler(path, path);
                    TestAssert.Equal("k", cfg.GetConfigValue("apikey"), "apikey");
                    TestAssert.Equal("m", cfg.GetConfigValue("model"), "model");
                }
            });

            TestRunner.Run("ImageEncoder.mime", () =>
            {
                TestAssert.Equal("image/jpeg", ImageEncoder.GuessMime("photo.JPG"), "jpeg");
                TestAssert.Equal("image/jpeg", ImageEncoder.GuessMime("x.jpeg"), "jpeg long");
                TestAssert.Equal("image/png", ImageEncoder.GuessMime("shot.PNG"), "png");
                TestAssert.Equal("image/gif", ImageEncoder.GuessMime("a.gif"), "gif");
                TestAssert.Equal("image/webp", ImageEncoder.GuessMime("a.webp"), "webp");
                TestAssert.Equal("image/png", ImageEncoder.GuessMime("unknown.bin"), "default");
                TestAssert.Equal("image/png", ImageEncoder.GuessMime(null), "null");
            });

            TestRunner.Run("ChatPipe.ready_parse", () =>
            {
                TestAssert.True(!ChatPipe.TryParseReadyLine("STATUS tokens=1"), "not ready");
                string workspace;
                TestAssert.True(ChatPipe.TryParseReadyLine(ChatPipe.FormatReady(@"C:\My Work\app"), out workspace), "ready");
                TestAssert.Equal(@"C:\My Work\app", workspace, "workspace round trip");
                TestAssert.True(!ChatPipe.TryParseReadyLine("STATUS ready"), "workspace required");
                TestAssert.True(ChatWorkspace.FolderName(@"C:\Work\App").StartsWith("App-"), "folder name");
                // Folder names differ only in case, which Windows treats as the same folder.
                TestAssert.True(string.Equals(ChatWorkspace.FolderName(@"C:\Work\App"), ChatWorkspace.FolderName(@"c:\work\app\"),
                    StringComparison.OrdinalIgnoreCase), "case and slash insensitive");
                TestAssert.True(ChatWorkspace.FolderName(@"C:\Work\App") != ChatWorkspace.FolderName(@"D:\Work\App"), "same name, different folder");
                TestAssert.True(ChatWorkspace.FolderName(@"C:\").StartsWith("C-"), "drive root");
            });

            TestRunner.Run("ChatPipe.approval_roundtrip", () =>
            {
                string args = "{\"command\":\"echo hi\\nnext\"}";
                string line = ChatPipe.FormatApproval("run_shell_command", args);
                string name, parsed, confidence;
                TestAssert.True(ChatPipe.TryParseApprovalLine(line, out name, out parsed, out confidence), "parse");
                TestAssert.Equal("run_shell_command", name, "name");
                TestAssert.Equal(args, parsed, "args");
                TestAssert.True(string.IsNullOrEmpty(confidence), "no confidence");

                string withConfidence = ChatPipe.FormatApproval("run_shell_command", args, 0.91);
                TestAssert.True(ChatPipe.TryParseApprovalLine(withConfidence, out name, out parsed, out confidence), "parse confidence");
                TestAssert.Equal("0.91", confidence, "confidence");
                TestAssert.Equal(args, parsed, "args with confidence");
            });

            TestRunner.Run("transcript.clean_model_title", () =>
            {
                TestAssert.Equal("Fixing the build", ChatTranscript.CleanModelTitle("\"Fixing the build.\""), "quotes and period");
                TestAssert.Equal("Debugging the parser", ChatTranscript.CleanModelTitle("Title: Debugging the parser"), "label");
                TestAssert.Equal("Plan", ChatTranscript.CleanModelTitle("<think>a\nb</think>\n\n**Plan**\nmore text"), "thinking, markdown, first line");
                TestAssert.True(ChatTranscript.CleanModelTitle("  \n ") == null, "blank");
                TestAssert.True(ChatTranscript.CleanModelTitle(null) == null, "failed request");
                TestAssert.True(ChatTranscript.CleanModelTitle(new string('x', 200)).Length <= 63, "capped like a typed title");
            });

            TestRunner.Run("config.per_tool_auto_approval", () =>
            {
                using (TempWorkspace ws = new TempWorkspace("approval-ini"))
                {
                    string path = ws.Combine("globalsettings.ini");

                    File.WriteAllText(path, "[Tools]\r\nautoapprovaltools=read_file\r\ntoolsrequiringapproval=run_shell_command\r\n");
                    TurnSettings perTool = TurnSettings.FromConfig(new ConfigHandler(path, path), false);
                    TestAssert.True(perTool.AutoApprovalSet.Contains("READ_FILE"), "listed tool is auto");
                    TestAssert.True(!perTool.AutoApprovalSet.Contains("run_shell_command"), "unlisted tool is not auto");
                }
            });
        }
    }
}
