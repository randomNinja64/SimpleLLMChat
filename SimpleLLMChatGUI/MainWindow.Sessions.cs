using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The running chats (see SessionManager): each keeps its CLI while another is shown.
    /// The sidebar switches between them and saved chats alike; a saved one gets a CLI
    /// when it is opened.
    /// </summary>
    public partial class MainWindow
    {
        private readonly SessionManager _sessions = new SessionManager();

        // The chat the window shows. Never null once the window has loaded.
        private ChatSession _session;

        // The chat list is invisible until the shown chat is rendered (ShowChatWhenRendered).
        private bool _chatHidden;

        // Saved chats closed with a reply unseen: still bold in the sidebar until opened.
        private readonly HashSet<string> _unseenChats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A new running chat, not started yet (see StartLater), in the mode the shown chat is
        /// in or was about to switch to.
        /// </summary>
        private ChatSession NewSession()
        {
            ChatSession session = new ChatSession(Dispatcher, CreateTurn);
            if (_session != null)
                session.Mode = _session.PendingMode ?? _session.Mode;
            session.OutputChanged += OnSessionOutputChanged;
            session.Ready += OnSessionReady;
            session.TokensChanged += OnSessionTokensChanged;
            session.ModeReported += OnModeReceived;
            session.SessionSaved += OnSessionSaved;
            session.TitleChanged += OnSessionTitleChanged;
            session.WorkspaceReported += OnWorkspaceReceived;
            session.ErrorOccurred += OnSessionError;
            session.StateChanged += OnSessionStateChanged;
            session.ReplyFinished += OnSessionReplyFinished;
            session.ApprovalRequested += OnSessionApprovalRequested;
            session.IndexingStatusChanged += OnSessionIndexingStatusChanged;
            _sessions.Add(session);
            return session;
        }

        /// <summary>
        /// Opens a chat and shows it: a new one, or one from a file, which <paramref name="command"/>
        /// (/load or /import) reads once its CLI is ready.
        /// </summary>
        private void OpenSession(string command, string chatPath)
        {
            ChatSession session = NewSession();
            session.PendingCommand = command;
            session.ChatPath = chatPath;
            SwitchTo(session);
            StartLater(session);
            EnforceSessionLimit();
        }

        private static string LoadCommand(string path)
        {
            return "/load \"" + path + "\"";
        }

        /// <summary>
        /// Starts <paramref name="session"/>'s CLI once pending UI work has run. BeginInvoke
        /// (fire-and-forget) so the UI thread doesn't pump re-entrantly while waiting: that
        /// caused intermittent crashes when switching chats.
        /// </summary>
        private void StartLater(ChatSession session)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (_sessions.Contains(session))
                    StartSession(session);
            }), DispatcherPriority.Background);
        }

        private void StartSession(ChatSession session)
        {
            if (session == _session && tokenTracker != null)
                tokenTracker.Reset();
            TakeStartMode(session);

            // CLI is always installed next to this executable. An absolute path
            // and that folder as the working directory ignore the shortcut Start-in
            // directory and any other SimpleLLMChatCLI.exe on PATH.
            string cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimpleLLMChatCLI.exe");
            bool started = session.Start(cliPath);
            if (session != _session)
                return;
            // Send waits for the CLI's first ready line, or that line would end the first reply early.
            UpdateInputControls();
            if (!started)
            {
                MessageBox.Show("Failed to start LLM process. Please check if SimpleLLMChatCLI.exe exists.");
                return;
            }
            chatInput.Focus();
        }

        /// <summary>Shows <paramref name="session"/> in place of the chat shown, which keeps running.</summary>
        private void SwitchTo(ChatSession session)
        {
            if (session == _session)
                return;

            // What was typed stays with its chat.
            _session.Draft = chatInput.Text;
            _session.DraftImagePath = imageHandler.IsImageAttached ? imageHandler.AttachedImagePath : null;
            ShowSession(session);
        }

        /// <summary>
        /// Shows <paramref name="session"/>: its turns (at the end), draft, mode, effort, tokens
        /// and Send/Stop. Settings read from its mode from now on, so Options edits that mode.
        /// </summary>
        private void ShowSession(ChatSession session)
        {
            _session = session;
            session.HasUnseenReply = false;
            session.LastShown = DateTime.UtcNow;
            IndexingStatusHub.Publish(session.IndexingStatus);   // Options shows this chat's.

            // The pane may have been resized while another chat was shown.
            foreach (ChatTurn turn in session.Turns)
                ApplyDocumentPageWidth(turn);
            chatList.ItemsSource = session.Turns;

            chatInput.Text = session.Draft ?? "";
            chatInput.CaretIndex = chatInput.Text.Length;
            if (session.DraftImagePath != null)
                imageHandler.AttachImage(session.DraftImagePath);
            else if (imageHandler.IsImageAttached)
                imageHandler.DetachImage();
            session.Draft = null;
            session.DraftImagePath = null;

            App.UseMode(session.Mode);
            ShowMode(session.PendingMode ?? session.Mode);
            UpdateReasoningEffortLabel();
            if (tokenTracker != null)
                tokenTracker.SetTokens(session.Tokens);
            UpdateInputControls();

            if (historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();
            ShowChatWhenRendered();

            // A tool call that waited while another chat was shown is asked about now.
            if (session.PendingApproval != null)
                AskApprovalLater(session);
        }

        /// <summary>
        /// Render, then show: the chat list stays invisible until the shown chat has loaded and
        /// been laid out at its end, so it isn't seen scrolling there or building from the top.
        /// A chat still loading is shown by OnSessionReady (or OnSessionStateChanged if it stops).
        /// </summary>
        private void ShowChatWhenRendered()
        {
            _chatHidden = true;
            chatList.Opacity = 0;
            // Background: after layout and Loaded, but not held off by a chat streaming (as idle is).
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_chatHidden || _session.IsLoading)
                    return;
                ScrollViewer scroll = FindScrollViewer(chatList);
                if (scroll != null)
                {
                    // Turns drawing at the end can differ from their placeholders (ChatTurnView).
                    int passes = 0;
                    do
                    {
                        scroll.ScrollToEnd();
                        chatList.UpdateLayout();
                    }
                    while (++passes < 3 && scroll.VerticalOffset < scroll.ScrollableHeight - 1);
                }
                _chatHidden = false;
                chatList.Opacity = 1;
            }));
        }

        private void ShowLoadedChat(ChatSession session)
        {
            if (session == _session && _chatHidden && !session.IsLoading)
                ShowChatWhenRendered();
        }

        /// <summary>
        /// Stops <paramref name="session"/>'s CLI. If it was shown, the blank new chat is
        /// shown instead (a new one if there is none).
        /// </summary>
        private void CloseSession(ChatSession session)
        {
            if (session.HasUnseenReply && session.ChatPath != null)
                _unseenChats.Add(session.ChatPath);
            _sessions.Remove(session);
            session.Dispose();
            if (session != _session)
                return;

            ChatSession blank = _sessions.FindBlank();
            if (blank != null)
                SwitchTo(blank);
            else
                OpenSession(null, null);
        }

        /// <summary>The shown chat's CLI has exited: a fresh one takes its place, reopening its saved file.</summary>
        private void RestartShownSession()
        {
            ChatSession exited = _session;
            ChatSession fresh = NewSession();
            fresh.ChatPath = exited.ChatPath;
            fresh.PendingCommand = exited.ChatPath != null ? LoadCommand(exited.ChatPath) : null;
            fresh.Draft = chatInput.Text;
            fresh.DraftImagePath = imageHandler.IsImageAttached ? imageHandler.AttachedImagePath : null;
            SwitchTo(fresh);
            _sessions.Remove(exited);
            exited.Dispose();
            StartLater(fresh);
        }

        private void newChatButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsBlank)
                return;   // Already a new chat.

            ChatSession blank = _sessions.FindBlank();
            if (blank != null)
                SwitchTo(blank);
            else
                OpenSession(null, null);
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

        // Asked at once for the chat shown; another chat's waits, marked in the sidebar,
        // until it is shown (ShowSession).
        private void OnSessionApprovalRequested(ChatSession session)
        {
            if (session == _session)
                AskApprovalLater(session);
        }

        // After the chat has been drawn, and not inside the CLI's request (its pipe thread waits).
        private void AskApprovalLater(ChatSession session)
        {
            Dispatcher.BeginInvoke((Action)(() => AskApproval(session)));
        }

        private void AskApproval(ChatSession session)
        {
            ApprovalRequest request = session.PendingApproval;
            if (session != _session || request == null)
                return;
            session.AnswerApproval(ApprovalDialog.Ask(this, request.ToolName, request.Arguments, request.Confidence));
        }

        // A reply ending or an approval answered can leave a chat to close (see EnforceSessionLimit).
        private void OnSessionStateChanged(ChatSession session)
        {
            if (session == _session)
                UpdateInputControls();   // Its CLI may have exited mid-reply.
            ShowLoadedChat(session);     // Or mid-load.
            UpdateSidebarRow(session);
            EnforceSessionLimit();
        }

        private void OnSessionIndexingStatusChanged(ChatSession session)
        {
            if (session == _session)
                IndexingStatusHub.Publish(session.IndexingStatus);
        }

        /// <summary>
        /// Closes chats beyond the concurrent sessions limit while any can go: never the one
        /// shown, one replying, waiting for approval or with background jobs running, or one
        /// with no saved file (it would be lost), except a blank one. Blank chats go first,
        /// then the least recently shown. Chats busy when over the limit are closed once idle
        /// (state changes call this).
        /// </summary>
        private void EnforceSessionLimit()
        {
            int limit = Math.Max(1, App.Config.Get(AppSettings.MaxSessions));
            bool closed = false;
            while (_sessions.All.Count > limit)
            {
                ChatSession next = NextToClose();
                if (next == null)
                    break;
                CloseSession(next);
                closed = true;
            }
            if (closed && historyPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        private ChatSession NextToClose()
        {
            ChatSession pick = null;
            foreach (ChatSession session in _sessions.All)
            {
                bool closable = session != _session && !session.Generating && session.PendingApproval == null
                    && session.RunningJobs == 0 && (session.IsBlank || session.ChatPath != null);
                if (!closable)
                    continue;
                if (session.IsBlank)
                    return session;
                if (pick == null || session.LastShown < pick.LastShown)
                    pick = session;
            }
            return pick;
        }

        // A reply that ends while another chat is shown is marked until this one is.
        private void OnSessionReplyFinished(ChatSession session)
        {
            if (session == _session)
                return;
            session.HasUnseenReply = true;
            UpdateSidebarRow(session);
        }

        // The CLI is ready for input: started, or done replying. Shown or not, a held
        // mode pick and a /load or /import go now.
        private void OnSessionReady(ChatSession session)
        {
            ApplyPendingMode(session);

            if (session.PendingCommand != null)
            {
                string command = session.PendingCommand;
                session.PendingCommand = null;
                if (!session.SendCommand(command))
                    MessageBox.Show("Failed to load chat.");
            }

            ShowLoadedChat(session);
            if (session != _session)
                return;
            UpdateInputControls();
            if (session.IsReady)
                chatInput.Focus();
        }
    }
}
