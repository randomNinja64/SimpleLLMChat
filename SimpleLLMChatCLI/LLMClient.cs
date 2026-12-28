using SimpleLLMChatCLI.RAG;
using System;
using System.Collections.Generic;
using System.Globalization;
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
        this.requestToolApproval = requestToolApproval ?? CliApproval.Request;
    }

    public sealed class ChatMessage
    {
        public string Role;
        public string Content;

        /// <summary>
        /// Auto-RAG context retrieved for this user message, kept apart from what was
        /// typed: merged in only when the request is built, so replays and chat recall
        /// see the user's words alone. Null when nothing was retrieved.
        /// </summary>
        public string Context;
        internal string PromptContent => string.IsNullOrEmpty(Context)
            ? Content : AutoRagContext.MergeIntoPrompt(Context, Content);

        public string Image;
        public string ImageMime;
        public List<ToolRegistry.ToolCall> ToolCalls;
        internal Newtonsoft.Json.Linq.JArray ReasoningItems;
        public string ToolCallId;

        internal void RemoveImage()
        {
            Image = null;
            ImageMime = null;
            const string note = "[Image removed]";
            Content = string.IsNullOrEmpty(Content) ? note : Content + "\n" + note;
        }

        public ChatMessage()
        {
        }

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
        internal Newtonsoft.Json.Linq.JArray ReasoningItems;
        public string FinishReason;

        public LLMCompletionResponse(string content, List<ToolRegistry.ToolCall> toolCalls, string finishReason)
        {
            Content = content;
            ToolCalls = toolCalls ?? new List<ToolRegistry.ToolCall>();
            FinishReason = finishReason;
            ReasoningItems = null;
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

            PublishStatusTokens(PrepareContextAndCountChars(conversation));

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
            PublishStatusTokens(PrepareContextAndCountChars(conversation));

            sink.EndLine();
            if (InjectSteers(turn))
                continue;
            break;
        }

        // Encrypted reasoning is only needed between calls within this turn.
        // Never carry it into another mode, provider or saved transcript.
        foreach (var message in conversation)
            message.ReasoningItems = null;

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
            PublishStatusTokens(PrepareContextAndCountChars(conversation));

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
            turn.Sink.ToolOutput(block, result.ExitCode, result.Image);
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
    private ToolRegistry.ToolResult StartBackgroundJob(ToolRegistry.ToolCall call)
    {
        int limit = config.Get(AppSettings.MaxBackgroundJobs);
        int number = BackgroundJobs.Start(registry.PrepareBackgroundCall(call.Name, call.Arguments), call.Name, limit);
        if (number == 0)
            return ToolRegistry.ToolResult.Failed(call.Name, "error: background job limit (" + limit + ") reached.");
        return new ToolRegistry.ToolResult(call.Name, BackgroundJobs.StartedText(number), 0);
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
            ReasoningItems = response.ReasoningItems,
            ToolCalls = response.ToolCalls
        });

        foreach (ToolRegistry.ToolCall call in response.ToolCalls)
        {
            ToolRegistry.ToolResult result = null; // set on every path below
            bool runTool = false;
            bool askUser = false;
            double? jevConfidence = null;

            if (Cancel.Requested)
            {
                // Stopped: skip this call; its result is filled in below.
            }
            else if (!settings.EnabledSet.Contains(call.Name))
            {
                result = ToolRegistry.ToolResult.Failed(call.Name, "error: tool '" + call.Name + "' is disabled by configuration.");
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
                result = ToolRegistry.ToolResult.Failed(
                    call.Name, "error: tool '" + call.Name + "' requires approval, which is currently unavailable.");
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
                    result = ToolRegistry.ToolResult.Failed(call.Name, "Tool execution was cancelled by the user.");
            }

            if (runTool && !Cancel.Requested)
            {
                result = registry.RunsInBackground(call.Name, call.Arguments)
                    ? StartBackgroundJob(call)
                    : registry.ExecuteToolCall(call.Name, call.Arguments);
            }

            // Every recorded call needs a result, or the API rejects the next request.
            if (Cancel.Requested)
                result = ToolRegistry.ToolResult.Failed(call.Name, "Tool execution was cancelled by the user.");

            ConsecutiveToolFailures.Record(
                ref turn.ConsecutiveFailedToolCalls, settings.MaxConsecutiveFailures, runTool || unapproved, result.ExitCode);

            conversation.Add(new ChatMessage
            {
                Role = "tool",
                Content = result.Content,
                ToolCallId = call.Id,
                Image = result.Image,
                ImageMime = result.ImageMime
            });

            sink.ToolOutput(result.Content, result.ExitCode, result.Image);
        }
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

    internal static bool IsRole(ChatMessage message, string role)
    {
        return string.Equals(message.Role, role, StringComparison.OrdinalIgnoreCase);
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
    /// Apply the image limit and estimate the full request size, including base overhead.
    /// </summary>
    public int PrepareContextAndCountChars(List<ChatMessage> conversation)
    {
        int count = GetBaseCharacterOverhead();
        if (conversation == null)
            return count;

        // The GUI already has its preview. Release older images before compaction and saving.
        int limit = config.Get(AppSettings.MaxContextImages);
        int images = 0;
        for (int i = conversation.Count - 1; i >= 0; i--)
        {
            ChatMessage msg = conversation[i];
            if (limit > 0 && !string.IsNullOrEmpty(msg.Image) && ++images > limit)
                msg.RemoveImage();

            count += GetMessageCharacterCount(msg);
        }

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
        LLMCompletionResponse response = SendMessages(request, new List<string>(), StreamSink.Silent,
            includeContextInjections: false);
        if (response.FinishReason == "request_failed")
            return null;
        return response.Content;
    }
}
}
