using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// One registration per Windows user, shared by the GUI and CLI.
internal sealed class OAuthChatGPT
{
    internal const string Resource = "https://api.openai.com/v1";
    private const string Issuer = "https://auth.openai.com";
    private const string Dynamic = "dynamic_agent_client";
    private const string Permission = "chatgpt.tokens.use.direct";
    internal readonly string Id;
    private readonly string FileName;

    internal OAuthChatGPT(string id = null)
    {
        Id = System.Text.RegularExpressions.Regex.IsMatch(id ?? "", @"\A[0-9a-f]{32}\z") ? id : Guid.NewGuid().ToString("N");
        FileName = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SimpleLLMChat"), "chatgpt-" + Id + ".dat");
    }

    private JObject Load()
    {
        if (!File.Exists(FileName)) return new JObject();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(FileName), null, DataProtectionScope.CurrentUser);
        return JObject.Parse(Encoding.UTF8.GetString(bytes));
    }

    private void Save(JObject data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName));
        AtomicFile.WriteAllBytes(FileName, ProtectedData.Protect(
            Encoding.UTF8.GetBytes(data.ToString()), null, DataProtectionScope.CurrentUser));
    }

    internal string Account()
    {
        var data = Load();
        return data["access_token"] == null ? null : (string)data["email"] ?? (string)data["sub"];
    }

    private string Locked(Func<JObject,string> action)
    {
        using (var mutex = new Mutex(false, @"Local\SimpleLLMChat-ChatGPT-" + Id))
        {
            try { if (!mutex.WaitOne(30000)) throw new IOException("ChatGPT sign-in is busy."); }
            catch (AbandonedMutexException) { }
            try { return action(Load()); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static JObject Request(string path, Dictionary<string,string> fields = null, string bearer = null)
    {
        string url = (bearer == null ? Issuer : Resource) + path;
        var headers = new Dictionary<string,string> { ["Accept"] = "application/json" };
        if (bearer != null) headers["Authorization"] = "Bearer " + bearer;
        JObject result = null;
        using (var http = new HttpTransport { Timeout = 20000 })
        using (var timer = new Timer(_ => http.Dispose(), null, http.Timeout, -1))
            http.Send(url, fields == null ? null : OAuth.Form(fields), "application/x-www-form-urlencoded", headers, reader => {
                if (http.Status != 200) throw new IOException("ChatGPT request failed (HTTP " + http.Status + ").");
                if (!path.EndsWith("/revoke")) result = JObject.Parse(reader.ReadToEnd());
            });
        return result;
    }

    private static byte[] Decode(string value)
    {
        return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length+3)/4*4, '='));
    }

    internal static JObject Verify(string token, string client, string nonce, JArray keys)
    {
        var parts = token.Split('.');
        var invalid = new IOException("Invalid ChatGPT ID token.");
        if (parts.Length != 3) throw invalid;
        var header = JObject.Parse(Encoding.UTF8.GetString(Decode(parts[0])));
        var key = keys.FirstOrDefault(k => (string)k["kid"] == (string)header["kid"] && (string)k["kty"] == "RSA");
        if (key == null || (string)header["alg"] != "RS256") throw invalid;
        using (var rsa = new RSACryptoServiceProvider(new CspParameters(24)))
        {
            rsa.PersistKeyInCsp = false;
            rsa.ImportParameters(new RSAParameters { Modulus = Decode((string)key["n"]), Exponent = Decode((string)key["e"]) });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0]+"."+parts[1]), "SHA256", Decode(parts[2]))) throw invalid;
        }
        var claims = JObject.Parse(Encoding.UTF8.GetString(Decode(parts[1])));
        var aud = claims["aud"];
        if ((string)claims["iss"] != Issuer || string.IsNullOrEmpty((string)claims["sub"]) ||
            (aud is JArray ? !aud.Values<string>().Contains(client) : (string)aud != client) ||
            (claims["azp"] != null && (string)claims["azp"] != client) ||
            ((long?)claims["exp"] ?? 0) <= Now || (nonce != null && (string)claims["nonce"] != nonce))
            throw invalid;
        return claims;
    }

    private static long Now => (long)(DateTime.UtcNow - new DateTime(1970,1,1)).TotalSeconds;

    private string Exchange(JObject data, Dictionary<string,string> fields, string nonce = null)
    {
        string client = (string)data["client_id"];
        fields["client_id"] = client;
        fields["resource"] = Resource;
        var reply = Request("/api/accounts/oauth/token", fields);
        if (nonce != null || reply["id_token"] != null)
        {
            var claims = Verify((string)reply["id_token"] ?? "", client, nonce,
                (JArray)Request("/.well-known/jwks.json")["keys"]);
            if (data["sub"] != null && (string)data["sub"] != (string)claims["sub"])
                throw new IOException("ChatGPT account changed. Sign in with the original account.");
            data["sub"] = claims["sub"];
            data["email"] = claims["email"];
        }
        string scope = (string)reply["scope"] ?? (nonce == null ? (string)data["scope"] : null);
        if (scope == null || !scope.Split(' ').Contains(Permission))
            throw new IOException("Enable ChatGPT plan usage when signing in.");
        if (string.IsNullOrEmpty((string)reply["access_token"])) throw new IOException("Missing ChatGPT access token.");
        data["scope"] = scope;
        foreach (string name in new[] { "access_token", "refresh_token", "id_token" })
            if (reply[name] != null) data[name] = reply[name];
        data["expires"] = Now + ((long?)reply["expires_in"] ?? 3600);
        Save(data);
        return (string)data["access_token"];
    }

    internal IList<string> Models(Dictionary<string,string> labels)
    {
        return VisibleModels(Request("/models", bearer: Token()), labels);
    }

    internal static IList<string> VisibleModels(JObject reply, Dictionary<string,string> labels)
    {
        var ids = new List<string>();
        foreach (var model in reply["models"] as JArray ?? new JArray())
        {
            string id = (string)model["slug"];
            if ((string)model["visibility"] != "list" || string.IsNullOrEmpty(id) || labels.ContainsKey(id)) continue;
            labels[id] = (string)model["display_name"] ?? id;
            ids.Add(id);
        }
        if (ids.Count == 0) throw new IOException("No models available for this ChatGPT account.");
        return ids;
    }

    internal string Token()
    {
        return Locked(data => {
            if ((long?)data["expires"] > Now + 60) return (string)data["access_token"];
            if (data["refresh_token"] == null) throw new IOException("Sign in to ChatGPT in Options > Providers.");
            return Exchange(data, new Dictionary<string,string> {
                ["grant_type"] = "refresh_token", ["refresh_token"] = (string)data["refresh_token"]
            });
        });
    }

    internal void SignOut()
    {
        Locked(data => {
            try
            {
                if (data["refresh_token"] != null)
                    Request("/api/accounts/oauth/revoke", new Dictionary<string,string> {
                        ["client_id"] = (string)data["client_id"], ["token"] = (string)data["refresh_token"],
                        ["token_type_hint"] = "refresh_token"
                    });
            }
            finally
            {
                File.Delete(FileName);
            }
            return null;
        });
    }

    internal static string HostId(string saved)
    {
        // Earlier builds saved a bare UUID. Keep the installation identity on upgrade.
        if (saved == null) return "urn:uuid:" + Guid.NewGuid();
        Guid id;
        return Guid.TryParse(saved, out id) ? "urn:uuid:" + id : saved;
    }

    internal void SignIn(Action<string> open, CancellationToken cancel)
    {
        Locked(data => {
            string host = HostId((string)data["host"]);
            if (host != (string)data["host"]) { data["host"] = host; Save(data); }
            string client = (string)data["client_id"];
            string state = OAuth.RandomKey(), nonce = OAuth.RandomKey(), verifier = OAuth.RandomKey();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                const string path = "/auth/callback";
                string redirect = "http://" + listener.LocalEndpoint + path;
                open(Issuer + "/api/accounts/authorize?" + OAuth.Form(new Dictionary<string,string> {
                    ["client_id"] = client ?? Dynamic, ["agent_name_hint"] = client == null ? "SimpleLLMChat" : null,
                    ["ext_agent_host_id"] = host, ["response_type"] = "code",
                    ["redirect_uri"] = redirect, ["resource"] = Resource, ["state"] = state, ["nonce"] = nonce,
                    ["scope"] = "openid profile email offline_access resource.invoke " + Permission,
                    ["code_challenge_method"] = "S256", ["code_challenge"] = OAuth.CreateChallenge(verifier)
                }));
                var callback = OAuth.Callback(cancel, path, listener, state, Issuer, false);
                string issued;
                if (!callback.TryGetValue("client_id", out issued)) issued = client;
                if (string.IsNullOrEmpty(issued) || issued == Dynamic || (client != null && client != issued))
                    throw new IOException("Invalid ChatGPT client registration.");
                data["client_id"] = issued;
                Save(data);
                cancel.ThrowIfCancellationRequested();
                return Exchange(data, new Dictionary<string,string> {
                    ["grant_type"] = "authorization_code", ["code"] = callback["code"],
                    ["redirect_uri"] = redirect, ["code_verifier"] = verifier
                }, nonce);
            }
            finally { listener.Stop(); }
        });
    }
}
