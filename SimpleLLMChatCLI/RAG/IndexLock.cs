using System;
using System.IO;
using System.Threading;

namespace SimpleLLMChatCLI.RAG
{
    /// <summary>
    /// One indexer per index folder across CLIs (the GUI runs one per open chat, all in the
    /// same workspace): a named mutex per folder. The others wait, then index from what the
    /// first one saved, which leaves them little or nothing to do.
    /// </summary>
    internal static class IndexLock
    {
        public static string NameFor(string indexDir)
        {
            return "SimpleLLMChat.Index." + RagIndexPaths.HashMd5Hex(Path.GetFullPath(indexDir), true);
        }

        /// <summary>
        /// Runs <paramref name="work"/> holding <paramref name="indexDir"/>'s lock, after
        /// <paramref name="onWait"/> if another process (or thread) holds it.
        /// </summary>
        public static void Run(string indexDir, Action onWait, Action work)
        {
            using (Mutex mutex = new Mutex(false, NameFor(indexDir)))
            {
                if (!Acquire(mutex, 0))
                {
                    if (onWait != null)
                        onWait();
                    Acquire(mutex, Timeout.Infinite);
                }

                try
                {
                    work();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        // An indexer that died holding the lock leaves it abandoned: ours now.
        private static bool Acquire(Mutex mutex, int timeoutMs)
        {
            try
            {
                return mutex.WaitOne(timeoutMs);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
        }
    }
}
