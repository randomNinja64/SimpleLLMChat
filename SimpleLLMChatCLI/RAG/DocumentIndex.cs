using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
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
    }

    public class IndexManifest
    {
        public string KnowledgePath;
        public string EmbeddingsModel;
        public int IndexChunkLines;
        public int IndexChunkOverlap;
        public int RagMaxSnippetLength;
        public Dictionary<string, IndexFileEntry> Files =
            new Dictionary<string, IndexFileEntry>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// On-disk document index: manifest.json + vectors.bin under rag-index/{md5(path)}/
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
            index.Vectors = VectorStore.Load(index.VectorsPath, index.FromStored);

            // Files listed but no vectors: the vectors file is damaged or gone (a damaged one
            // loads empty). Forget the manifest too, so the next pass sees every file as new
            // and rebuilds the index; otherwise the files would count as indexed and
            // unchanged, with nothing to retrieve, until each one changed. (An index of only
            // blank files also lands here; re-reading them embeds nothing.)
            if (index.Vectors.Count == 0 && index.Manifest.Files.Count > 0)
                index.Manifest = new IndexManifest();
            return index;
        }

        public void Save()
        {
            if (!Directory.Exists(IndexDir))
                Directory.CreateDirectory(IndexDir);

            Manifest.KnowledgePath = KnowledgePath;

            // Each file is swapped in whole, vectors first: if the manifest write then fails,
            // the old manifest only makes the next reconcile re-embed what changed, whereas
            // a new manifest over old vectors would mark files indexed that have no vectors.
            Vectors.Save(VectorsPath, ToDisplayPath);
            JObject json = JObject.FromObject(Manifest);
            json["Files"] = JObject.FromObject(MapFiles(Manifest.Files, ToDisplayPath));
            AtomicFile.WriteAllBytes(ManifestPath, new UTF8Encoding(false).GetBytes(json.ToString(Formatting.Indented)));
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
                    mapped[map(kvp.Key)] = kvp.Value;
            }
            return mapped;
        }

        public void Clear()
        {
            Vectors.Clear();
            Manifest.Files.Clear();
            try
            {
                if (File.Exists(VectorsPath))
                    File.Delete(VectorsPath);
                if (File.Exists(ManifestPath))
                    File.Delete(ManifestPath);
            }
            catch { }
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
