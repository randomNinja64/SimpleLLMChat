using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>
    /// A packaged CLI with a knowledge folder and the fake server for chat and embeddings.
    /// It starts with RAG off so the pipe probe is connected before any indexing; each
    /// Reconcile rewrites the settings with RAG on and sends /reload, which runs one pass.
    /// What the index holds is read back the way the model sees it: the retrieved hits.
    /// </summary>
    internal sealed class RagRig : IDisposable
    {
        public const string Reply = "rag-reply";

        public readonly FakeOpenAiServer Server = new FakeOpenAiServer();
        public readonly TempWorkspace Ws = Program.PackageCliWorkspace();
        public readonly string Knowledge;
        public CliProcess Cli;
        public ChatPipeProbe Probe;
        private int _passes;
        private int _replies;

        public RagRig()
        {
            Server.StreamDelayMs = 0;
            Server.FixedReply = Reply;
            Knowledge = Ws.Combine("knowledge");
            Directory.CreateDirectory(Knowledge);
            WriteIni(false, "");
        }

        public string Exe { get { return Program.CliExe(Ws); } }

        /// <summary>
        /// Settings for the next start or /reload: knowledge folder, embeddings on the fake
        /// server, retrieval every turn, all hits (100), then <paramref name="extra"/>
        /// (later keys win).
        /// </summary>
        public void WriteIni(bool enabled, string extra)
        {
            Program.WriteCliIni(Ws.Path, Server.BaseUrl + "/v1", "", "");
            Program.AppendCliIni(Ws.Path,
                "[RAG]\r\n" +
                "ragenabled=" + (enabled ? "1" : "0") + "\r\n" +
                "ragknowledgepath=" + Knowledge + "\r\n" +
                "embeddingsmodel=test-embed\r\n" +
                "ragretrievemode=everyturn\r\n" +
                "ragmaxresults=100\r\n" +
                extra);
        }

        public void Start(string workingDirectory = null)
        {
            Cli = new CliProcess(Exe, "--no-banners", workingDirectory ?? Ws.Path);
            Probe = new ChatPipeProbe(Cli.Id);
            Probe.Start();
            TestAssert.True(Probe.WaitForReady(15000), "ready");
        }

        public void Stop()
        {
            if (Cli == null)
                return;
            Cli.WriteLine("/exit");
            Cli.WaitForExit(10000);
            Probe.Dispose();
            Cli.Dispose();
            Cli = null;
            Probe = null;
            _passes = 0;
            _replies = 0;
        }

        public string WriteFile(string relativePath, string content)
        {
            string path = Path.Combine(Knowledge, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        public static string Lines(string prefix, int count)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 1; i <= count; i++)
                sb.Append(prefix + i.ToString("000", CultureInfo.InvariantCulture) + "\r\n");
            return sb.ToString();
        }

        /// <summary>Runs one indexing pass with RAG on and returns its last event.</summary>
        public IndexingStatusEvent Reconcile(string extra = "")
        {
            if (Cli == null)
                Start();
            WriteIni(true, extra);
            return Command("/reload");
        }

        /// <summary>Sends a command that runs (or refuses) a pass and returns its last event.</summary>
        public IndexingStatusEvent Command(string command)
        {
            Cli.WriteLine(command);
            IndexingStatusEvent end = Probe.WaitForIndexingEnd(++_passes, 30000);
            TestAssert.True(end != null, "pass " + _passes + " ended");
            return end;
        }

        /// <summary>The events of the latest pass, from its first event to its end.</summary>
        public List<IndexingStatusEvent> LastPass()
        {
            List<IndexingStatusEvent> all = Probe.IndexingEvents();
            int end = -1, start = 0, ends = 0;
            for (int i = 0; i < all.Count; i++)
            {
                if (!IsEnd(all[i]))
                    continue;
                if (++ends == _passes)
                {
                    end = i;
                    break;
                }
                start = i + 1;
            }
            return end < 0 ? new List<IndexingStatusEvent>() : all.GetRange(start, end - start + 1);
        }

        private static bool IsEnd(IndexingStatusEvent ev)
        {
            return ev.Phase == ChatPipe.IndexingPhaseDone || ev.Phase == ChatPipe.IndexingPhaseCleared
                || ev.Phase == ChatPipe.IndexingPhaseError;
        }

        /// <summary>
        /// Sends <paramref name="question"/> and waits for the reply. Returns the user
        /// message the model got: the retrieved context merged with the question.
        /// </summary>
        public string Ask(string question)
        {
            // At the prompt, or the question would steer the last turn (no retrieval).
            if (!Program.WaitForPrompt(Cli, 30000))
                throw new TestFailureException("CLI never got back to its prompt before: " + question);
            int before = Server.ChatBodies.Count;
            Cli.WriteLine(question.Replace("\n", "<<NEWLINE>>"));
            _replies++;
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (Occurrences(Cli.Stdout, Reply) < _replies)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TestFailureException("no reply to: " + question);
                Thread.Sleep(25);
            }
            JArray messages = Program.MessagesOf(Server.ChatBodies[before]);
            return (string)messages[messages.Count - 1]["content"];
        }

        /// <summary>Stdout written since <paramref name="mark"/> (a length of Cli.Stdout).</summary>
        public string StdoutSince(int mark)
        {
            return Cli.Stdout.Substring(mark);
        }

        private static int Occurrences(string text, string needle)
        {
            int count = 0;
            for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + 1, StringComparison.Ordinal))
                count++;
            return count;
        }

        private static readonly Regex HitLine = new Regex(@"^(?<path>.+?):(?<start>\d+)-(?<end>\d+)  \(score ", RegexOptions.Multiline);

        /// <summary>The hits in retrieved context, in order: (path, start, end).</summary>
        public static List<Tuple<string, int, int>> Hits(string context)
        {
            List<Tuple<string, int, int>> hits = new List<Tuple<string, int, int>>();
            foreach (Match m in HitLine.Matches(context ?? ""))
            {
                hits.Add(Tuple.Create(m.Groups["path"].Value.Trim(),
                    int.Parse(m.Groups["start"].Value, CultureInfo.InvariantCulture),
                    int.Parse(m.Groups["end"].Value, CultureInfo.InvariantCulture)));
            }
            return hits;
        }

        /// <summary>Start lines of the indexed chunks of one file, as retrieval reports them, joined ascending.</summary>
        public string ChunkStarts(string fileName)
        {
            List<int> starts = Hits(Ask("list chunks"))
                .Where(h => string.Equals(Path.GetFileName(h.Item1), fileName, StringComparison.OrdinalIgnoreCase))
                .Select(h => h.Item2).ToList();
            starts.Sort();
            return string.Join(",", starts.Select(s => s.ToString(CultureInfo.InvariantCulture)).ToArray());
        }

        /// <summary>Texts embedded from <paramref name="mark"/> (a count of Server.EmbeddingsInputs) on.</summary>
        public List<string> EmbeddedSince(int mark)
        {
            List<string> all = Server.EmbeddingsInputs;
            return all.GetRange(mark, all.Count - mark);
        }

        public void Dispose()
        {
            try { Stop(); } catch { }
            Server.Dispose();
            Ws.Dispose();
        }
    }

    /// <summary>Knowledge indexing and retrieval, and chat recall, through the packaged CLI.</summary>
    internal static class RagTests
    {
        public static void Run()
        {
            IndexerTests();
            CorruptionTests();
            RetrievalTests();
            RecallTests();
        }

        private static void IndexerTests()
        {
            TestRunner.Run("rag.indexer_first_pass", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 130));
                    rag.WriteFile(Path.Combine("sub", "more.md"), RagRig.Lines("MORE-", 5));
                    rag.WriteFile("skipped.bin", "not an allowed extension");
                    rag.WriteFile("blank.txt", "  \r\n\r\n");
                    File.WriteAllBytes(Path.Combine(rag.Knowledge, "binary.txt"), new byte[] { 65, 0, 66, 0 });

                    TestAssert.Equal("done", rag.Reconcile().Phase, "final phase");
                    List<IndexingStatusEvent> pass = rag.LastPass();
                    TestAssert.Equal("start", pass[0].Phase, "first phase");
                    TestAssert.Equal(4, pass[0].Total, "allowed files counted");
                    IndexingStatusEvent lastProgress = pass.Last(e => e.Phase == "progress");
                    TestAssert.Equal(4, lastProgress.Current, "progress reaches the total");
                    TestAssert.Equal(1, rag.Server.EmbeddingsRequestCount, "one embeddings batch");
                    TestAssert.Equal("Bearer test-key", rag.Server.LastAuthorization, "api key sent");
                    TestAssert.Contains(rag.Server.LastBody, "\"model\":\"test-embed\"", "model sent");

                    // 60-line chunks with a 10-line overlap.
                    TestAssert.Equal("1,51,101", rag.ChunkStarts("notes.txt"), "notes chunk starts");
                    TestAssert.Equal("1", rag.ChunkStarts("more.md"), "small file is one chunk");
                    TestAssert.Equal("", rag.ChunkStarts("blank.txt"), "blank file has no chunks");
                    TestAssert.Equal("", rag.ChunkStarts("binary.txt"), "binary skipped");
                    TestAssert.Equal("", rag.ChunkStarts("skipped.bin"), "extension skipped");
                    TestAssert.Equal(4, RagRig.Hits(rag.Ask("all")).Count, "total chunks");
                }
            });

            TestRunner.Run("rag.indexer_incremental", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    string notes = rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 130));
                    string more = rag.WriteFile("more.md", RagRig.Lines("MORE-", 5));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "first pass");
                    TestAssert.Equal(1, rag.Server.EmbeddingsRequestCount, "first pass embeds");

                    string vectors = VectorsFile(rag);
                    string directory = Path.GetDirectoryName(vectors);
                    string manifest = Path.Combine(directory, "manifest.json");
                    DateTime old = DateTime.UtcNow.AddDays(-1);
                    File.SetLastWriteTimeUtc(vectors, old);
                    File.SetLastWriteTimeUtc(manifest, old);
                    DateTime vectorTime = File.GetLastWriteTimeUtc(vectors);
                    DateTime manifestTime = File.GetLastWriteTimeUtc(manifest);
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "unchanged pass");
                    TestAssert.True(manifestTime == File.GetLastWriteTimeUtc(manifest), "unchanged manifest not rewritten");
                    TestAssert.True(vectorTime == File.GetLastWriteTimeUtc(vectors), "unchanged vectors not rewritten");
                    TestAssert.Equal(1, rag.Server.EmbeddingsRequestCount, "unchanged files are not embedded again");
                    TestAssert.Equal(4, RagRig.Hits(rag.Ask("all")).Count, "unchanged pass keeps the vectors");

                    // Same content, new timestamp: read and compared, not embedded.
                    int requests = rag.Server.EmbeddingsRequestCount;
                    File.SetLastWriteTimeUtc(notes, DateTime.UtcNow.AddMinutes(5));
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "touched pass");
                    TestAssert.Equal(requests, rag.Server.EmbeddingsRequestCount, "touched file is not embedded again");
                    TestAssert.True(vectorTime == File.GetLastWriteTimeUtc(vectors), "touch writes only manifest");
                    TestAssert.Equal(1, Directory.GetFiles(directory, "vectors*.bin").Length, "no new batch for touch");

                    File.WriteAllText(more, RagRig.Lines("CHANGED-", 70));
                    File.SetLastWriteTimeUtc(more, DateTime.UtcNow.AddMinutes(10));
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "changed pass");
                    TestAssert.Equal(requests + 1, rag.Server.EmbeddingsRequestCount, "changed file embedded");
                    TestAssert.True(vectorTime == File.GetLastWriteTimeUtc(vectors), "original batch unchanged");
                    TestAssert.Equal(2, Directory.GetFiles(directory, "vectors*.bin").Length, "one incremental batch");
                    TestAssert.Equal("1,51", rag.ChunkStarts("more.md"), "changed file rechunked");
                    TestAssert.Equal("1,51,101", rag.ChunkStarts("notes.txt"), "other file untouched");

                    requests = rag.Server.EmbeddingsRequestCount;
                    File.Delete(more);
                    IndexingStatusEvent deleted = rag.Command("/buildindex");
                    TestAssert.Equal("done", deleted.Phase, "deleted pass");
                    TestAssert.Equal(1, deleted.FileCount, "file count after delete");
                    TestAssert.Equal(1, Directory.GetFiles(directory, "vectors*.bin").Length, "unused batch collected");
                    TestAssert.True(vectorTime == File.GetLastWriteTimeUtc(vectors), "deletion leaves base alone");
                    TestAssert.Equal(requests, rag.Server.EmbeddingsRequestCount, "delete needs no embedding");
                    List<Tuple<string, int, int>> hits = RagRig.Hits(rag.Ask("all"));
                    TestAssert.Equal(3, hits.Count, "deleted file's chunks removed");

                    // Changing a chunking setting, or the model, rebuilds everything.
                    requests = rag.Server.EmbeddingsRequestCount;
                    TestAssert.Equal("done", rag.Reconcile("indexchunklines=100\r\n").Phase, "rebuild pass");
                    TestAssert.True(rag.Server.EmbeddingsRequestCount > requests, "rebuild embeds again");
                    TestAssert.Equal("1,91", rag.ChunkStarts("notes.txt"), "rebuilt chunk starts");

                    requests = rag.Server.EmbeddingsRequestCount;
                    TestAssert.Equal("done", rag.Reconcile("indexchunklines=100\r\nembeddingsmodel=other-embed\r\n").Phase, "model change");
                    TestAssert.True(rag.Server.EmbeddingsRequestCount > requests, "new model embeds the documents again");

                    using (var otherServer = new FakeOpenAiServer())
                    {
                        string options = "indexchunklines=100\r\nembeddingsmodel=other-embed\r\n" +
                            "provider=Local\r\nembeddingsprovider=Store\r\nprovider.Store.llmserver=" + otherServer.BaseUrl + "/v1\r\n";
                        TestAssert.Equal("done", rag.Reconcile(options).Phase, "endpoint change");
                        TestAssert.True(otherServer.EmbeddingsRequestCount > 0, "new endpoint rebuilds index");
                        TestAssert.True(string.IsNullOrEmpty(otherServer.LastAuthorization), "no chat key sent to other server");
                    }
                }
            });

            TestRunner.Run("rag.indexer_embeddings_failure_keeps_old_index", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 30));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "first pass");

                    rag.WriteFile("new.txt", RagRig.Lines("NEW-", 30));
                    rag.Server.EmbeddingsStatusCode = 500;
                    IndexingStatusEvent failed = rag.Command("/buildindex");
                    TestAssert.Equal("error", failed.Phase, "failed pass");
                    TestAssert.Contains(failed.Message, "Embeddings failed", "message");
                    TestAssert.Contains(failed.Message, "index not saved", "says nothing was saved");

                    rag.Server.EmbeddingsStatusCode = 200;
                    List<Tuple<string, int, int>> hits = RagRig.Hits(rag.Ask("all"));
                    TestAssert.Equal(1, hits.Count, "saved index untouched");
                    TestAssert.Equal("notes.txt", Path.GetFileName(hits[0].Item1), "only the file indexed before");

                    // The file that failed is picked up once embeddings work again.
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "retry pass");
                    TestAssert.Equal(2, RagRig.Hits(rag.Ask("all")).Count, "new file indexed on retry");
                }
            });

            TestRunner.Run("rag.indexer_snippet_cap_covers_every_line", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // 30-character lines cost 36 each against a 100-character cap: two per chunk.
                    StringBuilder content = new StringBuilder();
                    for (int i = 1; i <= 20; i++)
                        content.Append("L" + i.ToString("00", CultureInfo.InvariantCulture) + new string('x', 27) + "\r\n");
                    rag.WriteFile("wide.txt", content.ToString());

                    TestAssert.Equal("done", rag.Reconcile("ragmaxsnippetlength=100\r\n").Phase, "pass");
                    TestAssert.Equal("1,3,5,7,9,11,13,15,17,19", rag.ChunkStarts("wide.txt"), "no line left between chunks");
                }
            });

            TestRunner.Run("rag.indexer_leaves_out_overlong_lines", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // A 115-character cap less the 15-character "File: blob.txt" label leaves 100
                    // for lines. 10-character lines cost 16 each; line 6 alone (156) exceeds it,
                    // so it fits in no chunk and is left out. Lines 7-11 plus the empty line
                    // after the final break (6) fit in one chunk.
                    StringBuilder content = new StringBuilder();
                    for (int i = 1; i <= 11; i++)
                    {
                        content.Append(i == 6
                            ? new string('B', 150)
                            : "L" + i.ToString("00", CultureInfo.InvariantCulture) + new string('x', 7));
                        content.Append("\r\n");
                    }
                    rag.WriteFile("blob.txt", content.ToString());
                    rag.WriteFile("oneline.txt", new string('Q', 300));

                    TestAssert.Equal("done", rag.Reconcile("ragmaxsnippetlength=115\r\nindexchunkoverlap=2\r\n").Phase, "pass");
                    // 1-5 stops before line 6; no overlap step-back into a 2-line repeat (4-5).
                    List<Tuple<string, int, int>> hits = RagRig.Hits(rag.Ask("all"));
                    List<Tuple<string, int, int>> blob = hits.Where(h => Path.GetFileName(h.Item1) == "blob.txt").OrderBy(h => h.Item2).ToList();
                    TestAssert.Equal("1,7", string.Join(",", blob.Select(h => h.Item2.ToString(CultureInfo.InvariantCulture)).ToArray()),
                        "overlong line skipped");
                    foreach (Tuple<string, int, int> hit in blob)
                        TestAssert.True(hit.Item2 > 6 || hit.Item3 < 6, "no chunk covers line 6");
                    TestAssert.True(!hits.Any(h => Path.GetFileName(h.Item1) == "oneline.txt"), "a single overlong line has no chunks");
                }
            });

            TestRunner.Run("rag.indexer_label_counts_against_snippet_cap", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // A 64-character file name makes a 71-character "File: ..." label. 90-character
                    // lines cost 96 each against a 200-character cap: two would fit without the
                    // label, but label + two lines would be embedded as 255 characters.
                    string name = new string('n', 60) + ".txt";
                    StringBuilder content = new StringBuilder();
                    for (int i = 1; i <= 4; i++)
                        content.Append(new string((char)('a' + i), 90) + "\r\n");
                    rag.WriteFile(name, content.ToString());

                    int mark = rag.Server.EmbeddingsInputs.Count;
                    TestAssert.Equal("done", rag.Reconcile("ragmaxsnippetlength=200\r\n").Phase, "pass");
                    List<string> embedded = rag.EmbeddedSince(mark);
                    TestAssert.Equal(4, embedded.Count, "one line per chunk");
                    foreach (string input in embedded)
                        TestAssert.True(input.Length <= 200, "embedded text within the cap (" + input.Length + ")");
                    TestAssert.Equal("1,2,3,4", rag.ChunkStarts(name), "chunk starts");
                }
            });

            TestRunner.Run("rag.indexer_reuses_unchanged_chunks", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // 150 lines: chunks start at 1, 51 and 101 (60 lines, overlap 10).
                    string notes = rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 150));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "first pass");
                    TestAssert.Equal(3, rag.Server.EmbeddingsInputCount, "three chunks embedded");

                    // Appending a line changes only the last chunk's text.
                    File.AppendAllText(notes, "LINE-151\r\n");
                    File.SetLastWriteTimeUtc(notes, DateTime.UtcNow.AddMinutes(5));
                    int mark = rag.Server.EmbeddingsInputs.Count;
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "changed pass");
                    List<string> embedded = rag.EmbeddedSince(mark);
                    TestAssert.Equal(1, embedded.Count, "only the changed chunk is embedded");
                    TestAssert.Contains(embedded[0], "LINE-151", "the last chunk");

                    List<IndexingStatusEvent> embedding = rag.LastPass().FindAll(p => p.Phase == "embedding");
                    TestAssert.Equal(2, embedding.Count, "embedding progress: before and after the request");
                    TestAssert.Equal("0/1", embedding[0].Current + "/" + embedding[0].Total, "counts chunks, from zero");
                    TestAssert.Equal("1/1", embedding[1].Current + "/" + embedding[1].Total, "then each request");
                    TestAssert.Equal("1,51,101", rag.ChunkStarts("notes.txt"), "same chunks, no duplicates");
                }
            });

            TestRunner.Run("rag.indexer_refuses_without_settings", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 5));
                    rag.Start();

                    IndexingStatusEvent disabled = rag.Command("/buildindex");
                    TestAssert.Equal("error", disabled.Phase, "disabled");
                    TestAssert.Contains(disabled.Message, "RAG is disabled", "disabled message");

                    IndexingStatusEvent noModel = rag.Reconcile("embeddingsmodel=\r\n");
                    TestAssert.Equal("error", noModel.Phase, "no model");
                    TestAssert.Contains(noModel.Message, "Embeddings model is required", "no model message");

                    TestAssert.Equal(0, rag.Server.EmbeddingsRequestCount, "nothing was sent");
                }
            });

            TestRunner.Run("rag.indexer_clear", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 5));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "first pass");
                    TestAssert.Equal(1, RagRig.Hits(rag.Ask("all")).Count, "indexed");

                    TestAssert.Equal("cleared", rag.Command("/clearindex").Phase, "phase");
                    TestAssert.Equal(0, RagRig.Hits(rag.Ask("all")).Count, "nothing retrieved after clear");

                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "reindex after clear");
                    TestAssert.Equal(1, RagRig.Hits(rag.Ask("all")).Count, "indexed again");
                }
            });

            TestRunner.Run("rag.scan_filter", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("a.md", "A-TEXT");
                    rag.WriteFile("b.bin", "B-TEXT");
                    rag.WriteFile("noextension", "C-TEXT");
                    rag.WriteFile(Path.Combine("sub", "deeper", "c.TXT"), "D-TEXT");
                    rag.WriteFile("tool.exe", "E-TEXT");
                    // A NUL within the first 8000 bytes marks a binary file; one past it does not.
                    File.WriteAllBytes(Path.Combine(rag.Knowledge, "earlynul.txt"), new byte[] { 65, 0, 66 });
                    // 8000 bytes of short lines, then the NUL.
                    byte[] late = new byte[8001];
                    for (int i = 0; i < late.Length; i++)
                        late[i] = (byte)(i % 50 == 49 ? '\n' : 'z');
                    late[late.Length - 1] = 0;
                    File.WriteAllBytes(Path.Combine(rag.Knowledge, "latenul.txt"), late);

                    // Defaults: text files, not binaries.
                    TestAssert.Equal("done", rag.Reconcile().Phase, "defaults pass");
                    string[] files = RagRig.Hits(rag.Ask("all")).Select(h => Path.GetFileName(h.Item1)).Distinct().OrderBy(f => f).ToArray();
                    TestAssert.Equal("a.md,c.TXT,latenul.txt", string.Join(",", files), "default extensions, any depth, NUL files skipped");

                    // Configured: normalized, blanks ignored.
                    TestAssert.Equal("done", rag.Reconcile("ragallowedextensions=md, .EXE,,\r\n").Phase, "configured pass");
                    files = RagRig.Hits(rag.Ask("all")).Select(h => Path.GetFileName(h.Item1)).Distinct().OrderBy(f => f).ToArray();
                    TestAssert.Equal("a.md,tool.exe", string.Join(",", files), "configured extensions");
                }
            });

            TestRunner.Run("rag.embeddings_batches_and_errors", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // 40 one-chunk files: more than one batch of 32.
                    for (int i = 0; i < 40; i++)
                        rag.WriteFile("f" + i.ToString("00", CultureInfo.InvariantCulture) + ".txt", "TEXT " + i);
                    TestAssert.Equal("done", rag.Reconcile().Phase, "pass");
                    TestAssert.Equal(2, rag.Server.EmbeddingsRequestCount, "split into batches");
                    TestAssert.Equal(40, rag.Server.EmbeddingsInputCount, "every chunk sent once");

                    rag.WriteFile("short.txt", "SHORT");
                    rag.Server.EmbeddingsVectorCount = 0;
                    IndexingStatusEvent shortResponse = rag.Command("/buildindex");
                    TestAssert.Equal("error", shortResponse.Phase, "short response fails");
                    TestAssert.Contains(shortResponse.Message, "fewer vectors than requested", "short response");

                    rag.Server.EmbeddingsVectorCount = 32;
                    rag.Server.EmbeddingsStatusCode = 500;
                    rag.WriteFile("http.txt", "HTTP");
                    IndexingStatusEvent http = rag.Command("/buildindex");
                    TestAssert.Equal("error", http.Phase, "http failure");
                    TestAssert.Contains(http.Message, "Embeddings request failed", "http failure message");
                }
            });

            // One indexer per index folder: a second CLI waits, told so, until the first is done.
            TestRunner.Run("rag.one_indexer_at_a_time", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 5));
                    rag.Start();
                    using (ManualResetEventSlim gate = new ManualResetEventSlim(false))
                    using (CliProcess second = new CliProcess(rag.Exe, "--no-banners", rag.Ws.Path))
                    using (ChatPipeProbe secondProbe = new ChatPipeProbe(second.Id))
                    {
                        secondProbe.Start();
                        TestAssert.True(secondProbe.WaitForReady(15000), "second ready");

                        rag.Server.EmbeddingsGate = gate;
                        rag.WriteIni(true, "");
                        rag.Cli.WriteLine("/reload");
                        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                        while (rag.Server.EmbeddingsRequestCount == 0 && !rag.Probe.IndexingEvents().Any(e => e.Phase == "embedding"))
                        {
                            TestAssert.True(DateTime.UtcNow < deadline, "first indexer running");
                            Thread.Sleep(25);
                        }

                        second.WriteLine("/reload");
                        deadline = DateTime.UtcNow.AddSeconds(15);
                        while (!secondProbe.IndexingEvents().Any(e => e.Phase == ChatPipe.IndexingPhaseWaiting))
                        {
                            TestAssert.True(DateTime.UtcNow < deadline, "second told to wait");
                            Thread.Sleep(25);
                        }
                        TestAssert.True(secondProbe.IndexingEvents().All(e => e.Phase != "start"), "second has not started");

                        gate.Set();
                        TestAssert.Equal("done", rag.Probe.WaitForIndexingEnd(1, 30000).Phase, "first done");
                        IndexingStatusEvent secondEnd = secondProbe.WaitForIndexingEnd(1, 30000);
                        TestAssert.True(secondEnd != null && secondEnd.Phase == "done", "second ran once the first was done");
                        rag.Server.EmbeddingsGate = null;
                        second.WriteLine("/exit");
                        second.WaitForExit(10000);
                    }
                }
            });

            TestRunner.Run("rag.index_survives_restart", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 130));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "indexed");
                    rag.Stop();

                    // A new process reads the saved index: nothing embedded but the question.
                    int mark = rag.Server.EmbeddingsInputs.Count;
                    rag.Start();
                    TestAssert.Equal("1,51,101", rag.ChunkStarts("notes.txt"), "chunks survive");
                    TestAssert.Equal(1, rag.EmbeddedSince(mark).Count, "only the question embedded");
                }
            });
        }

        /// <summary>The vectors file of the only document index in the data folder.</summary>
        private static string VectorsFile(RagRig rag)
        {
            string[] found = Directory.GetFiles(rag.Ws.Combine("rag-index"), "vectors*.bin", SearchOption.AllDirectories);
            TestAssert.Equal(1, found.Length, "one index");
            return found[0];
        }

        private static void CorruptionTests()
        {
            TestRunner.Run("rag.incremental_restart", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("keep.txt", "unchanged");
                    string path = rag.WriteFile("edit.txt", RagRig.Lines("BEFORE-", 120));
                    rag.WriteFile("remove.txt", "deleted");
                    TestAssert.Equal("done", rag.Reconcile().Phase, "initial pass");
                    rag.WriteFile("edit.txt", "changed");
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
                    File.Delete(Path.Combine(rag.Knowledge, "remove.txt"));
                    TestAssert.Equal("done", rag.Command("/buildindex").Phase, "incremental pass");
                    rag.Stop();
                    int mark = rag.Server.EmbeddingsInputs.Count;
                    rag.Start();
                    TestAssert.Equal("1", rag.ChunkStarts("edit.txt"), "only replacement survives");
                    TestAssert.Equal("1", rag.ChunkStarts("keep.txt"), "base survives");
                    TestAssert.Equal("", rag.ChunkStarts("remove.txt"), "deleted file stays deleted");
                    TestAssert.Equal(3, rag.EmbeddedSince(mark).Count, "only queries embedded");
                }
            });

            TestRunner.Run("rag.damaged_index_file", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 130));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "indexed");
                    rag.Stop();
                    string vectors = VectorsFile(rag);
                    byte[] whole = File.ReadAllBytes(vectors);

                    // Garbage, cut short, or gone: the next start rebuilds the index (the
                    // launch pass runs before the first turn's retrieval).
                    foreach (byte[] damaged in new[] { new byte[] { 1, 2, 3 }, whole.Take(whole.Length / 2).ToArray(), null })
                    {
                        vectors = VectorsFile(rag);
                        if (damaged == null)
                            File.Delete(vectors);
                        else
                            File.WriteAllBytes(vectors, damaged);
                        int inputs = rag.Server.EmbeddingsInputs.Count;
                        rag.Start();
                        TestAssert.Equal("1,51,101", rag.ChunkStarts("notes.txt"), "index rebuilt");
                        TestAssert.Equal(4, rag.EmbeddedSince(inputs).Count, "three chunks re-embedded, then the question");
                        rag.Stop();
                    }
                }
            });
        }

        private static void RetrievalTests()
        {
            TestRunner.Run("rag.ranking", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    // Each file's text picks its vector; the question is [1, 0].
                    rag.Server.EmbeddingFor = text =>
                        text.Contains("OPPOSITE") ? new[] { -1f, 0f } :
                        text.Contains("ORTHO") ? new[] { 0f, 1f } :
                        text.Contains("DIAG") ? new[] { 1f, 1f } :
                        text.Contains("NEAR") ? new[] { 1f, 0.1f } :
                        text.Contains("EXACT") ? new[] { 2f, 0f } :
                        text.Contains("ZERO") ? new[] { 0f, 0f } :
                        new[] { 1f, 0f };
                    foreach (string marker in new[] { "OPPOSITE", "ORTHO", "DIAG", "NEAR", "EXACT", "ZERO" })
                        rag.WriteFile(marker.ToLowerInvariant() + ".txt", marker);

                    TestAssert.Equal("done", rag.Reconcile("ragmaxresults=2\r\n").Phase, "indexed");
                    string[] top = RagRig.Hits(rag.Ask("rank")).Select(h => Path.GetFileName(h.Item1)).ToArray();
                    TestAssert.Equal("exact.txt,near.txt", string.Join(",", top), "top 2, best first whatever its length");

                    TestAssert.Equal("done", rag.Reconcile().Phase, "all results");
                    string[] all = RagRig.Hits(rag.Ask("rank")).Select(h => Path.GetFileName(h.Item1)).ToArray();
                    TestAssert.Equal("exact.txt,near.txt,diag.txt,ortho.txt,opposite.txt", string.Join(",", all),
                        "ranked, zero-length vector never a hit");
                }
            });

            TestRunner.Run("rag.retrieval_formats_hits", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    string notes = rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 130));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "indexed");

                    int mark = rag.Cli.Stdout.Length;
                    string sent = rag.Ask("what is on line one").Replace("\r\n", "\n");
                    TestAssert.Contains(sent, "Semantic search results for: what is on line one", "header");
                    TestAssert.Contains(sent, notes + ":1-60  (score ", "location line");
                    TestAssert.Contains(sent, "\n    LINE-001", "snippet indented");
                    TestAssert.Contains(sent, "    LINE-130", "last chunk included");
                    TestAssert.Contains(rag.StdoutSince(mark), "[reading notes.txt]", "file listed once");

                    TestAssert.Equal("done", rag.Reconcile("ragmaxresults=1\r\n").Phase, "one result");
                    TestAssert.Equal(1, RagRig.Hits(rag.Ask("q")).Count, "max results honoured");
                }
            });

            TestRunner.Run("rag.auto_context_merge", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    string notes = rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 10));
                    TestAssert.Equal("done", rag.Reconcile().Phase, "indexed");

                    int mark = rag.Cli.Stdout.Length;
                    string sent = rag.Ask("my question");
                    TestAssert.Contains(rag.StdoutSince(mark), "[reading notes.txt]", "status line");
                    TestAssert.True(sent.StartsWith("---Retrieved Context---\n", StringComparison.Ordinal), "block start");
                    TestAssert.Contains(sent, "LINE-010", "chunk text");
                    // What the model reads: the context, then the question.
                    TestAssert.True(sent.EndsWith("\n---End Retrieved Context---\n\n---\n\nmy question", StringComparison.Ordinal),
                        "question last");

                    // A prompt that already has a separator gets the context ahead of it.
                    string split = rag.Ask("preamble\n\n---\n\nq");
                    TestAssert.True(split.StartsWith("preamble\n\n---Retrieved Context---\n", StringComparison.Ordinal),
                        "context after the preamble");
                    TestAssert.True(split.EndsWith("\n\n---\n\nq", StringComparison.Ordinal), "separator kept");

                    TestAssert.Equal("   ", rag.Ask("   "), "blank question retrieves nothing");

                    // The embeddings server going away must not fail the turn.
                    rag.Server.EmbeddingsStatusCode = 500;
                    TestAssert.Equal("q", rag.Ask("q"), "embeddings failure retrieves nothing");
                    rag.Server.EmbeddingsStatusCode = 200;

                    // A source file deleted since indexing is skipped rather than quoted.
                    File.Delete(notes);
                    mark = rag.Cli.Stdout.Length;
                    TestAssert.Equal("q", rag.Ask("q"), "deleted source retrieves nothing");
                    TestAssert.True(rag.StdoutSince(mark).IndexOf("[reading", StringComparison.Ordinal) < 0, "deleted source has no status");

                    rag.WriteIni(false, "");
                    rag.Cli.WriteLine("/reload");
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 10));
                    TestAssert.Equal("q", rag.Ask("q"), "disabled retrieves nothing");
                }
            });
        }

        private static void RecallTests()
        {
            TestRunner.Run("rag.chat_exchange_chunks", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    string project = Program.UseProjectWorkspace(rag.Ws.Path, "project");
                    string chats = ChatsFolder(rag, project);
                    string garden = Path.Combine(chats, "garden.json");
                    Program.WriteExchangeChat(garden, "Garden plans", project,
                        "what grows in shade", "TOOL-OUTPUT-SECRET", "ferns and hostas", "and in sun", "tomatoes",
                        "---Retrieved Context---\nOLD-CONTEXT\n---End Retrieved Context---");

                    rag.WriteIni(false, "ragchathistory=1\r\n");
                    rag.Start(project);
                    string sent = rag.Ask("q").Replace("\r\n", "\n");

                    List<Tuple<string, int, int>> hits = RagRig.Hits(sent).Where(h => Path.GetFileName(h.Item1) == "garden.json")
                        .OrderBy(h => h.Item2).ToList();
                    TestAssert.Equal(2, hits.Count, "one chunk per exchange");
                    string[] lines = File.ReadAllLines(garden);
                    TestAssert.Contains(lines[hits[0].Item2 - 1], "{", "starts at the user message");
                    TestAssert.Contains(lines[hits[0].Item2], "\"role\": \"user\"", "the user message");
                    TestAssert.Equal(hits[1].Item2 - 1, hits[0].Item3, "runs to the next exchange");
                    TestAssert.Equal(lines.Length - 2, hits[1].Item3, "last runs to the last message");

                    TestAssert.Contains(sent, "Chat: Garden plans", "title");
                    TestAssert.Contains(sent, "User: what grows in shade", "user's words");
                    TestAssert.Contains(sent, "Assistant: ferns and hostas", "reply");
                    TestAssert.Contains(sent, "User: and in sun", "second exchange");
                    TestAssert.True(sent.IndexOf("OLD-CONTEXT", StringComparison.Ordinal) < 0, "earlier retrieval left out");
                    TestAssert.True(sent.IndexOf("TOOL-OUTPUT-SECRET", StringComparison.Ordinal) < 0, "tool output left out");
                }
            });

            TestRunner.Run("rag.chat_recall", () =>
            {
                using (RagRig rag = new RagRig())
                {
                    string project = Program.UseProjectWorkspace(rag.Ws.Path, "project");
                    string chats = ChatsFolder(rag, project);
                    string older = Path.Combine(chats, "older.json");
                    string other = Path.Combine(chats, "other.json");
                    string open = Path.Combine(chats, "open.json");
                    Program.WriteExchangeChat(older, "Older chat", project, "OLDER-QUESTION", null, "OLDER-ANSWER", "OLDER-FOLLOWUP", "OLDER-FOLLOWUP-ANSWER");
                    Program.WriteExchangeChat(other, "Other chat", project, "OTHER-QUESTION", null, "OTHER-ANSWER", null, null);
                    Program.WriteExchangeChat(open, "Open chat", project, "OPEN-QUESTION", null, "OPEN-ANSWER", null, null);

                    // Chats only: knowledge off. The loaded chat is the open one.
                    rag.WriteIni(false, "ragchathistory=1\r\n");
                    rag.Start(project);
                    rag.Cli.WriteLine("/load \"" + open + "\"");
                    int mark = rag.Cli.Stdout.Length;
                    string sent = rag.Ask("q");
                    string status = rag.StdoutSince(mark);
                    TestAssert.Contains(sent, "Earlier chats in this workspace matching: q", "chat section");
                    TestAssert.Contains(sent, older + ":", "file and lines for read/grep tools");
                    TestAssert.Contains(sent, "    User: OLDER-QUESTION", "exchange text, indented");
                    TestAssert.Contains(sent, "OTHER-ANSWER", "other chat");
                    TestAssert.True(sent.IndexOf("OPEN-QUESTION", StringComparison.Ordinal) < 0, "open chat left out");
                    TestAssert.True(sent.IndexOf("\"role\"", StringComparison.Ordinal) < 0, "no JSON quoted");
                    TestAssert.Contains(status, "[recalling 2 earlier chats]", "3 exchanges from 2 chats");
                    TestAssert.True(status.IndexOf("[reading", StringComparison.Ordinal) < 0, "no knowledge status");

                    // Nothing changed: only the question is embedded.
                    int inputs = rag.Server.EmbeddingsInputs.Count;
                    rag.Ask("q");
                    TestAssert.Equal(1, rag.EmbeddedSince(inputs).Count, "unchanged chats not embedded again");

                    // A deleted chat drops out of the index.
                    File.Delete(other);
                    mark = rag.Cli.Stdout.Length;
                    sent = rag.Ask("q");
                    TestAssert.True(sent.IndexOf("OTHER-ANSWER", StringComparison.Ordinal) < 0, "deleted chat gone");
                    TestAssert.Contains(rag.StdoutSince(mark), "[recalling 1 earlier chat]", "one chat left");

                    // Both on: top results of each, each with its own status line.
                    rag.WriteFile("notes.txt", RagRig.Lines("LINE-", 10));
                    TestAssert.Equal("done", rag.Reconcile("ragchathistory=1\r\nragmaxresults=1\r\n").Phase, "knowledge indexed");
                    mark = rag.Cli.Stdout.Length;
                    sent = rag.Ask("q");
                    status = rag.StdoutSince(mark);
                    TestAssert.Contains(sent, "Semantic search results for: q", "knowledge section");
                    TestAssert.Contains(sent, "Earlier chats in this workspace matching: q", "chat section");
                    TestAssert.Contains(status, "[reading notes.txt]", "knowledge status");
                    TestAssert.Contains(status, "[recalling 1 earlier chat]", "one result each");

                    // Off when history isn't kept.
                    rag.WriteIni(false, "ragchathistory=1\r\n");
                    Program.SetSystemIniValue(rag.Ws.Path, "chathistorylimit=0");
                    rag.Cli.WriteLine("/reload");
                    sent = rag.Ask("q");
                    TestAssert.True(sent.IndexOf("Earlier chats", StringComparison.Ordinal) < 0, "history off");
                }
            });
        }

        /// <summary>The folder chats started in <paramref name="project"/> are saved in (found by saving one, then removing it).</summary>
        private static string ChatsFolder(RagRig rag, string project)
        {
            using (CliProcess cli = new CliProcess(rag.Exe, "--no-banners", project))
            using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
            {
                probe.Start();
                TestAssert.True(probe.WaitForReady(15000), "ready");
                cli.WriteLine("hello");
                TestAssert.True(probe.WaitForSessions(1, 20000), "saved");
                string session = probe.Sessions()[0];
                cli.WriteLine("/exit");
                cli.WaitForExit(10000);
                File.Delete(session);
                return Path.GetDirectoryName(session);
            }
        }
    }
}
