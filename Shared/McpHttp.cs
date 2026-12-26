using System;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

// One request at a time per instance.
internal sealed class McpHttp : IDisposable
{
    private volatile HttpWebRequest request;
    private volatile Process curl;
    private volatile bool closed;
    public int Status;
    public WebHeaderCollection Headers;
    public int Timeout = 30000;

    public static Uri Endpoint(string url)
    {
        Uri u;
        if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.UserInfo != "" || u.Fragment != "" ||
            (u.Scheme != "https" && !(u.Scheme == "http" && (u.Host == "127.0.0.1" || u.Host == "localhost" || u.Host == "[::1]"))))
            throw new FormatException("MCP requires HTTPS or a loopback HTTP URL.");
        return u;
    }

    public void Dispose()
    {
        closed = true;
        var r = request;
        if (r != null) r.Abort();
        var p = curl;
        if (p != null) try { p.Kill(); } catch (InvalidOperationException) { }
    }

    public void Send(string url, string body, string type, IDictionary<string,string> headers, Action<StreamReader> read)
    {
        if (closed) throw new ObjectDisposedException("MCP");
        Uri target = Endpoint(url);
        TlsConfig.EnsureModernProtocols();
        foreach (var pair in headers)
            if (!Regex.IsMatch(pair.Key, @"\A[A-Za-z0-9_-]+\z") || Regex.IsMatch(pair.Value, @"[\x00-\x1f]") ||
                WebHeaderCollection.IsRestricted(pair.Key) && !pair.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                throw new FormatException("Invalid or restricted HTTP header.");
        // XP's native TLS stack cannot negotiate modern HTTPS.
        if (target.Scheme == "https" && Environment.OSVersion.Version.Major < 6 && File.Exists(TlsCurlFallback.DefaultCurlPath))
        {
            SendCurl(url, body, type, headers, read);
            return;
        }
        Status = 0;
        Headers = null;
        try
        {
            var r = (HttpWebRequest)WebRequest.Create(target);
            request = r;
            if (closed) throw new ObjectDisposedException("MCP");
            if (r.RequestUri.IsLoopback) r.Proxy = null;
            r.AllowAutoRedirect = false;
            r.Timeout = Timeout;
            r.ReadWriteTimeout = Timeout;
            r.ServicePoint.ConnectionLimit = Math.Max(8, r.ServicePoint.ConnectionLimit);
            foreach (var pair in headers)
                if (pair.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) r.Accept = pair.Value;
                else r.Headers[pair.Key] = pair.Value;
            if (body != null)
            {
                r.Method = "POST";
                r.ContentType = type;
                byte[] data = Encoding.UTF8.GetBytes(body);
                r.ContentLength = data.Length;
                using (Stream stream = r.GetRequestStream()) stream.Write(data, 0, data.Length);
            }
            HttpWebResponse response;
            try { response = (HttpWebResponse)r.GetResponse(); }
            catch (WebException ex)
            {
                response = ex.Response as HttpWebResponse;
                if (response == null) throw;
            }
            using (response)
            {
                Status = (int)response.StatusCode;
                Headers = response.Headers;
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8)) read(reader);
            }
        }
        catch (WebException ex)
        {
            // Never replay an operation after a response or ambiguous delivery failure.
            if (closed || Status != 0 || !TlsCurlFallback.CanAttempt(url, ex) ||
                (ex.Status != WebExceptionStatus.SecureChannelFailure && ex.Status != WebExceptionStatus.TrustFailure &&
                 ex.Status != WebExceptionStatus.ConnectFailure)) throw;
            SendCurl(url, body, type, headers, read);
        }
        finally { request = null; }
    }

    // Use stdin for curl configuration so tokens and arguments stay off the command line.
    private static string Quote(string value)
    {
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
    }

    internal void SendCurl(string url, string body, string type, IDictionary<string,string> headers, Action<StreamReader> read)
    {
        var cfg = new StringBuilder("url = " + Quote(url) + "\n");
        foreach (var h in headers) cfg.AppendLine("header = " + Quote(h.Key + ": " + h.Value));
        if (body != null)
        {
            cfg.AppendLine("header = " + Quote("Content-Type: " + type));
            cfg.AppendLine("data-raw = " + Quote(body));
        }
        var info = new ProcessStartInfo(TlsCurlFallback.DefaultCurlPath, "-q -g -s -N -i --config -")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        using (var p = Process.Start(info))
        {
            curl = p;
            try
            {
                if (closed) throw new ObjectDisposedException("MCP");
                byte[] bytes = Encoding.UTF8.GetBytes(cfg.ToString());
                p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                p.StandardInput.BaseStream.Close();
                var reader = p.StandardOutput;
                string line;
                do
                {
                    line = reader.ReadLine();
                    if (line == null || !line.StartsWith("HTTP/")) throw new IOException("MCP curl connection failed.");
                    Status = int.Parse(line.Split(' ')[1]);
                    bool proxy = line.IndexOf("connection established", StringComparison.OrdinalIgnoreCase) >= 0;
                    Headers = new WebHeaderCollection();
                    while (!string.IsNullOrEmpty(line = reader.ReadLine())) Headers.Add(line);
                    if (!proxy && Status >= 200) break;
                } while (true);
                read(reader);
            }
            finally
            {
                curl = null;
                try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
            }
        }
    }

    public JObject Json(string url, string body = null)
    {
        JObject result = null;
        using (var timer = new System.Threading.Timer(_ => Dispose(), null, 30000, -1))
            Send(url, body, "application/x-www-form-urlencoded", new Dictionary<string,string> { {"Accept","application/json"} },
                reader => { Check(); result = JObject.Parse(reader.ReadToEnd()); });
        return result;
    }

    public void Check()
    {
        if (Status < 200 || Status >= 300) throw new IOException("HTTP " + Status + (Status == 401 ? ". Authenticate in MCP settings." : "."));
    }
}
