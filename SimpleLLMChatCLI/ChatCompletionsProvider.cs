using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using static SimpleLLMChatCLI.LLMClient;

namespace SimpleLLMChatCLI
{
internal interface ILLMProvider
{
    string Endpoint { get; }
    void BuildRequest(JObject payload, string systemPrompt, List<ChatMessage> conversation, string effort, bool showReasoning);
    LLMCompletionResponse ReadResponse(TextReader reader, StreamSink sink);
}

internal sealed class ChatCompletionsProvider : ILLMProvider
{
    public string Endpoint => "/chat/completions";

    public LLMCompletionResponse ReadResponse(TextReader reader, StreamSink sink)
    {
        return new SseStreamParser(sink).Read(reader);
    }

    public void BuildRequest(JObject payload, string systemPrompt, List<ChatMessage> conversation, string effort, bool showReasoning)
    {
        if (!string.IsNullOrEmpty(effort))
            payload["reasoning_effort"] = effort;

        JArray messages = new JArray();
        messages.Add(new JObject
        {
            ["role"] = "system",
            ["content"] = systemPrompt
        });

        if (conversation != null)
        {
            // Tool messages may only hold text (OpenAI's schema), so their images go to
            // the user message after them, or to a new one when an assistant message
            // or the end comes first.
            JArray toolImages = new JArray();
            foreach (var msg in conversation)
            {
                JObject msgObj = BuildMessageObject(msg);
                if (IsRole(msg, "tool"))
                {
                    if (!string.IsNullOrEmpty(msg.Image))
                        toolImages.Add(ImagePart(msg));
                }
                else if (toolImages.Count > 0)
                {
                    if (IsRole(msg, "user"))
                        AddToolImages(msgObj, toolImages);
                    else
                        messages.Add(AddToolImages(new JObject { ["role"] = "user", ["content"] = new JArray() }, toolImages));
                    toolImages = new JArray();
                }
                messages.Add(msgObj);
            }
            if (toolImages.Count > 0)
                messages.Add(AddToolImages(new JObject { ["role"] = "user", ["content"] = new JArray() }, toolImages));
        }

        payload["messages"] = messages;
    }

    private JObject BuildMessageObject(ChatMessage msg)
    {
        string content = msg.PromptContent;

        JObject msgObj = new JObject
        {
            ["role"] = msg.Role
        };

        if (!string.IsNullOrEmpty(msg.ToolCallId))
            msgObj["tool_call_id"] = msg.ToolCallId;

        if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
        {
            msgObj["content"] = msg.Content ?? "";
            JArray toolCallsArray = new JArray();

            foreach (var call in msg.ToolCalls)
            {
                JObject toolObj = new JObject
                {
                    ["id"] = call.Id ?? "",
                    ["type"] = "function"
                };

                JObject functionObj = new JObject
                {
                    ["name"] = call.Name ?? "",
                    ["arguments"] = call.Arguments ?? ""
                };

                toolObj["function"] = functionObj;
                toolCallsArray.Add(toolObj);
            }

            msgObj["tool_calls"] = toolCallsArray;
        }
        else if (!string.IsNullOrEmpty(msg.Image) && !LLMClient.IsRole(msg, "tool"))
        {
            JArray contentArray = new JArray();

            if (!string.IsNullOrEmpty(content))
            {
                JObject textPart = new JObject
                {
                    ["type"] = "text",
                    ["text"] = content
                };
                contentArray.Add(textPart);
            }

            contentArray.Add(ImagePart(msg));
            msgObj["content"] = contentArray;
        }
        else
        {
            msgObj["content"] = content ?? "";
        }

        return msgObj;
    }

    private static JObject ImagePart(ChatMessage message)
    {
        return new JObject
        {
            ["type"] = "image_url",
            ["image_url"] = new JObject { ["url"] = "data:" + message.ImageMime + ";base64," + message.Image }
        };
    }

    /// <summary>Puts tool result images, under a label, ahead of a user message's content.</summary>
    private static JObject AddToolImages(JObject userMsg, JArray images)
    {
        JArray parts = userMsg["content"] as JArray;
        if (parts == null)
            parts = new JArray { new JObject { ["type"] = "text", ["text"] = (string)userMsg["content"] ?? "" } };

        int at = 0;
        parts.Insert(at++, new JObject { ["type"] = "text", ["text"] = "[Image(s) returned by the tool call(s) above]" });
        foreach (JToken image in images)
            parts.Insert(at++, image);
        userMsg["content"] = parts;
        return userMsg;
    }
}
}
