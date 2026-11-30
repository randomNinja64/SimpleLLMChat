using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The history sidebar: lists the window's running chats and its workspace's saved ones,
    /// and shows (or opens) one on click.
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<SidebarChat> _historyEntries =
            new ObservableCollection<SidebarChat>();

        // The folder the CLI's tools run in, from its ready line; the sidebar lists
        // this workspace's chats only. Null until the CLI first reports it.
        private string _currentWorkspace;

        // A running chat's row until its CLI reports a title (see ChatSession.Title).
        private const string NewChatTitle = "New chat";

        // At most 250 the sidebar, handle (5) and chat (150 minimum) fit the smallest
        // window (MinWidth 415, less margins), so window resizes never need to re-fit it.
        private const double SidebarMinWidth = 100;
        private const double SidebarMaxWidth = 250;
        private const double SidebarDefaultWidth = 140;

        // layout.ini keys: what the GUI remembers about its own layout.
        private const string SidebarWidthKey = "historysidebarwidth";
        private const string SidebarOpenKey = "historysidebaropen";
        private const string WindowWidthKey = "windowwidth";
        private const string WindowHeightKey = "windowheight";
        private const string WindowMaximizedKey = "windowmaximized";

        // The width the user chose by dragging.
        private double _sidebarWidth = SidebarDefaultWidth;

        // Whether the chat was scrolled to its end when a sidebar drag began.
        private bool _chatAtEndBeforeDrag;

        /// <summary>
        /// Restores what layout.ini remembers: the sidebar as it was left, at its saved
        /// width, and the mode last used (checked when the CLI starts in it).
        /// </summary>
        private void RestoreLayout()
        {
            Dictionary<string, string> layout = LoadLayoutFile();
            if (layout == null)
                return;

            string text;
            int width;
            if (layout.TryGetValue(SidebarWidthKey, out text)
                && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out width))
                _sidebarWidth = Math.Max(SidebarMinWidth, Math.Min(SidebarMaxWidth, width));   // A hand-edited file.

            // Before the sidebar opens: opening it saves the layout, mode included.
            if (layout.TryGetValue(ModeKey, out text) && text.Trim().Length > 0)
                _session.Mode = text.Trim();

            if (layout.TryGetValue(SidebarOpenKey, out text) && text.Trim() == "1")
                historyButton.IsChecked = true;   // Opens it through historyButton_Toggled.
        }

        /// <summary>layout.ini's keys, or null when it is missing or unreadable (the defaults, as with colors.ini).</summary>
        private static Dictionary<string, string> LoadLayoutFile()
        {
            try
            {
                return IniFileHandler.LoadIni(App.LayoutFilePath);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Restores the window's saved size, and maximized state, before it is first shown so
        /// it never flashes at the default size. Position is left to the OS: a saved position
        /// can be off every screen after a monitor change.
        /// </summary>
        private void RestoreWindowSize()
        {
            Dictionary<string, string> layout = LoadLayoutFile();
            if (layout == null)
                return;

            string text;
            int width, height;
            if (layout.TryGetValue(WindowWidthKey, out text)
                && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
                && layout.TryGetValue(WindowHeightKey, out text)
                && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out height))
            {
                // Within the minimum and the work area: a hand-edited file or a smaller screen now.
                Rect workArea = SystemParameters.WorkArea;
                Width = Math.Max(MinWidth, Math.Min(workArea.Width, width));
                Height = Math.Max(MinHeight, Math.Min(workArea.Height, height));
            }

            if (layout.TryGetValue(WindowMaximizedKey, out text) && text.Trim() == "1")
                WindowState = WindowState.Maximized;
        }

        private void SaveLayout()
        {
            // Maximized or minimized: the size it returns to.
            Size size = WindowState == WindowState.Normal || RestoreBounds.IsEmpty
                ? new Size(Width, Height)
                : RestoreBounds.Size;

            try
            {
                File.WriteAllLines(App.LayoutFilePath, new[]
                {
                    SidebarOpenKey + "=" + (historyButton.IsChecked == true ? "1" : "0"),
                    SidebarWidthKey + "=" + ((int)_sidebarWidth).ToString(CultureInfo.InvariantCulture),
                    ModeKey + "=" + _session.Mode,
                    WindowWidthKey + "=" + ((int)Math.Round(size.Width)).ToString(CultureInfo.InvariantCulture),
                    WindowHeightKey + "=" + ((int)Math.Round(size.Height)).ToString(CultureInfo.InvariantCulture),
                    WindowMaximizedKey + "=" + (WindowState == WindowState.Maximized ? "1" : "0")
                });
            }
            catch (Exception)
            {
                // Not remembered this time.
            }
        }

        private void historyButton_Toggled(object sender, RoutedEventArgs e)
        {
            bool open = historyButton.IsChecked == true;
            if (open)
                RefreshHistory();

            bool atEnd = IsChatAtEnd();
            Visibility visibility = open ? Visibility.Visible : Visibility.Collapsed;
            historyPanel.Visibility = visibility;
            historySplitter.Visibility = visibility;
            ApplySidebarWidth();
            if (atEnd)
                ScrollChatToEndAfterLayout();
            SaveLayout();
        }

        private void ApplySidebarWidth()
        {
            if (historyPanel.Visibility != Visibility.Visible)
            {
                historyColumn.MinWidth = 0;
                historyColumn.MaxWidth = 0;
                historyColumn.Width = new GridLength(0);
                return;
            }

            // The limits also bound the drag.
            historyColumn.MaxWidth = SidebarMaxWidth;
            historyColumn.MinWidth = SidebarMinWidth;
            historyColumn.Width = new GridLength(_sidebarWidth);
        }

        private void historySplitter_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
        {
            _chatAtEndBeforeDrag = IsChatAtEnd();
        }

        private void historySplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            _sidebarWidth = Math.Round(historyColumn.Width.Value);
            if (_chatAtEndBeforeDrag)
                ScrollChatToEndAfterLayout();
            SaveLayout();
        }

        // Narrowing or widening the chat reflows every turn (chatList_SizeChanged
        // resets page widths), which changes heights. A reader who was following
        // the end of the chat is kept at the end.
        private bool IsChatAtEnd()
        {
            ScrollViewer scroll = FindScrollViewer(chatList);
            return scroll != null && scroll.VerticalOffset >= scroll.ScrollableHeight - 1;
        }

        private void ScrollChatToEndAfterLayout()
        {
            ScrollViewer scroll = FindScrollViewer(chatList);
            if (scroll != null)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => scroll.ScrollToEnd()));
        }

        // A CLI saved its session after a turn: a new chat now has its file,
        // and its title and position in the list may have changed.
        private void OnSessionSaved(ChatSession session, string path)
        {
            if (historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        // Sent with every ready line. Every chat's CLI runs in the window's workspace, so
        // the chat shown reports the same one as the rest.
        private void OnWorkspaceReceived(ChatSession session, string workspace)
        {
            if (session != _session || ChatWorkspace.SamePath(workspace, _currentWorkspace))
                return;
            _currentWorkspace = workspace;
            if (historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        // A chat not saved yet (or never, with history off) is listed under its title.
        private void OnSessionTitleChanged(ChatSession session)
        {
            if (historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        /// <summary>
        /// Lists the saved chats, newest first, under the running chats that have no saved file
        /// (new chats, or every chat with history off), newest first too. A blank chat (nothing
        /// sent yet) isn't listed: New Chat gets back to it.
        /// </summary>
        private void RefreshHistory()
        {
            if (historyList.ItemsSource == null)
                historyList.ItemsSource = _historyEntries;

            _historyEntries.Clear();
            bool enabled = IsHistoryEnabled();
            List<ChatHistoryEntry> saved = enabled && _currentWorkspace != null
                ? ChatHistoryStore.Read(ChatWorkspace.DirectoryFor(_currentWorkspace))
                : new List<ChatHistoryEntry>();

            HashSet<ChatSession> listed = new HashSet<ChatSession>();
            foreach (ChatHistoryEntry entry in saved)
            {
                ChatSession session = _sessions.FindByPath(entry.Path);
                if (session != null)
                    listed.Add(session);
            }

            for (int i = _sessions.All.Count - 1; i >= 0; i--)
            {
                ChatSession session = _sessions.All[i];
                if (!listed.Contains(session) && !session.IsBlank)
                    _historyEntries.Add(new SidebarChat(session.Title ?? NewChatTitle, session.ChatPath, session));
            }
            foreach (ChatHistoryEntry entry in saved)
            {
                ChatSession session = _sessions.FindByPath(entry.Path);
                _historyEntries.Add(new SidebarChat(entry.Title, entry.Path, session,
                    session == null && _unseenChats.Contains(entry.Path)));
            }

            historyEmptyText.Text = enabled ? "(empty)" : "Chat history disabled.";
            // Not "(empty)" before the CLI has said which workspace it is in (the
            // sidebar can open at startup, ahead of the CLI).
            bool known = !enabled || _currentWorkspace != null;
            historyEmptyText.Visibility = _historyEntries.Count == 0 && known ? Visibility.Visible : Visibility.Collapsed;
            SelectCurrentChat();
        }

        /// <summary>Shows <paramref name="session"/>'s state (replying, waiting for approval, unseen) on its row.</summary>
        private void UpdateSidebarRow(ChatSession session)
        {
            foreach (SidebarChat row in _historyEntries)
            {
                if (row.Session == session)
                    row.Refresh();
            }
        }

        // Marks the open chat (its own highlight, kept while arrow keys move the
        // selection) and starts the selection there for keyboard use.
        private void SelectCurrentChat()
        {
            historyList.SelectedItem = null;
            foreach (SidebarChat entry in _historyEntries)
            {
                entry.IsCurrent = entry.Session != null && entry.Session == _session;
                if (entry.IsCurrent)
                {
                    historyList.SelectedItem = entry;
                    historyList.ScrollIntoView(entry);
                }
            }
        }

        private void historyItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ListBoxItem item = sender as ListBoxItem;
            if (item != null)
                OpenHistoryEntry(item.DataContext as SidebarChat);
        }

        // Opening is on click or Enter, not selection change, so arrowing through
        // the list doesn't start a CLI for every saved chat passed. Delete acts on the
        // selected row, as in Explorer.
        private void historyList_KeyDown(object sender, KeyEventArgs e)
        {
            SidebarChat entry = historyList.SelectedItem as SidebarChat;
            if (e.Key == Key.Enter)
                OpenHistoryEntry(entry);
            else if (e.Key == Key.Delete && entry != null)
                DeleteChat(entry);
            else
                return;
            e.Handled = true;
        }

        private static bool IsHistoryEnabled()
        {
            return App.Config.Get(AppSettings.ChatHistoryLimit) > 0;
        }

        // Built when it opens: a chat's actions when right-clicking a chat, and
        // Import anywhere in the list.
        private void historyList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            DependencyObject node = e.OriginalSource as DependencyObject;
            while (node != null && !(node is ListBoxItem))
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            SidebarChat entry = node != null ? ((ListBoxItem)node).DataContext as SidebarChat : null;

            ContextMenu menu = historyList.ContextMenu;
            menu.Items.Clear();
            if (entry != null)
            {
                if (entry.Path != null)   // Not saved yet: nothing to export.
                    menu.Items.Add(MenuItemFor("Export...", () => ExportChat(entry)));
                menu.Items.Add(MenuItemFor("Delete", () => DeleteChat(entry)));
                menu.Items.Add(new Separator());
            }
            MenuItem import = MenuItemFor("Import...", ImportChat);
            import.IsEnabled = IsHistoryEnabled();
            menu.Items.Add(import);
        }

        private static MenuItem MenuItemFor(string header, Action action)
        {
            MenuItem item = new MenuItem { Header = header };
            item.Click += (s, a) => action();
            return item;
        }

        // A copy of the saved file: auto-save keeps it current after every turn.
        private void ExportChat(SidebarChat entry)
        {
            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Filter = "Chat (*.json)|*.json";
            dialog.FileName = SafeFileName(entry.Title) + ".json";
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                File.Copy(entry.Path, dialog.FileName, true);
            }
            catch (Exception ex)
            {
                ShowError("Failed to export chat: " + ex.Message);
            }
        }

        // Copies the chat into the current workspace (the CLI's /import), so it
        // shows in this workspace's history; the original file is untouched.
        private void ImportChat()
        {
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog();
            dialog.Filter = "Chat (*.json)|*.json";
            if (dialog.ShowDialog(this) != true)
                return;

            // Opened as a new chat; the copy's path arrives with the CLI's first session message.
            OpenSession("/import \"" + dialog.FileName + "\"", null);
        }

        private void DeleteChat(SidebarChat entry)
        {
            ChatSession running = entry.Session;
            string question = running != null && running.Generating
                ? "\"" + entry.Title + "\" is still replying. Delete it anyway? This can't be undone."
                : "Delete \"" + entry.Title + "\"? This can't be undone.";
            MessageBoxResult answer = MessageBox.Show(
                question, "Delete Chat", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;

            // Stop its CLI first, or its next auto-save would write the chat back.
            if (running != null)
                CloseSession(running);

            if (entry.Path != null)
            {
                _unseenChats.Remove(entry.Path);
                try
                {
                    File.Delete(entry.Path);
                }
                catch (Exception ex)
                {
                    ShowError("Failed to delete chat: " + ex.Message);
                }
            }
            RefreshHistory();
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static string SafeFileName(string title)
        {
            string name = title ?? "chat";
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            return name.Trim().Length == 0 ? "chat" : name.Trim();
        }

        /// <summary>Shows the chat if it is running; otherwise opens its saved file in a new CLI.</summary>
        private void OpenHistoryEntry(SidebarChat entry)
        {
            if (entry == null)
                return;

            ChatSession running = entry.Session ?? _sessions.FindByPath(entry.Path);
            if (running != null)
            {
                SwitchTo(running);
                return;
            }

            if (!File.Exists(entry.Path))
            {
                ShowError("Chat file not found.");
                RefreshHistory();
                return;
            }

            _unseenChats.Remove(entry.Path);
            OpenSession(LoadCommand(entry.Path), entry.Path);
        }
    }
}
