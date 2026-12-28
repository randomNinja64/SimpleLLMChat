using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SimpleLLMChatCLI.RAG
{
    /// <summary>
    /// Per-file bookkeeping for incremental re-indexing.
    /// <see cref="Mtime"/> skips disk reads on reconcile; <see cref="Hash"/> confirms content when read.
    /// </summary>
    public class IndexFileEntry
    {
        public string Hash;
        public long Mtime;
        // Older indexes and the first batch use vectors.bin.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public Guid Segment;
        [JsonIgnore] public bool Pending;
    }

    public class IndexManifest
    {
        public Guid Revision;
        public string KnowledgePath;
        public string EmbeddingsModel;
        public string EmbeddingsEndpoint;
        public int IndexChunkLines;
        public int IndexChunkOverlap;
        public int RagMaxSnippetLength;
        public Dictionary<string, IndexFileEntry> Files =
            new Dictionary<string, IndexFileEntry>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// On-disk document index: manifest.json + immutable vector batches under rag-index/{md5(path)}/
    /// (see RagIndexPaths). In memory, files are full paths; on disk they are stored
    /// relative to the indexed folder, so moving the folder (a renamed mode, a moved data
    /// folder) keeps the index. Full paths written by older versions still load.
    /// Holds a process-wide cache so retrieval does not re-read vectors.bin every turn.
    /// </summary>
    public class DocumentIndex
    {
        private static readonly object CurrentGate = new object();
        private static DocumentIndex _current;

        public string KnowledgePath { get; private set; }
        public string IndexDir { get; private set; }
        public IndexManifest Manifest { get; private set; }
        public VectorStore Vectors { get; private set; }

        public bool HasIndex
        {
            get { return Vectors != null && Vectors.Count > 0; }
        }

        public string ManifestPath
        {
            get { return Path.Combine(IndexDir, "manifest.json"); }
        }

        public string VectorsPath
        {
            get { return Path.Combine(IndexDir, "vectors.bin"); }
        }

        /// <summary>
        /// Returns the cached index for the configured knowledge path, (re)loading from disk
        /// if the cache is empty or the knowledge path changed.
        /// </summary>
        public static DocumentIndex GetCurrent(ConfigHandler config)
        {
            string knowledgePath = ResolveKnowledgePath(config);
            lock (CurrentGate)
            {
                if (_current != null
                    && string.Equals(_current.KnowledgePath, knowledgePath, StringComparison.OrdinalIgnoreCase))
                    return _current;

                _current = LoadFor(knowledgePath);
                return _current;
            }
        }

        /// <summary>Replaces the cached index (called by the indexer after a run).</summary>
        public static void SetCurrent(DocumentIndex index)
        {
            lock (CurrentGate) { _current = index; }
        }

        /// <summary>Drops the cached index so the next access reloads from disk.</summary>
        public static void Invalidate()
        {
            lock (CurrentGate) { _current = null; }
        }

        /// <summary>The configured knowledge folder, else knowledge\ in the mode's folder.</summary>
        public static string ResolveKnowledgePath(ConfigHandler config)
        {
            string path = config != null ? config.Get(AppSettings.RagKnowledgePath) : null;
            if (string.IsNullOrEmpty(path))
                return Path.Combine(config != null ? config.DataDirectory : AppPaths.DataRoot, "knowledge");
            try
            {
                // Relative paths are taken from the app folder, not the working directory.
                return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    Environment.ExpandEnvironmentVariables(path.Trim())));
            }
            catch
            {
                return path.Trim();
            }
        }

        public static DocumentIndex LoadFor(string knowledgePath)
        {
            DocumentIndex index = new DocumentIndex();
            index.KnowledgePath = knowledgePath;
            index.IndexDir = RagIndexPaths.DirectoryFor(knowledgePath);
            index.Manifest = LoadManifest(index.ManifestPath) ?? new IndexManifest();
            index.Manifest.Files = MapFiles(index.Manifest.Files, index.FromStored);
            index.Vectors = new VectorStore();
            foreach (Guid id in index.Segments())
            {
                // A batch can contain stale records for files since replaced or deleted.
                bool loaded = index.Vectors.ReadSegment(index.SegmentPath(id), index.FromStored,
                    file => index.Manifest.Files.TryGetValue(file, out IndexFileEntry entry) && entry.Segment == id);
                if (!loaded)
                {
                    // Never treat a partial index as up to date.
                    index.Manifest = new IndexManifest { Revision = index.Manifest.Revision };
                    index.Vectors.Clear();
                    break;
                }
            }
            return index;
        }

        private string SegmentPath(Guid id)
        {
            return id == Guid.Empty ? VectorsPath : Path.Combine(IndexDir, "vectors-" + id.ToString("N") + ".bin");
        }

        private HashSet<Guid> Segments()
        {
            return new HashSet<Guid>(Manifest.Files.Values.Where(e => !e.Pending).Select(e => e.Segment));
        }

        // Chat recall can spend time embedding while a different CLI commits an update.
        // Check the revision under the same cross-process lock as the commit.
        internal bool TrySaveCurrent()
        {
            bool saved = false;
            IndexLock.Run(IndexDir, null, () =>
            {
                IndexManifest current = LoadManifest(ManifestPath);
                if ((current == null ? Guid.Empty : current.Revision) != Manifest.Revision)
                    return;
                Save();
                saved = true;
            });
            return saved;
        }

        public void Save()
        {
            Manifest.KnowledgePath = KnowledgePath;

            // Publish the manifest last. Until that atomic swap, the old batches are
            // untouched. A timestamp-only change or deletion needs no vector write.
            if (Manifest.Files.Values.Any(e => e.Pending))
            {
                bool compact = Segments().Count >= 32; // Bound the batches opened at startup.
                Guid id = File.Exists(VectorsPath) ? Guid.NewGuid() : Guid.Empty;
                Vectors.Save(SegmentPath(id), ToDisplayPath, v => compact || Manifest.Files[v.File].Pending);
                foreach (var entry in Manifest.Files.Values.Where(e => compact || e.Pending))
                {
                    entry.Segment = id;
                    entry.Pending = false;
                }
            }
            Manifest.Revision = Guid.NewGuid();
            JObject json = JObject.FromObject(Manifest);
            json["Files"] = JObject.FromObject(MapFiles(Manifest.Files, ToDisplayPath));
            AtomicFile.WriteAllBytes(ManifestPath, new UTF8Encoding(false).GetBytes(json.ToString(Formatting.None)));
            CollectUnusedSegments();
        }

        private void CollectUnusedSegments()
        {
            if (!Directory.Exists(IndexDir))
                return;
            var live = Segments();
            foreach (string path in Directory.GetFiles(IndexDir, "vectors*.bin"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                Guid id = Guid.Empty;
                if (name != "vectors" && !(name.StartsWith("vectors-", StringComparison.Ordinal)
                    && Guid.TryParseExact(name.Substring(8), "N", out id)))
                    continue;
                if (live.Contains(id))
                    continue;
                try { File.Delete(path); }
                catch (IOException) { } // A reader may still have it open. Retry next save.
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>A stored file as a full path: relative ones are under the indexed folder.</summary>
        private string FromStored(string file)
        {
            if (string.IsNullOrEmpty(file))
                return file;
            try { return DocumentScanFilter.NormalizePath(Path.Combine(KnowledgePath, file)); }
            catch (ArgumentException) { return file; }
        }

        private static Dictionary<string, IndexFileEntry> MapFiles(Dictionary<string, IndexFileEntry> files, Func<string, string> map)
        {
            var mapped = new Dictionary<string, IndexFileEntry>(StringComparer.OrdinalIgnoreCase);
            if (files != null)
            {
                foreach (var kvp in files)
                    if (kvp.Value != null)
                        mapped[map(kvp.Key)] = kvp.Value;
            }
            return mapped;
        }

        public void Clear()
        {
            Vectors.Clear();
            Manifest.Files.Clear();
            if (File.Exists(ManifestPath)) File.Delete(ManifestPath);
            CollectUnusedSegments();
        }

        public List<ChunkVector> GetFileVectors(string filePath)
        {
            return Vectors.GetByFile(DocumentScanFilter.NormalizePath(filePath));
        }

        public void RemoveFileData(string filePath)
        {
            string key = DocumentScanFilter.NormalizePath(filePath);
            Vectors.RemoveByFile(key);
            Manifest.Files.Remove(key);
        }

        /// <summary>The path relative to the indexed folder, or as given when it is outside it.</summary>
        public string ToDisplayPath(string absolutePath)
        {
            try
            {
                string root = KnowledgePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (absolutePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return absolutePath.Substring(root.Length);
            }
            catch { }
            return absolutePath;
        }

        /// <summary>True when stored index params differ from current config (requires full rebuild).</summary>
        public bool ParamsMismatch(ConfigHandler config)
        {
            if (config == null)
                return true;
            if (Manifest.EmbeddingsEndpoint != config.EmbeddingsProvider?.ServerUrl)
                return true;
            string model = config.Get(AppSettings.EmbeddingsModel);
            if (!string.Equals(Manifest.EmbeddingsModel ?? string.Empty, model, StringComparison.Ordinal))
                return true;
            if (Manifest.IndexChunkLines != config.Get(AppSettings.IndexChunkLines))
                return true;
            if (Manifest.IndexChunkOverlap != config.Get(AppSettings.IndexChunkOverlap))
                return true;
            if (Manifest.RagMaxSnippetLength != config.Get(AppSettings.RagMaxSnippetLength))
                return true;
            return false;
        }

        private static IndexManifest LoadManifest(string path)
        {
            if (!File.Exists(path))
                return null;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonConvert.DeserializeObject<IndexManifest>(json);
            }
            catch
            {
                return null;
            }
        }
    }
}
