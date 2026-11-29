using System;
using System.IO;
using System.Windows;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        public const string ColorsFileName = "colors.ini";
        public const string LayoutFileName = "layout.ini";
        public static ConfigHandler Config;

        /// <summary>The mode <see cref="Config"/> reads: the one the CLI is in.</summary>
        public static string Mode { get; private set; } = ModeRegistry.DefaultName;

        /// <summary>Absolute path to globalsettings.ini in the data folder.</summary>
        public static string ConfigFilePath
        {
            get { return AppPaths.GlobalSettingsPath; }
        }

        /// <summary>Absolute path to colors.ini in the data folder.</summary>
        public static string ColorsFilePath
        {
            get { return AppPaths.Combine(ColorsFileName); }
        }

        /// <summary>Absolute path to layout.ini (window layout the GUI remembers) in the data folder.</summary>
        public static string LayoutFilePath
        {
            get { return AppPaths.Combine(LayoutFileName); }
        }

        /// <summary>
        /// The folder the app was started in (a shortcut's "Start in", or the shell's folder),
        /// captured at startup because file dialogs can change the current directory later.
        /// The CLI is started here, so it is the workspace tools run in and chats are grouped by.
        /// </summary>
        public static readonly string StartDirectory = Environment.CurrentDirectory;

        /// <summary>True when globalsettings.ini does not exist yet (first-run setup needed).</summary>
        public static bool NeedsOnboarding { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // Report an unexpected UI-thread error instead of closing the app.
            DispatcherUnhandledException += (s, args) =>
            {
                MessageBox.Show(args.Exception.Message, "Unexpected Error", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            };
            // --data-dir must be applied before settings load; the CLI is started with it too.
            try
            {
                DataDirArgs.Apply(e.Args);
            }
            catch (ArgumentException ex)
            {
                MessageBox.Show(ex.Message, "SimpleLLMChat", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            LoadSettings();
        }

        public static void LoadSettings()
        {
            NeedsOnboarding = !File.Exists(ConfigFilePath);
            Config = new ConfigHandler(ConfigFilePath, ModeRegistry.IniPathFor(Mode));
        }

        /// <summary>Reads <paramref name="mode"/>'s settings from now on.</summary>
        public static void UseMode(string mode)
        {
            Mode = mode;
            Config.LoadMode(ModeRegistry.IniPathFor(mode));
        }
    }
}
