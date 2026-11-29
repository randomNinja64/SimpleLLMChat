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

        // The mode the CLI is in, or will be started in.
        private string _mode = ModeRegistry.DefaultName;

        // Picked while a reply was generating; sent when the turn ends. Only the latest is kept.
        private string _pendingMode;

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
            ShowMode(_pendingMode ?? _mode);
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

            if (_generating)
            {
                // Picking the mode in use again drops a held pick.
                _pendingMode = string.Equals(picked, _mode, StringComparison.OrdinalIgnoreCase) ? null : picked;
                return;
            }

            if (processHandler != null && processHandler.IsProcessRunning)
                processHandler.SendMode(picked);   // The CLI reports it back: OnModeReceived.
            else
                SetMode(picked);   // Started in it next time.
        }

        private void OnModeReceived(string mode)
        {
            Dispatcher.BeginInvoke((Action)(() => SetMode(mode)));
        }

        /// <summary>The CLI is (or will start) in <paramref name="mode"/>: settings, dropdown and layout.ini follow.</summary>
        private void SetMode(string mode)
        {
            _mode = mode;
            App.UseMode(mode);
            if (tokenTracker != null)
                tokenTracker.Refresh();   // The context window size is per mode.
            // The CLI reports a mode wherever it resets the effort to the mode's (and New
            // Chat starts a new CLI, which comes through here too).
            ResetReasoningEffortToMode();
            if (_pendingMode == null)
                ShowMode(mode);
            SaveLayout();
        }

        /// <summary>
        /// When a turn ends: sends the mode picked while it ran. Otherwise shows the mode
        /// the CLI is in, which undoes a pick the CLI refused (a mode deleted meanwhile).
        /// </summary>
        private void ApplyPendingMode()
        {
            string pending = _pendingMode;
            _pendingMode = null;
            if (pending != null && processHandler != null && processHandler.SendMode(pending))
                return;
            ShowMode(_mode);
        }

        /// <summary>
        /// Options renamed a mode (its folder has moved). The mode in use follows it at once,
        /// so settings read from the new folder; the CLI is told (it is idle: Options doesn't
        /// rename the mode in use during a reply).
        /// </summary>
        private void OnModeRenamed(string oldName, string newName)
        {
            if (SameMode(_pendingMode, oldName))
                _pendingMode = newName;
            if (SameMode(_mode, oldName))
                SwitchNow(newName);
            RefreshModeSelector();
        }

        /// <summary>Options deleted a mode. If it was in use, the chat goes on in Default.</summary>
        private void OnModeDeleted(string name)
        {
            if (SameMode(_pendingMode, name))
                _pendingMode = null;
            if (SameMode(_mode, name))
                SwitchNow(ModeRegistry.DefaultName);
            RefreshModeSelector();
        }

        private void SwitchNow(string mode)
        {
            SetMode(mode);
            if (processHandler != null && processHandler.IsProcessRunning)
                processHandler.SendMode(mode);
        }

        private static bool SameMode(string a, string b)
        {
            return a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The mode to start the CLI in: a held pick, else the mode in use; Default if it is gone.</summary>
        private string TakeStartMode()
        {
            string mode = _pendingMode ?? _mode;
            _pendingMode = null;

            string resolved;
            try { resolved = ModeRegistry.Resolve(mode); }
            catch (Exception) { resolved = null; }
            SetMode(resolved ?? ModeRegistry.DefaultName);
            return _mode;
        }
    }
}
