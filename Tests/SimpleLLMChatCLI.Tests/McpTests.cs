using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SimpleLLMChatCLI.Tests
{
    internal static class McpTests
    {
        private static JObject Reply(JObject request)
        {
            JObject result;
            switch ((string)request["method"])
            {
                case "initialize":
                    result = new JObject { ["protocolVersion"] = request["params"]["protocolVersion"] };
                    break;
                case "tools/list":
                    result = JObject.Parse(@"{'tools':[
                        {'name':'search','inputSchema':{'type':'object','properties':{'q':{'enum':['one','two']}}}},
                        {'name':'disabled','inputSchema':{'type':'object'}}]}");
                    break;
                case "tools/call":
                    if ((string)request["params"]["arguments"]["q"] == "hang") Thread.Sleep(15000);
                    result = new JObject { ["content"] = new JArray(new JObject {
                        ["type"] = "text", ["text"] = "called " + request["params"]["name"] + " " + request["params"]["arguments"]["q"]
                    }) };
                    break;
                default: return null;
            }
            return new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"], ["result"] = result };
        }

        public static int Serve()
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                JObject reply = Reply(JObject.Parse(line));
                if (reply != null) Console.WriteLine(reply.ToString(Formatting.None));
            }
            return 0;
        }

        public static void Run()
        {
            TestRunner.Run("mcp.stdio_registry", () => {
                using (var model = new FakeOpenAiServer())
                using (var ws = Program.FixtureCli(model, "Demo__search"))
                {
                    var server = new McpServer { Name = "Demo", Command = Process.GetCurrentProcess().MainModule.FileName,
                        Arguments = new[] { "--mock-mcp" } };
                    var config = new ConfigHandler(ws.Combine("globalsettings.ini"), ws.Combine("mode.ini"));
                    var file = new McpConfig(config);
                    file.Servers.Add(server);
                    file.Save();
                    var entry = JObject.Parse(File.ReadAllText(ws.Combine("mcp.json")))["mcpServers"]["Demo"];
                    TestAssert.Equal(server.Command, (string)entry["command"], "saved command");
                    TestAssert.True(entry["name"] == null && entry["transport"] == null, "portable stdio entry");
                    string output = ToolRegistryTests.CallTool(model, ws, "Demo__search", "{\"q\":\"one\"}");
                    TestAssert.True(output.Contains("called search one"), output);
                    var tools = (JArray)JObject.Parse(model.ChatBodies[0])["tools"];
                    TestAssert.Equal(1, tools.Count, "disabled tool not offered");
                    TestAssert.Equal("two", (string)tools[0]["function"]["parameters"]["properties"]["q"]["enum"][1], "schema");
                    server.Validate(ws.Path);
                    TestAssert.Equal(2, server.Cached().Count, "cached");
                }
            });
            TestRunner.Run("mcp.atomic_writes", () => {
                using (var ws = new TempWorkspace("mcp-atomic"))
                {
                    string path = ws.Combine("MCP", "tools.json");
                    try
                    {
                        AtomicFile.Write(path, stream => {
                            stream.WriteByte(0);
                            AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes("{}"));
                            throw new InvalidOperationException("interrupted");
                        });
                        throw new TestFailureException("Expected interrupted write");
                    }
                    catch (InvalidOperationException ex) { TestAssert.Equal("interrupted", ex.Message, "write error"); }
                    TestAssert.Equal("{}", File.ReadAllText(path), "completed write survives interrupted writer");
                    TestAssert.Equal(1, Directory.GetFiles(Path.GetDirectoryName(path)).Length, "no orphan temp file");
                }
            });
            TestRunner.Run("mcp.json_config", () => {
                using (var ws = new TempWorkspace("mcp-json"))
                {
                    var config = new ConfigHandler(ws.Combine("globalsettings.ini"), ws.Combine("mode.ini"));
                    string path = ws.Combine("mcp.json");
                    File.WriteAllText(path, @"{ 'meta': 1, 'mcpServers': {
                        'Demo': {'url':'https://example.org/mcp','headers':{'X-Key':'a=b'},'custom':true,
                                 'oauth':true,'bearer':'ignored','clientSecret':'unused'},
                        'Other': {'type':'http','url':'https://example.org/other'}
                    }}".Replace('\'','"'));
                    var file = new McpConfig(config);
                    TestAssert.Equal("http", file.Servers[0].Transport, "URL implies Streamable HTTP");
                    TestAssert.True(file.Servers[0].OAuth && file.Servers[0].Bearer == null, "OAuth takes precedence");
                    TestAssert.True(file.Servers[0].ClientSecret == null, "ignore secret without client ID");
                    TestAssert.Equal("http", file.Servers[1].Transport, "explicit type");
                    file.Servers.RemoveAt(1);
                    file.Save();
                    var saved = JObject.Parse(File.ReadAllText(path));
                    TestAssert.Equal(1, (int)saved["meta"], "extra root property");
                    TestAssert.True((bool)saved["mcpServers"]["Demo"]["custom"], "extra server property");
                    TestAssert.True(saved["mcpServers"]["Demo"]["bearer"] == null, "omit unused bearer token");
                    TestAssert.True(saved["mcpServers"]["Demo"]["clientSecret"] == null, "omit unused secret");
                    TestAssert.Equal("a=b", new McpConfig(config).Servers[0].Headers["X-Key"], "headers");
                    File.WriteAllText(path, "{}");
                    file.Servers.Clear();
                    try { file.Save(); throw new TestFailureException("overwrote external edit"); }
                    catch (IOException) { }
                    TestAssert.Equal("{}", File.ReadAllText(path), "external edit preserved");
                }
            });
            TestRunner.Run("mcp.timeout", () => {
                using (var ws = new TempWorkspace("mcp-timeout"))
                {
                    var server = new McpServer { Name = "Demo", Command = Process.GetCurrentProcess().MainModule.FileName,
                        Arguments = new[] { "--mock-mcp" } };
                    server.Validate(ws.Path);
                    using (var client = new McpClient(server))
                    {
                        client.Run(5, client.Discover);
                        try { client.Run(1, () => client.Call("search", "{\"q\":\"hang\"}")); }
                        catch (TimeoutException) { return; }
                        throw new TestFailureException("Expected a timeout");
                    }
                }
            });
            TestRunner.Run("mcp.curl", () => {
                if (!File.Exists(TlsCurlFallback.DefaultCurlPath)) TestRunner.Skip("No bundled curl");
                string url;
                using (var listener = TestHttpListener.StartLoopback(out url))
                using (var http = new McpHttp())
                using (var timeout = new Timer(_ => http.Dispose(), null, 5000, -1))
                {
                    var worker = new Thread(() => {
                        try
                        {
                            var ctx = listener.GetContext();
                            ctx.Response.Headers["Mcp-Session-Id"] = "abc";
                            Write(ctx.Response, ctx.Request.Headers["Authorization"] + " " + new StreamReader(ctx.Request.InputStream).ReadToEnd());
                        }
                        catch (HttpListenerException) { }
                    }) { IsBackground = true };
                    worker.Start();
                    const string body = "{\"value\":\"a\\\\b\"}";
                    var headers = new System.Collections.Generic.Dictionary<string,string> { {"Authorization","Bearer test"} };
                    http.SendCurl(url, body, "application/json", headers, reader => {
                        TestAssert.Equal("abc", http.Headers["Mcp-Session-Id"], "response headers");
                        TestAssert.Equal("Bearer test " + body, reader.ReadToEnd(), "curl body and headers");
                    });
                }
            });
            TestRunner.Run("mcp.http", () => Remote("2099-01-01"));
            TestRunner.Run("mcp.missing_version", () => Remote(null));
            TestRunner.Run("mcp.blank_version", () => Remote("  "));
            TestRunner.Run("mcp.oauth", () => OAuth(true));
            TestRunner.Run("mcp.oauth_cancel", () => OAuth(true, true));
            TestRunner.Run("mcp.oauth_manual_registration", () => OAuth(false));
        }

        private static void Write(HttpListenerResponse response, string data)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(data);
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.OutputStream.Flush();
            response.Close();
        }

        private static void Remote(string version)
        {
            bool invalid = string.IsNullOrWhiteSpace(version);
            string url;
            using (var ws = new TempWorkspace("mcp-http"))
            using (var listener = TestHttpListener.StartLoopback(out url))
            {
                var server = new McpServer { Name = "Mock", Transport = "http", Url = url + "/mcp", Bearer = "test" };
                server.Validate(ws.Path);
                Exception failure = null;
                var worker = new Thread(() => {
                    try
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            var ctx = listener.GetContext();
                            TestAssert.Equal("/mcp", ctx.Request.Url.AbsolutePath, "endpoint");
                            TestAssert.Equal("Bearer test", ctx.Request.Headers["Authorization"], "token");
                            if (i > 0)
                            {
                                TestAssert.Equal("abc", ctx.Request.Headers["Mcp-Session-Id"], "session");
                                TestAssert.Equal(version, ctx.Request.Headers["MCP-Protocol-Version"], "negotiated version");
                            }
                            var reply = Reply(JObject.Parse(new StreamReader(ctx.Request.InputStream).ReadToEnd()));
                            if (reply == null)
                            {
                                ctx.Response.StatusCode = 202;
                                ctx.Response.Close();
                                continue;
                            }
                            if (i == 0)
                            {
                                if (version == null) ((JObject)reply["result"]).Remove("protocolVersion");
                                else reply["result"]["protocolVersion"] = version;
                                ctx.Response.Headers["Mcp-Session-Id"] = "abc";
                                Write(ctx.Response, reply.ToString(Formatting.None));
                                if (invalid) return;
                            }
                            else
                            {
                                ctx.Response.ContentType = "text/event-stream";
                                Write(ctx.Response, "event: message\ndata: " + reply.ToString(Formatting.None) + "\n\n");
                            }
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                }) { IsBackground = true };
                worker.Start();
                using (var client = new McpClient(server))
                {
                    try
                    {
                        if (invalid)
                        {
                            try { client.Run(5, client.Discover); }
                            catch (IOException ex)
                            {
                                TestAssert.True(ex.Message.Contains("protocol version"), ex.Message);
                                return;
                            }
                            throw new TestFailureException("Accepted an empty protocol version");
                        }
                        TestAssert.Equal(2, client.Run(5, client.Discover).Count, "discovery");
                        JObject result = client.Run(5, () => client.Call("search", "{\"q\":\"two\"}"));
                        TestAssert.Equal("called search two", (string)result["content"][0]["text"], "reply");
                    }
                    finally { if (failure != null) throw failure; }
                }
            }
        }

        private static void OAuth(bool automatic, bool cancel = false)
        {
            string url;
            using (var ws = new TempWorkspace("mcp-auth"))
            using (var listener = TestHttpListener.StartLoopback(out url))
            {
                var server = new McpServer { Name = "Mock", Transport = "http", Url = url + "/mcp", OAuth = true };
                server.Validate(ws.Path);
                var auth = new McpOAuth(server);
                string registeredRedirect = null;
                var worker = new Thread(() => {
                    try
                    {
                        for (int i = 0; i < (automatic ? 5 : 2); i++)
                        {
                            var ctx = listener.GetContext();
                            string body = new StreamReader(ctx.Request.InputStream).ReadToEnd();
                            object result;
                            switch (ctx.Request.Url.AbsolutePath)
                            {
                                case "/.well-known/oauth-protected-resource/mcp":
                                    result = new { resource = server.Url, authorization_servers = new[] { url } }; break;
                                case "/.well-known/oauth-authorization-server":
                                    result = new { issuer = url, authorization_endpoint = url + "/login", token_endpoint = url + "/token",
                                        registration_endpoint = automatic ? url + "/register" : null, code_challenge_methods_supported = new[] { "S256" } }; break;
                                case "/register":
                                    registeredRedirect = (string)JObject.Parse(body)["redirect_uris"][0];
                                    result = new { client_id = "test" };
                                    break;
                                default:
                                    result = new { access_token = body.Contains("refresh_token=refresh") ? "renewed" :
                                        body.Contains("code_verifier=") && body.Contains("code=demo") ? "original" : "bad", refresh_token = "refresh" };
                                    break;
                            }
                            Write(ctx.Response, JsonConvert.SerializeObject(result));
                        }
                    }
                    catch (Exception) { }
                }) { IsBackground = true };
                worker.Start();
                if (!automatic)
                {
                    try { auth.Authenticate(login => { throw new TestFailureException("Unexpected browser launch"); }); }
                    catch (McpOAuth.RegistrationRequired) { return; }
                    throw new TestFailureException("Expected a request for manual registration");
                }
                if (cancel)
                {
                    using (var stop = new CancellationTokenSource())
                    {
                        try { new McpOAuth(server, stop.Token).Authenticate(login => ThreadPool.QueueUserWorkItem(_ => {
                            Thread.Sleep(150);
                            stop.Cancel();
                        })); }
                        catch (OperationCanceledException)
                        {
                            TestAssert.True(!auth.HasCredentials(), "canceled login saved no credentials");
                            return;
                        }
                        throw new TestFailureException("Expected cancellation");
                    }
                }
                auth.Authenticate(login => {
                    string state = "", redirect = "";
                    foreach (string pair in new Uri(login).Query.Substring(1).Split('&'))
                    {
                        if (pair.StartsWith("state=")) state = pair.Substring(6);
                        if (pair.StartsWith("redirect_uri=")) redirect = Uri.UnescapeDataString(pair.Substring(13));
                    }
                    TestAssert.Equal(registeredRedirect, redirect, "registered callback");
                    TestAssert.Contains(login, "client_id=test", "registered client");
                    TestAssert.Contains(login, "code_challenge_method=S256", "PKCE method");
                    TestAssert.True(System.Text.RegularExpressions.Regex.IsMatch(login,
                        @"[?&]code_challenge=[A-Za-z0-9_-]{43}(&|$)"), "base64url PKCE challenge");
                    var req = WebRequest.Create(redirect + "?state=" + state + "&code=demo");
                    req.BeginGetResponse(ar => { try { req.EndGetResponse(ar).Close(); } catch (WebException) { } }, null);
                });
                string path = ws.Combine("mcp-oauth-tokens.json");
                var store = JObject.Parse(File.ReadAllText(path));
                TestAssert.Equal("original", (string)store["Mock"]["access_token"], "plain JSON access token");
                var second = new McpServer { Name = "Other", Transport = "http", Url = url + "/other", OAuth = true };
                second.Validate(ws.Path);
                var other = new McpOAuth(second);
                store["Other"] = store["Mock"].DeepClone();
                store["Other"]["identity"] = second.Identity;
                store["Other"]["access_token"] = "independent";
                File.WriteAllText(path, store.ToString());

                TestAssert.Equal("original", auth.Token(), "stored token");
                TestAssert.Equal("renewed", auth.Token("original"), "refresh");
                TestAssert.Equal("renewed", new McpOAuth(server).Token(), "refresh persisted");
                TestAssert.Equal("independent", other.Token(), "other token survives refresh");
                server.Url = url + "/changed";
                TestAssert.True(!auth.HasCredentials(), "different endpoint cannot reuse credentials");
                server.Url = url + "/mcp";
                auth.SignOut();
                TestAssert.True(!auth.HasCredentials(), "signed out");
                TestAssert.Equal("independent", other.Token(), "other token survives sign-out");
                other.SignOut();
                TestAssert.True(!File.Exists(path), "empty store removed");
            }
        }
    }
}
