using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using static SimpleLLMChatCLI.LLMClient;

namespace SimpleLLMChatCLI
{
internal sealed class ResponsesProvider : ILLMProvider
{
    public string Endpoint => "/responses";

    public void BuildRequest(JObject payload, string systemPrompt, List<ChatMessage> conversation, string effort, bool showReasoning)
    {
        payload["store"] = false;
        if (!string.IsNullOrEmpty(systemPrompt))
            payload["instructions"] = systemPrompt;

        var reasoning = new JObject();
        if (!string.IsNullOrEmpty(effort))
            reasoning["effort"] = effort;
        if (showReasoning && !string.IsNullOrEmpty(effort) && effort != "none")
            reasoning["summary"] = "auto";
        if (reasoning.HasValues)
            payload["reasoning"] = reasoning;

        if (payload["tools"] is JArray tools)
        {
            var functions = new JArray();
            foreach (JObject tool in tools)
            {
                var function = (JObject)tool["function"].DeepClone();
                function["type"] = "function";
                function["strict"] = false;
                functions.Add(function);
            }
            payload["tools"] = functions;
            if (effort != "none")
                payload["include"] = new JArray("reasoning.encrypted_content");
        }

        var input = new JArray();
        if (conversation != null)
            foreach (ChatMessage message in conversation)
                AddMessage(input, message);
        payload["input"] = input;
    }

    private static void AddMessage(JArray input, ChatMessage message)
    {
        JToken content = message.PromptContent ?? "";
        if (!string.IsNullOrEmpty(message.Image))
        {
            content = new JArray(
                new JObject { ["type"] = "input_text", ["text"] = content },
                new JObject { ["type"] = "input_image",
                    ["image_url"] = "data:" + message.ImageMime + ";base64," + message.Image });
        }

        if (LLMClient.IsRole(message, "tool"))
        {
            input.Add(new JObject { ["type"] = "function_call_output",
                ["call_id"] = message.ToolCallId, ["output"] = content });
            return;
        }

        bool calls = message.ToolCalls != null && message.ToolCalls.Count > 0;
        if (calls && message.ReasoningItems != null)
            foreach (var item in message.ReasoningItems)
                input.Add(item);
        if (!calls || !string.IsNullOrEmpty(message.Content))
            input.Add(new JObject { ["type"] = "message", ["role"] = message.Role, ["content"] = content });
        if (calls)
            foreach (var call in message.ToolCalls)
                input.Add(new JObject { ["type"] = "function_call", ["call_id"] = call.Id,
                    ["name"] = call.Name, ["arguments"] = call.Arguments });
    }

    public LLMCompletionResponse ReadResponse(TextReader reader, StreamSink sink)
    {
        return new ResponsesStream(sink).Read(reader);
    }

    private sealed class ResponsesStream : StreamParser
    {
        private readonly SortedDictionary<int, ToolRegistry.ToolCall> calls = new SortedDictionary<int, ToolRegistry.ToolCall>();
        private readonly SortedDictionary<int, JObject> reasoning = new SortedDictionary<int, JObject>();
        private readonly HashSet<int> streamedReasoning = new HashSet<int>();
        private readonly HashSet<int> streamedText = new HashSet<int>();

        public ResponsesStream(StreamSink sink) : base(sink) { }

        public LLMCompletionResponse Read(TextReader reader)
        {
            try
            {
                foreach (var ev in Events(reader))
                {
                    int index = (int?)ev["output_index"] ?? 0;
                    var response = ev["response"];
                    if (ev["error"] is JObject error)
                        return Failed((string)error["message"]);
                    switch ((string)ev["type"])
                    {
                        case "response.reasoning_summary_text.delta":
                        case "response.reasoning_text.delta":
                            streamedReasoning.Add(index);
                            Reasoning((string)ev["delta"]);
                            break;
                        case "response.output_text.delta":
                        case "response.refusal.delta":
                            streamedText.Add(index);
                            Content((string)ev["delta"]);
                            break;
                        case "response.output_item.added":
                        case "response.output_item.done":
                            Item(index, ev["item"] as JObject);
                            break;
                        case "response.function_call_arguments.delta":
                            AppendArguments(Call(index), (string)ev["delta"]);
                            break;
                        case "response.function_call_arguments.done":
                            SetArguments(Call(index), (string)ev["arguments"]);
                            break;
                        case "error":
                        case "response.failed":
                        case "response.incomplete":
                            return Failed((string)response?["error"]?["message"] ??
                                (string)response?["incomplete_details"]?["reason"] ?? (string)ev["message"]);
                        case "response.completed":
                            // Some compatible servers supply complete items only in the final event.
                            if ((string)response?["status"] == "incomplete" || (string)response?["status"] == "failed")
                                return Failed((string)response["error"]?["message"] ?? (string)response["incomplete_details"]?["reason"]);
                            if (response?["output"] is JArray output)
                                for (int i = 0; i < output.Count; i++)
                                    Item(i, output[i] as JObject);
                            foreach (var call in calls.Values)
                                if (string.IsNullOrEmpty(call.Id) || string.IsNullOrEmpty(call.Name))
                                    return Failed("Incomplete function call.");
                            return new LLMCompletionResponse(_output.ToString(),
                                new List<ToolRegistry.ToolCall>(calls.Values), calls.Count == 0 ? "stop" : "tool_calls")
                            {
                                ReasoningItems = reasoning.Count == 0 ? null : new JArray(reasoning.Values)
                            };
                    }
                }
                return Cancel.Requested ? new LLMCompletionResponse(_output.ToString(), null, "") :
                    Failed("Stream ended before response.completed.");
            }
            finally { CloseReasoningIfOpen(); }
        }

        private static LLMCompletionResponse Failed(string message)
        {
            return new LLMCompletionResponse(message ?? "Responses request failed.", null, "request_failed");
        }

        private ToolRegistry.ToolCall Call(int index)
        {
            if (!calls.TryGetValue(index, out var call))
                calls[index] = call = new ToolRegistry.ToolCall();
            return call;
        }

        private void Item(int index, JObject item)
        {
            switch ((string)item?["type"])
            {
                case "reasoning":
                    if (!streamedReasoning.Contains(index) && item["summary"] is JArray summary && summary.Count > 0)
                    {
                        foreach (var part in summary)
                            Reasoning((string)part["text"]);
                        streamedReasoning.Add(index);
                    }
                    if (!string.IsNullOrEmpty((string)item["encrypted_content"]))
                        reasoning[index] = item;
                    break;
                case "message":
                    if (!streamedText.Contains(index) && item["content"] is JArray parts && parts.Count > 0)
                    {
                        foreach (var part in parts)
                            Content((string)part["text"] ?? (string)part["refusal"]);
                        streamedText.Add(index);
                    }
                    break;
                case "function_call":
                    CloseReasoningIfOpen();
                    var call = Call(index);
                    call.Id = (string)item["call_id"] ?? call.Id;
                    if (string.IsNullOrEmpty(call.Name) && !string.IsNullOrEmpty((string)item["name"]))
                    {
                        call.Name = (string)item["name"];
                        _sink.ToolCallStarted(call.Name);
                        if (call.Arguments.Length > 0)
                            _sink.ToolCallArgs(call.Arguments);
                    }
                    SetArguments(call, (string)item["arguments"]);
                    break;
            }
        }

        private void SetArguments(ToolRegistry.ToolCall call, string arguments)
        {
            if (string.IsNullOrEmpty(arguments)) return;
            if (arguments.StartsWith(call.Arguments, System.StringComparison.Ordinal))
                AppendArguments(call, arguments.Substring(call.Arguments.Length));
            else
                call.Arguments = arguments;
        }

        private void AppendArguments(ToolRegistry.ToolCall call, string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            call.Arguments += delta;
            if (!string.IsNullOrEmpty(call.Name))
                _sink.ToolCallArgs(delta);
        }
    }
}
}
