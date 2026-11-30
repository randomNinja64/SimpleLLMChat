using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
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

    /// <summary>
    /// One answer line for a tool approval, or null when there can be none: the turn
    /// was stopped, or stdin closed. Only lines sent since InputQueue.BeginAnswer count:
    /// messages already waiting steer the turn instead. A command sent while the turn
    /// was running (the GUI's /save, /reload, /reasoning) is never an answer: it stays
    /// queued for the main loop.
    /// </summary>
    private static string ReadApprovalAnswer()
    {
        if (ConsoleInput.Active)
        {
            // The bar shows the prompt; the answer is kept in the transcript like a typed one.
            string answer = ConsoleInput.ReadAnswer(ToolApproval.ApprovalPrompt);
            if (answer != null)
                ChatOutput.Write(ToolApproval.ApprovalPrompt + answer + "\n", false);
            return answer;
        }

        ChatOutput.Write(ToolApproval.ApprovalPrompt, false);
        Console.Out.Flush();

        // No stop check: after a Stop the GUI still sends its "N", which must not be
        // left over to start the next turn.
        string input = InputQueue.TakeAnswer(null);
        ChatOutput.EndInputLine();
        if (input == null)
        {
            // Ctrl+C ends ReadLine before its handler has run; give it a moment.
            // Otherwise stdin is closed and no answer can arrive, so deny.
            System.Threading.Thread.Sleep(100);
        }
        return input;
    }

    private static bool CliRequestApproval(string toolName, string arguments, double? confidence)
    {
        // Before the GUI hears of the approval, so its answer can't arrive first.
        InputQueue.BeginAnswer();
        try
        {
            return AskApproval(toolName, arguments, confidence);
        }
        finally
        {
            InputQueue.EndAnswer();
        }
    }

    private static bool AskApproval(string toolName, string arguments, double? confidence)
    {
        if (confidence.HasValue)
        {
            string confidenceText = confidence.Value.ToString("0.00", CultureInfo.InvariantCulture);
            ChatOutput.WriteLine(ToolApproval.FormatApprovalMessage(toolName, arguments, confidenceText));
            if (Program.Pipe != null)
                Program.Pipe.PublishDiscrete(ChatPipe.FormatApproval(toolName, arguments, confidence.Value));
        }
        else
        {
            ChatOutput.WriteLine(ToolApproval.FormatApprovalMessage(toolName, arguments));
            if (Program.Pipe != null)
                Program.Pipe.PublishDiscrete(ChatPipe.FormatApproval(toolName, arguments));
        }
        Console.Out.Flush();

        while (true)
        {
            string input = ReadApprovalAnswer();
            if (input == null)
                return false;

            input = input.Trim();
            if (input.Length == 0)
                continue;

            if (string.Equals(input, "Y", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, "yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(input, "N", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, "no", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ChatOutput.WriteLine("Please enter Y or N.");
        }
    }
}
}
