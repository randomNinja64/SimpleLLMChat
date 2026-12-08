using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    public partial class MainWindow : Window
    {
        private readonly ImageHandler imageHandler;
        private TokenTracker tokenTracker;
        private ContextMenu reasoningEffortMenu;

        private const double ChatTurnGapMin = 8;
        private const double ChatTurnGapMax = 24;

        /// <summary>
        /// Bottom gap between chat turns; scales with font size (~1em + 2), clamped.
        /// </summary>
        public static readonly DependencyProperty ChatTurnItemMarginProperty =
            DependencyProperty.Register(
                nameof(ChatTurnItemMargin),
                typeof(Thickness),
                typeof(MainWindow),
                new PropertyMetadata(new Thickness(0, 0, 0, AppConstants.DefaultChatFontSize + 2)));

        public Thickness ChatTurnItemMargin
        {
            get { return (Thickness)GetValue(ChatTurnItemMarginProperty); }
            set { SetValue(ChatTurnItemMarginProperty, value); }
        }

        public MainWindow()
        {
            InitializeComponent();
            RestoreWindowSize();

            // Initialize image handler and centralize UI updates via events
            imageHandler = new ImageHandler();

            imageHandler.ImageSelected += () =>
            {
                attachButton.ToolTip = "Detach Image";
                attachButton.IsChecked = true;
                attachButton.Background = System.Windows.Media.Brushes.LightBlue;
            };

            imageHandler.ImageDetached += () =>
            {
                attachButton.ToolTip = "Attach Image";
                attachButton.IsChecked = false;
                attachButton.ClearValue(Button.BackgroundProperty);
            };
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Started after first paint (below).
            ShowSession(NewSession());
            ChatTurn.ThinkingExpanderStyle = TryFindResource("ThinkingExpanderStyle") as Style;

            FontHandler.ApplyFontToWindow(this);
            FontHandler.ApplyCodeBlockFontFamily();
            LoadAndApplyFontSize();
            LoadAndApplyColors();
            UpdateReasoningEffortLabel();
            BuildReasoningEffortMenu();
            tokenTracker = new TokenTracker(tokenStatusText);
            RestoreLayout();
            RefreshModeSelector();

            // After first paint: Process.Start can take 100–1000ms and would white-out Loaded.
            EventHandler onRendered = null;
            onRendered = (s, args) =>
            {
                ContentRendered -= onRendered;
                if (Options.ShowSetupIfNeeded(this))
                    ApplySavedSettings();
                StartSession(_session);
            };
            ContentRendered += onRendered;
        }

        private void UpdateReasoningEffortLabel()
        {
            reasoningEffortLabel.Text = ReasoningEfforts.LabelFor(_session != null ? _session.ReasoningEffort : "");
        }

        /// <summary>
        /// The CLI has (or will start with) the mode's effort: on start, New Chat, a loaded
        /// chat, a mode switch and a reload (Options saved, perhaps with a new effort), which
        /// drop a pick made in the status bar.
        /// </summary>
        private void ResetReasoningEffortToMode()
        {
            _session.ReasoningEffort = App.Config != null ? ReasoningEfforts.FromConfig(App.Config) : "";
            UpdateReasoningEffortLabel();
        }

        private void BuildReasoningEffortMenu()
        {
            reasoningEffortMenu = new ContextMenu();
            foreach (KeyValuePair<string, string> option in ReasoningEfforts.Options)
            {
                MenuItem item = new MenuItem();
                item.Header = option.Key;
                item.Tag = option.Value;
                item.IsCheckable = true;
                item.Click += reasoningEffortMenuItem_Click;
                reasoningEffortMenu.Items.Add(item);
            }
        }

        private void reasoningEffortLabel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (reasoningEffortMenu == null)
                return;

            foreach (MenuItem item in reasoningEffortMenu.Items)
            {
                string value = item.Tag as string ?? "";
                item.IsChecked = string.Equals(value, _session.ReasoningEffort, StringComparison.OrdinalIgnoreCase);
            }

            reasoningEffortMenu.PlacementTarget = (UIElement)sender;
            reasoningEffortMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            reasoningEffortMenu.IsOpen = true;
        }

        private void reasoningEffortMenuItem_Click(object sender, RoutedEventArgs e)
        {
            MenuItem item = sender as MenuItem;
            if (item == null)
                return;

            _session.ReasoningEffort = item.Tag as string ?? "";
            UpdateReasoningEffortLabel();
            if (_session.IsProcessRunning)
                _session.Process.SendReasoningEffort(_session.ReasoningEffort);
        }

        /// <summary>
        /// Attach and Send follow the chat shown. While it replies, Send steers the reply
        /// with what is typed, or stops it when nothing is (Attach waits); otherwise Send
        /// waits for the CLI to be ready (starting, or loading a chat, ends with its ready line).
        /// </summary>
        private void UpdateInputControls()
        {
            bool generating = _session.Generating;
            attachButton.IsEnabled = !generating;
            sendButton.Content = !generating ? "Send" : HasInputText() ? "Steer" : "Stop";
            sendButton.IsEnabled = generating || _session.IsReady || _session.IsStopped;
        }

        private bool HasInputText()
        {
            return chatInput.Text.Trim().Length > 0;
        }

        private void chatInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Steer and Stop swap as text comes and goes. Not before the first chat is shown.
            if (_session != null)
                UpdateInputControls();
        }

        private void LoadAndApplyFontSize()
        {
            int fontSize = FontHandler.GetFontSize();
            FontSize = fontSize;
            Resources["ButtonIconSize"] = FontHandler.GetButtonIconSize(fontSize);
            ChatTurnItemMargin = new Thickness(0, 0, 0,
                Math.Max(ChatTurnGapMin, Math.Min(ChatTurnGapMax, fontSize + 2)));
            FontHandler.ApplyFontSizeToControl(chatList, fontSize);
            FontHandler.ApplyFontSizeToControl(chatInput, fontSize);
            foreach (ChatSession session in _sessions.All)
            {
                foreach (ChatTurn turn in session.Turns)
                    turn.ApplyFontSize(fontSize);
            }
        }

        // A turn sized for the chat pane; the session adds it to its turns.
        private ChatTurn CreateTurn()
        {
            ChatTurn turn = new ChatTurn();
            turn.ApplyFontSize(FontHandler.GetFontSize());
            ApplyDocumentPageWidth(turn);
            return turn;
        }

        private void chatList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_session == null)
                return;
            foreach (ChatTurn turn in _session.Turns)
                ApplyDocumentPageWidth(turn);
        }

        private void ApplyDocumentPageWidth(ChatTurn turn)
        {
            if (turn == null || chatList == null)
                return;

            double width = chatList.ActualWidth
                - SystemParameters.VerticalScrollBarWidth
                - 16;
            if (width > 50)
                turn.SetPageWidth(width);
        }

        private void ScrollChatToEnd()
        {
            ObservableCollection<ChatTurn> turns = _session.Turns;
            if (turns.Count == 0)
                return;

            // Clear selection before forcing scroll — scrolling while text is
            // highlighted during streaming can freeze the UI thread.
            ClearChatSelection(chatList);

            chatList.ScrollIntoView(turns[turns.Count - 1]);

            ScrollViewer scrollViewer = FindScrollViewer(chatList);
            if (scrollViewer != null)
                scrollViewer.ScrollToEnd();
        }

        private static void ClearChatSelection(DependencyObject root)
        {
            RichTextBox richTextBox = root as RichTextBox;
            if (richTextBox != null
                && richTextBox.Selection != null
                && !richTextBox.Selection.IsEmpty)
            {
                TextPointer end = richTextBox.Document.ContentEnd;
                richTextBox.Selection.Select(end, end);
            }
            else
            {
                TextBox textBox = root as TextBox;
                if (textBox != null && textBox.SelectionLength > 0)
                    textBox.Select(0, 0);
            }

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                ClearChatSelection(VisualTreeHelper.GetChild(root, i));
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer viewer)
                return viewer;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                ScrollViewer child = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (child != null)
                    return child;
            }
            return null;
        }

        private void LoadAndApplyColors()
        {
            if (File.Exists(App.ColorsFilePath))
            {
                try
                {
                    var colorSettings = IniFileHandler.LoadIni(App.ColorsFilePath);
                    ColorHelper.LoadAndApplyColors(colorSettings);
                }
                catch
                {
                    // On error, do nothing (use system defaults)
                }
            }
        }


        private void sendButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.Generating)
            {
                if (!HasInputText())
                {
                    _session.Process.SendStop();
                    return;
                }

                // Steers the reply: shown when the CLI takes it, at its next safe point.
                if (!_session.Process.SendInput(chatInput.Text))
                {
                    MessageBox.Show("Failed to send input to the process.");
                    return;
                }
                chatInput.Clear();
                return;
            }

            // Its CLI exited: a fresh one reopens the chat, keeping what was typed to send next.
            if (_session.IsStopped)
            {
                RestartShownSession();
                return;
            }

            // Shown when the CLI takes it (its USER line), like a steer.
            string userInput = chatInput.Text;
            bool withImage = imageHandler.IsImageAttached && !string.IsNullOrEmpty(imageHandler.AttachedImagePath);
            if (!_session.SendMessage(userInput, withImage ? imageHandler.AttachedImagePath : null))
            {
                MessageBox.Show(withImage
                    ? "Failed to send input with image to the process."
                    : "Failed to send input to the process.");
                return;
            }

            if (withImage)
            {
                imageHandler.DetachImage();
                attachButton.IsChecked = false;
            }
            chatInput.Clear();
            UpdateInputControls();
        }

        // Closing stops every chat: asks first if one is replying or waiting for approval.
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!e.Cancel && IsAnyChatBusy())
            {
                MessageBoxResult answer = MessageBox.Show(this,
                    "Generation is still in progress; closing will lose any unfinished replies. Close anyway?",
                    "Generation in Progress", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                    e.Cancel = true;
            }
            if (!e.Cancel && _session != null)
                SaveLayout();   // While RestoreBounds is still valid; remembers the window's size.
        }

        private bool IsAnyChatBusy()
        {
            foreach (ChatSession session in _sessions.All)
            {
                if (session.Generating || session.PendingApproval != null)
                    return true;
            }
            return false;
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            foreach (ChatSession session in _sessions.All)
                session.Dispose();
        }

        // Fired when the attach button is toggled ON
        private void attachButton_Checked(object sender, RoutedEventArgs e)
        {
            if (imageHandler.IsImageAttached)
                return;   // Checked for a chat's draft image coming back into view.
            if (!imageHandler.SelectImage())
            {
                attachButton.IsChecked = false;
            }
        }

        // Fired when the attach button is toggled OFF
        private void attachButton_Unchecked(object sender, RoutedEventArgs e)
        {
            if (imageHandler != null)
                imageHandler.DetachImage();
        }

        private void chatInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // Send (or steer) on Enter (without Shift), create new line on Shift+Enter
            if (e.Key == Key.Enter && sendButton.IsEnabled)
            {
                if (Keyboard.Modifiers != ModifierKeys.Shift)
                {
                    e.Handled = true; // prevent the ding sound and new line
                    // Only the button stops a reply: Enter on an empty input does nothing then.
                    if (_session.Generating && !HasInputText())
                        return;
                    sendButton_Click(sendButton, new RoutedEventArgs());
                }
                // If Shift+Enter, allow default behavior (new line)
            }
        }

        // One Scheduled Tasks window; the button brings it back to the front.
        private TasksWindow _tasksWindow;

        private void tasksButton_Click(object sender, RoutedEventArgs e)
        {
            if (_tasksWindow != null)
            {
                if (_tasksWindow.WindowState == WindowState.Minimized)
                    _tasksWindow.WindowState = WindowState.Normal;
                _tasksWindow.Activate();
                return;
            }
            _tasksWindow = new TasksWindow { Owner = this };
            _tasksWindow.Closed += (s, a) => _tasksWindow = null;
            _tasksWindow.Show();
        }

        private void optionsButton_Click(object sender, RoutedEventArgs e)
        {
            var optionsDialog = new Options(() => _session.Process)
            {
                Owner = this,
                IsReplyingIn = _sessions.IsReplyingIn
            };
            optionsDialog.Applied += OnOptionsApplied;
            optionsDialog.ModeRenamed += OnModeRenamed;
            optionsDialog.ModeDeleted += OnModeDeleted;
            optionsDialog.ShowDialog();

            // Modes added in Options are listed whichever button closed it.
            RefreshModeSelector();
        }

        // OK, Apply or Index Now in Options.
        private void OnOptionsApplied()
        {
            ApplySavedSettings();
            RefreshModeSelector();
            // The chat history limit may have been turned on or off.
            if (historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();

            foreach (ChatSession session in _sessions.All)
            {
                if (session.IsProcessRunning)
                    session.Reload();
            }
            if (!_session.IsProcessRunning)
                RestartShownSession();
            // The concurrent sessions limit may have been lowered.
            EnforceSessionLimit();
        }

        /// <summary>Reloads globalsettings.ini after Options or setup saved it and re-applies appearance.</summary>
        private void ApplySavedSettings()
        {
            App.LoadSettings();
            FontHandler.ApplyFontToWindow(this);
            FontHandler.ApplyCodeBlockFontFamily();
            LoadAndApplyFontSize();
            LoadAndApplyColors();
            if (tokenTracker != null)
                tokenTracker.Refresh();
        }
    }
}
