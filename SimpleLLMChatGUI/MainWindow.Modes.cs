using System;
using System.Collections.Generic;
using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The mode dropdown: which mode (agent) the CLI runs in. A pick made while a reply is
    /// generating is held and sent when the turn ends. The CLI reports every change
    /// (STATUS mode=), and the dropdown, App.Config and layout.ini follow what it reports.
    /// </summary>
    public partial class MainWindow
    {
        // layout.ini: the mode last used, which the next launch starts in.
        private const string ModeKey = "mode";

        // True while code, not the user, sets the dropdown's selection.
        private bool _selectingMode;

        /// <summary>Fills the dropdown from the modes folder and selects the mode in use.</summary>
        private void RefreshModeSelector()
        {
            List<string> modes;
            try { modes = ModeRegistry.List(); }
            catch (Exception) { modes = new List<string> { ModeRegistry.DefaultName }; }

            _selectingMode = true;
            modeSelector.ItemsSource = modes;
            _selectingMode = false;
            ShowMode(_session.PendingMode ?? _session.Mode);
        }

        /// <summary>Selects <paramref name="mode"/> in the dropdown (Default if it isn't listed) without sending it.</summary>
        private void ShowMode(string mode)
        {
            string listed = ModeRegistry.DefaultName;
            foreach (object item in modeSelector.Items)
            {
                if (string.Equals(item as string, mode, StringComparison.OrdinalIgnoreCase))
                    listed = (string)item;
            }

            _selectingMode = true;
            modeSelector.SelectedItem = listed;
            _selectingMode = false;
        }

        private void modeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string picked = modeSelector.SelectedItem as string;
            if (_selectingMode || picked == null)
                return;

            if (_session.Generating)
            {
                // Picking the mode in use again drops a held pick.
                _session.PendingMode = string.Equals(picked, _session.Mode, StringComparison.OrdinalIgnoreCase) ? null : picked;
                return;
            }

            if (_session.IsProcessRunning)
                _session.Process.SendMode(picked);   // The CLI reports it back: OnModeReceived.
            else
                SetMode(picked);   // Started in it next time.
        }

        private void OnModeReceived(ChatSession session, string mode)
        {
            if (session == _session)
                SetMode(mode);
        }

        /// <summary>The CLI is (or will start) in <paramref name="mode"/>: settings, dropdown and layout.ini follow.</summary>
        private void SetMode(string mode)
        {
            _session.Mode = mode;
            App.UseMode(mode);
            if (tokenTracker != null)
                tokenTracker.Refresh();   // The context window size is per mode.
            // The CLI reports a mode wherever it resets the effort to the mode's (and New
            // Chat starts a new CLI, which comes through here too).
            ResetReasoningEffortToMode();
            if (_session.PendingMode == null)
                ShowMode(mode);
            SaveLayout();
        }

        /// <summary>
        /// When a turn ends: sends the mode picked while it ran. Otherwise shows the mode
        /// the CLI is in, which undoes a pick the CLI refused (a mode deleted meanwhile).
        /// </summary>
        private void ApplyPendingMode()
        {
            string pending = _session.PendingMode;
            _session.PendingMode = null;
            if (pending != null && _session.Process != null && _session.Process.SendMode(pending))
                return;
            ShowMode(_session.Mode);
        }

        /// <summary>
        /// Options renamed a mode (its folder has moved). The mode in use follows it at once,
        /// so settings read from the new folder; the CLI is told (it is idle: Options doesn't
        /// rename the mode in use during a reply).
        /// </summary>
        private void OnModeRenamed(string oldName, string newName)
        {
            if (SameMode(_session.PendingMode, oldName))
                _session.PendingMode = newName;
            if (SameMode(_session.Mode, oldName))
                SwitchNow(newName);
            RefreshModeSelector();
        }

        /// <summary>Options deleted a mode. If it was in use, the chat goes on in Default.</summary>
        private void OnModeDeleted(string name)
        {
            if (SameMode(_session.PendingMode, name))
                _session.PendingMode = null;
            if (SameMode(_session.Mode, name))
                SwitchNow(ModeRegistry.DefaultName);
            RefreshModeSelector();
        }

        private void SwitchNow(string mode)
        {
            SetMode(mode);
            if (_session.IsProcessRunning)
                _session.Process.SendMode(mode);
        }

        private static bool SameMode(string a, string b)
        {
            return a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Settles the mode to start <paramref name="session"/>'s CLI in (the chat shown): a held
        /// pick, else the mode in use; Default if it is gone.
        /// </summary>
        private void TakeStartMode(ChatSession session)
        {
            string mode = session.PendingMode ?? session.Mode;
            session.PendingMode = null;

            string resolved;
            try { resolved = ModeRegistry.Resolve(mode); }
            catch (Exception) { resolved = null; }
            SetMode(resolved ?? ModeRegistry.DefaultName);
        }
    }
}
