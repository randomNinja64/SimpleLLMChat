using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

/// <summary>
/// GUI-side named pipe client. Connects to SimpleLLMChat.Chat.{cliPid} and raises events.
/// </summary>
public sealed class ChatPipeClient : IDisposable
{
    private readonly int _processId;
    private Thread _thread;
    private volatile bool _running;
    private NamedPipeClientStream _pipe;

    public event Action<int> StatusReceived;
    public event Action<IndexingStatusEvent> IndexingStatusReceived;
    public event Action ReadyReceived;
    public event Action<string, string, string> ApprovalReceived;
    public event Action<string> TextReceived;
    public event Action<ChatBlockKind, string> BlockStarted;
    public event Action BlockEnded;
    public event Action<string> ImageReceived;
    public event Action<string> UserReceived;
    public event Action BackgroundTurnReceived;
    public event Action<int> JobsReceived;
    public event Action<string> SessionReceived;
    public event Action<string> WorkspaceReceived;
    public event Action<string> ModeReceived;
    public event Action<string> TitleReceived;

    public ChatPipeClient(int processId)
    {
        _processId = processId;
    }

    public void Start()
    {
        if (_thread != null)
            return;

        _running = true;
        _thread = new Thread(ClientLoop);
        _thread.IsBackground = true;
        _thread.Name = "ChatPipeClient";
        _thread.Start();
    }

    private void ClientLoop()
    {
        string pipeName = ChatPipe.GetPipeName(_processId);
        int attempt = 0;

        while (_running && attempt < 50)
        {
            try
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
                pipe.Connect(200);
                _pipe = pipe;

                using (var reader = new StreamReader(pipe, Encoding.UTF8))
                {
                    while (_running)
                    {
                        string line = reader.ReadLine();
                        if (line == null)
                            break;

                        if (line.StartsWith(ChatPipe.ImagePrefix, StringComparison.Ordinal))
                        {
                            ImageReceived?.Invoke(line.Substring(ChatPipe.ImagePrefix.Length));
                            continue;
                        }

                        string text;
                        if (ChatPipe.TryParseTextLine(line, out text))
                        {
                            Action<string> handler = TextReceived;
                            if (handler != null)
                                handler(text);
                            continue;
                        }

                        ChatBlockKind blockKind;
                        string blockName;
                        if (ChatPipe.TryParseBlockLine(line, out blockKind, out blockName))
                        {
                            Action<ChatBlockKind, string> handler = BlockStarted;
                            if (handler != null)
                                handler(blockKind, blockName);
                            continue;
                        }

                        if (ChatPipe.TryParseEndBlockLine(line))
                        {
                            Action handler = BlockEnded;
                            if (handler != null)
                                handler();
                            continue;
                        }

                        string user;
                        if (ChatPipe.TryParseUserLine(line, out user))
                        {
                            Action<string> handler = UserReceived;
                            if (handler != null)
                                handler(user);
                            continue;
                        }

                        if (ChatPipe.IsBackgroundTurnLine(line))
                        {
                            Action handler = BackgroundTurnReceived;
                            if (handler != null)
                                handler();
                            continue;
                        }

                        int jobs;
                        if (ChatPipe.TryParseJobsLine(line, out jobs))
                        {
                            Action<int> handler = JobsReceived;
                            if (handler != null)
                                handler(jobs);
                            continue;
                        }

                        string sessionPath;
                        if (ChatPipe.TryParseSessionLine(line, out sessionPath))
                        {
                            Action<string> handler = SessionReceived;
                            if (handler != null)
                                handler(sessionPath);
                            continue;
                        }

                        string title;
                        if (ChatPipe.TryParseTitleLine(line, out title))
                        {
                            Action<string> handler = TitleReceived;
                            if (handler != null)
                                handler(title);
                            continue;
                        }

                        string mode;
                        if (ChatPipe.TryParseModeLine(line, out mode))
                        {
                            Action<string> handler = ModeReceived;
                            if (handler != null)
                                handler(mode);
                            continue;
                        }

                        string workspace;
                        if (ChatPipe.TryParseReadyLine(line, out workspace))
                        {
                            Action<string> workspaceHandler = WorkspaceReceived;
                            if (workspace != null && workspaceHandler != null)
                                workspaceHandler(workspace);

                            Action handler = ReadyReceived;
                            if (handler != null)
                                handler();
                            continue;
                        }

                        string approvalTool;
                        string approvalArgs;
                        string approvalConfidence;
                        if (ChatPipe.TryParseApprovalLine(line, out approvalTool, out approvalArgs, out approvalConfidence))
                        {
                            Action<string, string, string> handler = ApprovalReceived;
                            if (handler != null)
                                handler(approvalTool, approvalArgs, approvalConfidence);
                            continue;
                        }

                        int tokens;
                        if (ChatPipe.TryParseStatusLine(line, out tokens))
                        {
                            Action<int> handler = StatusReceived;
                            if (handler != null)
                                handler(tokens);
                            continue;
                        }

                        IndexingStatusEvent indexing;
                        if (ChatPipe.TryParseIndexingLine(line, out indexing))
                        {
                            Action<IndexingStatusEvent> indexingHandler = IndexingStatusReceived;
                            if (indexingHandler != null)
                                indexingHandler(indexing);
                        }
                    }
                }

                break;
            }
            catch
            {
                attempt++;
                Thread.Sleep(100);
            }
            finally
            {
                if (_pipe != null)
                {
                    try { _pipe.Dispose(); } catch { }
                    _pipe = null;
                }
            }
        }
    }

    public void Dispose()
    {
        _running = false;
        StatusReceived = null;
        IndexingStatusReceived = null;
        ReadyReceived = null;
        ApprovalReceived = null;
        TextReceived = null;
        BlockStarted = null;
        BlockEnded = null;
        ImageReceived = null;
        UserReceived = null;
        BackgroundTurnReceived = null;
        JobsReceived = null;
        SessionReceived = null;
        WorkspaceReceived = null;
        ModeReceived = null;
        TitleReceived = null;

        NamedPipeClientStream pipe = _pipe;
        _pipe = null;
        if (pipe != null)
        {
            try { pipe.Dispose(); } catch { }
        }

        Thread thread = _thread;
        _thread = null;
        if (thread != null && thread.IsAlive)
        {
            try { thread.Join(50); } catch { }
        }
    }
}
