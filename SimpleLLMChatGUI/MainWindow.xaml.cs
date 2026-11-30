using System;
using System.Collections.Generic;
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
        private ChatSession _session;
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

            // Gate send until the CLI is up; leave input/attach usable meanwhile.
            sendButton.IsEnabled = false;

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
        /// A chat whose CLI isn't started yet (see StartSession), in the mode the shown
        /// chat is in or was about to switch to.
        /// </summary>
        private ChatSession NewSession()
        {
            ChatSession session = new ChatSession(Dispatcher, CreateTurn);
            if (_session != null)
            {
                session.Mode = _session.Mode;
                session.PendingMode = _session.PendingMode;
            }
            session.OutputChanged += OnSessionOutputChanged;
            session.Ready += OnSessionReady;
            session.TokensChanged += OnSessionTokensChanged;
            session.ModeReported += OnModeReceived;
            session.SessionSaved += OnSessionSaved;
            session.WorkspaceReported += OnWorkspaceReceived;
            session.ErrorOccurred += OnSessionError;
            session.ApprovalHandler = OnApprovalRequested;
            return session;
        }

        /// <summary>Shows <paramref name="session"/>'s turns in the chat pane.</summary>
        private void ShowSession(ChatSession session)
        {
            _session = session;
            chatList.ItemsSource = session.Turns;
        }

        private void StartSession(ChatSession session)
        {
            if (tokenTracker != null)
                tokenTracker.Reset();
            TakeStartMode(session);

            // CLI is always installed next to this executable. An absolute path
            // and that folder as the working directory ignore the shortcut Start-in
            // directory and any other SimpleLLMChatCLI.exe on PATH.
            string cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimpleLLMChatCLI.exe");
            if (!session.Start(cliPath))
            {
                MessageBox.Show("Failed to start LLM process. Please check if SimpleLLMChatCLI.exe exists.");
                return;
            }

            // Typing is fine meanwhile; Send waits for the CLI's first ready line
            // (OnSessionReady), or that line would end the first reply early.
            sendButton.IsEnabled = false;
            SetInputControlsEnabled(true);
            chatInput.Focus();
        }

        private void OnSessionTokensChanged(ChatSession session)
        {
            if (session == _session && tokenTracker != null)
                tokenTracker.SetTokens(session.Tokens);
        }

        private void OnSessionOutputChanged(ChatSession session)
        {
            if (session == _session)
                ScrollChatToEnd();
        }

        private void OnSessionError(ChatSession session, string errorMessage)
        {
            MessageBox.Show(errorMessage, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private bool OnApprovalRequested(ChatSession session, string toolName, string arguments, string confidence)
        {
            return ApprovalDialog.Ask(this, toolName, arguments, confidence);
        }

        // The CLI is ready for input: started, or done replying.
        private void OnSessionReady(ChatSession session)
        {
            if (session != _session)
                return;

            sendButton.IsEnabled = true;   // The CLI is up: see StartSession.
            ApplyPendingMode();

            if (session.PendingCommand != null)
            {
                string command = session.PendingCommand;
                session.PendingCommand = null;
                if (session.Process != null && session.Process.SendInput(command))
                {
                    SetInputControlsEnabled(false);
                    return;
                }
                MessageBox.Show("Failed to load chat.");
            }

            SetInputControlsEnabled(true);
            chatInput.Focus();
        }

        private bool IsMarkdownParsingEnabled()
        {
            return App.Config.Get(AppSettings.MarkdownParsing);
        }

        private void LoadAndApplyFontSize()
        {
            int fontSize = FontHandler.GetFontSize();
            FontSize = fontSize;
            ChatTurnItemMargin = new Thickness(0, 0, 0,
                Math.Max(ChatTurnGapMin, Math.Min(ChatTurnGapMax, fontSize + 2)));
            FontHandler.ApplyFontSizeToControl(chatList, fontSize);
            FontHandler.ApplyFontSizeToControl(chatInput, fontSize);
            if (_session != null)
            {
                foreach (ChatTurn turn in _session.Turns)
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


        private void SetInputControlsEnabled(bool enabled)
        {
            attachButton.IsEnabled = enabled;
            chatInput.IsEnabled = enabled;
            // While input is disabled, the send button acts as Stop.
            sendButton.Content = enabled ? "Send" : "Stop";
        }

        private void sendButton_Click(object sender, RoutedEventArgs e)
        {
            if (!chatInput.IsEnabled)
            {
                if (_session.Process != null)
                    _session.Process.SendStop();
                return;
            }

            string userInput = chatInput.Text;

            ChatTurn userTurn = _session.AddTurn();
            userTurn.AppendText("You: " + userInput);
            if (IsMarkdownParsingEnabled())
            {
                userTurn.ProcessMarkdown();
            }
            userTurn.Complete();
            _session.BeginReply();
            ScrollChatToEnd();

            // Disable input controls while LLM is generating
            SetInputControlsEnabled(false);

            ProcessHandler process = _session.Process;
            if (_session.IsProcessRunning)
            {
                if (imageHandler?.IsImageAttached == true && !string.IsNullOrEmpty(imageHandler.AttachedImagePath))
                {
                    // Send input with image
                    if (!process.SendInputWithImage(imageHandler.AttachedImagePath, userInput))
                    {
                        MessageBox.Show("Failed to send input with image to the process.");
                        SetInputControlsEnabled(true);
                        return;
                    }

                    // Detach image after sending
                    imageHandler.DetachImage();
                    attachButton.IsChecked = false;
                }
                else
                {
                    // Normal input
                    if (!process.SendInput(userInput))
                    {
                        MessageBox.Show("Failed to send input to the process.");
                        SetInputControlsEnabled(true);
                        return;
                    }
                }

                _session.Generating = true;
                chatInput.Clear();
            }
            else
            {
                MessageBox.Show("Error: CLI is not running!");
                SetInputControlsEnabled(false);
                chatInput.Clear();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            if (_session != null)
                _session.Dispose();
        }

        // Fired when the attach button is toggled ON
        private void attachButton_Checked(object sender, RoutedEventArgs e)
        {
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
            // Send on Enter (without Shift), create new line on Shift+Enter
            if (e.Key == Key.Enter && sendButton.IsEnabled)
            {
                if (Keyboard.Modifiers != ModifierKeys.Shift)
                {
                    e.Handled = true; // prevent the ding sound and new line
                    sendButton_Click(sendButton, new RoutedEventArgs());
                }
                // If Shift+Enter, allow default behavior (new line)
            }
        }

        /// <summary>Starts a fresh CLI for the chat shown, as it was when its CLI was started.</summary>
        private void ClearChatAndRestart()
        {
            ReplaceSession(_session.PendingCommand, _session.ChatPath);
        }

        // Opens a saved chat (the history sidebar); the CLI keeps /load for its own use.
        private void LoadChat(string path)
        {
            RestartChat("/load \"" + path + "\"", path);
        }

        private void newChatButton_Click(object sender, RoutedEventArgs e)
        {
            RestartChat(null, null);
        }

        /// <summary>
        /// Starts a fresh CLI, then sends <paramref name="command"/> once it is ready:
        /// chat output published before the GUI connects to the pipe is lost.
        /// Returns false if the user chose to keep a reply that is still generating.
        /// </summary>
        private bool RestartChat(string command, string chatPath)
        {
            if (_session.Generating)
            {
                MessageBoxResult answer = MessageBox.Show(this,
                    "Generation is still in progress; switching chats will lose the current reply. Switch anyway?",
                    "Generation in Progress", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                    return false;
            }

            ReplaceSession(command, chatPath);
            if (historyPanel.Visibility == Visibility.Visible)
                SelectCurrentChat();
            return true;
        }

        /// <summary>
        /// Replaces the chat shown with a new one for <paramref name="chatPath"/> (null for a
        /// new chat), whose CLI sends <paramref name="command"/> once it is ready.
        /// </summary>
        private void ReplaceSession(string command, string chatPath)
        {
            ChatSession session = NewSession();
            session.PendingCommand = command;
            session.ChatPath = chatPath;

            // Stop the old CLI first so no more of its output arrives.
            _session.Dispose();
            ShowSession(session);
            SetInputControlsEnabled(false);

            // Started once pending UI work has run. BeginInvoke (fire-and-forget) so the UI
            // thread doesn't pump re-entrantly while waiting: that caused intermittent
            // crashes when clicking Clear.
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (session == _session)
                    StartSession(session);
            }), System.Windows.Threading.DispatcherPriority.Background);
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
                IsGenerating = () => _session.Generating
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

            if (_session.IsProcessRunning)
                _session.Process.SendReload();
            else
                ClearChatAndRestart();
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