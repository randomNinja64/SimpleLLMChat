using System;
using System.IO;
using System.Net;
using System.Text;

/// <summary>
/// Buffered JSON HTTP with the same curl.exe fallback as chat and embeddings.
/// Streaming chat completions stay on their own path.
/// </summary>
public static class JsonHttpClient
{
    public static string Post(string url, string apiKey, string jsonBody, int timeoutMs, out string error)
    {
        return Send(url, apiKey, jsonBody ?? "", timeoutMs, out error);
    }

    public static string Get(string url, string apiKey, int timeoutMs, out string error)
    {
        return Send(url, apiKey, null, timeoutMs, out error);
    }

    /// <summary>
    /// POSTs <paramref name="jsonBody"/>, or GETs when it is null. Returns the response body,
    /// or null with <paramref name="error"/> set; a curl failure's error starts "curl: ".
    /// </summary>
    private static string Send(string url, string apiKey, string jsonBody, int timeoutMs, out string error)
    {
        error = null;
        string key = apiKey ?? string.Empty;
        try
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = jsonBody == null ? "GET" : "POST";
            request.Accept = "application/json";
            if (key.Length > 0)
                request.Headers.Add("Authorization", "Bearer " + key);
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;

            if (jsonBody != null)
            {
                request.ContentType = "application/json";
                byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
                request.ContentLength = bytes.Length;
                using (Stream stream = request.GetRequestStream())
                    stream.Write(bytes, 0, bytes.Length);
            }

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream responseStream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(responseStream, Encoding.UTF8))
                return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            if (TlsCurlFallback.CanAttempt(url, ex))
            {
                int exitCode;
                string body = jsonBody == null
                    ? CurlHttpsClient.GetJson(url, key, out exitCode)
                    : CurlHttpsClient.PostJson(url, key, jsonBody, out exitCode);
                if (exitCode == 0 && !string.IsNullOrEmpty(body))
                    return body;
                error = "curl: " + (body ?? ex.Message);
                return null;
            }

            error = ErrorText(ex);
            return null;
        }
    }

    /// <summary>
    /// A failed request, for a message: "HTTP 401 Unauthorized: {the server's body}" when
    /// the server answered (the body cut at 1000 characters), else the exception's message.
    /// </summary>
    public static string ErrorText(Exception ex)
    {
        WebException webEx = ex as WebException;
        HttpWebResponse response = webEx != null ? webEx.Response as HttpWebResponse : null;
        if (response == null)
            return ex.Message;

        string body = null;
        try
        {
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                body = reader.ReadToEnd().Trim();
        }
        catch
        {
        }

        string status = "HTTP " + (int)response.StatusCode + " " + response.StatusDescription;
        if (string.IsNullOrEmpty(body))
            return status;
        return status + ": " + (body.Length > 1000 ? body.Substring(0, 1000) + "..." : body);
    }
}
