using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Threading;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// One chat: its CLI, its turns, and the state that belongs to it rather than to the
    /// window (mode, reasoning effort, tokens, the saved file). It keeps its turns up to
    /// date from the CLI's output, and raises events on the UI thread for the window to
    /// update what it shows.
    /// </summary>
    public sealed class ChatSession : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Func<ChatTurn> _createTurn;
        private ProcessHandler _process;
        private bool _ready;
        private bool _used;
        private bool _reloadPending;
        private bool _disposed;

        /// <param name="createTurn">Makes an empty turn sized for the chat pane.</param>
        public ChatSession(Dispatcher dispatcher, Func<ChatTurn> createTurn)
        {
            _dispatcher = dispatcher;
            _createTurn = createTurn;
            Turns = new ObservableCollection<ChatTurn>();
            ReasoningEffort = "";
            Mode = ModeRegistry.DefaultName;
        }

        public ObservableCollection<ChatTurn> Turns { get; private set; }

        /// <summary>The turn the CLI's output goes into, or null between replies.</summary>
        public ChatTurn StreamingTurn { get; private set; }

        /// <summary>True from sending a message until the CLI's next ready line.</summary>
        public bool Generating { get; private set; }

        /// <summary>
        /// True while the CLI waits for input: from its ready line until a message or
        /// command is sent. False while it starts, replies, or loads a chat, and once it has exited.
        /// </summary>
        public bool IsReady
        {
            get { return _ready && IsProcessRunning; }
        }

        /// <summary>Sent when the CLI is next ready (a /load or /import for a fresh CLI).</summary>
        public string PendingCommand { get; set; }

        private bool _loading;

        /// <summary>A /load or /import is pending or replaying: until the ready line after it, or the CLI stops.</summary>
        public bool IsLoading
        {
            get { return !IsStopped && (PendingCommand != null || _loading); }
        }

        /// <summary>The saved session file, or null for an unsaved new chat.</summary>
        public string ChatPath { get; set; }

        /// <summary>The title the CLI reported (see ChatPipe.FormatTitle), or null before it has one.</summary>
        public string Title { get; private set; }

        /// <summary>A new chat nothing has been sent to, nor is about to be (a /load or /import).</summary>
        public bool IsBlank
        {
            get { return !_used && PendingCommand == null && ChatPath == null; }
        }

        /// <summary>What was typed in the input while another chat was shown.</summary>
        public string Draft { get; set; }

        /// <summary>The image attached to <see cref="Draft"/>, or null.</summary>
        public string DraftImagePath { get; set; }

        /// <summary>The mode the CLI is in, or will be started in.</summary>
        public string Mode { get; set; }

        /// <summary>Picked while a reply was generating; sent when the turn ends. Only the latest is kept.</summary>
        public string PendingMode { get; set; }

        /// <summary>The effort picked in the status bar, or "" for the mode's (or the API's) default.</summary>
        public string ReasoningEffort { get; set; }

        /// <summary>Tokens in context, from the CLI's last status line.</summary>
        public int Tokens { get; private set; }

        /// <summary>Background jobs the CLI has running. A chat with jobs running isn't closed for the limit.</summary>
        public int RunningJobs { get; private set; }

        /// <summary>A tool call the CLI waits for the user to approve or deny, or null.</summary>
        public ApprovalRequest PendingApproval { get; private set; }

        /// <summary>A reply finished while another chat was shown; cleared when this one is.</summary>
        public bool HasUnseenReply { get; set; }

        /// <summary>When the chat was last shown: the least recent idle one is closed first.</summary>
        public DateTime LastShown { get; set; }

        /// <summary>The CLI's latest indexing status, or null before it has reported one.</summary>
        public IndexingStatusEvent IndexingStatus { get; private set; }

        public ProcessHandler Process
        {
            get { return _process; }
        }

        public bool IsProcessRunning
        {
            get { return _process != null && _process.IsProcessRunning; }
        }

        /// <summary>The CLI was started but isn't running: it exited, or failed to start. Send restarts it.</summary>
        public bool IsStopped
        {
            get { return _process != null && !_process.IsProcessRunning; }
        }

        // Raised on the UI thread.
        public event Action<ChatSession> OutputChanged;
        public event Action<ChatSession> Ready;
        public event Action<ChatSession> TokensChanged;
        public event Action<ChatSession, string> ModeReported;
        public event Action<ChatSession, string> SessionSaved;
        public event Action<ChatSession> TitleChanged;
        public event Action<ChatSession, string> WorkspaceReported;
        public event Action<ChatSession, string> ErrorOccurred;

        /// <summary><see cref="Generating"/>, <see cref="PendingApproval"/> or <see cref="RunningJobs"/> changed.</summary>
        public event Action<ChatSession> StateChanged;

        /// <summary>A reply ended (finished or stopped).</summary>
        public event Action<ChatSession> ReplyFinished;

        /// <summary>The CLI waits on <see cref="PendingApproval"/>; answer with <see cref="AnswerApproval"/>.</summary>
        public event Action<ChatSession> ApprovalRequested;

        public event Action<ChatSession> IndexingStatusChanged;

        /// <summary>Starts the CLI in <see cref="Mode"/>.</summary>
        public bool Start(string executablePath)
        {
            DisposeProcess();
            Tokens = 0;
            _ready = false;

            _process = new ProcessHandler();
            _process.OutputReceived += OnOutputReceived;
            _process.BlockStarted += OnBlockStarted;
            _process.BlockEnded += OnBlockEnded;
            _process.ImageReceived += OnImageReceived;
            _process.UserReceived += OnUserReceived;
            _process.BackgroundTurnStarted += OnBackgroundTurnStarted;
            _process.RunningJobsReceived += OnRunningJobsReceived;
            _process.ErrorOccurred += OnErrorOccurred;
            _process.CliErrorReceived += OnCliErrorReceived;
            _process.GenerationComplete += OnGenerationComplete;
            _process.ApprovalRequested += OnApprovalRequested;
            _process.StatusReceived += OnStatusReceived;
            _process.SessionSaved += OnSessionSaved;
            _process.ModeReceived += OnModeReceived;
            _process.TitleReceived += OnTitleReceived;
            _process.WorkspaceReceived += OnWorkspaceReceived;
            _process.IndexingStatusReceived += OnIndexingStatusReceived;
            _process.Exited += OnProcessExited;

            return _process.StartProcess(executablePath, Mode);
        }

        /// <summary>
        /// Sends a message the user typed, with <paramref name="imagePath"/> attached unless it
        /// is null; the reply runs until the CLI's next ready line.
        /// </summary>
        public bool SendMessage(string text, string imagePath)
        {
            if (!IsProcessRunning)
                return false;

            bool sent = imagePath != null
                ? _process.SendInputWithImage(imagePath, text)
                : _process.SendInput(text);
            if (sent)
            {
                Generating = true;
                _ready = false;
                _used = true;
                Raise(StateChanged);
            }
            return sent;
        }

        /// <summary>Sends a command the CLI answers with a ready line, such as /load.</summary>
        public bool SendCommand(string command)
        {
            if (!IsProcessRunning || !_process.SendInput(command))
                return false;
            _ready = false;
            _used = true;
            _loading = true;
            return true;
        }

        /// <summary>
        /// Has the CLI re-read its settings (Options were saved): now if it is waiting for
        /// input, else when it is next ready. Mid-reply, stdin answers tool approvals.
        /// </summary>
        public void Reload()
        {
            if (IsReady)
                _process.SendReload();
            else
                _reloadPending = true;
        }

        /// <summary>Answers <see cref="PendingApproval"/>: the CLI runs the tool call, or doesn't.</summary>
        public void AnswerApproval(bool approved)
        {
            ApprovalRequest request = PendingApproval;
            if (request == null)
                return;
            PendingApproval = null;
            request.Answer(approved);
            Raise(StateChanged);
        }

        /// <summary>Adds an empty turn at the end of the chat.</summary>
        public ChatTurn AddTurn()
        {
            ChatTurn turn = _createTurn();
            Turns.Add(turn);
            return turn;
        }

        /// <summary>Adds the turn the reply to a message just sent streams into.</summary>
        private void BeginReply()
        {
            StreamingTurn = AddTurn();
        }

        public void EndStreamingTurn()
        {
            if (StreamingTurn == null)
                return;

            StreamingTurn.Complete();
            if (!StreamingTurn.HasRenderedContent())
                Turns.Remove(StreamingTurn);
            StreamingTurn = null;
        }

        /// <summary>
        /// A generation now spans several turns; each tracks what it already
        /// rendered, so processed blocks are not revisited.
        /// </summary>
        public void ApplyMarkdown()
        {
            foreach (ChatTurn turn in Turns)
                turn.ProcessMarkdown();
        }

        private void OnStatusReceived(int tokens)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                Tokens = tokens;
                Raise(TokensChanged);
            }), DispatcherPriority.Background);
        }

        // An independent turn stays visible even when tool output is hidden.
        private void OnImageReceived(string base64)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed) return;
                EndStreamingTurn();
                ChatTurn turn = AddTurn();
                turn.SetImage(base64);
                turn.Complete();
                Raise(OutputChanged);
            }));
        }

        private void OnOutputReceived(string text)
        {
            // BeginInvoke so pipe reading is not gated behind UI paint/scroll work.
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                if (StreamingTurn == null)
                    StreamingTurn = AddTurn();
                StreamingTurn.AppendText(text);
                Raise(OutputChanged);
            }));
        }

        /// <summary>
        /// Each thinking / tool-call block gets its own turn, so the chat list's
        /// item margin separates them the way it separates user and LLM turns.
        /// </summary>
        private void OnBlockStarted(ChatBlockKind kind, string name)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                if (StreamingTurn != null && StreamingTurn.HasRenderedContent())
                    EndStreamingTurn();
                if (StreamingTurn == null)
                    StreamingTurn = AddTurn();
                StreamingTurn.BeginBlock(kind, name);
                Raise(OutputChanged);
            }));
        }

        private void OnBlockEnded()
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (!_disposed)
                    EndStreamingTurn();
            }));
        }

        // The CLI took a message the user sent (a prompt, or steering, several joined into
        // one): a "You:" turn, and the reply that follows in a new turn after it. A message
        // it took while the chat looked idle (one sent too late to steer, which it reads as
        // its next prompt) starts a reply here.
        private void OnUserReceived(string text)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                EndStreamingTurn();
                ChatTurn turn = AddTurn();
                turn.AppendText("You: " + text);
                if (App.Config.Get(AppSettings.MarkdownParsing))
                    turn.ProcessMarkdown();
                turn.Complete();
                BeginReply();
                if (!Generating)
                {
                    Generating = true;
                    _ready = false;
                    _used = true;
                    Raise(StateChanged);
                }
                Raise(OutputChanged);
            }));
        }

        // The CLI started a turn itself, for background results: the chat replies as if a
        // message had been sent. The results arrive as tool output blocks, each its own turn.
        private void OnBackgroundTurnStarted()
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed || Generating)
                    return;
                EndStreamingTurn();
                Generating = true;
                _ready = false;
                Raise(StateChanged);
            }));
        }

        private void OnRunningJobsReceived(int count)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                RunningJobs = count;
                Raise(StateChanged);   // None left: the chat may close for the limit now.
            }));
        }

        private void OnCliErrorReceived(string line)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                ChatTurn errorTurn = AddTurn();
                errorTurn.AppendText(line);
                errorTurn.Complete();
                Raise(OutputChanged);
            }));
        }

        private void OnErrorOccurred(string errorMessage)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                Action<ChatSession, string> handler = ErrorOccurred;
                if (handler != null)
                    handler(this, errorMessage);
            }));
        }

        // On the chat pipe's thread, which waits for the answer: given when the user decides
        // (once this chat is shown), or a denial if the chat is closed first.
        private bool OnApprovalRequested(string toolName, string arguments, string confidence)
        {
            ApprovalRequest request = new ApprovalRequest(toolName, arguments, confidence);
            bool asked = false;
            // Run after queued output updates so the approval block's leading
            // separator can be removed before the (hidden) GUI prompt is shown.
            _dispatcher.Invoke(DispatcherPriority.Background, (Action)(() =>
            {
                if (_disposed)
                    return;
                if (StreamingTurn != null)
                {
                    StreamingTurn.TrimTrailingBlankParagraphs();
                    // Keep half of the block separator; the CLI emits the
                    // second newline after receiving the approval response.
                    StreamingTurn.AppendText("\r\n");
                }

                PendingApproval = request;
                asked = true;
                Raise(StateChanged);
                Raise(ApprovalRequested);
            }));
            return asked && request.WaitForAnswer();
        }

        private void OnGenerationComplete()
        {
            // Same priority as output and user lines, which come off the same pipe thread:
            // handled in the order the CLI sent them, so output before the ready line is
            // shown first, and a message it takes right after (USER) starts the next reply.
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;

                bool replied = Generating;
                Generating = false;
                _ready = true;
                _loading = false;
                EndStreamingTurn();
                if (App.Config.Get(AppSettings.MarkdownParsing))
                    ApplyMarkdown();
                if (_reloadPending)
                {
                    _reloadPending = false;
                    _process.SendReload();
                }
                if (replied)
                {
                    Raise(ReplyFinished);   // First: StateChanged can close this chat (the limit).
                    Raise(StateChanged);
                }
                Raise(Ready);
            }));
        }

        // The CLI exited on its own (crashed, killed, /exit): no ready line or approval
        // answer will come, so the reply ends here.
        private void OnProcessExited()
        {
            // Background so output it sent before exiting is shown first.
            _dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
            {
                if (_disposed)
                    return;
                ApprovalRequest request = PendingApproval;
                PendingApproval = null;
                if (request != null)
                    request.Answer(false);
                Generating = false;
                _ready = false;
                RunningJobs = 0;
                EndStreamingTurn();

                ChatTurn notice = AddTurn();
                notice.AppendText(ChatPath != null
                    ? "This chat stopped unexpectedly. Press Send to restart it."
                    : "This chat stopped unexpectedly and wasn't saved. Press Send to start over.");
                notice.Complete();
                Raise(OutputChanged);
                Raise(StateChanged);
            }));
        }

        private void OnSessionSaved(string path)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                ChatPath = path;
                Raise(SessionSaved, path);
            }));
        }

        private void OnTitleReceived(string title)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                Title = title;
                Raise(TitleChanged);
            }));
        }

        private void OnIndexingStatusReceived(IndexingStatusEvent status)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_disposed)
                    return;
                IndexingStatus = status;
                Raise(IndexingStatusChanged);
            }));
        }

        private void OnWorkspaceReceived(string workspace)
        {
            _dispatcher.BeginInvoke((Action)(() => Raise(WorkspaceReported, workspace)));
        }

        private void OnModeReceived(string mode)
        {
            _dispatcher.BeginInvoke((Action)(() => Raise(ModeReported, mode)));
        }

        private void Raise(Action<ChatSession> handler)
        {
            if (handler != null && !_disposed)
                handler(this);
        }

        private void Raise(Action<ChatSession, string> handler, string value)
        {
            if (handler != null && !_disposed)
                handler(this, value);
        }

        private void DisposeProcess()
        {
            if (_process != null)
            {
                _process.Dispose();
                _process = null;
            }
        }

        /// <summary>Stops the CLI; output it had already sent is dropped.</summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            // Release the pipe thread waiting on an approval: the tool call isn't run.
            ApprovalRequest request = PendingApproval;
            PendingApproval = null;
            if (request != null)
                request.Answer(false);
            DisposeProcess();
            EndStreamingTurn();
            OutputChanged = null;
            Ready = null;
            TokensChanged = null;
            ModeReported = null;
            SessionSaved = null;
            TitleChanged = null;
            WorkspaceReported = null;
            ErrorOccurred = null;
            StateChanged = null;
            ReplyFinished = null;
            ApprovalRequested = null;
            IndexingStatusChanged = null;
        }
    }

    /// <summary>A tool call waiting for the user's yes or no; the CLI's pipe thread waits on it.</summary>
    public sealed class ApprovalRequest
    {
        private readonly ManualResetEventSlim _answered = new ManualResetEventSlim(false);
        private bool _approved;

        public ApprovalRequest(string toolName, string arguments, string confidence)
        {
            ToolName = toolName;
            Arguments = arguments;
            Confidence = confidence;
        }

        public string ToolName { get; private set; }
        public string Arguments { get; private set; }
        public string Confidence { get; private set; }

        internal void Answer(bool approved)
        {
            _approved = approved;
            _answered.Set();
        }

        internal bool WaitForAnswer()
        {
            _answered.Wait();
            return _approved;
        }
    }
}
