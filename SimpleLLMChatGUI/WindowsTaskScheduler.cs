using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace SimpleLLMChatGUI
{
    /// <summary>What Task Scheduler says about a task.</summary>
    internal sealed class SchedulerStatus
    {
        public bool Registered;
        /// <summary>Task Scheduler's next run time, as it formats it ("N/A" when there is none).</summary>
        public string NextRun;
    }

    /// <summary>
    /// Registers scheduled tasks (see ScheduledTasks) with Windows Task Scheduler through
    /// schtasks.exe. Vista and later take an XML definition: dates in a fixed format, a
    /// working directory, "run only when logged on" without a password, and starting on
    /// battery power. XP's Task Scheduler 1.0 has none of that: its schtasks takes the
    /// schedule as options and needs the account's password (see <see cref="RegisterLegacy"/>).
    /// </summary>
    internal static partial class WindowsTaskScheduler
    {
        /// <summary>Windows XP / Server 2003: Task Scheduler 1.0.</summary>
        public static bool IsLegacy
        {
            get { return Environment.OSVersion.Version.Major < 6; }
        }

        public static string CliPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimpleLLMChatCLI.exe"); }
        }

        /// <summary>The CLI's arguments for running <paramref name="name"/> (names can't hold quotes).</summary>
        public static string CliArguments(string name)
        {
            string dataDir = DataDirArgs.ToArgument();
            return ScheduledTasks.RunTaskFlag + " \"" + name + "\"" + (dataDir.Length > 0 ? " " + dataDir : "");
        }

        private static string CurrentUser
        {
            get { return WindowsIdentity.GetCurrent().Name; }
        }

        /// <summary>
        /// Registers (or replaces) the task. Returns why it couldn't be, or null. On XP it may
        /// ask for the account's password, so <paramref name="owner"/> parents the prompt.
        /// </summary>
        public static string Register(ScheduledTask task, Window owner)
        {
            if (IsLegacy)
                return RegisterLegacy(task, owner);

            string xmlPath = Path.Combine(Path.GetTempPath(), "SimpleLLMChat-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                SaveXml(BuildXml(task, CliPath, CliArguments(task.Name), CurrentUser), xmlPath);
                SchtasksResult result = RunSchtasks("/Create /TN " + WindowsCommandLine.QuoteArg(ScheduledTasks.SchedulerNameFor(task.Name))
                    + " /XML " + WindowsCommandLine.QuoteArg(xmlPath) + " /F");
                return result.ExitCode == 0 ? null : result.Message;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            finally
            {
                try { File.Delete(xmlPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Removes the task from Task Scheduler; a task that isn't there is not an error.</summary>
        public static string Unregister(string name)
        {
            try
            {
                if (!Query(name).Registered)
                    return null;
                SchtasksResult result = RunSchtasks("/Delete /TN " + WindowsCommandLine.QuoteArg(ScheduledTasks.SchedulerNameFor(name)) + " /F");
                return result.ExitCode == 0 ? null : result.Message;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Whether the task is registered, and its next run time. XP's /Query can't pick one task, so it lists them all.</summary>
        public static SchedulerStatus Query(string name)
        {
            string schedulerName = ScheduledTasks.SchedulerNameFor(name);
            SchtasksResult result = IsLegacy
                ? RunSchtasks("/Query /FO CSV /NH")
                : RunSchtasks("/Query /TN " + WindowsCommandLine.QuoteArg(schedulerName) + " /FO CSV /NH");
            if (result.ExitCode == 0)
            {
                foreach (string line in result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    List<string> fields = ParseCsvLine(line);
                    if (fields.Count >= 2 && string.Equals(fields[0].TrimStart('\\'), schedulerName, StringComparison.OrdinalIgnoreCase))
                        return new SchedulerStatus { Registered = true, NextRun = fields[1] };
                }
            }
            return new SchedulerStatus { Registered = false };
        }

        // --- XP: schtasks options ---

        /// <summary>
        /// XP: registers the task to run as the current user, which needs the account's
        /// password. An account without one can only run tasks when Windows' "Limit local
        /// account use of blank passwords to console logon only" policy is off; if it is
        /// on, this offers to turn it off (which needs administrator rights).
        /// </summary>
        private static string RegisterLegacy(ScheduledTask task, Window owner)
        {
            const int maxCommandLength = 261;   // XP's schtasks /TR limit.
            string command = "\"" + CliPath + "\" " + CliArguments(task.Name);
            if (command.Length > maxCommandLength)
                return "The maximum length of a scheduled task's command is " + maxCommandLength + " characters. The command for this task is " + command.Length + " characters long. Shorten the task name or SimpleLLMChat's installation path.";

            string password;
            switch (LegacyAccount.ProbeBlankPassword())
            {
                case BlankPassword.Allowed:
                    password = string.Empty;
                    break;

                case BlankPassword.Blocked:
                    string problem = LegacyAccount.OfferToAllowBlankPasswords(owner);
                    if (problem != null)
                        return problem;
                    password = string.Empty;
                    break;

                default:
                    // Checked first: schtasks would delete the old task, then fail or keep a task that can't run.
                    while (true)
                    {
                        password = PasswordPrompt.Show(owner, CurrentUser);
                        if (password == null)
                            return "No password was entered.";
                        if (LegacyAccount.CheckPassword(password))
                            break;
                        MessageBox.Show(owner, "That password is incorrect.", "Windows Password",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    break;
            }

            // XP's /Create can't replace a task.
            Unregister(task.Name);
            List<string> args = BuildLegacyArgs(task, command, CurrentUser, password);
            StringBuilder line = new StringBuilder();
            foreach (string arg in args)
                line.Append(line.Length > 0 ? " " : string.Empty).Append(arg);
            SchtasksResult result = RunSchtasks(line.ToString());
            return result.ExitCode == 0 ? null : result.Message;
        }

        // --- schtasks.exe ---

        private sealed class SchtasksResult
        {
            public int ExitCode;
            public string Output;
            public string Error;

            /// <summary>What schtasks said went wrong.</summary>
            public string Message
            {
                get
                {
                    string text = (Error ?? string.Empty).Trim();
                    if (text.Length == 0)
                        text = (Output ?? string.Empty).Trim();
                    return text.Length > 0 ? text : "schtasks.exe exited with code " + ExitCode + ".";
                }
            }
        }

        private static SchtasksResult RunSchtasks(string arguments)
        {
            var info = new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Closed at once: a prompt (XP's password prompt) fails instead of waiting.
                RedirectStandardInput = true
            };
            using (Process process = Process.Start(info))
            {
                process.StandardInput.Close();
                var error = new StringBuilder();
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) error.AppendLine(e.Data); };
                process.BeginErrorReadLine();
                string output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(30000))
                {
                    try { process.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                    return new SchtasksResult { ExitCode = -1, Error = "schtasks.exe didn't finish." };
                }
                process.WaitForExit();
                return new SchtasksResult { ExitCode = process.ExitCode, Output = output, Error = error.ToString() };
            }
        }

    }

    internal enum BlankPassword
    {
        /// <summary>The account has a password (or it couldn't be told).</summary>
        No,
        /// <summary>No password, and tasks can run with it.</summary>
        Allowed,
        /// <summary>No password, but the blank-password policy keeps tasks from using it.</summary>
        Blocked
    }

    /// <summary>XP: whether the current account has a password, and the policy that lets one without run tasks.</summary>
    internal static class LegacyAccount
    {
        private const string LsaKey = @"SYSTEM\CurrentControlSet\Control\Lsa";
        private const string LimitBlankPasswordUse = "limitblankpassworduse";
        private const int LogonInteractive = 2;
        private const int LogonProviderDefault = 0;
        private const int ErrorAccountRestriction = 1327;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Logs on with an empty password: success means there is none; "account
        /// restriction" means there is none but the blank-password policy refuses it.
        /// </summary>
        public static BlankPassword ProbeBlankPassword()
        {
            if (CheckPassword(string.Empty))
                return BlankPassword.Allowed;
            return Marshal.GetLastWin32Error() == ErrorAccountRestriction ? BlankPassword.Blocked : BlankPassword.No;
        }

        /// <summary>Whether <paramref name="password"/> logs on the current account (the last error says why not).</summary>
        public static bool CheckPassword(string password)
        {
            IntPtr token;
            if (!LogonUser(Environment.UserName, Environment.UserDomainName, password, LogonInteractive, LogonProviderDefault, out token))
                return false;
            CloseHandle(token);
            return true;
        }

        /// <summary>Asks to turn the blank-password policy off and does it; returns why it wasn't, or null.</summary>
        public static string OfferToAllowBlankPasswords(Window owner)
        {
            MessageBoxResult answer = MessageBox.Show(owner,
                "Your Windows account has no password. Scheduled tasks can only run for accounts "
                + "without a password when the security setting \"Accounts: Limit local account use of blank "
                + "passwords to console logon only\" is turned off.\n\n"
                + "Turning it off also lets other computers on your network sign in to accounts on this "
                + "computer that have no password. Setting a Windows password instead avoids this.\n\n"
                + "Turn the setting off?",
                "Scheduled Tasks", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return "Scheduled tasks can't run for an account without a password while that setting is on.";

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(LsaKey, true))
                {
                    if (key == null)
                        return "The security setting couldn't be found.";
                    key.SetValue(LimitBlankPasswordUse, 0, RegistryValueKind.DWord);
                }
                return null;
            }
            catch (Exception ex) when (ex is SecurityException || ex is UnauthorizedAccessException)
            {
                return "Administrator rights are required to change this security setting. Run SimpleLLMChat as an administrator or set it manually (HKLM\\SYSTEM\\CurrentControlSet\\Control\\Lsa\\LimitBlankPasswordUse to 0).";
            }
        }
    }

    /// <summary>XP: asks for the Windows password a scheduled task runs with.</summary>
    internal static class PasswordPrompt
    {
        /// <returns>The password entered, or null when cancelled.</returns>
        public static string Show(Window owner, string user)
        {
            var label = new TextBlock
            {
                Text = "Enter the Windows password for " + user + ":",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5)
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "LabelTextColorBrush");
            var box = new PasswordBox { Height = 23 };

            var ok = new Button { Content = "OK", Width = 75, Height = 23, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Cancel", Width = 75, Height = 23, IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(10) };
            panel.Children.Add(label);
            panel.Children.Add(box);
            panel.Children.Add(buttons);

            var window = new Window
            {
                Title = "Windows Password",
                Owner = owner,
                Content = panel,
                Width = 360,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
            };
            window.SetResourceReference(Control.BackgroundProperty, "WindowBackgroundColorBrush");
            ok.Click += (s, e) => window.DialogResult = true;
            window.Loaded += (s, e) =>
            {
                FontHandler.ApplyFontToWindow(window);
                box.Focus();
            };
            return window.ShowDialog() == true ? box.Password : null;
        }
    }
}
