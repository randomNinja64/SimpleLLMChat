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
        private ProcessHandler processHandler;
        private readonly ImageHandler imageHandler;
        private string _reasoningEffort = "";
        private TokenTracker tokenTracker;
        private ContextMenu reasoningEffortMenu;
        private readonly ObservableCollection<ChatTurn> _chatTurns = new ObservableCollection<ChatTurn>();
        private ChatTurn _streamingTurn;
        private string _pendingCommand;
        private bool _generating;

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
            chatList.ItemsSource = _chatTurns;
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
                StartLLMProcess();
            };
            ContentRendered += onRendered;
        }

        // The effort in use, so a change to the mode's shows too.
        private void UpdateReasoningEffortLabel()
        {
            reasoningEffortLabel.Text = ReasoningEfforts.LabelFor(_reasoningEffort);
        }

        private static string ModeReasoningEffort()
        {
            return App.Config != null ? ReasoningEfforts.FromConfig(App.Config) : "";
        }

        /// <summary>
        /// The CLI has (or will start with) the mode's effort: on start, New Chat, a loaded
        /// chat, a mode switch and a reload (Options saved, perhaps with a new effort), which
        /// drop a pick made in the status bar.
        /// </summary>
        private void ResetReasoningEffortToMode()
        {
            _reasoningEffort = ModeReasoningEffort();
            UpdateReasoningEffortLabel();
        }

        // The first item, Default, is the mode's effort; the rest override it for this chat.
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

            string modeEffort = ModeReasoningEffort();
            // Picking the mode's own effort shows as Default: the two behave the same.
            bool followingMode = string.Equals(_reasoningEffort, modeEffort, StringComparison.OrdinalIgnoreCase);
            foreach (MenuItem item in reasoningEffortMenu.Items)
            {
                string value = item.Tag as string ?? "";
                if (value.Length == 0)
                {
                    // "Default (High)": what Default means for this mode.
                    item.Header = modeEffort.Length == 0
                        ? ReasoningEfforts.Options[0].Key
                        : ReasoningEfforts.Options[0].Key + " (" + ReasoningEfforts.LabelFor(modeEffort) + ")";
                    item.IsChecked = followingMode;
                }
                else
                {
                    item.IsChecked = !followingMode
                        && string.Equals(value, _reasoningEffort, StringComparison.OrdinalIgnoreCase);
                }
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

            string picked = item.Tag as string ?? "";
            if (picked.Length == 0)
                ResetReasoningEffortToMode();
            else
            {
                _reasoningEffort = picked;
                UpdateReasoningEffortLabel();
            }
            // "" sends bare /reasoning: the CLI goes back to the mode's effort too.
            if (processHandler != null && processHandler.IsProcessRunning)
                processHandler.SendReasoningEffort(picked);
        }

        private void StartLLMProcess()
        {
            if (processHandler != null)
            {
                processHandler.Dispose();
                processHandler = null;
            }

            processHandler = new ProcessHandler();

            processHandler.OutputReceived += OnOutputReceived;
            processHandler.BlockStarted += OnBlockStarted;
            processHandler.BlockEnded += OnBlockEnded;
            processHandler.ErrorOccurred += OnErrorOccurred;
            processHandler.CliErrorReceived += OnCliErrorReceived;
            processHandler.GenerationComplete += OnGenerationComplete;
            processHandler.ApprovalRequested += OnApprovalRequested;
            processHandler.StatusReceived += OnStatusReceived;
            processHandler.SessionSaved += OnSessionSaved;
            processHandler.WorkspaceReceived += OnWorkspaceReceived;
            processHandler.ModeReceived += OnModeReceived;

            if (tokenTracker != null)
                tokenTracker.Reset();

            // CLI is always installed next to this executable. An absolute path
            // and that folder as the working directory ignore the shortcut Start-in
            // directory and any other SimpleLLMChatCLI.exe on PATH.
            string cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimpleLLMChatCLI.exe");
            if (!processHandler.StartProcess(cliPath, TakeStartMode()))
            {
                MessageBox.Show("Failed to start LLM process. Please check if SimpleLLMChatCLI.exe exists.");
                return;
            }

            // Typing is fine meanwhile; Send waits for the CLI's first ready line
            // (OnGenerationComplete), or that line would end the first reply early.
            sendButton.IsEnabled = false;
            SetInputControlsEnabled(true);
            chatInput.Focus();
        }

        private void OnStatusReceived(int tokens)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (tokenTracker != null)
                    tokenTracker.SetTokens(tokens);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void OnOutputReceived(string text)
        {
            // BeginInvoke so pipe reading is not gated behind UI paint/scroll work.
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (_streamingTurn == null)
                    _streamingTurn = AddTurn();
                _streamingTurn.AppendText(text);
                ScrollChatToEnd();
            }));
        }

        /// <summary>
        /// Each thinking / tool-call block gets its own turn, so the chat list's
        /// item margin separates them the way it separates user and LLM turns.
        /// </summary>
        private void OnBlockStarted(ChatBlockKind kind, string name)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (_streamingTurn != null && _streamingTurn.HasRenderedContent())
                    EndStreamingTurn();
                if (_streamingTurn == null)
                    _streamingTurn = AddTurn();
                _streamingTurn.BeginBlock(kind, name);
                ScrollChatToEnd();
            }));
        }

        private void OnBlockEnded()
        {
            Dispatcher.BeginInvoke((Action)EndStreamingTurn);
        }

        private void EndStreamingTurn()
        {
            if (_streamingTurn == null)
                return;

            _streamingTurn.Complete();
            if (!_streamingTurn.HasRenderedContent())
                _chatTurns.Remove(_streamingTurn);
            _streamingTurn = null;
        }

        private void OnCliErrorReceived(string line)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                ChatTurn errorTurn = AddTurn();
                errorTurn.AppendText(line);
                errorTurn.Complete();
                ScrollChatToEnd();
            }));
        }

        private void OnErrorOccurred(string errorMessage)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                MessageBox.Show(errorMessage, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }));
        }

        private bool OnApprovalRequested(string toolName, string arguments, string confidence)
        {
            bool approved = false;
            // Run after queued output updates so the approval block's leading
            // separator can be removed before the (hidden) GUI prompt is shown.
            Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, (Action)(() =>
            {
                if (_streamingTurn != null)
                {
                    _streamingTurn.TrimTrailingBlankParagraphs();
                    // Keep half of the block separator; the CLI emits the
                    // second newline after receiving the approval response.
                    _streamingTurn.AppendText("\r\n");
                }

                approved = ApprovalDialog.Ask(this, toolName, arguments, confidence);
            }));
            return approved;
        }

        private void OnGenerationComplete()
        {
            // Background so any already-queued output updates (Normal) run first.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)(() =>
            {
                _generating = false;
                sendButton.IsEnabled = true;   // The CLI is up: see StartLLMProcess.
                EndStreamingTurn();
                if (IsMarkdownParsingEnabled())
                    ApplyMarkdown();
                ApplyPendingMode();

                if (_pendingCommand != null)
                {
                    string command = _pendingCommand;
                    _pendingCommand = null;
                    if (processHandler != null && processHandler.SendInput(command))
                    {
                        SetInputControlsEnabled(false);
                        return;
                    }
                    MessageBox.Show("Failed to load chat.");
                }

                SetInputControlsEnabled(true);
                chatInput.Focus();
            }));
        }

        /// <summary>
        /// A generation now spans several turns; each tracks what it already
        /// rendered, so processed blocks are not revisited.
        /// </summary>
        private void ApplyMarkdown()
        {
            foreach (ChatTurn turn in _chatTurns)
            {
                turn.ProcessMarkdown();
            }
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
            foreach (ChatTurn turn in _chatTurns)
                turn.ApplyFontSize(fontSize);
        }

        private ChatTurn AddTurn()
        {
            ChatTurn turn = new ChatTurn();
            turn.ApplyFontSize(FontHandler.GetFontSize());
            ApplyDocumentPageWidth(turn);
            _chatTurns.Add(turn);
            return turn;
        }

        private void chatList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            foreach (ChatTurn turn in _chatTurns)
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
            if (_chatTurns.Count == 0)
                return;

            // Clear selection before forcing scroll — scrolling while text is
            // highlighted during streaming can freeze the UI thread.
            ClearChatSelection(chatList);

            chatList.ScrollIntoView(_chatTurns[_chatTurns.Count - 1]);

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
                processHandler.SendStop();
                return;
            }

            string userInput = chatInput.Text;

            ChatTurn userTurn = AddTurn();
            userTurn.AppendText("You: " + userInput);
            if (IsMarkdownParsingEnabled())
            {
                userTurn.ProcessMarkdown();
            }
            userTurn.Complete();
            _streamingTurn = AddTurn();
            ScrollChatToEnd();

            // Disable input controls while LLM is generating
            SetInputControlsEnabled(false);

            if (processHandler != null && processHandler.IsProcessRunning)
            {
                if (imageHandler?.IsImageAttached == true && !string.IsNullOrEmpty(imageHandler.AttachedImagePath))
                {
                    // Send input with image
                    if (!processHandler.SendInputWithImage(imageHandler.AttachedImagePath, userInput))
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
                    if (!processHandler.SendInput(userInput))
                    {
                        MessageBox.Show("Failed to send input to the process.");
                        SetInputControlsEnabled(true);
                        return;
                    }
                }

                _generating = true;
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

            if (processHandler != null)
            {
                processHandler.Dispose();
            }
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

        private void ClearChatAndRestart()
        {
            // Queue the clear operation to run after all pending output has been processed.
            // Use BeginInvoke (fire-and-forget) so the UI thread doesn't pump re-entrantly
            // while waiting — that caused intermittent crashes when clicking Clear.
            Dispatcher.BeginInvoke((Action)(() =>
            {
                EndStreamingTurn();
                _chatTurns.Clear();
                _streamingTurn = null;
                SetInputControlsEnabled(false);
                StartLLMProcess();
            }), System.Windows.Threading.DispatcherPriority.Background);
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
            if (_generating)
            {
                MessageBoxResult answer = MessageBox.Show(this,
                    "Generation is still in progress; switching chats will lose the current reply. Switch anyway?",
                    "Generation in Progress", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                    return false;
                _generating = false;
            }

            // Kill running process first to stop any new output
            if (processHandler != null)
            {
                processHandler.Dispose();
                processHandler = null;
            }

            _pendingCommand = command;
            _currentChatPath = chatPath;
            if (historyPanel.Visibility == Visibility.Visible)
                SelectCurrentChat();

            ClearChatAndRestart();
            return true;
        }

        private void optionsButton_Click(object sender, RoutedEventArgs e)
        {
            var optionsDialog = new Options(() => processHandler)
            {
                Owner = this,
                IsGenerating = () => _generating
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

            if (processHandler != null && processHandler.IsProcessRunning)
                processHandler.SendReload();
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