using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

internal static class OAuth
{
    internal static string Form(Dictionary<string,string> fields)
    {
        return string.Join("&", fields.Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
    }

    internal static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    }

    internal static string RandomKey()
    {
        var bytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        return Base64UrlEncode(bytes);
    }

    internal static string CreateChallenge(string verifier)
    {
        using (var sha = SHA256.Create())
            return Base64UrlEncode(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
    }

    internal static Dictionary<string,string> Callback(CancellationToken cancellation, string path, TcpListener listener, string state, string issuer, bool requireIssuer)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed.TotalMinutes < 3)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!listener.Pending()) { cancellation.WaitHandle.WaitOne(100); continue; }
            using (var socket = listener.AcceptTcpClient())
            using (cancellation.Register(socket.Close))
            {
                socket.ReceiveTimeout = 3000;
                var stream = socket.GetStream();
                var reader = new StreamReader(stream);
                string line = reader.ReadLine();
                if (line == null || !line.StartsWith("GET " + path + "?")) continue;
                var fields = new Dictionary<string,string>();
                foreach (string part in line.Split(' ')[1].Substring(path.Length + 1).Split('&'))
                {
                    string[] pair = part.Split(new[]{'='}, 2);
                    if (pair.Length == 2) fields[pair[0]] = Uri.UnescapeDataString(pair[1].Replace('+',' '));
                }
                if (!fields.ContainsKey("state") || fields["state"] != state) continue;
                if ((requireIssuer || fields.ContainsKey("iss")) && (!fields.ContainsKey("iss") || fields["iss"] != issuer))
                    throw new IOException("OAuth response issuer mismatch.");
                // Closing with unread browser headers can reset the connection on Windows.
                try
                {
                    while (!string.IsNullOrEmpty(reader.ReadLine())) cancellation.ThrowIfCancellationRequested();
                    const string body = "You can close this tab and return to SimpleLLMChat to check sign-in.";
                    byte[] result = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                        "Cache-Control: no-store\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n" + body);
                    stream.Write(result, 0, result.Length);
                }
                catch (IOException) { } // A closed tab does not invalidate the received code.
                cancellation.ThrowIfCancellationRequested();
                if (fields.ContainsKey("error") || !fields.ContainsKey("code")) throw new IOException("Authorization declined.");
                return fields;
            }
        }
        throw new TimeoutException("OAuth authentication timed out.");
    }
}
