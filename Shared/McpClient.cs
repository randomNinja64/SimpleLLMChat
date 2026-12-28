using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal sealed class McpClient : IDisposable
{
    private readonly McpServer server;
    private readonly HttpTransport http = new HttpTransport();
    private readonly object disposeLock = new object();
    private volatile Process process;
    private volatile bool closed;
    private string session, version;
    private int next;

    public McpClient(McpServer server) { this.server = server; }

    public void Dispose()
    {
        lock (disposeLock)
        {
            if (closed) return;
            closed = true;
        }
        http.Dispose();
        var p = process;
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
            p.Dispose();
        }
    }

    public T Run<T>(int seconds, Func<T> action)
    {
        if (closed) throw new IOException("MCP session closed.");
        int timeout = seconds > 0 ? (int)Math.Min(int.MaxValue, seconds * 1000L) : -1;
        using (var timer = new Timer(_ => Dispose(), null, timeout, -1))
        {
            http.Timeout = timeout;
            try
            {
                T value = action();
                if (closed) throw new TimeoutException();
                return value;
            }
            catch (Exception)
            {
                if (closed) throw new TimeoutException("MCP request timed out.");
                Dispose();
                throw;
            }
        }
    }

    public JArray Discover()
    {
        if (server.Transport == "stdio")
        {
            var info = new ProcessStartInfo(server.Command, string.Join(" ", Array.ConvertAll(server.Arguments, WindowsCommandLine.QuoteArg))) {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false)
            };
            foreach (var item in server.Environment) info.EnvironmentVariables[item.Key] = item.Value;
            process = Process.Start(info);
            if (closed) { process.Kill(); process.Dispose(); throw new TimeoutException(); }
            process.BeginErrorReadLine();
        }
        JObject init = Initialize();
        version = (string)init["protocolVersion"];
        if (string.IsNullOrWhiteSpace(version))
            throw new IOException("MCP server returned no protocol version.");
        Rpc("notifications/initialized", null, true);
        var tools = new JArray();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>();
        string cursor = null;
        do
        {
            var page = Rpc("tools/list", cursor == null ? new JObject() : new JObject { ["cursor"] = cursor });
            foreach (JObject tool in (JArray)page["tools"])
            {
                string name = (string)tool["name"];
                if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[]{'\r','\n','/'}) >= 0 ||
                    !(tool["inputSchema"] is JObject) || !ids.Add(server.ToolId(name)))
                    throw new IOException("Invalid or duplicate MCP tool definition.");
                tools.Add(tool);
            }
            cursor = (string)page["nextCursor"];
            if (!cursors.Add(cursor)) throw new IOException("Repeated MCP cursor.");
        } while (!string.IsNullOrEmpty(cursor));
        var manifest = new JObject { ["name"] = server.Name, ["tools"] = tools };
        AtomicFile.WriteAllBytes(server.CachePath, Encoding.UTF8.GetBytes(manifest.ToString(Formatting.None)));
        return tools;
    }

    private JObject Initialize()
    {
        return Rpc("initialize", new JObject {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JObject(),
            ["clientInfo"] = new JObject { ["name"] = "SimpleLLMChat", ["version"] = AppConstants.AppVersion }
        });
    }

    public JObject Call(string name, string arguments)
    {
        return Rpc("tools/call", new JObject {
            ["name"] = name, ["arguments"] = string.IsNullOrWhiteSpace(arguments) ? new JObject() : JObject.Parse(arguments)
        });
    }

    private JObject Rpc(string method, JObject args, bool notify = false)
    {
        int id = ++next;
        var request = new JObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (args != null) request["params"] = args;
        if (!notify) request["id"] = id;
        JObject reply = null;
        Func<string,bool> receive = line => {
            JObject msg = JObject.Parse(line);
            if (msg["method"] != null)
            {
                if ((string)msg["method"] == "ping" && msg["id"] != null)
                    Send(new JObject { ["jsonrpc"] = "2.0", ["id"] = msg["id"], ["result"] = new JObject() }, null);
                return false;
            }
            if ((string)msg["id"] != id.ToString()) return false;
            reply = msg;
            return true;
        };
        Send(request, notify ? null : receive);
        if (notify) return null;
        while (reply == null)
        {
            if (process == null) throw new IOException("MCP response missing.");
            string line = process.StandardOutput.ReadLine();
            if (line == null) throw new IOException("MCP server exited.");
            receive(line);
        }
        if (reply["error"] != null) throw new IOException((string)reply["error"]["message"] ?? "MCP error.");
        return reply["result"] as JObject ?? throw new IOException("Invalid MCP result.");
    }

    private void Send(JObject message, Func<string,bool> receive)
    {
        string body = message.ToString(Formatting.None);
        if (process != null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body + "\n");
            process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            process.StandardInput.BaseStream.Flush();
            return;
        }
        Request(body, reader => {
            if (receive == null) return;
            if (http.Headers["Mcp-Session-Id"] != null) session = http.Headers["Mcp-Session-Id"];
            if ((http.Headers["Content-Type"] ?? "").StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
                ReadEvents(reader, receive);
            else receive(reader.ReadToEnd());
        });
    }

    private void Request(string body, Action<StreamReader> read)
    {
        var headers = new Dictionary<string,string>(server.Headers, StringComparer.OrdinalIgnoreCase);
        headers["Accept"] = "application/json, text/event-stream";
        if (session != null) headers["Mcp-Session-Id"] = session;
        if (version != null) headers["MCP-Protocol-Version"] = version;
        var auth = new McpOAuth(server);
        string token = server.OAuth ? auth.Token() : server.Bearer;
        for (int attempt = 0; ; attempt++)
        {
            if (!string.IsNullOrEmpty(token)) headers["Authorization"] = "Bearer " + token;
            http.Send(server.Url, body, "application/json", headers, reader => {
                if (http.Status == 401 && server.OAuth && attempt == 0) return;
                http.Check();
                read(reader);
            });
            if (http.Status != 401) return;
            token = auth.Token(token);
        }
    }

    private static void ReadEvents(StreamReader reader, Func<string,bool> consume)
    {
        string line;
        var data = new StringBuilder();
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("data:")) data.AppendLine(line.Substring(5).TrimStart());
            else if (line == "")
            {
                string value = data.ToString().TrimEnd();
                if (value.Length > 0 && consume(value)) return;
                data.Clear();
            }
        }
    }
}
