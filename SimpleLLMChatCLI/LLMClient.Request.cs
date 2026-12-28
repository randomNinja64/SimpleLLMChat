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

    // Project instructions and injector output, taken once per chat. A live snapshot on every turn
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
        string key = enabledTools == null ? "" : string.Join("\n", enabledTools.ToArray());
        if (contextSnapshot == null || contextSnapshotKey != key)
        {
            string folder = registry == null ? System.Environment.CurrentDirectory : registry.ResolveWorkingDirectory();
            string instructions = ProjectInstructions.Load(folder, config.Get(AppSettings.ContextWindowSize));
            contextSnapshot = new List<string>();
            if (instructions.Length > 0)
                contextSnapshot.Add(instructions);
            if (registry != null && enabledTools != null && enabledTools.Count > 0)
                contextSnapshot.AddRange(registry.GetContextInjections(enabledTools));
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

    private string BuildSystemPrompt(List<string> enabledTools, bool includeContextInjections = true)
    {
        string sysprompt = ConfigHandler.DecodeStoredPrompt(config.Get(AppSettings.SysPrompt)) ?? "";

        if (includeContextInjections)
        {
            foreach (string injection in GetContextInjections(enabledTools))
                sysprompt += "\n\n" + injection;
        }

        string ragHint = RagHost.GetKnowledgePathHint(config);
        if (!string.IsNullOrEmpty(ragHint))
        {
            if (sysprompt.Length > 0)
                sysprompt += "\n\n";
            sysprompt += ragHint;
        }

        return sysprompt;
    }

    private JObject BuildRequestPayload(ILLMProvider provider, bool showReasoning, List<ChatMessage> conversation, List<string> enabledTools, bool includeContextInjections)
    {
        JObject payload = new JObject
        {
            ["model"] = config.Get(AppSettings.Model)
        };

        string systemPrompt = BuildSystemPrompt(enabledTools, includeContextInjections);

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

        if (includeContextInjections && !BaseOverheadChars.HasValue)
            BaseOverheadChars = systemPrompt.Length + toolsChars;

        payload["stream"] = true;

        provider.BuildRequest(payload, systemPrompt, conversation, ReasoningEffort, showReasoning);
        return payload;
    }
}
}
