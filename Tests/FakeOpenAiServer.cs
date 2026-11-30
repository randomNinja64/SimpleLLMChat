using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

/// <summary>
/// Binds <see cref="HttpListener"/> on loopback without the TcpListener-then-HTTP.SYS
/// handoff. On XP that pattern throws ERROR_SHARING_VIOLATION (32):
/// "The process cannot access the file because it is being used by another process".
/// </summary>
public static class TestHttpListener
{
    private const int MinPort = 49152;
    private const int MaxPort = 65535;
    private const int MaxAttempts = 40;

    public static HttpListener StartLoopback(out string baseUrl)
    {
        Random rng = new Random(Environment.TickCount ^ Thread.CurrentThread.ManagedThreadId);
        HttpListenerException last = null;

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            int port = MinPort + rng.Next(MaxPort - MinPort);
            string url = "http://127.0.0.1:" + port;
            HttpListener listener = new HttpListener();
            listener.Prefixes.Add(url + "/");
            try
            {
                listener.Start();
                baseUrl = url;
                return listener;
            }
            catch (HttpListenerException ex)
            {
                last = ex;
                TestLog.Detail("HttpListener bind failed port=" + port +
                    " NativeErrorCode=" + ex.NativeErrorCode + ": " + ex.Message);
                try { listener.Close(); } catch { }

                // Access denied is a URL-ACL problem; other ports will not help.
                if (ex.NativeErrorCode == 5)
                    break;
            }
        }

        throw new TestFailureException(
            "HttpListener bind failed after " + MaxAttempts + " attempts. Last: " +
            (last != null
                ? ("NativeErrorCode=" + last.NativeErrorCode + " " + last.Message)
                : "unknown"));
    }
}

public sealed class FakeOpenAiServer : IDisposable
{
    private sealed class ScriptedReply
    {
        public bool IsToolCall;
        public bool IsApiError;
        public bool IsTruncated;
        public int HttpStatus;
        public bool IncludeNullError;
        public string Content;
        public string Reasoning;
        public string ToolName;
        public string ToolId;
        public string ToolArguments;
    }

    private readonly HttpListener _listener;
    private readonly Thread _thread;
    private readonly object _scriptGate = new object();
    private readonly Queue<ScriptedReply> _script = new Queue<ScriptedReply>();
    private volatile bool _running;
    private int _turn;

    public string BaseUrl { get; private set; }
    public string LastPath { get; private set; }
    public string LastBody { get; private set; }
    public string LastAuthorization { get; private set; }

    public int EmbeddingsRequestCount { get; private set; }

    /// <summary>Texts sent for embedding across all requests (the "input" array entries).</summary>
    public int EmbeddingsInputCount { get; private set; }

    /// <summary>Strings in the request's "input" array; no JSON library in this shared file.</summary>
    private static int CountInputStrings(string body)
    {
        int i = body.IndexOf("\"input\":[", StringComparison.Ordinal);
        if (i < 0)
            return 0;
        int count = 0;
        bool inString = false;
        for (i += "\"input\":[".Length; i < body.Length; i++)
        {
            char c = body[i];
            if (inString)
            {
                if (c == '\\')
                    i++;
                else if (c == '"')
                    inString = false;
            }
            else if (c == '"')
            {
                inString = true;
                count++;
            }
            else if (c == ']')
                break;
        }
        return count;
    }

    /// <summary>Status for /v1/embeddings; anything but 200 fails the request.</summary>
    public int EmbeddingsStatusCode { get; set; }

    /// <summary>Vectors returned per embeddings request (a full batch by default).</summary>
    public int EmbeddingsVectorCount { get; set; }

    private readonly List<string> _chatBodies = new List<string>();

    /// <summary>Every chat completion request body received, oldest first.</summary>
    public List<string> ChatBodies
    {
        get { lock (_scriptGate) return new List<string>(_chatBodies); }
    }

    /// <summary>
    /// Text in the CLI's chat-title request. Title requests are answered with
    /// <see cref="TitleReply"/> and kept apart from the scripted replies and
    /// <see cref="ChatBodies"/>, so tests script only the conversation.
    /// </summary>
    public const string TitleRequestMarker = "Reply with the title only";

    /// <summary>The model's answer to a title request. Null: an empty reply, so the CLI keeps the first-message title.</summary>
    public string TitleReply { get; set; }

    private readonly List<string> _titleBodies = new List<string>();

    public List<string> TitleBodies
    {
        get { lock (_scriptGate) return new List<string>(_titleBodies); }
    }

    public int SystemOneRequestCount { get; private set; }
    public string SystemOneAuthorization { get; private set; }
    public string SystemOneBody { get; private set; }
    public string SystemOneChoice { get; set; }
    public double? SystemOneConfidence { get; set; }
    public int SystemOneStatusCode { get; set; }

    /// <summary>When true, chat replies include ~2KB markdown with a turn index.</summary>
    public bool LongMarkdownReplies { get; set; }

    public string FixedReply { get; set; }

    /// <summary>
    /// Delay between SSE content chunks (~20–40ms ≈ LLM-ish token cadence).
    /// 0 = still stream + flush each chunk, but with no sleep.
    /// </summary>
    public int StreamDelayMs { get; set; }

    /// <summary>
    /// When set, chat replies wait (up to a minute) until it is open: a test holds a reply
    /// back while it does something else. Title requests don't wait.
    /// </summary>
    public ManualResetEventSlim ReplyGate { get; set; }

    /// <summary>Characters per SSE content delta.</summary>
    public int StreamChunkChars { get; set; }

    public FakeOpenAiServer()
    {
        FixedReply = "Hello from FakeOpenAiServer.";
        StreamDelayMs = 30;
        StreamChunkChars = 16;
        SystemOneStatusCode = 200;
        EmbeddingsStatusCode = 200;
        EmbeddingsVectorCount = 32;
        string baseUrl;
        _listener = TestHttpListener.StartLoopback(out baseUrl);
        BaseUrl = baseUrl;
        _running = true;
        _thread = new Thread(ListenLoop) { IsBackground = true };
        _thread.Start();
        TestLog.Detail("FakeOpenAiServer listening at " + BaseUrl);
    }

    public void ClearScript()
    {
        lock (_scriptGate)
            _script.Clear();
    }

    public void EnqueueContent(string content)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                IsToolCall = false,
                Content = content ?? ""
            });
        }
    }

    /// <summary>Streams a reasoning_content delta, then the content.</summary>
    public void EnqueueReasoningThenContent(string reasoning, string content)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                Reasoning = reasoning ?? "",
                Content = content ?? ""
            });
        }
    }

    public void EnqueueContentWithNullError(string content)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                Content = content ?? "",
                IncludeNullError = true
            });
        }
    }

    public void EnqueueApiError(string message)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                IsApiError = true,
                Content = message ?? ""
            });
        }
    }

    /// <summary>Answers the next chat request with a plain HTTP error instead of a stream.</summary>
    public void EnqueueHttpError(int statusCode, string body)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                HttpStatus = statusCode,
                Content = body ?? ""
            });
        }
    }

    /// <summary>Streams the content, then drops the connection with no finish or [DONE].</summary>
    public void EnqueueTruncatedContent(string content)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                IsTruncated = true,
                Content = content ?? ""
            });
        }
    }

    public void EnqueueToolCall(string name, string id, string argumentsJson)
    {
        lock (_scriptGate)
        {
            _script.Enqueue(new ScriptedReply
            {
                IsToolCall = true,
                ToolName = name ?? "",
                ToolId = string.IsNullOrEmpty(id) ? "call_1" : id,
                ToolArguments = argumentsJson ?? "{}"
            });
        }
    }

    private void ListenLoop()
    {
        while (_running)
        {
            HttpListenerContext ctx = null;
            try
            {
                ctx = _listener.GetContext();
            }
            catch
            {
                if (!_running) break;
                continue;
            }

            try
            {
                Handle(ctx);
            }
            catch (Exception ex)
            {
                try
                {
                    byte[] err = Encoding.UTF8.GetBytes("{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}");
                    ctx.Response.StatusCode = 500;
                    ctx.Response.OutputStream.Write(err, 0, err.Length);
                    ctx.Response.Close();
                }
                catch { }
            }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        string path = ctx.Request.Url.AbsolutePath ?? "";
        LastPath = path;
        LastAuthorization = ctx.Request.Headers["Authorization"];
        string body = "";
        if (ctx.Request.HasEntityBody)
        {
            using (StreamReader reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = reader.ReadToEnd();
        }
        // A title request follows a chat's first reply; tests asking for the last
        // request mean the conversation's (see TitleBodies for title requests).
        if (body.IndexOf(TitleRequestMarker, StringComparison.Ordinal) < 0)
            LastBody = body;
        TestLog.Detail("FakeOpenAi " + ctx.Request.HttpMethod + " " + path + " body_len=" + body.Length);

        if (path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase))
        {
            string json = "{\"object\":\"list\",\"data\":[{\"id\":\"test-model\",\"object\":\"model\"}]}";
            WriteJson(ctx, 200, json);
            return;
        }

        if (path.IndexOf("/v1/systemone", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            SystemOneRequestCount++;
            SystemOneAuthorization = LastAuthorization;
            SystemOneBody = body;
            if (SystemOneStatusCode != 200)
            {
                WriteJson(ctx, SystemOneStatusCode, "{\"error\":{\"message\":\"forced\"}}");
                return;
            }

            string choice = string.IsNullOrEmpty(SystemOneChoice) ? "confirm" : SystemOneChoice;
            string confidenceField = "";
            if (SystemOneConfidence.HasValue)
            {
                confidenceField = ",\"confidence\":" + SystemOneConfidence.Value.ToString(
                    "0.00", CultureInfo.InvariantCulture);
            }
            string json = "{\"model\":\"jev-latest\",\"answers\":{\"gate\":{\"type\":\"choice\",\"choice\":\""
                + choice + "\"" + confidenceField
                + "}},\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}";
            WriteJson(ctx, 200, json);
            return;
        }

        if (path.IndexOf("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            if (body.IndexOf(TitleRequestMarker, StringComparison.Ordinal) >= 0)
            {
                lock (_scriptGate)
                    _titleBodies.Add(body);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                using (Stream output = ctx.Response.OutputStream)
                    WriteContentSse(output, TitleReply ?? "", false);
                ctx.Response.Close();
                return;
            }

            lock (_scriptGate)
                _chatBodies.Add(body);
            WriteSseChat(ctx);
            return;
        }

        if (path.IndexOf("/v1/embeddings", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            EmbeddingsRequestCount++;
            EmbeddingsInputCount += CountInputStrings(body);
            if (EmbeddingsStatusCode != 200)
            {
                WriteJson(ctx, EmbeddingsStatusCode, "{\"error\":{\"message\":\"forced\"}}");
                return;
            }
            // Every input gets the same vector, so every chunk matches every query.
            // A full batch (32) is returned by default; the client ignores the surplus.
            StringBuilder data = new StringBuilder();
            for (int i = 0; i < EmbeddingsVectorCount; i++)
            {
                if (i > 0)
                    data.Append(',');
                data.Append("{\"object\":\"embedding\",\"index\":" + i + ",\"embedding\":[1.0,0.0]}");
            }
            WriteJson(ctx, 200, "{\"object\":\"list\",\"data\":[" + data + "]}");
            return;
        }

        WriteJson(ctx, 404, "{\"error\":\"not found\"}");
    }

    private void WriteSseChat(HttpListenerContext ctx)
    {
        ManualResetEventSlim gate = ReplyGate;
        if (gate != null)
            gate.Wait(60000);

        _turn++;
        ScriptedReply scripted = null;
        lock (_scriptGate)
        {
            if (_script.Count > 0)
                scripted = _script.Dequeue();
        }

        if (scripted != null && scripted.HttpStatus != 0)
        {
            WriteJson(ctx, scripted.HttpStatus, scripted.Content);
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.SendChunked = true;

        if (scripted != null && scripted.IsTruncated)
        {
            WriteContentChunks(ctx.Response.OutputStream, scripted.Content, false);
            // Let the client read what was sent before the reset discards it.
            Thread.Sleep(300);
            ctx.Response.Abort();
            return;
        }

        using (Stream output = ctx.Response.OutputStream)
        {
            if (scripted != null && scripted.IsApiError)
                WriteApiErrorSse(output, scripted.Content);
            else if (scripted != null && scripted.IsToolCall)
                WriteToolCallSse(output, scripted);
            else
            {
                if (scripted != null && !string.IsNullOrEmpty(scripted.Reasoning))
                {
                    byte[] reasoning = Encoding.UTF8.GetBytes(
                        "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"" +
                        EscapeJson(scripted.Reasoning) + "\"}}]}\n\n");
                    output.Write(reasoning, 0, reasoning.Length);
                    output.Flush();
                }
                WriteContentSse(output, ResolveContent(scripted), scripted != null && scripted.IncludeNullError);
            }
        }
        ctx.Response.Close();
    }

    private string ResolveContent(ScriptedReply scripted)
    {
        if (scripted != null)
            return scripted.Content ?? "";

        if (LongMarkdownReplies)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Reply turn " + _turn);
            sb.AppendLine();
            sb.AppendLine("This is a canned markdown reply for long-chat profiling.");
            sb.AppendLine();
            sb.AppendLine("- item one");
            sb.AppendLine("- item two");
            sb.AppendLine("- item three");
            sb.AppendLine();
            sb.AppendLine("```csharp");
            for (int i = 0; i < 40; i++)
                sb.AppendLine("// line " + i + " padding for ~2KB body turn=" + _turn);
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("End of turn " + _turn + ".");
            return sb.ToString();
        }

        return FixedReply ?? "ok";
    }

    private void WriteApiErrorSse(Stream output, string message)
    {
        string evt = "data: {\"error\":{\"message\":\"" + EscapeJson(message) + "\"}}\n\n" +
            "data: [DONE]\n\n";
        byte[] bytes = Encoding.UTF8.GetBytes(evt);
        output.Write(bytes, 0, bytes.Length);
        output.Flush();
    }

    private void WriteContentSse(Stream output, string content)
    {
        WriteContentSse(output, content, false);
    }

    private void WriteContentSse(Stream output, string content, bool includeNullError)
    {
        WriteContentChunks(output, content, includeNullError);

        byte[] trail = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n");
        output.Write(trail, 0, trail.Length);
        output.Flush();
    }

    private void WriteContentChunks(Stream output, string content, bool includeNullError)
    {
        int delayMs = StreamDelayMs;
        int chunkChars = StreamChunkChars > 0 ? StreamChunkChars : 16;
        if (content == null)
            content = "";

        for (int i = 0; i < content.Length; i += chunkChars)
        {
            if (!_running)
                break;

            int len = Math.Min(chunkChars, content.Length - i);
            string piece = content.Substring(i, len);
            string errorField = includeNullError ? "\"error\":null," : "";
            string evt = "data: {" + errorField + "\"choices\":[{\"delta\":{\"content\":\"" +
                EscapeJson(piece) + "\"}}]}\n\n";
            byte[] bytes = Encoding.UTF8.GetBytes(evt);
            output.Write(bytes, 0, bytes.Length);
            output.Flush();
            if (delayMs > 0)
                Thread.Sleep(delayMs);
        }
    }

    private void WriteToolCallSse(Stream output, ScriptedReply call)
    {
        // Name announcement (matches SseStreamParser: name with empty args first).
        string nameEvt = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"" +
            EscapeJson(call.ToolId) + "\",\"function\":{\"name\":\"" +
            EscapeJson(call.ToolName) + "\",\"arguments\":\"\"}}]}}]}\n\n";
        byte[] nameBytes = Encoding.UTF8.GetBytes(nameEvt);
        output.Write(nameBytes, 0, nameBytes.Length);
        output.Flush();

        string args = call.ToolArguments ?? "{}";
        int chunkChars = StreamChunkChars > 0 ? StreamChunkChars : 16;
        for (int i = 0; i < args.Length; i += chunkChars)
        {
            if (!_running)
                break;
            int len = Math.Min(chunkChars, args.Length - i);
            string piece = args.Substring(i, len);
            string argsEvt = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"" +
                EscapeJson(piece) + "\"}}]}}]}\n\n";
            byte[] argsBytes = Encoding.UTF8.GetBytes(argsEvt);
            output.Write(argsBytes, 0, argsBytes.Length);
            output.Flush();
        }

        byte[] trail = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n\n");
        output.Write(trail, 0, trail.Length);
        output.Flush();
    }

    private static string EscapeJson(string s)
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t");
    }

    private static void WriteJson(HttpListenerContext ctx, int status, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }

    public void Dispose()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try
        {
            if (!_thread.Join(2000))
                TestLog.Detail("FakeOpenAiServer thread did not exit promptly");
        }
        catch { }
    }
}
