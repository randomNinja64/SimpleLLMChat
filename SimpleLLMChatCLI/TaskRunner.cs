using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SimpleLLMChatCLI.RAG;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// --run-task &lt;name&gt;: runs a scheduled task (see ScheduledTasks) once, as -o would, in
    /// the task's mode and working directory. Its output (and any errors) is appended to the
    /// task's response log under a header line, and the result goes to lastrun.ini for the GUI.
    /// </summary>
    internal static class TaskRunner
    {
        /// <summary>
        /// Removes --run-task &lt;name&gt; from <paramref name="args"/> and returns the rest.
        /// <paramref name="name"/> is the task's name, or null without the flag.
        /// Throws ArgumentException when the name is missing.
        /// </summary>
        public static string[] TakeArg(string[] args, out string name)
        {
            name = null;
            List<string> rest = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] != ScheduledTasks.RunTaskFlag)
                {
                    rest.Add(args[i]);
                    continue;
                }

                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    throw new ArgumentException(ScheduledTasks.RunTaskFlag + " requires a task name.");
                name = args[++i];
            }
            return rest.ToArray();
        }

        /// <summary>Runs the task; returns the process exit code (0 when it completed).</summary>
        public static int Run(string name)
        {
            DateTime started = DateTime.Now;
            string resolved = ScheduledTasks.Resolve(name);
            if (resolved == null)
            {
                Console.Error.WriteLine("Error: There is no task named \"" + name.Trim() + "\".");
                return 1;
            }

            ScheduledTask task = ScheduledTask.Load(resolved);
            string mode = ModeRegistry.Resolve(task.Mode);
            string workDir = task.ResolvedWorkingDirectory();

            StreamWriter output;
            string outputPath = task.ResolvedOutputFile();
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                output = new StreamWriter(outputPath, !task.OverwriteOutput, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                return Finish(resolved, started, "Can't write the response log: " + ex.Message, null);
            }

            using (output)
            {
                output.WriteLine("==== " + started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " | " + resolved + " | " + (mode ?? task.Mode) + " ====");

                if (mode == null)
                    return Finish(resolved, started, "There is no mode named \"" + task.Mode + "\".", output);
                if (!Directory.Exists(workDir))
                    return Finish(resolved, started, "The working directory \"" + workDir + "\" doesn't exist.", output);
                if (string.IsNullOrWhiteSpace(task.Prompt))
                    return Finish(resolved, started, "The task has no prompt.", output);

                string error;
                try
                {
                    error = RunPrompt(task, mode, workDir, output);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                return Finish(resolved, started, error, output);
            }
        }

        /// <summary>Sends the prompt as -o does, with the console's output going to <paramref name="output"/>.</summary>
        private static string RunPrompt(ScheduledTask task, string mode, string workDir, StreamWriter output)
        {
            Program.Mode = mode;
            Program.Config = new ConfigHandler(AppPaths.GlobalSettingsPath, ModeRegistry.IniPathFor(mode));
            Environment.CurrentDirectory = workDir;

            TextWriter consoleOut = Console.Out;
            TextWriter consoleError = Console.Error;
            Program.Pipe = new ChatPipeServer();
            Program.Pipe.Start();
            var registry = new ToolRegistry(Program.Config);
            try
            {
                Console.SetOut(output);
                Console.SetError(output);

                registry.WorkingDirectoryOverride = workDir;
                registry.LoadToolsFromDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools"));

                LLMClient client = new LLMClient(Program.Config, registry);
                client.ReasoningEffort = ReasoningEfforts.FromConfig(Program.Config);
                RagHost.Initialize(Program.Config);

                return client.ProcessConversation(new List<LLMClient.ChatMessage>(), task.Prompt, null, null,
                    TurnSettings.FromConfig(Program.Config, true));
            }
            finally
            {
                registry.Dispose();
                output.Flush();
                Console.SetOut(consoleOut);
                Console.SetError(consoleError);
                Program.Pipe.Dispose();
                Program.Pipe = null;
            }
        }

        /// <summary>Records the run (lastrun.ini), notes a failure in the output, and returns the exit code.</summary>
        private static int Finish(string name, DateTime started, string error, StreamWriter output)
        {
            if (output != null)
            {
                if (error != null)
                    output.WriteLine("[Task failed: " + error + "]");
                output.WriteLine();
            }

            try
            {
                ScheduledTaskRun.Save(name, started, error == null ? "Completed" : "Failed: " + error);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Error recording the task's run: " + ex.Message);
            }

            if (error != null)
                Console.Error.WriteLine("Error: " + error);
            return error == null ? 0 : 1;
        }
    }
}
