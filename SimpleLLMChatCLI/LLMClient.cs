using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI.RAG;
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
    private readonly ConfigHandler config;
    private readonly ToolRegistry registry;
    private readonly Func<string, string, double?, bool> requestToolApproval;

    // Cached sysprompt + tools schema length (NyoCoder-style base overhead).
    // Cleared (set null) on /reload so the next request recomputes it.
    public int? BaseOverheadChars;

    public string ReasoningEffort { get; set; }

    public LLMClient(ConfigHandler config, ToolRegistry registry, Func<string, string, double?, bool> requestToolApproval = null)
    {
        this.registry = registry;
        this.config = config;
        this.requestToolApproval = requestToolApproval ?? CliRequestApproval;
    }

    public struct ChatMessage
    {
        public string Role;
        public string Content;

        /// <summary>
        /// Auto-RAG context retrieved for this user message, kept apart from what was
        /// typed: merged in only when the request is built, so replays and chat recall
        /// see the user's words alone. Null when nothing was retrieved.
        /// </summary>
        public string Context;

        public string Image;
        public string ImageMime;
        public List<ToolRegistry.ToolCall> ToolCalls;
        public string ToolCallId;

        public ChatMessage(string role, string content)
        {
            Role = role;
            Content = content;
            Context = null;
            ToolCallId = "";
            Image = null;
            ImageMime = null;
            ToolCalls = new List<ToolRegistry.ToolCall>();
        }
    }

    public struct LLMCompletionResponse
    {
        public string Content;
        public List<ToolRegistry.ToolCall> ToolCalls;
        public string FinishReason;

        public LLMCompletionResponse(string content, List<ToolRegistry.ToolCall> toolCalls, string finishReason)
        {
            Content = content;
            ToolCalls = toolCalls ?? new List<ToolRegistry.ToolCall>();
            FinishReason = finishReason;
        }
    }

    /// <summary>State that lives for one turn.</summary>
    private sealed class Turn
    {
        public List<ChatMessage> Conversation;
        public TurnSettings Settings;
        public StreamSink Sink;
        public int ConsecutiveFailedToolCalls;
    }

    /// <summary>
    /// The workspace's chats for retrieval to recall from (set by the session before
    /// each turn); null recalls none.
    /// </summary>
    public ChatRecallScope ChatRecall { get; set; }

    /// <summary>
    /// Runs one turn. Returns why it stopped before its reply (a failed request, or too many
    /// failed tool calls), or null when it finished or was stopped by the user.
    /// </summary>
    public string ProcessConversation(
        List<ChatMessage> conversation,
        string userMessage,
        string image,
        string imageMime,
        TurnSettings settings)
    {
        StreamSink sink = StreamSink.For(settings);
        Turn turn = new Turn { Conversation = conversation, Settings = settings, Sink = sink };

        RagHost.FlushPendingErrorOnce();
        RagHost.WaitIfIndexing();

        string retrieved = null;
        if (config.Get(AppSettings.RagEnabled) || (ChatRecall != null && AutoRagContext.IsChatRecallEnabled(config)))
        {
            bool everyTurn = string.Equals(
                config.Get(AppSettings.RagRetrieveMode),
                "everyturn",
                StringComparison.OrdinalIgnoreCase);
            bool isNewChat = conversation == null || conversation.Count == 0;

            if (everyTurn || isNewChat)
            {
                AutoRagResult rag = AutoRagContext.TryRetrieve(config, userMessage, ChatRecall);
                if (settings.ShowDocStatus && !string.IsNullOrEmpty(rag.UserStatusLine))
                    sink.Notice(rag.UserStatusLine);
                if (settings.ShowChatStatus && !string.IsNullOrEmpty(rag.ChatStatusLine))
                    sink.Notice(rag.ChatStatusLine);
                retrieved = rag.Context;
            }
        }

        string summary = TakeTrailingSummary(conversation);
        if (summary != null)
            retrieved = string.IsNullOrEmpty(retrieved) ? summary : summary + "\n\n" + retrieved;

        conversation.Add(new ChatMessage
        {
            Role = "user",
            Content = userMessage ?? string.Empty,
            Context = retrieved,
            Image = image,
            ImageMime = string.IsNullOrEmpty(imageMime) ? null : imageMime
        });

        return RunTurn(turn);
    }

    /// <summary>
    /// Runs a turn for background jobs that finished while the chat was idle: their
    /// results are its user message (see InjectSteers). False when there were none.
    /// </summary>
    public bool ProcessBackgroundResults(List<ChatMessage> conversation, TurnSettings settings)
    {
        Turn turn = new Turn { Conversation = conversation, Settings = settings, Sink = StreamSink.For(settings) };
        if (!InjectSteers(turn))
            return false;
        RunTurn(turn);
        return true;
    }

    /// <summary>
    /// The requests of a turn whose user message is in place, until the reply (and any
    /// steering after it) is done. Returns why it stopped early, as ProcessConversation.
    /// </summary>
    private string RunTurn(Turn turn)
    {
        string error = null;
        List<ChatMessage> conversation = turn.Conversation;
        TurnSettings settings = turn.Settings;
        StreamSink sink = turn.Sink;

        while (true)
        {
            // Before every request, so the new prompt, its retrieved context and this
            // turn's tool output all count toward the context window.
            MaybeSummarizeInBackground(turn);
            if (Cancel.Requested)
                break;

            PublishStatusTokens(GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead());

            LLMCompletionResponse response = SendMessages(
                conversation, settings.EnabledTools, sink);
            sink.EndResponse();

            if (Cancel.Requested)
            {
                // Keep the partial reply; half-streamed tool calls are dropped.
                if (!string.IsNullOrEmpty(response.Content))
                    conversation.Add(new ChatMessage("assistant", response.Content));
                break;
            }

            if (response.FinishReason == "request_failed")
            {
                error = "Request to LLM Failed (" + response.Content + ")";
                sink.Error(error);
                break;
            }

            if (response.ToolCalls != null && response.ToolCalls.Count > 0)
            {
                RunToolCalls(turn, response);

                if (Cancel.Requested)
                    break;

                if (settings.MaxConsecutiveFailures > 0
                    && turn.ConsecutiveFailedToolCalls >= settings.MaxConsecutiveFailures)
                {
                    error = "Stopped: " + turn.ConsecutiveFailedToolCalls + " consecutive tool calls failed";
                    sink.Error("[" + error + "]");
                    break;
                }

                // Every call has its result, so a user message can follow.
                InjectSteers(turn);
                continue;
            }

            conversation.Add(new ChatMessage
            {
                Role = "assistant",
                Content = response.Content
            });
            PublishStatusTokens(GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead());

            sink.EndLine();
            if (InjectSteers(turn))
                continue;
            break;
        }

        // Stop drops what was sent to steer this turn; it never becomes the next prompt.
        // It also kills the background jobs still running.
        if (Cancel.Requested)
        {
            InputQueue.DropSteers();
            MarkStoppedJobs(conversation, BackgroundJobs.Stop());
        }

        // Stopped or failed before any reply: drop the unanswered prompt, so the chat
        // (and its saved file) never has two user messages in a row.
        if (DropUnansweredPrompt(conversation))
            PublishStatusTokens(GetConversationCharacterCount(conversation) + GetBaseCharacterOverhead());

        if (Cancel.Requested)
            sink.Notice("[Stopped]");
        return error;
    }

    /// <summary>
    /// Adds finished background jobs' results and the messages the user sent during the
    /// turn (see InputQueue.TakeSteers) as one user message, so the next request sees
    /// them. Only call where a user message may follow: after a whole tool batch's
    /// results, or after the reply. The user stepping in also restarts the count of
    /// failed tool calls (a job's result doesn't count either way). Returns true when
    /// something was added.
    /// </summary>
    private static bool InjectSteers(Turn turn)
    {
        List<BackgroundJobs.Result> results = BackgroundJobs.TakeFinished();
        string steer = InputQueue.TakeSteers();
        if (results.Count == 0 && steer == null)
            return false;

        // Finished background jobs first, then what the user sent, in one message.
        ChatMessage message = new ChatMessage("user", null);
        StringBuilder text = new StringBuilder();
        foreach (BackgroundJobs.Result result in results)
        {
            string block = BackgroundJobs.ResultText(result);
            if (text.Length > 0)
                text.Append("\n\n");
            text.Append(block);
            if (result.Image != null) // at most one (see TakeFinished)
            {
                message.Image = result.Image;
                message.ImageMime = result.ImageMime;
            }
            turn.Sink.ToolOutput(block, result.ExitCode);
        }

        if (steer != null)
        {
            if (text.Length > 0)
                text.Append("\n\n");
            text.Append(steer);
            turn.ConsecutiveFailedToolCalls = 0;
            turn.Sink.UserMessage(steer);
        }

        message.Content = text.ToString();
        turn.Conversation.Add(message);
        return true;
    }

    /// <summary>
    /// Starts the call as a background job. Its result for now says so; the real one
    /// comes later (see InjectSteers). Over the mode's limit the call fails instead.
    /// </summary>
    private void StartBackgroundJob(ToolRegistry.ToolCall call, out string toolContent, out int exitCode)
    {
        int limit = config.Get(AppSettings.MaxBackgroundJobs);
        int number = BackgroundJobs.Start(registry.PrepareBackgroundCall(call.Name, call.Arguments), call.Name, limit);
        if (number == 0)
        {
            exitCode = -1;
            toolContent = ToolRegistry.FormatCommandResult(
                call.Name, "error: background job limit (" + limit + ") reached.", exitCode);
            return;
        }

        exitCode = 0;
        toolContent = ToolRegistry.FormatCommandResult(call.Name, BackgroundJobs.StartedText(number), exitCode);
    }

    /// <summary>Stop killed these jobs: their "started" results say so, in case the chat goes on.</summary>
    private static void MarkStoppedJobs(List<ChatMessage> conversation, List<int> numbers)
    {
        foreach (int number in numbers)
        {
            string started = BackgroundJobs.StartedText(number);
            for (int i = conversation.Count - 1; i >= 0; i--)
            {
                ChatMessage message = conversation[i];
                if (IsRole(message, "tool") && (message.Content ?? "").EndsWith(started))
                {
                    message.Content += BackgroundJobs.StoppedNote;
                    conversation[i] = message;
                    break;
                }
            }
        }
    }

    /// <summary>Records the assistant tool call, then approves and runs each call.</summary>
    private void RunToolCalls(Turn turn, LLMCompletionResponse response)
    {
        List<ChatMessage> conversation = turn.Conversation;
        TurnSettings settings = turn.Settings;
        StreamSink sink = turn.Sink;

        conversation.Add(new ChatMessage
        {
            Role = "assistant",
            // Keep any text the model sent alongside the calls so it stays in history.
            Content = response.Content ?? string.Empty,
            ToolCalls = response.ToolCalls
        });

        foreach (ToolRegistry.ToolCall call in response.ToolCalls)
        {
            int exitCode = 0;
            string toolContent = string.Empty;
            string toolImage = null;
            string toolImageMime = null;
            bool runTool = false;
            bool askUser = false;
            double? jevConfidence = null;

            if (Cancel.Requested)
            {
                // Stopped: skip this call; its result is filled in below.
            }
            else if (!settings.EnabledSet.Contains(call.Name))
            {
                exitCode = -1;
                toolContent = ToolRegistry.FormatCommandResult(
                    call.Name,
                    "error: tool '" + call.Name + "' is disabled by configuration.",
                    exitCode
                );
            }
            else if (settings.AutoApprovalSet.Contains(call.Name))
            {
                JevGateDecision decision = JevDecisionClient.Decide(
                    config,
                    call.Name,
                    call.Arguments,
                    registry.GetToolDescription(call.Name),
                    RecentMessagesForDecision(conversation));
                if (decision.Choice == JevGateChoice.Allow)
                {
                    if (settings.ShowJevConfidence)
                    {
                        sink.Notice(decision.Confidence.HasValue
                            ? "[" + call.Name + " auto allowed, confidence " + decision.Confidence.Value.ToString("0.00", CultureInfo.InvariantCulture) + "]"
                            : "[" + call.Name + " auto allowed]");
                    }
                    runTool = true;
                }
                else
                {
                    askUser = true;
                    if (settings.ShowJevConfidence)
                        jevConfidence = decision.Confidence;
                }
            }
            else if (settings.ApprovalSet.Contains(call.Name))
            {
                askUser = true;
            }
            else
            {
                runTool = true;
            }

            // Output-only: no one can approve. The call fails, and counts toward the failure limit.
            bool unapproved = askUser && settings.OutputOnly && !Cancel.Requested;
            if (unapproved)
            {
                askUser = false;
                exitCode = -1;
                toolContent = ToolRegistry.FormatCommandResult(
                    call.Name,
                    "error: tool '" + call.Name + "' requires approval, which is currently unavailable.",
                    exitCode);
                ChatOutput.WriteError("[" + call.Name + " requires approval; skipped]");
            }

            // The tool call block itself was already streamed (if not suppressed
            // for approval); the prompt that follows shows the call.
            if (askUser && !Cancel.Requested)
            {
                sink.BeginApproval();
                if (requestToolApproval(call.Name, call.Arguments, jevConfidence))
                    runTool = true;
                else
                {
                    exitCode = -1;
                    toolContent = ToolRegistry.FormatCommandResult(
                        call.Name,
                        "Tool execution was cancelled by the user.",
                        exitCode
                    );
                }
            }

            if (runTool && !Cancel.Requested)
            {
                if (registry.RunsInBackground(call.Name, call.Arguments))
                    StartBackgroundJob(call, out toolContent, out exitCode);
                else
                    registry.ExecuteToolCall(call.Name, call.Arguments, out toolContent, out exitCode, out toolImage, out toolImageMime);
            }

            // Every recorded call needs a result, or the API rejects the next request.
            if (Cancel.Requested)
            {
                exitCode = -1;
                toolContent = ToolRegistry.FormatCommandResult(
                    call.Name, "Tool execution was cancelled by the user.", exitCode);
                toolImage = null;
                toolImageMime = null;
            }

            ConsecutiveToolFailures.Record(
                ref turn.ConsecutiveFailedToolCalls, settings.MaxConsecutiveFailures, runTool || unapproved, exitCode);

            conversation.Add(new ChatMessage
            {
                Role = "tool",
                Content = toolContent,
                ToolCallId = call.Id,
                Image = toolImage,
                ImageMime = toolImageMime
            });

            sink.ToolOutput(toolContent, exitCode);
        }
    }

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
    /// Drops a trailing user message that got no reply (the turn was stopped or failed
    /// first). A summary message stays: it holds the earlier conversation. So does a
    /// summary riding on the dropped prompt's hidden context: it goes back as a summary
    /// message, which the next prompt takes (TakeTrailingSummary). Returns true when
    /// the conversation changed.
    /// </summary>
    private static bool DropUnansweredPrompt(List<ChatMessage> conversation)
    {
        int last = conversation.Count - 1;
        if (last < 0 || !IsRole(conversation[last], "user")
            || (conversation[last].Content ?? string.Empty).StartsWith(SummaryHeader, StringComparison.Ordinal))
            return false;

        string context = conversation[last].Context ?? string.Empty;
        conversation.RemoveAt(last);

        int end = context.StartsWith(SummaryHeader, StringComparison.Ordinal)
            ? context.IndexOf(SummaryEnd, StringComparison.Ordinal) : -1;
        if (end > 0)
            conversation.Add(new ChatMessage("user", context.Substring(0, end) + NextMessageHint));
        return true;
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
    /// not get smaller. ChatMessage is a struct, so the change is stored back.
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
        conversation[index] = message;
        savedChars = before - after;
        return true;
    }

    private static bool IsRole(ChatMessage message, string role)
    {
        return string.Equals(message.Role, role, StringComparison.OrdinalIgnoreCase);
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
            recent[0] = first;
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

    private static List<JevContextMessage> RecentMessagesForDecision(List<ChatMessage> conversation)
    {
        var selected = new List<JevContextMessage>();
        if (conversation == null || conversation.Count == 0)
            return selected;

        int start = conversation.Count - JevDecisionClient.RecentMessageCount;
        if (start < 0)
            start = 0;
        for (int i = start; i < conversation.Count; i++)
            selected.Add(ToJevContextMessage(conversation[i]));
        return selected;
    }

    private static JevContextMessage ToJevContextMessage(ChatMessage message)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrEmpty(message.Content))
            text.Append(message.Content);
        if (message.ToolCalls != null)
        {
            for (int i = 0; i < message.ToolCalls.Count; i++)
            {
                if (text.Length > 0)
                    text.Append('\n');
                text.Append(message.ToolCalls[i].Name ?? string.Empty);
                text.Append(' ');
                text.Append(message.ToolCalls[i].Arguments ?? string.Empty);
            }
        }

        return new JevContextMessage
        {
            Role = message.Role ?? string.Empty,
            Text = text.ToString()
        };
    }

    public void PublishStatusTokens(int characterCount)
    {
        if (Program.Pipe == null)
            return;

        Program.Pipe.PublishStatus(TokenEstimator.ApproximateTokens(characterCount));
    }

    /// <summary>
    /// Sum of message content, a flat estimate per image, and tool-call name/arguments (excludes base overhead).
    /// </summary>
    public static int GetConversationCharacterCount(List<ChatMessage> conversation)
    {
        int count = 0;
        if (conversation == null)
            return count;

        foreach (var msg in conversation)
            count += GetMessageCharacterCount(msg);

        return count;
    }

    private static int GetMessageCharacterCount(ChatMessage msg)
    {
        int count = 0;
        if (!string.IsNullOrEmpty(msg.Content))
            count += msg.Content.Length;
        if (!string.IsNullOrEmpty(msg.Context))
            count += msg.Context.Length;

        if (!string.IsNullOrEmpty(msg.Image))
            count += TokenEstimator.ImageCharEstimate;

        if (msg.ToolCalls != null)
        {
            foreach (var toolCall in msg.ToolCalls)
            {
                if (!string.IsNullOrEmpty(toolCall.Name))
                    count += toolCall.Name.Length;
                if (!string.IsNullOrEmpty(toolCall.Arguments))
                    count += toolCall.Arguments.Length;
            }
        }
        return count;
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

    /// <summary>
    /// Asks the model for a short title for a chat from its first exchange. The
    /// raw answer, or null when the request fails; see ChatTranscript.CleanModelTitle.
    /// </summary>
    public string GenerateTitle(string prompt, string reply)
    {
        const int excerpt = 1000;
        Func<string, string> cut = text =>
            text == null ? string.Empty : text.Length <= excerpt ? text : text.Substring(0, excerpt);

        List<ChatMessage> request = new List<ChatMessage>
        {
            new ChatMessage("user",
                "Write a short title (3 to 6 words) for a chat that begins with the exchange below. " +
                "Reply with the title only, no quotes or punctuation at the end.\n\n" +
                "User: " + cut(prompt) + "\n\nAssistant: " + cut(reply))
        };

        // No tools, silent sink, like the summary.
        LLMCompletionResponse response = SendMessages(request, new List<string>(), StreamSink.Silent);
        if (response.FinishReason == "request_failed")
            return null;
        return response.Content;
    }
}
}