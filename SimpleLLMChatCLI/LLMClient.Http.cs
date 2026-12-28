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
        StreamSink sink,
        bool includeContextInjections = true)
    {
        return SendHttpRequest(BuildRequestPayload(conversation, enabledTools, includeContextInjections), sink);
    }

    private LLMCompletionResponse SendHttpRequest(JObject payload, StreamSink sink)
    {
        var provider = config.CurrentProvider;
        if (provider == null)
            return new LLMCompletionResponse("Select a provider for this mode.", null, "request_failed");

        // Set once the server answers: TLS worked, and output may already have streamed,
        // so a failure after this is not retried through curl (it would stream it again).
        bool responded = false;
        try
        {
            var request = (HttpWebRequest)WebRequest.Create(provider.ServerUrl.Trim().TrimEnd('/') + "/chat/completions");
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Headers.Add("Authorization", "Bearer " + provider.ApiKey);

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

            string reason = JsonHttpClient.ErrorText(ex);
            if (!responded && TlsCurlFallback.CanAttempt(provider.ServerUrl, ex))
                return CurlClient.SendRequest(provider.ServerUrl, provider.ApiKey, payload, sink);

            return new LLMCompletionResponse(reason, null, "request_failed");
        }
    }
}
}
