using System.Collections.Generic;
using System.Threading;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// Tool calls the model ran in the background (see ToolRegistry.RunsInBackground).
    /// Each runs on its own thread; its result waits here until the turn can take it.
    /// Jobs are numbered per chat, from 1. Stop kills the running ones; a new or loaded
    /// chat, or the CLI exiting, kills them and drops what wasn't delivered.
    /// </summary>
    internal static class BackgroundJobs
    {
        public sealed class Result
        {
            public int Number;
            public string Tool;
            public string Content;
            public int ExitCode;
            public string Image;
            public string ImageMime;
        }

        private sealed class Job
        {
            public int Number;
            public string Tool;
            public ToolRegistry.BackgroundCall Call;
        }

        private static readonly object Sync = new object();
        private static readonly List<Job> _running = new List<Job>();
        private static readonly List<Result> _finished = new List<Result>();
        private static int _lastNumber;

        /// <summary>The tool result a call gets when it starts as job <paramref name="number"/>.</summary>
        public static string StartedText(int number)
        {
            return "Started in the background as job " + number + ". Output will be sent when it finishes.";
        }

        public const string StoppedNote = " [Job stopped.]";

        /// <summary>How a delivered result starts; a chat replay shows such a message as tool output.</summary>
        public const string ResultPrefix = "[Background job ";

        /// <summary>A finished job as the model gets it: a header line, then the tool's result.</summary>
        public static string ResultText(Result result)
        {
            return ResultPrefix + result.Number + " (" + result.Tool + ") finished]\n" + result.Content;
        }

        /// <summary>
        /// Starts <paramref name="call"/> as a job and returns its number, or 0 when
        /// <paramref name="limit"/> jobs are already running.
        /// </summary>
        public static int Start(ToolRegistry.BackgroundCall call, string tool, int limit)
        {
            Job job;
            lock (Sync)
            {
                if (_running.Count >= limit)
                    return 0;
                job = new Job { Number = ++_lastNumber, Tool = tool, Call = call };
                _running.Add(job);
                ChatOutput.PublishRunningJobs(_running.Count);
            }

            Thread thread = new Thread(() => Run(job));
            thread.IsBackground = true;
            thread.Start();
            return job.Number;
        }

        private static void Run(Job job)
        {
            ToolRegistry.ToolResult output = job.Call.Run();
            Result result = new Result { Number = job.Number, Tool = job.Tool,
                Content = output.Content, ExitCode = output.ExitCode, Image = output.Image, ImageMime = output.ImageMime };
            lock (Sync)
            {
                // Gone from the list: it was killed, and its result is not wanted.
                if (!_running.Remove(job))
                    return;
                _finished.Add(result);
                ChatOutput.PublishRunningJobs(_running.Count);
            }
            // An idle chat starts a turn for it; a running turn takes it at its next stop.
            InputQueue.SignalResults();
        }

        /// <summary>True when a result is waiting to be delivered.</summary>
        public static bool HasFinished
        {
            get { lock (Sync) return _finished.Count > 0; }
        }

        /// <summary>
        /// Results not yet delivered, oldest first; empty when there are none. They go in
        /// one message, which holds one image, so results with a second image or more wait
        /// for the next delivery.
        /// </summary>
        public static List<Result> TakeFinished()
        {
            lock (Sync)
            {
                List<Result> taken = new List<Result>();
                bool hasImage = false;
                for (int i = 0; i < _finished.Count; i++)
                {
                    Result result = _finished[i];
                    if (result.Image != null)
                    {
                        if (hasImage)
                            continue;
                        hasImage = true;
                    }
                    taken.Add(result);
                    _finished.RemoveAt(i--);
                }
                return taken;
            }
        }

        /// <summary>
        /// Interrupt tools before aborting a pending request. Leave the jobs tracked so
        /// Stop can still report their numbers even if they finish during cancellation.
        /// </summary>
        public static void InterruptRunning()
        {
            Job[] jobs;
            lock (Sync)
                jobs = _running.ToArray();
            foreach (Job job in jobs)
                job.Call.Kill();
        }

        /// <summary>
        /// The turn was stopped: kills the running jobs and drops results not yet delivered,
        /// so nothing starts a turn after Stop. Returns the numbers of both.
        /// </summary>
        public static List<int> Stop()
        {
            List<Job> stopped;
            List<int> numbers = new List<int>();
            lock (Sync)
            {
                stopped = new List<Job>(_running);
                _running.Clear();
                if (stopped.Count > 0)
                    ChatOutput.PublishRunningJobs(0);
                foreach (Result result in _finished)
                    numbers.Add(result.Number);
                _finished.Clear();
            }

            foreach (Job job in stopped)
            {
                job.Call.Kill();
                numbers.Add(job.Number);
            }
            return numbers;
        }

        /// <summary>A new or loaded chat, or exit: kills every job, drops undelivered results, and numbers from 1 again.</summary>
        public static void Reset()
        {
            Stop();
            lock (Sync)
                _lastNumber = 0;
        }
    }
}
