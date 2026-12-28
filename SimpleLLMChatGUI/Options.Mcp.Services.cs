using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal sealed class McpSettings : McpConfig
{
    private string baseline;

    public McpSettings(string dataRoot) : base(dataRoot)
    {
        baseline = Serialize();
    }

    private string Serialize()
    {
        var entries = new JObject();
        foreach (var server in Servers)
        {
            var fields = new JObject();
            if (server.Transport == "stdio")
            {
                fields["command"] = server.Command;
                if (server.Arguments.Length > 0) fields["args"] = JArray.FromObject(server.Arguments);
                if (server.Environment.Count > 0) fields["env"] = JObject.FromObject(server.Environment);
            }
            else
            {
                fields["type"] = server.Transport;
                fields["url"] = server.Url;
                if (server.Headers.Count > 0) fields["headers"] = JObject.FromObject(server.Headers);
                if (server.Bearer != null) fields["bearer"] = server.Bearer;
                if (server.OAuth)
                {
                    fields["oauth"] = true;
                    if (server.ClientId != null) fields["clientId"] = server.ClientId;
                    if (server.ClientSecret != null) fields["clientSecret"] = server.ClientSecret;
                    if (server.Scope != null) fields["scope"] = server.Scope;
                    if (server.CallbackPort != 0) fields["callbackPort"] = server.CallbackPort;
                }
            }
            if (server.Extra != null)
                foreach (var item in server.Extra) fields.Add(item.Key, item.Value);
            entries.Add(server.Name, fields);
        }
        document["mcpServers"] = entries;
        return document.ToString(Formatting.Indented) + Environment.NewLine;
    }

    public void Save()
    {
        string updated = Serialize();
        if (updated == baseline) return;
        AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes(updated));
        baseline = updated;
    }
}

internal sealed partial class McpOAuth
{
    internal sealed class RegistrationRequired : IOException
    {
        public RegistrationRequired() : base("Set clientId for this server in mcp.json to a registered client ID or client metadata URL, then reopen Options.") { }
    }

    public bool HasCredentials()
    {
        var entry = Entry(ReadStore());
        return !string.IsNullOrEmpty((string)entry?["access_token"]);
    }

    public void SignOut()
    {
        WithStore(store => {
            if (Entry(store) != null && store.Remove(server.Name)) SaveStore(store);
            return true;
        });
    }

    private JObject Discover(Uri uri, string kind)
    {
        string origin = uri.GetLeftPart(UriPartial.Authority);
        string path = uri.AbsolutePath.TrimEnd('/');
        try { return http.Json(origin + "/.well-known/" + kind + path); }
        catch (IOException)
        {
            if (http.Status != 404 || path == "") throw;
            return http.Json(origin + "/.well-known/" + kind);
        }
    }

    private JObject ResourceMetadata(Uri resource)
    {
        try { return Discover(resource, "oauth-protected-resource"); }
        catch (IOException)
        {
            // Some servers publish a nonstandard metadata path in the bearer challenge.
            var probe = http;
            probe.Send(resource.AbsoluteUri, null, null, new Dictionary<string,string> { {"Accept","text/event-stream"} }, reader => { });
            var match = Regex.Match(probe.Headers["WWW-Authenticate"] ?? "", @"\bresource_metadata=""([^""]+)""", RegexOptions.IgnoreCase);
            if (probe.Status != 401 || !match.Success) throw;
            return http.Json(match.Groups[1].Value);
        }
    }

    // A public native client. An HTTPS client ID can point to a published metadata document.
    public void Authenticate(Action<string> openBrowser)
    {
        using (cancellation.Register(http.Dispose))
        {
            cancellation.ThrowIfCancellationRequested();
            try { SignIn(openBrowser); }
            catch
            {
                cancellation.ThrowIfCancellationRequested();
                throw;
            }
        }
    }

    private sealed class AuthorizationServer
    {
        public string Resource, Scope, Issuer, RegistrationEndpoint;
        public Uri Login, TokenEndpoint;
        public bool RequireIssuer;
    }

    private AuthorizationServer DiscoverAuthorizationServer()
    {
        Uri resource = HttpTransport.Endpoint(server.Url);
        JObject metadata = ResourceMetadata(resource);
        Uri audience = HttpTransport.Endpoint((string)metadata["resource"]);
        if (audience.GetLeftPart(UriPartial.Authority) != resource.GetLeftPart(UriPartial.Authority) ||
            !(resource.AbsolutePath + "/").StartsWith(audience.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new IOException("OAuth resource mismatch.");

        string issuer = (string)metadata["authorization_servers"]?.First;
        Uri authority = HttpTransport.Endpoint(issuer);
        if (resource.Scheme == "https" && authority.Scheme != "https")
            throw new IOException("An HTTPS resource requires an HTTPS issuer.");

        JObject auth;
        try { auth = Discover(authority, "oauth-authorization-server"); }
        catch (IOException) { auth = http.Json(issuer.TrimEnd('/') + "/.well-known/openid-configuration"); }
        if ((string)auth["issuer"] != issuer)
            throw new IOException("OAuth issuer mismatch.");
        if (auth["code_challenge_methods_supported"]?.Values<string>().Contains("S256") != true)
            throw new IOException("OAuth server does not advertise S256 PKCE support.");

        Uri login = HttpTransport.Endpoint((string)auth["authorization_endpoint"]);
        Uri token = HttpTransport.Endpoint((string)auth["token_endpoint"]);
        if (authority.Scheme == "https" && (login.Scheme != "https" || token.Scheme != "https"))
            throw new IOException("An HTTPS issuer requires HTTPS endpoints.");

        string scope = server.Scope;
        if (string.IsNullOrEmpty(scope) && metadata["scopes_supported"] is JArray)
            scope = string.Join(" ", metadata["scopes_supported"].Values<string>());

        return new AuthorizationServer {
            Resource = (string)metadata["resource"],
            Scope = scope,
            Issuer = issuer,
            RequireIssuer = (bool?)auth["authorization_response_iss_parameter_supported"] == true,
            Login = login,
            TokenEndpoint = token,
            RegistrationEndpoint = (string)auth["registration_endpoint"]
        };
    }

    private string RegisterClient(string endpoint, string redirect)
    {
        if (string.IsNullOrEmpty(endpoint)) throw new RegistrationRequired();
        string body = JsonConvert.SerializeObject(new {
            client_name = "SimpleLLMChat",
            redirect_uris = new[] { redirect },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none"
        });

        string id = null;
        http.Send(endpoint, body, "application/json", new Dictionary<string,string>(), reader => {
            if (http.Status == 401 || http.Status == 403 || http.Status == 405)
                throw new RegistrationRequired();
            http.Check();
            id = (string)JObject.Parse(reader.ReadToEnd())["client_id"];
        });
        if (string.IsNullOrEmpty(id)) throw new IOException("Registration returned no client ID.");
        return id;
    }

    private void SignIn(Action<string> openBrowser)
    {
        var auth = DiscoverAuthorizationServer();
        var listener = new TcpListener(IPAddress.Loopback, server.CallbackPort);
        listener.Start();
        try
        {
            string redirect = "http://" + listener.LocalEndpoint + "/callback";
            string clientId = server.ClientId;
            if (string.IsNullOrWhiteSpace(clientId))
                clientId = RegisterClient(auth.RegistrationEndpoint, redirect);

            string verifier = OAuth.RandomKey();
            string state = OAuth.RandomKey();
            string query = OAuth.Form(new Dictionary<string,string> {
                ["response_type"] = "code",
                ["client_id"] = clientId,
                ["redirect_uri"] = redirect,
                ["state"] = state,
                ["resource"] = auth.Resource,
                ["scope"] = auth.Scope,
                ["code_challenge"] = OAuth.CreateChallenge(verifier),
                ["code_challenge_method"] = "S256"
            });

            cancellation.ThrowIfCancellationRequested();
            openBrowser(auth.Login.AbsoluteUri + (auth.Login.Query == "" ? "?" : "&") + query);
            string code = OAuth.Callback(cancellation, "/callback", listener, state, auth.Issuer, auth.RequireIssuer)["code"];

            var saved = new JObject {
                ["client_id"] = clientId,
                ["endpoint"] = auth.TokenEndpoint.AbsoluteUri,
                ["resource"] = auth.Resource
            };
            WithStore(store => Exchange(store, saved, new Dictionary<string,string> {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirect,
                ["code_verifier"] = verifier
            }));
        }
        finally { listener.Stop(); }
    }
}
