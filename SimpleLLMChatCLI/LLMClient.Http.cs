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
        var provider = config.CurrentProvider;
        if (provider == null)
            return new LLMCompletionResponse("Select a provider for this mode.", null, "request_failed");

        ILLMProvider api;
        string kind = (provider.Type ?? "").Trim().ToLowerInvariant();
        switch (kind)
        {
            case "":
            case "chat-completions": api = new ChatCompletionsProvider(); break;
            case "chatgpt":
            case "responses": api = new ResponsesProvider(); break;
            default: return new LLMCompletionResponse("Unknown provider type: " + provider.Type, null, "request_failed");
        }
        string url = provider.ServerUrl.Trim().TrimEnd('/') + api.Endpoint;
        JObject payload = BuildRequestPayload(api, sink.ShowsReasoning, conversation, enabledTools, includeContextInjections);

        // Set once the server answers: TLS worked, and output may already have streamed,
        // so a failure after this is not retried through curl (it would stream it again).
        bool responded = false;
        string credentials = null;
        try
        {
            credentials = provider.IsChatGPT ? provider.ChatGPT.Token() : provider.ApiKey ?? "";
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Headers.Add("Authorization", "Bearer " + credentials);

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
                    return api.ReadResponse(reader, sink);
                }
            }
        }
        catch (Exception ex)
        {
            if (Cancel.Requested)
                return new LLMCompletionResponse(string.Empty, null, string.Empty);

            string reason = JsonHttpClient.ErrorText(ex);
            if (credentials != null && !responded && TlsCurlFallback.CanAttempt(url, ex))
                return CurlClient.SendRequest(api, url, credentials, payload, sink);

            return new LLMCompletionResponse(reason, null, "request_failed");
        }
    }
}
}
