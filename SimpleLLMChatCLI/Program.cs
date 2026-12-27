using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SimpleLLMChatCLI.RAG;

namespace SimpleLLMChatCLI
{
    internal class Program
    {
        public static ConfigHandler Config;
        public static ChatPipeServer Pipe;

        /// <summary>The mode in use (see ModeRegistry): --mode, else Default; /mode and /load change it.</summary>
        public static string Mode;

        static void Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = Encoding.UTF8;
            TlsConfig.EnsureModernProtocols();

            // --data-dir must be applied before anything reads settings or data.
            try
            {
                args = DataDirArgs.Apply(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                return;
            }

            // A scheduled task (Task Scheduler starts the CLI this way): its own mode and folder.
            string task;
            try
            {
                args = TaskRunner.TakeArg(args, out task);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                Environment.ExitCode = 1;
                return;
            }
            if (task != null)
            {
                ModeRegistry.EnsureDefault();
                Environment.ExitCode = TaskRunner.Run(task);
                return;
            }

            // Load configuration: globalsettings.ini and the mode's mode.ini.
            try
            {
                ModeRegistry.EnsureDefault();
                args = TakeModeArg(args, out Mode);
                Config = new ConfigHandler(AppPaths.GlobalSettingsPath, ModeRegistry.IniPathFor(Mode));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                return;
            }

            // Always-on chat pipe for GUI (and optional external monitors)
            Pipe = new ChatPipeServer();
            Pipe.Start();
            Cancel.Listen();

            try
            {
                using (var registry = new ToolRegistry(Config))
                    Run(args, registry);
            }
            finally
            {
                if (Pipe != null)
                {
                    Pipe.Dispose();
                    Pipe = null;
                }
            }
        }

        /// <summary>
        /// Takes --mode &lt;name&gt; out of <paramref name="args"/> and returns the rest;
        /// <paramref name="mode"/> is that mode's name as stored, or Default without the flag.
        /// Throws ArgumentException when the name is missing or names no mode.
        /// </summary>
        private static string[] TakeModeArg(string[] args, out string mode)
        {
            mode = ModeRegistry.DefaultName;
            List<string> rest = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] != "--mode")
                {
                    rest.Add(args[i]);
                    continue;
                }

                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    throw new ArgumentException("--mode requires a mode name.");
                string name = args[++i];
                mode = ModeRegistry.Resolve(name);
                if (mode == null)
                    throw new ArgumentException("There is no mode named \"" + name.Trim() + "\".");
            }
            return rest.ToArray();
        }

        /// <summary>Reads settings from <paramref name="mode"/>'s mode.ini from now on.</summary>
        public static void ApplyMode(string mode)
        {
            Mode = mode;
            Config.LoadMode(ModeRegistry.IniPathFor(mode));
        }

        private static void Run(string[] args, ToolRegistry registry)
        {
            string toolsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools");
            registry.LoadToolsFromDirectory(toolsDir);

            LLMClient client = new LLMClient(Config, registry);
            // The mode's effort; --reasoning-effort and /reasoning override it.
            client.ReasoningEffort = ReasoningEfforts.FromConfig(Config);

            // Auto-RAG index check on launch when enabled
            RagHost.Initialize(Config);

            TurnSettings settings = TurnSettings.FromConfig(Config, false);

            // Token status starts at 0; base overhead is measured on the first real request.
            client.PublishStatusTokens(0);

            bool showBanners = true;

            if (args.Length > 0)
            {
                List<string> promptParts = new List<string>();
                bool outputOnly = false;
                string imagePath = null;

                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];

                    if (arg == "--no-banners")
                    {
                        showBanners = false;
                        continue;
                    }

                    if (arg == "-o" || arg == "--output-only")
                    {
                        outputOnly = true;
                        continue;
                    }

                    if (arg == "--reasoning-effort")
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: --reasoning-effort flag requires a value.");
                            return;
                        }

                        string effort = ReasoningEfforts.Parse(args[++i]);
                        if (string.IsNullOrEmpty(effort))
                        {
                            Console.Error.WriteLine("Error: Invalid reasoning effort. Valid values: " + ReasoningEfforts.ValidValuesText + ".");
                            return;
                        }

                        client.ReasoningEffort = effort;
                        continue;
                    }

                    if (arg == "--image")
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Error: --image flag requires a file path.");
                            return;
                        }

                        imagePath = args[++i];
                        continue;
                    }

                    promptParts.Add(arg);
                }

                string textPrompt = string.Join(" ", promptParts.ToArray());

                bool runNonInteractive = promptParts.Count > 0 || imagePath != null || outputOnly;
                if (runNonInteractive)
                {
                    string base64Image = null;
                    string imageMime = null;
                    if (imagePath != null)
                    {
                        try
                        {
                            base64Image = ImageEncoder.ReadFile(imagePath, out imageMime, ref textPrompt);
                        }
                        catch (Exception e)
                        {
                            Console.Error.WriteLine("Error processing image: " + e.Message);
                            return;
                        }
                    }

                    client.ProcessConversation(
                        new List<LLMClient.ChatMessage>(),
                        textPrompt,
                        base64Image,
                        imageMime,
                        TurnSettings.FromConfig(Config, outputOnly));
                    return;
                }
            }

            new ChatSession(client, registry, toolsDir, settings, showBanners).Run();
        }
    }
}
