using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SimpleLLMChatGUI
{
    public class ProcessHandler : IDisposable
    {
        private Process llmProcess;
        private StreamWriter stdinWriter;
        private bool disposed;

        public event Action<string> OutputReceived;
        public event Action<ChatBlockKind, string> BlockStarted;
        public event Action BlockEnded;
        public event Action<string> ImageReceived;
        public event Action<string> UserReceived;
        public event Action BackgroundTurnStarted;
        public event Action<int> RunningJobsReceived;
        public event Action<string> ErrorOccurred;
        public event Action<string> CliErrorReceived;
        public event Action GenerationComplete;
        public event Func<string, string, string, bool> ApprovalRequested;
        public event Action<int> StatusReceived;
        public event Action<string> SessionSaved;
        public event Action<string> WorkspaceReceived;
        public event Action<string> ModeReceived;
        public event Action<string> TitleReceived;
        public event Action<IndexingStatusEvent> IndexingStatusReceived;
        public event Action Exited;

        private ChatPipeClient chatPipeClient;

        public bool IsProcessRunning
        {
            get { return llmProcess != null && !llmProcess.HasExited; }
        }

        public ProcessHandler()
        {
        }

        /// <summary>Starts the CLI in <paramref name="mode"/> (a mode that exists: see ModeRegistry.Resolve).</summary>
        public bool StartProcess(string executablePath, string mode)
        {
            try
            {
                DisposeChatPipeClient();

                llmProcess = new Process();
                llmProcess.StartInfo.FileName = executablePath;
                // The CLI finds its own files from its EXE folder; its current directory is
                // its workspace: where tools run and which chat history it uses.
                llmProcess.StartInfo.WorkingDirectory = App.StartDirectory;
                llmProcess.StartInfo.UseShellExecute = false;
                llmProcess.StartInfo.RedirectStandardOutput = true;
                llmProcess.StartInfo.RedirectStandardError = true;
                llmProcess.StartInfo.RedirectStandardInput = true;
                llmProcess.StartInfo.StandardErrorEncoding = Encoding.UTF8;
                llmProcess.StartInfo.CreateNoWindow = true;
                // Mode names are folder names: no quotes, no trailing backslash.
                llmProcess.StartInfo.Arguments = "--no-banners --mode \"" + mode + "\" " + DataDirArgs.ToArgument();
                llmProcess.ErrorDataReceived += OnErrorDataReceived;
                llmProcess.EnableRaisingEvents = true;
                llmProcess.Exited += OnProcessExited;
                llmProcess.Start();
                // The CLI reads stdin as UTF-8; Process.StandardInput would use the ANSI code page.
                stdinWriter = new StreamWriter(llmProcess.StandardInput.BaseStream, new UTF8Encoding(false));
                llmProcess.BeginErrorReadLine();

                chatPipeClient = new ChatPipeClient(llmProcess.Id);
                chatPipeClient.StatusReceived += OnChatPipeStatus;
                chatPipeClient.IndexingStatusReceived += OnChatPipeIndexingStatus;
                chatPipeClient.ReadyReceived += OnChatPipeReady;
                chatPipeClient.ApprovalReceived += OnChatPipeApproval;
                chatPipeClient.TextReceived += OutputText;
                chatPipeClient.BlockStarted += OnChatPipeBlockStarted;
                chatPipeClient.BlockEnded += OnChatPipeBlockEnded;
                chatPipeClient.ImageReceived += data => ImageReceived?.Invoke(data);
                chatPipeClient.UserReceived += OnChatPipeUser;
                chatPipeClient.BackgroundTurnReceived += OnChatPipeBackgroundTurn;
                chatPipeClient.JobsReceived += OnChatPipeJobs;
                chatPipeClient.SessionReceived += OnChatPipeSession;
                chatPipeClient.WorkspaceReceived += OnChatPipeWorkspace;
                chatPipeClient.ModeReceived += OnChatPipeMode;
                chatPipeClient.TitleReceived += OnChatPipeTitle;
                chatPipeClient.Start();

                // Chat output arrives on the chat pipe. Stdout is only drained
                // so the CLI never blocks on a full buffer.
                var buffer = new byte[256];
                Stream outputStream = llmProcess.StandardOutput.BaseStream;
                BeginReadOutput(outputStream, buffer);

                return true;
            }
            catch (Exception ex)
            {
                // Forgotten, so IsProcessRunning reads false (HasExited throws for one never started).
                if (llmProcess != null)
                {
                    try { llmProcess.Kill(); } catch { }
                    llmProcess.Dispose();
                    llmProcess = null;
                }
                ErrorOccurred?.Invoke("Failed to start process: " + ex.Message);
                return false;
            }
        }

        private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (disposed || string.IsNullOrEmpty(e.Data))
                return;

            Action<string> handler = CliErrorReceived;
            if (handler != null)
                handler(e.Data);
        }

        // Not when Dispose stopped it.
        private void OnProcessExited(object sender, EventArgs e)
        {
            Action handler = Exited;
            if (!disposed && handler != null)
                handler();
        }

        private void OnChatPipeStatus(int tokens)
        {
            Action<int> handler = StatusReceived;
            if (handler != null)
                handler(tokens);
        }

        private void OnChatPipeBlockStarted(ChatBlockKind kind, string name)
        {
            Action<ChatBlockKind, string> handler = BlockStarted;
            if (handler != null)
                handler(kind, name);
        }

        private void OnChatPipeBlockEnded()
        {
            Action handler = BlockEnded;
            if (handler != null)
                handler();
        }

        private void OnChatPipeUser(string text)
        {
            Action<string> handler = UserReceived;
            if (handler != null)
                handler(text);
        }

        private void OnChatPipeBackgroundTurn()
        {
            Action handler = BackgroundTurnStarted;
            if (handler != null)
                handler();
        }

        private void OnChatPipeJobs(int count)
        {
            Action<int> handler = RunningJobsReceived;
            if (handler != null)
                handler(count);
        }

        private void OnChatPipeSession(string path)
        {
            Action<string> handler = SessionSaved;
            if (handler != null)
                handler(path);
        }

        private void OnChatPipeWorkspace(string workspace)
        {
            Action<string> handler = WorkspaceReceived;
            if (handler != null)
                handler(workspace);
        }

        private void OnChatPipeMode(string mode)
        {
            Action<string> handler = ModeReceived;
            if (handler != null)
                handler(mode);
        }

        private void OnChatPipeTitle(string title)
        {
            Action<string> handler = TitleReceived;
            if (handler != null)
                handler(title);
        }

        private void OnChatPipeReady()
        {
            Action handler = GenerationComplete;
            if (handler != null)
                handler();
        }

        private void OnChatPipeApproval(string toolName, string arguments, string confidence)
        {
            bool approved = false;
            if (ApprovalRequested != null)
                approved = ApprovalRequested(toolName, arguments, confidence);

            SendApprovalResponse(approved);
        }

        private void OnChatPipeIndexingStatus(IndexingStatusEvent status)
        {
            Action<IndexingStatusEvent> handler = IndexingStatusReceived;
            if (handler != null)
                handler(status);
        }

        // Dispose drops the client's handlers, so nothing it reads afterwards reaches us.
        private void DisposeChatPipeClient()
        {
            if (chatPipeClient != null)
            {
                chatPipeClient.Dispose();
                chatPipeClient = null;
            }
        }

        public bool SendInput(string input)
        {
            if (llmProcess != null && !llmProcess.HasExited)
            {
                try
                {
                    // Encode multi-line text as single line: replace newlines with <<NEWLINE>> marker
                    string encodedInput = input.Replace("\r\n", "<<NEWLINE>>").Replace("\n", "<<NEWLINE>>").Replace("\r", "<<NEWLINE>>");
                    stdinWriter.WriteLine(encodedInput);
                    stdinWriter.Flush();
                    return true;
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke("Error sending input: " + ex.Message);
                    return false;
                }
            }
            return false;
        }

        public bool SendInputWithImage(string imagePath, string prompt)
        {
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                ErrorOccurred?.Invoke("Image path cannot be empty.");
                return false;
            }

            // Ensure the path is quoted
            string quotedPath = "\"" + imagePath + "\"";

            // Build the final command
            string command = "/image " + quotedPath + " " + prompt;

            return SendInput(command);
        }

        public bool SendMode(string mode)
        {
            return SendInput("/mode " + mode);
        }

        public bool SendReasoningEffort(string effort)
        {
            return SendInput(string.IsNullOrEmpty(effort) ? "/reasoning" : "/reasoning " + effort);
        }

        /// <summary>Asks the CLI to stop the turn in progress.</summary>
        public void SendStop()
        {
            try
            {
                using (var stopEvent = System.Threading.EventWaitHandle.OpenExisting(
                    ChatPipe.GetCancelEventName(llmProcess.Id)))
                {
                    stopEvent.Set();
                }
            }
            catch
            {
                // CLI already gone; nothing to stop.
            }
        }

        public bool SendReload()
        {
            return SendInput("/reload");
        }

        private void BeginReadOutput(Stream stream, byte[] buffer)
        {
            try
            {
                stream.BeginRead(buffer, 0, buffer.Length, new AsyncCallback(OutputReadCallback), new Tuple<Stream, byte[]>(stream, buffer));
            }
            catch
            {
                // ignore errors
            }
        }

        private void OutputReadCallback(IAsyncResult ar)
        {
            var state = (Tuple<Stream, byte[]>)ar.AsyncState;
            Stream stream = state.Item1;
            byte[] buffer = state.Item2;

            int bytesRead;
            try
            {
                bytesRead = stream.EndRead(ar);
            }
            catch
            {
                return;
            }

            if (bytesRead > 0)
                BeginReadOutput(stream, buffer);
        }

        public bool SendApprovalResponse(bool approved)
        {
            if (llmProcess != null && !llmProcess.HasExited)
            {
                try
                {
                    stdinWriter.WriteLine(approved ? "Y" : "N");
                    stdinWriter.Flush();
                    return true;
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke("Error sending approval response: " + ex.Message);
                    return false;
                }
            }

            return false;
        }

        private void OutputText(string text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                string filteredText = NormalizeLineEndings(text);

                if (!string.IsNullOrEmpty(filteredText))
                {
                    OutputReceived?.Invoke(filteredText);
                }
            }
        }

        private string NormalizeLineEndings(string text)
        {
            // First normalize all line endings to \n
            text = text.Replace("\r\n", "\n").Replace("\r", "\n");
            // Then convert to Windows standard \r\n
            return text.Replace("\n", "\r\n");
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            DisposeChatPipeClient();
            OutputReceived = null;
            BlockStarted = null;
            BlockEnded = null;
            ImageReceived = null;
            UserReceived = null;
            BackgroundTurnStarted = null;
            RunningJobsReceived = null;
            ErrorOccurred = null;
            CliErrorReceived = null;
            GenerationComplete = null;
            ApprovalRequested = null;
            StatusReceived = null;
            SessionSaved = null;
            WorkspaceReceived = null;
            ModeReceived = null;
            TitleReceived = null;
            IndexingStatusReceived = null;
            Exited = null;
            if (llmProcess != null && !llmProcess.HasExited)
            {
                try { llmProcess.Kill(); }
                catch { }
            }
            if (llmProcess != null)
            {
                llmProcess.Dispose();
                llmProcess = null;
            }
        }
    }
}
