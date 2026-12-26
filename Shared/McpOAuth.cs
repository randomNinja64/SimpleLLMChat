using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal sealed partial class McpOAuth
{
    private readonly McpServer server;
    private readonly string path;
    private readonly CancellationToken cancellation;
    private readonly McpHttp http = new McpHttp();

    public McpOAuth(McpServer server, CancellationToken cancellation = default(CancellationToken))
    {
        this.cancellation = cancellation;
        this.server = server;
        path = Path.Combine(Path.GetDirectoryName(server.DirectoryPath), "mcp-oauth-tokens.json");
    }

    // The GUI and independent CLI sessions share one file. Serialize refreshes as well
    // as writes because a provider can rotate a refresh token after a single use.
    private T WithStore<T>(Func<JObject,T> action)
    {
        using (var mutex = new System.Threading.Mutex(false, @"Local\SLLMC-MCP-" + McpServer.Hash(path.ToUpperInvariant())))
        {
            try { while (!mutex.WaitOne(100)) cancellation.ThrowIfCancellationRequested(); }
            catch (System.Threading.AbandonedMutexException) { } // We now own the mutex.
            try { return action(ReadStore()); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private JObject ReadStore()
    {
        if (!File.Exists(path)) return new JObject();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (var text = new StreamReader(file))
        using (var json = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None })
            return JObject.Load(json);
    }

    private void SaveStore(JObject store)
    {
        if (store.HasValues)
            AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes(store.ToString(Formatting.Indented)));
        else File.Delete(path);
    }

    private JObject Entry(JObject store)
    {
        var entry = store[server.Name] as JObject;
        return (string)entry?["identity"] == server.Identity ? entry : null;
    }

    private static string Form(Dictionary<string,string> fields)
    {
        return string.Join("&", fields.Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
    }

    private string Exchange(JObject store, JObject saved, Dictionary<string,string> fields)
    {
        fields["client_id"] = (string)saved["client_id"];
        fields["client_secret"] = server.ClientSecret;
        fields["resource"] = (string)saved["resource"];
        JObject reply = http.Json((string)saved["endpoint"], Form(fields));
        cancellation.ThrowIfCancellationRequested();
        string token = (string)reply["access_token"];
        if (string.IsNullOrEmpty(token)) throw new IOException("OAuth returned no access token.");
        saved["identity"] = server.Identity;
        saved["access_token"] = token;
        if (reply["refresh_token"] != null) saved["refresh_token"] = reply["refresh_token"];
        saved["expires_at"] = DateTime.UtcNow.AddSeconds((long?)reply["expires_in"] ?? 3600).ToString("o");
        if (saved.Parent == null) store[server.Name] = saved;
        SaveStore(store);
        return token;
    }

    public string Token(string rejected = null)
    {
        return WithStore(store => {
            JObject saved = Entry(store);
            if (saved == null) throw new InvalidOperationException("Authenticate in MCP settings first.");
            if ((string)saved["access_token"] != rejected && (DateTimeOffset)saved["expires_at"] > DateTimeOffset.UtcNow.AddSeconds(30))
                return (string)saved["access_token"];
            if (saved["refresh_token"] == null) throw new IOException("Sign in again in MCP settings.");
            return Exchange(store, saved, new Dictionary<string,string> {
                {"grant_type","refresh_token"}, {"refresh_token",(string)saved["refresh_token"]}
            });
        });
    }
}
