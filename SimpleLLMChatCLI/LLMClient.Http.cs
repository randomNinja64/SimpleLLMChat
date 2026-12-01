using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace SimpleLLMChatCLI
{
public partial class LLMClient
{
    private LLMCompletionResponse SendMessages(
        List<ChatMessage> conversation,
        List<string> enabledTools,
        StreamSink sink)
    {
        return SendHttpRequest(BuildRequestPayload(conversation, enabledTools), sink);
    }

    private LLMCompletionResponse SendHttpRequest(JObject payload, StreamSink sink)
    {
        // Set once the server answers: TLS worked, and output may already have streamed,
        // so a failure after this is not retried through curl (it would stream it again).
        bool responded = false;
        try
        {
            var request = (HttpWebRequest)WebRequest.Create(config.Get(AppSettings.LlmServer).Trim().TrimEnd('/') + "/chat/completions");
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Headers.Add("Authorization", "Bearer " + config.Get(AppSettings.ApiKey));

            byte[] payloadBytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            request.ContentLength = payloadBytes.Length;
            Cancel.OnAbort(request.Abort);

            using (var stream = request.GetRequestStream())
            {
                stream.Write(payloadBytes, 0, payloadBytes.Length);
            }

            using (var httpResponse = (HttpWebResponse)request.GetResponse())
            {
                responded = true;
                using (var responseStream = httpResponse.GetResponseStream())
                using (var reader = new StreamReader(responseStream, Encoding.UTF8))
                {
                    return new SseStreamParser(sink).Read(reader);
                }
            }
        }
        catch (Exception ex)
        {
            if (Cancel.Requested)
                return new LLMCompletionResponse(string.Empty, null, string.Empty);

            string reason;
            WebException webEx = ex as WebException;
            if (webEx != null && webEx.Response is HttpWebResponse errorResponse)
            {
                using (var errorStream = errorResponse.GetResponseStream())
                using (var errorReader = new StreamReader(errorStream, Encoding.UTF8))
                {
                    string body = errorReader.ReadToEnd();
                    reason = "HTTP " + (int)errorResponse.StatusCode + " " + errorResponse.StatusDescription + ": " + body;
                }
            }
            else
            {
                reason = ex.Message;
            }

            string serverUrl = config.Get(AppSettings.LlmServer) ?? "";
            if (!responded && TlsCurlFallback.CanAttempt(serverUrl, ex))
                return CurlClient.SendRequest(serverUrl, config.Get(AppSettings.ApiKey), payload, sink);

            return new LLMCompletionResponse(reason, null, "request_failed");
        }
    }
}
}
