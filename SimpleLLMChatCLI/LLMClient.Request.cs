using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI.RAG;
using System.Collections.Generic;

namespace SimpleLLMChatCLI
{
public partial class LLMClient
{
    public int GetBaseCharacterOverhead()
    {
        return BaseOverheadChars.HasValue ? BaseOverheadChars.Value : 0;
    }

    // Context injector output, taken once per chat. A live snapshot on every turn
    // would change the system prompt each time and invalidate the provider's cached
    // prompt prefix; tools like list_windows give the model the current state instead.
    private List<string> contextSnapshot;
    private string contextSnapshotKey;

    /// <summary>
    /// Drops the context injector snapshot so the next request takes a fresh one.
    /// Called when a chat starts, is loaded, or is replaced by a summary.
    /// </summary>
    public void ResetContextInjections()
    {
        contextSnapshot = null;
        contextSnapshotKey = null;
    }

    private List<string> GetContextInjections(List<string> enabledTools)
    {
        if (registry == null || enabledTools == null || enabledTools.Count == 0)
            return new List<string>();

        // A different tool set changes the tools array (and the cache) anyway.
        string key = string.Join("\n", enabledTools.ToArray());
        if (contextSnapshot == null || contextSnapshotKey != key)
        {
            contextSnapshot = registry.GetContextInjections(enabledTools);
            contextSnapshotKey = key;
        }
        return contextSnapshot;
    }

    public void RefreshBaseCharacterOverhead(List<string> enabledTools)
    {
        string systemPrompt = BuildSystemPrompt(enabledTools);
        int toolsChars = 0;
        if (enabledTools != null && enabledTools.Count > 0 && registry != null)
        {
            JArray toolsArray = registry.BuildToolsArray(enabledTools);
            if (toolsArray.Count > 0)
                toolsChars = toolsArray.ToString(Formatting.None).Length;
        }
        BaseOverheadChars = systemPrompt.Length + toolsChars;
    }

    private string BuildSystemPrompt(List<string> enabledTools)
    {
        string sysprompt = ConfigHandler.DecodeStoredPrompt(config.Get(AppSettings.SysPrompt)) ?? "";

        foreach (string injection in GetContextInjections(enabledTools))
            sysprompt += "\n\n" + injection;

        string ragHint = RagHost.GetKnowledgePathHint(config);
        if (!string.IsNullOrEmpty(ragHint))
        {
            if (sysprompt.Length > 0)
                sysprompt += "\n\n";
            sysprompt += ragHint;
        }

        return sysprompt;
    }

    private JObject BuildRequestPayload(List<ChatMessage> conversation, List<string> enabledTools)
    {
        JObject payload = new JObject
        {
            ["model"] = config.Get(AppSettings.Model)
        };

        string systemPrompt = BuildSystemPrompt(enabledTools);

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
                    if (msg.Image != null)
                        toolImages.Add(ImagePart(msg.Image, msg.ImageMime));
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

        int toolsChars = 0;
        if (enabledTools != null && enabledTools.Count > 0 && registry != null)
        {
            JArray toolsArray = registry.BuildToolsArray(enabledTools);
            if (toolsArray.Count > 0)
            {
                payload["tools"] = toolsArray;
                toolsChars = toolsArray.ToString(Formatting.None).Length;
            }
        }

        if (!BaseOverheadChars.HasValue)
        {
            List<string> configuredTools = config.GetList(AppSettings.EnabledTools);
            bool summarizationPass = (enabledTools == null || enabledTools.Count == 0)
                && configuredTools != null && configuredTools.Count > 0;
            if (!summarizationPass)
                BaseOverheadChars = systemPrompt.Length + toolsChars;
        }

        payload["stream"] = true;

        if (!string.IsNullOrEmpty(ReasoningEffort))
            payload["reasoning_effort"] = ReasoningEffort;

        return payload;
    }

    private JObject BuildMessageObject(ChatMessage msg)
    {
        // What the model reads: retrieved context (if any) ahead of the user's words.
        string content = string.IsNullOrEmpty(msg.Context)
            ? msg.Content
            : AutoRagContext.MergeIntoPrompt(msg.Context, msg.Content);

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
        else if (msg.Image != null && !IsRole(msg, "tool"))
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

            if (!string.IsNullOrEmpty(msg.Image))
                contentArray.Add(ImagePart(msg.Image, msg.ImageMime));

            if (contentArray.Count == 0)
            {
                JObject emptyText = new JObject
                {
                    ["type"] = "text",
                    ["text"] = ""
                };
                contentArray.Add(emptyText);
            }

            msgObj["content"] = contentArray;
        }
        else
        {
            msgObj["content"] = content ?? "";
        }

        return msgObj;
    }

    private static JObject ImagePart(string base64, string mime)
    {
        return new JObject
        {
            ["type"] = "image_url",
            ["image_url"] = new JObject
            {
                ["url"] = "data:" + (string.IsNullOrEmpty(mime) ? "image/png" : mime) + ";base64," + base64
            }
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
