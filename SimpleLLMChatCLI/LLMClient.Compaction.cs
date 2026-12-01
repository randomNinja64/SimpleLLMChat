using System;
using System.Collections.Generic;

namespace SimpleLLMChatCLI
{
/// <summary>
/// Keeping the conversation inside the context window: clearing old tool output,
/// summarizing older messages (automatically, or by /compact), and carrying a summary
/// into the next prompt.
/// </summary>
public partial class LLMClient
{
    /// <summary>
    /// If context usage is high, first clears old tool output (see ClearOldToolOutputs);
    /// if that is not enough, summarizes on this thread and replaces the conversation
    /// with a compact summary message. The summary text itself is not shown.
    /// </summary>
    private void MaybeSummarizeInBackground(Turn turn)
    {
        List<ChatMessage> conversation = turn.Conversation;
        StreamSink sink = turn.Sink;
        int contextWindow = config.Get(AppSettings.ContextWindowSize);

        int statusChars = CurrentCharacterCount(conversation);
        PublishStatusTokens(statusChars);

        if (!TokenEstimator.ShouldSummarize(statusChars, contextWindow))
            return;

        // Usage was at 90% or more, so getting under the clearing target means something was cleared.
        bool enough;
        ClearOldToolOutputs(conversation, statusChars, false, out enough);
        if (enough)
        {
            sink.Notice(CompactedNotice);
            return;
        }

        sink.Notice("[Context usage high - compacting conversation...]");

        // The latest user message is never summarized away: the model gets what was
        // typed. A cut past it (one long agent turn) summarizes the turn's work too,
        // and the prompt goes back on top with the summary as its hidden context.
        int promptIndex = LatestPromptIndex(conversation);
        int keepFrom = RecentKeepStart(conversation, TokenEstimator.KeepRecentChars(contextWindow));
        // Only with work after the prompt to summarize; a new prompt alone stays as it is.
        bool keepPrompt = promptIndex >= 0 && keepFrom > promptIndex + 1;
        if (promptIndex >= 0 && !keepPrompt)
            keepFrom = Math.Min(keepFrom, promptIndex);
        string summary = keepFrom > 0 ? SummarizeConversation(conversation.GetRange(0, keepFrom)) : null;
        if (Cancel.Requested)
            return;
        if (string.IsNullOrEmpty(summary))
        {
            int dropped = DropOldestMessagesUntilFit(conversation, contextWindow);
            int chars = CurrentCharacterCount(conversation);
            if (dropped > 0)
                sink.Notice("[Compaction failed - dropped older messages]");

            // Last resort: this turn's own tool output, all but the newest result.
            if (TokenEstimator.ShouldSummarize(chars, contextWindow)
                && ClearCurrentTurnToolOutputs(conversation) > 0)
                chars = CurrentCharacterCount(conversation);

            PublishStatusTokens(chars);
            if (TokenEstimator.ShouldSummarize(chars, contextWindow))
                sink.Notice("[Compaction failed - current turn still exceeds the context window]");
            return;
        }

        if (keepPrompt)
            ReplaceWithSummaryKeepingPrompt(conversation, promptIndex, keepFrom, summary);
        else
            ReplaceWithSummary(conversation, keepFrom, summary, NextMessageHint);
        sink.Notice(CompactedNotice);

        // The kept messages can still be over (a huge newest tool result): clear this
        // turn's tool output too, all but the newest.
        int after = CurrentCharacterCount(conversation);
        if (TokenEstimator.ShouldSummarize(after, contextWindow) && ClearCurrentTurnToolOutputs(conversation) > 0)
        {
            after = CurrentCharacterCount(conversation);
            PublishStatusTokens(after);
        }
        if (TokenEstimator.ShouldSummarize(after, contextWindow))
            sink.Notice("[Compaction failed - current turn still exceeds the context window]");
    }

    /// <summary>
    /// The /compact command: the same rule as automatic summarization, at any usage.
    /// All old tool output is cleared; if usage is then at or under the clearing
    /// target, that is all, otherwise the conversation is summarized. A failed
    /// summary keeps the conversation, less any cleared output. Ending under the target
    /// prints "[Conversation compacted]" even when nothing needed clearing. Returns true
    /// when the conversation changed.
    /// </summary>
    public bool CompactConversation(List<ChatMessage> conversation, TurnSettings settings)
    {
        StreamSink sink = StreamSink.For(settings);

        if (conversation == null || conversation.Count == 0)
        {
            ChatOutput.MarkSeparated();
            return false;
        }

        bool enough;
        int cleared = ClearOldToolOutputs(conversation, CurrentCharacterCount(conversation), true, out enough);
        if (enough)
        {
            sink.Notice("[Conversation compacted]");
            return cleared > 0;
        }

        sink.Notice("[Compacting conversation...]");

        int keepFrom = RecentKeepStart(
            conversation, TokenEstimator.KeepRecentChars(config.Get(AppSettings.ContextWindowSize)));
        string summary = SummarizeConversation(conversation.GetRange(0, keepFrom));
        if (Cancel.Requested || string.IsNullOrEmpty(summary))
        {
            PublishStatusTokens(CurrentCharacterCount(conversation));
            if (!Cancel.Requested)
                sink.Error("[Compaction failed]");
            return cleared > 0;
        }

        ReplaceWithSummary(conversation, keepFrom, summary, NextMessageHint);
        sink.Notice("[Conversation compacted]");
        return true;
    }

    private const string CompactedNotice = "[Conversation compacted - continuing...]";

    private const string NextMessageHint ="\n\n[Continue from this context. The user's next message follows.]";

    private const string ToolOutputHeaderEnd = "\nOutput:\n";

    private const string ClearedToolOutput = "[Output cleared to save context]";

    private int CurrentCharacterCount(List<ChatMessage> conversation)
    {
        return GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead();
    }

    /// <summary>
    /// Clears tool results before the latest user message, oldest first. The tool
    /// calls stay, so the model still sees what it ran; results already cleared are
    /// skipped. Automatic compaction stops as soon as usage is under the target
    /// (TokenEstimator.IsUnderClearTarget); with <paramref name="clearAll"/> (/compact)
    /// every old result is cleared. Returns the number cleared; <paramref name="enough"/>
    /// says whether usage ended under the target.
    /// </summary>
    private int ClearOldToolOutputs(List<ChatMessage> conversation, int beforeChars, bool clearAll, out bool enough)
    {
        int contextWindow = config.Get(AppSettings.ContextWindowSize);
        int end = LatestUserIndex(conversation);
        int chars = beforeChars;
        int cleared = 0;

        for (int i = 0; i < end; i++)
        {
            if (!clearAll && TokenEstimator.IsUnderClearTarget(chars, contextWindow))
                break;
            int saved;
            if (!TryClearToolOutput(conversation, i, out saved))
                continue;
            chars -= saved;
            cleared++;
        }
        enough = TokenEstimator.IsUnderClearTarget(chars, contextWindow);

        if (cleared > 0)
            PublishStatusTokens(chars);
        return cleared;
    }

    /// <summary>
    /// Clears this turn's tool results (after the latest user message), all but the
    /// newest, which the model is acting on. Returns the number cleared.
    /// </summary>
    private static int ClearCurrentTurnToolOutputs(List<ChatMessage> conversation)
    {
        int newest = -1;
        for (int i = conversation.Count - 1; i >= 0 && newest < 0; i--)
        {
            if (IsRole(conversation[i], "tool"))
                newest = i;
        }

        int cleared = 0;
        int saved;
        for (int i = LatestUserIndex(conversation) + 1; i < newest; i++)
        {
            if (TryClearToolOutput(conversation, i, out saved))
                cleared++;
        }
        return cleared;
    }

    /// <summary>
    /// Replaces a tool result's output (and any image) with a short note, keeping the
    /// "Command: / Exit Code:" header. False when it is not a tool result or would
    /// not get smaller.
    /// </summary>
    private static bool TryClearToolOutput(List<ChatMessage> conversation, int index, out int savedChars)
    {
        savedChars = 0;
        ChatMessage message = conversation[index];
        if (!IsRole(message, "tool"))
            return false;

        string content = message.Content ?? string.Empty;
        int header = content.IndexOf(ToolOutputHeaderEnd, StringComparison.Ordinal);
        string replacement = header >= 0
            ? content.Substring(0, header + ToolOutputHeaderEnd.Length) + ClearedToolOutput
            : ClearedToolOutput;

        int before = GetMessageCharacterCount(message);
        int after = replacement.Length;
        if (after >= before)
            return false;

        message.Content = replacement;
        message.Image = null;
        message.ImageMime = null;
        savedChars = before - after;
        return true;
    }

    /// <summary>Index of the latest user message, or 0 when there is none.</summary>
    private static int LatestUserIndex(List<ChatMessage> conversation)
    {
        for (int i = conversation.Count - 1; i >= 0; i--)
        {
            if (IsRole(conversation[i], "user"))
                return i;
        }
        return 0;
    }

    private const string SummaryHeader = "[Previous conversation summary]\n";

    private const string SummaryEnd = "\n\n[End of summary. The conversation continues from here.]";

    private const string RecentFollowHint = "\n\n[Continue from this context. The most recent messages follow.]";

    /// <summary>
    /// When a summary kept no messages (/compact), or a stopped turn's prompt was
    /// dropped with the summary it carried (DropUnansweredPrompt), the conversation
    /// ends with the summary as its own user message. That message is removed and
    /// returned as hidden context for the new prompt, since some chat templates reject
    /// two user messages in a row. It stays in the conversation until then, so a chat
    /// saved in between keeps it. Null when the conversation does not end with a summary.
    /// </summary>
    private static string TakeTrailingSummary(List<ChatMessage> conversation)
    {
        if (conversation == null || conversation.Count == 0)
            return null;

        ChatMessage last = conversation[conversation.Count - 1];
        string content = last.Content ?? string.Empty;
        if (!IsRole(last, "user") || !content.StartsWith(SummaryHeader, StringComparison.Ordinal))
            return null;

        if (content.EndsWith(NextMessageHint, StringComparison.Ordinal))
            content = content.Substring(0, content.Length - NextMessageHint.Length);
        conversation.RemoveAt(conversation.Count - 1);

        string block = content + SummaryEnd;
        return string.IsNullOrEmpty(last.Context) ? block : block + "\n\n" + last.Context;
    }

    /// <summary>
    /// Where the messages kept verbatim after summarizing start: the earliest index
    /// whose messages from there to the end fit in <paramref name="budgetChars"/>, at
    /// a boundary the summary joins cleanly. A user message takes the summary as its
    /// hidden context; an assistant message after a tool result or another assistant
    /// message (mid-turn) follows a summary message. An assistant message right after
    /// a user message is not a boundary: the summary request would then follow that
    /// user message, and some chat templates reject two user messages in a row.
    /// Index 0 is never chosen, so something is always summarized. Returns
    /// conversation.Count when nothing fits, which summarizes everything.
    /// </summary>
    private static int RecentKeepStart(List<ChatMessage> conversation, int budgetChars)
    {
        int keepFrom = conversation.Count;
        int tail = 0;
        for (int i = conversation.Count - 1; i > 0; i--)
        {
            tail += GetMessageCharacterCount(conversation[i]);
            if (tail > budgetChars)
                break;
            if (IsRole(conversation[i], "user")
                || (IsRole(conversation[i], "assistant") && !IsRole(conversation[i - 1], "user")))
                keepFrom = i;
        }
        return keepFrom;
    }

    /// <summary>
    /// Replaces the messages before <paramref name="keepFrom"/> with the summary. When
    /// the kept messages start with a user message, the summary goes ahead of that
    /// message's hidden context, so what the user typed stays as it was; otherwise a
    /// summary message comes first. With nothing kept, the next prompt takes that
    /// message as its hidden context (TakeTrailingSummary).
    /// </summary>
    private void ReplaceWithSummary(List<ChatMessage> conversation, int keepFrom, string summary, string continueHint)
    {
        // The summary replaces the whole prefix, so a fresh snapshot costs no cache.
        ResetContextInjections();
        List<ChatMessage> recent = conversation.GetRange(keepFrom, conversation.Count - keepFrom);
        conversation.Clear();

        if (recent.Count > 0 && IsRole(recent[0], "user"))
        {
            ChatMessage first = recent[0];
            string block = SummaryHeader + summary + SummaryEnd;
            first.Context = string.IsNullOrEmpty(first.Context) ? block : block + "\n\n" + first.Context;
        }
        else
        {
            conversation.Add(new ChatMessage(
                "user",
                SummaryHeader + summary + (recent.Count > 0 ? RecentFollowHint : continueHint)));
        }
        conversation.AddRange(recent);

        PublishStatusTokens(GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead());
    }

    /// <summary>
    /// Replaces everything before <paramref name="keepFrom"/> with the summary, except
    /// the prompt at <paramref name="promptIndex"/>, which comes first again exactly as
    /// typed. The summary covers the prompt's earlier hidden context (it was sent with
    /// it), so it replaces that context. The kept messages start with an assistant
    /// message (RecentKeepStart), which follows the prompt cleanly; with none kept,
    /// the prompt alone is sent and the model carries on from the summary.
    /// </summary>
    private void ReplaceWithSummaryKeepingPrompt(List<ChatMessage> conversation, int promptIndex, int keepFrom, string summary)
    {
        ResetContextInjections();
        ChatMessage prompt = conversation[promptIndex];
        List<ChatMessage> recent = conversation.GetRange(keepFrom, conversation.Count - keepFrom);
        conversation.Clear();

        prompt.Context = SummaryHeader + summary + SummaryEnd;
        conversation.Add(prompt);
        conversation.AddRange(recent);

        PublishStatusTokens(GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead());
    }

    /// <summary>
    /// Index of the latest user message the user typed (a summary message doesn't
    /// count), or -1 when there is none.
    /// </summary>
    private static int LatestPromptIndex(List<ChatMessage> conversation)
    {
        for (int i = conversation.Count - 1; i >= 0; i--)
        {
            if (IsRole(conversation[i], "user"))
                return (conversation[i].Content ?? string.Empty).StartsWith(SummaryHeader, StringComparison.Ordinal) ? -1 : i;
        }
        return -1;
    }

    /// <summary>
    /// Drops messages older than the latest user turn until usage is under the
    /// summarize threshold. The latest user message and everything after it stay.
    /// The result always starts with a user message.
    /// </summary>
    private int DropOldestMessagesUntilFit(List<ChatMessage> conversation, int contextWindowSize)
    {
        int keepFrom = LatestUserIndex(conversation);

        // Keep dropping until a user message is at the front: an orphaned tool result
        // or a leading assistant message is rejected by strict servers and chat
        // templates. The latest user message (at keepFrom) always stops this.
        int dropped = 0;
        while (keepFrom > 0
            && (TokenEstimator.ShouldSummarize(
                    GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead(),
                    contextWindowSize)
                || !string.Equals(conversation[0].Role, "user", StringComparison.OrdinalIgnoreCase)))
        {
            conversation.RemoveAt(0);
            keepFrom--;
            dropped++;
        }
        return dropped;
    }

    private string SummarizeConversation(List<ChatMessage> conversation)
    {
        if (conversation == null || conversation.Count == 0)
            return string.Empty;

        List<ChatMessage> summaryConversation = new List<ChatMessage>(conversation);
        summaryConversation.Add(new ChatMessage(
            "user",
            "Please provide a concise summary of our conversation so far. " +
            "Focus on: the main topics discussed, important details or decisions, " +
            "and anything that still needs follow-up."));

        // No tools, silent sink: a background pass.
        LLMCompletionResponse response = SendMessages(summaryConversation, new List<string>(), StreamSink.Silent);
        if (response.FinishReason == "request_failed")
            return string.Empty;

        return response.Content ?? string.Empty;
    }
}
}
