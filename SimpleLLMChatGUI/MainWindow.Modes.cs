using System;
using System.Collections.Generic;
using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The mode dropdown: which mode (agent) the shown chat's CLI runs in. A pick made while a
    /// reply is generating is held and sent when the turn ends. Each CLI reports every change
    /// (STATUS mode=); for the chat shown, the dropdown, App.Config and layout.ini follow it.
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
                SetMode(_session, picked);   // Started in it next time.
        }

        private void OnModeReceived(ChatSession session, string mode)
        {
            SetMode(session, mode);
        }

        /// <summary>
        /// <paramref name="session"/>'s CLI is (or will start) in <paramref name="mode"/>, with the
        /// mode's effort. For the chat shown, settings, dropdown and layout.ini follow.
        /// </summary>
        private void SetMode(ChatSession session, string mode)
        {
            session.Mode = mode;
            if (session != _session)
            {
                session.ReasoningEffort = ReasoningEfforts.FromConfig(
                    new ConfigHandler(App.ConfigFilePath, ModeRegistry.IniPathFor(mode)));
                return;
            }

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
        /// When <paramref name="session"/>'s turn ends: sends the mode picked while it ran. Otherwise
        /// shows the mode the CLI is in, which undoes a pick the CLI refused (a mode deleted meanwhile).
        /// </summary>
        private void ApplyPendingMode(ChatSession session)
        {
            string pending = session.PendingMode;
            session.PendingMode = null;
            if (pending != null && session.Process != null && session.Process.SendMode(pending))
                return;
            if (session == _session)
                ShowMode(session.Mode);
        }

        /// <summary>
        /// Options renamed a mode (its folder has moved). Chats in it follow at once, so settings
        /// read from the new folder; their CLIs are told (they are idle: Options doesn't rename
        /// a mode while a chat in it replies).
        /// </summary>
        private void OnModeRenamed(string oldName, string newName)
        {
            foreach (ChatSession session in _sessions.All)
            {
                if (SameMode(session.PendingMode, oldName))
                    session.PendingMode = newName;
                if (SameMode(session.Mode, oldName))
                    SwitchNow(session, newName);
            }
            RefreshModeSelector();
        }

        /// <summary>Options deleted a mode. Chats that were in it go on in Default.</summary>
        private void OnModeDeleted(string name)
        {
            foreach (ChatSession session in _sessions.All)
            {
                if (SameMode(session.PendingMode, name))
                    session.PendingMode = null;
                if (SameMode(session.Mode, name))
                    SwitchNow(session, ModeRegistry.DefaultName);
            }
            RefreshModeSelector();
        }

        private void SwitchNow(ChatSession session, string mode)
        {
            SetMode(session, mode);
            if (session.IsProcessRunning)
                session.Process.SendMode(mode);
        }

        private static bool SameMode(string a, string b)
        {
            return a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Settles the mode to start <paramref name="session"/>'s CLI in: a held pick, else the
        /// mode in use; Default if it is gone.
        /// </summary>
        private void TakeStartMode(ChatSession session)
        {
            string mode = session.PendingMode ?? session.Mode;
            session.PendingMode = null;

            string resolved;
            try { resolved = ModeRegistry.Resolve(mode); }
            catch (Exception) { resolved = null; }
            SetMode(session, resolved ?? ModeRegistry.DefaultName);
        }
    }
}
