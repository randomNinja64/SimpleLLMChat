using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace WebTools.Tests
{
    internal static class Program
    {
        private const string Exe = "WebTools.exe";

        static int Main(string[] args)
        {
            return SuiteMain.Run("WebTools", args, Run);
        }

        static void Run()
        {
            TestRunner.Run("unknown_tool", () => ToolClient.AssertUnknownTool(Exe));

            TestRunner.Run("get_image.file", () =>
            {
                if (!ToolClient.ProductExists("curl.exe")) TestRunner.Skip("curl.exe unavailable");
                using (var ws = new TempWorkspace("image"))
                {
                    const string gif = "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==";
                    string path = ws.Combine("local image.gif");
                    File.WriteAllBytes(path, Convert.FromBase64String(gif));
                    var result = ToolClient.InvokeProduct(Exe, "get_image",
                        new JObject { ["URL"] = new Uri(path).AbsoluteUri });
                    TestAssert.Equal(0, result.ExitCode, result.Text);
                    TestAssert.Equal(gif, result.ImageBase64, "local image bytes");
                }
            });

            TestRunner.Run("get_image.local", () =>
            {
                if (!ToolClient.ProductExists("curl.exe")) TestRunner.Skip("curl.exe unavailable");
                foreach (string[] sample in new[] {
                    new[] { "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==" },
                    new[] { "image/png", "iVBORw0KGgo=" },
                    new[] { "image/jpeg", "/9j/4A==" } })
                {
                    using (var server = new LocalHttpServer(Convert.FromBase64String(sample[1]), "application/octet-stream"))
                    {
                        var result = ToolClient.InvokeProduct(Exe, "get_image", new JObject { ["URL"] = server.Url });
                        TestAssert.Equal(0, result.ExitCode, result.Text);
                        TestAssert.Equal(sample[0], result.ImageMime, "detected type");
                        TestAssert.Equal(sample[1], result.ImageBase64, "original bytes");
                    }
                }
                using (var server = new LocalHttpServer("<html>not an image</html>", "image/jpeg"))
                    ToolClient.AssertToolError(ToolClient.InvokeProduct(Exe, "get_image",
                        new JObject { ["URL"] = server.Url }), "PNG");
                byte[] oversized = new byte[10 * 1024 * 1024 + 1];
                foreach (bool chunked in new[] { false, true })
                {
                    using (var server = new LocalHttpServer(oversized, "image/png", chunked))
                        ToolClient.AssertToolError(ToolClient.InvokeProduct(Exe, "get_image",
                            new JObject { ["URL"] = server.Url }), "10 MiB");
                }
            });

            TestRunner.Run("read_website.local", () =>
            {
                if (!ToolClient.ProductExists("curl.exe"))
                    TestRunner.Skip("curl.exe not packaged beside test EXE");

                using (LocalHttpServer server = new LocalHttpServer(
                    "<html><head><title>T</title></head><body><p>HelloLocal</p><a href=\"http://example.com/a\">A</a></body></html>"))
                {
                    const string agent = "SimpleLLMChat \"test client\"\\";
                    ToolInvokeResult r = ToolClient.InvokeProduct(Exe, "read_website",
                        new JObject { ["URL"] = server.Url },
                        new JObject { ["useragent"] = agent },
                        60000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Text, "HelloLocal", "body");
                    TestAssert.Equal(agent, server.UserAgent, "quoted user agent");
                }
            });

            TestRunner.Run("read_website.local_post", () =>
            {
                if (!ToolClient.ProductExists("curl.exe")) TestRunner.Skip("curl.exe unavailable");
                using (var server = new LocalHttpServer("{\"data\":{\"markdown\":\"PostOK\"}}", "application/json"))
                {
                    var result = ToolClient.InvokeProduct(Exe, "read_website",
                        new JObject { ["URL"] = server.Url },
                        new JObject { ["firecrawlendpoint"] = server.Url, ["firecrawlapikey"] = "test-key" });
                    TestAssert.Equal(0, result.ExitCode, "exit");
                    TestAssert.Contains(result.Text, "PostOK", "Firecrawl response");
                    TestAssert.Equal("Bearer test-key", server.Authorization, "authorization header");
                    TestAssert.Equal(server.Url, (string)JObject.Parse(server.RequestBody)["url"], "POST body");
                }
            });

            TestRunner.Run("download_file.local", () =>
            {
                if (!ToolClient.ProductExists("curl.exe"))
                    TestRunner.Skip("curl.exe not packaged beside test EXE");

                using (TempWorkspace ws = new TempWorkspace("webdl"))
                using (LocalHttpServer server = new LocalHttpServer("download-body", "application/octet-stream"))
                {
                    string dest = ws.Combine("file with spaces.bin");
                    ToolInvokeResult r = ToolClient.InvokeProduct(Exe, "download_file",
                        new JObject { ["URL"] = server.Url, ["filename"] = dest },
                        null,
                        60000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.True(File.Exists(dest), "file exists");
                    TestAssert.Contains(File.ReadAllText(dest), "download-body", "content");
                }
            });

            TestRunner.Run("run_web_search.live", () =>
            {
                ToolInvokeResult r = ToolClient.InvokeProduct(Exe, "run_web_search",
                    new JObject { ["query"] = "OpenAI" },
                    null,
                    120000);
                TestAssert.Equal(0, r.ExitCode, "exit");
                TestAssert.True(!string.IsNullOrWhiteSpace(r.Text), "non-empty results");
            });

            TestRunner.Run("download_video.live", () =>
            {
                if (!ToolClient.ProductExists("yt-dlp.exe"))
                    TestRunner.Skip("yt-dlp.exe not packaged beside test EXE");

                // Use a tiny well-known short clip; fail if offline/remote error.
                ToolInvokeResult r = ToolClient.InvokeProduct(Exe, "download_video",
                    new JObject { ["URL"] = "https://www.youtube.com/watch?v=jNQXAC9IVRw" },
                    null,
                    300000);
                TestAssert.Equal(0, r.ExitCode, "exit");
            });
        }

        private sealed class LocalHttpServer : IDisposable
        {
            private readonly HttpListener _listener;
            private readonly Thread _thread;
            private volatile bool _running;
            private readonly byte[] _body;
            private readonly string _contentType;
            private readonly bool _chunked;

            public string Url { get; private set; }
            public string UserAgent, Authorization, RequestBody;

            public LocalHttpServer(string body)
                : this(body, "text/html; charset=utf-8")
            {
            }

            public LocalHttpServer(string body, string contentType)
                : this(Encoding.UTF8.GetBytes(body), contentType) { }

            public LocalHttpServer(byte[] body, string contentType, bool chunked = false)
            {
                _chunked = chunked;
                _body = body;
                _contentType = string.IsNullOrEmpty(contentType)
                    ? "text/html; charset=utf-8"
                    : contentType;
                string baseUrl;
                _listener = TestHttpListener.StartLoopback(out baseUrl);
                Url = baseUrl + "/";
                _running = true;
                _thread = new Thread(Loop) { IsBackground = true };
                _thread.Start();
            }

            private void Loop()
            {
                while (_running)
                {
                    try
                    {
                        HttpListenerContext ctx = _listener.GetContext();
                        UserAgent = ctx.Request.UserAgent;
                        Authorization = ctx.Request.Headers["Authorization"];
                        if (ctx.Request.HasEntityBody)
                            using (var reader = new StreamReader(ctx.Request.InputStream))
                                RequestBody = reader.ReadToEnd();
                        byte[] bytes = _body;
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = _contentType;
                        ctx.Response.KeepAlive = false;
                        bool head = string.Equals(ctx.Request.HttpMethod, "HEAD",
                            StringComparison.OrdinalIgnoreCase);
                        if (head)
                        {
                            // download_file probes MIME with curl -I. HTTP.SYS on XP
                            // can deadlock if a HEAD response writes a body (or a
                            // non-zero Content-Length) that curl never reads.
                            ctx.Response.ContentLength64 = 0;
                        }
                        else
                        {
                            if (_chunked) ctx.Response.SendChunked = true;
                            else ctx.Response.ContentLength64 = bytes.Length;
                            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        }
                        ctx.Response.Close();
                    }
                    catch
                    {
                        if (!_running) break;
                    }
                }
            }

            public void Dispose()
            {
                _running = false;
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }
            }
        }
    }
}
