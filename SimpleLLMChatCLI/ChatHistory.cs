using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// The auto-saved sessions, one folder per workspace (see <see cref="ChatWorkspace"/>):
    /// naming a new session's file, and pruning a workspace's oldest beyond the limit.
    /// The session file this process is using is claimed with a named mutex, so another CLI
    /// (the GUI runs one per open chat) neither takes its name nor prunes it.
    /// </summary>
    internal static class ChatHistory
    {
        // This process's session file and its claim, or null.
        private static string _claimedPath;
        private static Mutex _claim;

        /// <summary>
        /// A file name from the start time, e.g. 20261123-221530.json, claimed for this
        /// process: a name already saved, or claimed by another CLI, gets a -2, -3, ... suffix.
        /// </summary>
        public static string NewSessionPath(string workspace)
        {
            string directory = ChatWorkspace.DirectoryFor(workspace);
            string stem = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            for (int n = 1; ; n++)
            {
                string name = n == 1 ? stem : stem + "-" + n.ToString(CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, name + ".json");
                if (File.Exists(path))
                    continue;

                bool createdNew;
                Mutex claim = new Mutex(false, ClaimName(path), out createdNew);
                if (!createdNew)
                {
                    claim.Dispose();
                    continue;
                }
                Hold(path, claim);
                return path;
            }
        }

        /// <summary>Claims <paramref name="path"/> (a loaded chat) as this process's session file.</summary>
        public static void Claim(string path)
        {
            if (path == null || string.Equals(path, _claimedPath, StringComparison.OrdinalIgnoreCase))
                return;
            Hold(path, new Mutex(false, ClaimName(path)));
        }

        /// <summary>Gives up this process's claim (the chat was cleared).</summary>
        public static void ReleaseClaim()
        {
            Hold(null, null);
        }

        /// <summary>The claim's mutex name: by full path, case ignored.</summary>
        public static string ClaimName(string path)
        {
            return "SimpleLLMChat.Session." + RagIndexPaths.HashMd5Hex(Path.GetFullPath(path), true);
        }

        /// <summary>
        /// Deletes the oldest sessions in <paramref name="currentPath"/>'s folder beyond
        /// <paramref name="keep"/>, never the current one nor one another CLI has open: the
        /// folder can hold a few over the limit while chats are open. The limit is per workspace.
        /// </summary>
        public static void Prune(int keep, string currentPath)
        {
            DirectoryInfo directory = new DirectoryInfo(Path.GetDirectoryName(currentPath));
            // Only workspace folders under chats\: a chat /load'ed from elsewhere
            // saves back to its own folder, which is never pruned.
            if (!directory.Exists || directory.Parent == null
                || !ChatWorkspace.SamePath(directory.Parent.FullName, ChatWorkspace.ChatsRoot))
                return;

            FileInfo[] sessions = directory.GetFiles("*.json");
            Array.Sort(sessions, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

            int kept = 0;
            foreach (FileInfo session in sessions)
            {
                bool current = string.Equals(session.FullName, currentPath, StringComparison.OrdinalIgnoreCase);
                if (current || kept < keep)
                {
                    kept++;
                    continue;
                }
                if (!IsClaimed(session.FullName))
                    TryDelete(session);
            }
        }

        private static bool IsClaimed(string path)
        {
            try
            {
                Mutex.OpenExisting(ClaimName(path)).Dispose();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;   // No such claim.
            }
            catch (UnauthorizedAccessException)
            {
                return true;   // It exists; it just isn't ours to open.
            }
        }

        // Takes the new claim before letting the old one go.
        private static void Hold(string path, Mutex claim)
        {
            Mutex old = _claim;
            _claimedPath = path;
            _claim = claim;
            if (old != null)
                old.Dispose();
        }

        private static void TryDelete(FileInfo file)
        {
            try { file.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
