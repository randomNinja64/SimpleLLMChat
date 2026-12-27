using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Packaged CLI: token counting, compaction, and context injection.</summary>
    internal static class ContextTests
    {
        public static void Run()
        {
            TestRunner.Run("cli.summary_failure_drops_old_messages", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueContent("second-reply");
                    server.EnqueueApiError("summary-down");
                    server.EnqueueContent("after-trim");
                    // Window 200 tokens: summarize at 540 chars (25-char system prompt included).
                    // Turn 2 stays under it (~396); the long third prompt goes over (~620).
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 200);
                    string oldMarker = new string('A', 300);
                    string keptMarker = new string('B', 60);
                    string thirdPrompt = "please trim " + new string('C', 200);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine(oldMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "first-reply", 20000), "first reply");

                        cli.WriteLine(keptMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-reply", 20000), "second reply");

                        cli.WriteLine(thirdPrompt);
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-trim", 20000), "follow-up");
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Compaction failed - dropped older messages]", 5000), "dropped note");
                        TestAssert.True(
                            cli.Stdout.IndexOf("current turn still exceeds", StringComparison.Ordinal) < 0,
                            "current turn fits");

                        int tokens = 0;
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(5000);
                        while (DateTime.UtcNow < deadline)
                        {
                            tokens = probe.LastTokens();
                            if (tokens > 0 && tokens < 180)
                                break;
                            System.Threading.Thread.Sleep(25);
                        }
                        TestAssert.True(tokens > 0 && tokens < 180, "tokens under window tokens=" + tokens);
                        TestAssert.True(server.LastBody.IndexOf(oldMarker, StringComparison.Ordinal) < 0, "old history omitted");
                        TestAssert.Contains(server.LastBody, keptMarker, "previous turn kept");
                        TestAssert.Contains(server.LastBody, "please trim", "new message kept");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.summary_keeps_recent_messages", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueContent("second-reply");
                    server.EnqueueContent("SUMMARY-TEXT");
                    server.EnqueueContent("after-summary");
                    // Window 1000 tokens: summarize at 2700 chars, keep the last 300 chars.
                    // Turn 2 stays under (~2656 with the system prompt); turn 3 goes over (~2748).
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 1000);
                    string oldMarker = new string('A', 2420);
                    string keptMarker = "KEEP-" + new string('B', 195);
                    // With the kept turn, still within the 300-char keep budget.
                    string thirdPrompt = "third question " + new string('C', 65);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine(oldMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "first-reply", 20000), "first reply");

                        cli.WriteLine(keptMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-reply", 20000), "second reply");

                        cli.WriteLine(thirdPrompt);
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-summary", 20000), "reply after summary");
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Conversation compacted - continuing...]", 5000), "summarized note");
                        TestAssert.Equal(4, server.ChatBodies.Count, "one summary request");

                        string summaryRequest = server.ChatBodies[2];
                        TestAssert.Contains(summaryRequest, oldMarker, "old turn summarized");
                        TestAssert.True(summaryRequest.IndexOf("KEEP-", StringComparison.Ordinal) < 0, "kept turn not summarized");

                        string last = server.LastBody;
                        TestAssert.True(last.IndexOf(oldMarker, StringComparison.Ordinal) < 0, "old turn replaced");
                        TestAssert.Contains(last, "[End of summary", "summary merged into kept user message");
                        TestAssert.Contains(last, keptMarker, "kept user message verbatim");
                        TestAssert.Contains(last, "second-reply", "kept reply");
                        TestAssert.Contains(last, "third question", "new message");
                        int summaryAt = last.IndexOf("SUMMARY-TEXT", StringComparison.Ordinal);
                        TestAssert.True(summaryAt >= 0 && summaryAt < last.IndexOf(keptMarker, StringComparison.Ordinal),
                            "summary ahead of kept messages");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            // Compaction runs with the new prompt already in the conversation, so a large
            // prompt counts toward the window; the prompt itself is never summarized.
            TestRunner.Run("cli.auto_compaction_counts_and_keeps_new_prompt", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueContent("SUMMARY-TEXT");
                    server.EnqueueHttpError(401, "{\"error\":{\"message\":\"turn-failed\"}}");
                    server.EnqueueContent("after-retry");
                    // Window 1000 tokens: summarize at 2700 chars, keep the last 300 chars.
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 1000);
                    string oldMarker = "OLD-" + new string('A', 1496);
                    // Under the trigger before it is added, over it after; larger than the keep budget.
                    string bigPrompt = "BIG-" + new string('B', 1196);
                    string work = Directory.CreateDirectory(Path.Combine(ws.Path, "work")).FullName;
                    File.WriteAllText(Path.Combine(work, "AGENTS.md"), "chat-only instructions");

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        work))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine(oldMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "first-reply", 20000), "first reply");

                        cli.WriteLine(bigPrompt);
                        TestAssert.True(Program.WaitStdoutContains(cli, "Request to LLM Failed (HTTP 401", 20000), "turn failed");
                        TestAssert.Contains(cli.Stdout, "[Conversation compacted - continuing...]", "compacted for the new prompt");

                        string summaryRequest = server.ChatBodies[1];
                        TestAssert.Contains(Program.SystemPromptOf(server.ChatBodies[0]), "chat-only instructions",
                            "ordinary chat includes instructions without tools");
                        TestAssert.Equal("You are a test assistant.", Program.SystemPromptOf(summaryRequest),
                            "summary uses the base prompt");
                        TestAssert.Contains(summaryRequest, "OLD-", "old turn summarized");
                        TestAssert.True(summaryRequest.IndexOf("BIG-", StringComparison.Ordinal) < 0, "new prompt not summarized");

                        JArray failed = (JArray)JObject.Parse(server.ChatBodies[2])["messages"];
                        string failedPrompt = (string)failed[failed.Count - 1]["content"];
                        TestAssert.Contains(failedPrompt, bigPrompt, "new prompt sent verbatim");
                        TestAssert.True(failedPrompt.IndexOf("SUMMARY-TEXT", StringComparison.Ordinal) >= 0
                            && failedPrompt.IndexOf("SUMMARY-TEXT", StringComparison.Ordinal)
                                < failedPrompt.IndexOf(bigPrompt, StringComparison.Ordinal),
                            "summary ahead of the prompt");
                        TestAssert.True(server.ChatBodies[2].IndexOf("OLD-", StringComparison.Ordinal) < 0, "old turn replaced");

                        // The failed prompt is dropped; the summary it carried is not.
                        cli.WriteLine("again");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-retry", 20000), "next turn works");
                        TestAssert.Equal(4, server.ChatBodies.Count, "one summary request");
                        string last = server.LastBody;
                        TestAssert.Contains(last, "SUMMARY-TEXT", "summary kept after the failed turn");
                        TestAssert.True(last.IndexOf("BIG-", StringComparison.Ordinal) < 0, "failed prompt dropped");
                        TestAssert.True(last.IndexOf("OLD-", StringComparison.Ordinal) < 0, "old turn stays replaced");
                        JArray sent = (JArray)JObject.Parse(last)["messages"];
                        for (int i = 1; i < sent.Count; i++)
                            TestAssert.True((string)sent[i]["role"] != "user" || (string)sent[i - 1]["role"] != "user",
                                "no two user messages in a row");
                        TestAssert.Contains((string)sent[sent.Count - 1]["content"], "again", "new prompt last");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.auto_compaction_summarizes_long_single_prompt_turn", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    // One prompt, then tool calls whose arguments can't be cleared. The tool
                    // is disabled, so each result is a short fixed error (~108 chars).
                    // Window 2000 tokens: summarize at 5400 chars, keep the last 600.
                    // After call_b (~5100) it is under; call_c (~425) takes it over and fits the keep budget.
                    string bigA = "AAA-" + new string('a', 2377);
                    string bigB = "BBB-" + new string('b', 2377);
                    string tailC = "CCC-" + new string('c', 277);
                    server.EnqueueToolCall("run_shell_command", "call_a", "{\"command\":\"echo " + bigA + "\"}");
                    server.EnqueueToolCall("run_shell_command", "call_b", "{\"command\":\"echo " + bigB + "\"}");
                    server.EnqueueToolCall("run_shell_command", "call_c", "{\"command\":\"echo " + tailC + "\"}");
                    server.EnqueueContent("SUMMARY-TEXT");
                    server.EnqueueContent("final-reply");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 2000);
                    const string prompt = "start the long task";

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine(prompt);
                        TestAssert.True(Program.WaitStdoutContains(cli, "final-reply", 20000), "turn finished");
                        TestAssert.Contains(cli.Stdout, "[Conversation compacted - continuing...]", "compacted mid-turn");
                        TestAssert.True(cli.Stdout.IndexOf("Compaction failed", StringComparison.Ordinal) < 0, "no failure");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(5, bodies.Count, "three tool rounds, one summary, one final request");
                        TestAssert.Contains(bodies[3], "AAA-", "turn's work summarized");
                        TestAssert.Contains(bodies[3], "BBB-", "turn's work summarized (b)");

                        JArray sent = (JArray)JObject.Parse(bodies[4])["messages"];
                        TestAssert.Equal(4, sent.Count, "system, prompt, kept call, kept result");
                        TestAssert.Equal("user", (string)sent[1]["role"], "prompt first");
                        string sentPrompt = (string)sent[1]["content"];
                        TestAssert.Contains(sentPrompt, prompt, "prompt sent verbatim");
                        TestAssert.True(sentPrompt.IndexOf("SUMMARY-TEXT", StringComparison.Ordinal) >= 0
                            && sentPrompt.IndexOf("SUMMARY-TEXT", StringComparison.Ordinal)
                                < sentPrompt.IndexOf(prompt, StringComparison.Ordinal),
                            "summary ahead of the prompt");
                        TestAssert.Equal("assistant", (string)sent[2]["role"], "kept call");
                        TestAssert.Equal("tool", (string)sent[3]["role"], "kept result");
                        TestAssert.Contains(bodies[4], "CCC-", "latest call kept verbatim");
                        TestAssert.True(bodies[4].IndexOf("AAA-", StringComparison.Ordinal) < 0, "older call replaced");
                        TestAssert.True(bodies[4].IndexOf("BBB-", StringComparison.Ordinal) < 0, "older call replaced (b)");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.compact_command", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-reply");
                    server.EnqueueApiError("compact-down");
                    server.EnqueueContent("COMPACT-SUMMARY");
                    server.EnqueueContent("after-compact");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string oldMarker = "OLD-MARKER-" + new string('A', 50);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");

                        cli.WriteLine("/compact");
                        cli.WriteLine(oldMarker);
                        TestAssert.True(Program.WaitStdoutContains(cli, "first-reply", 20000), "first reply");
                        TestAssert.Equal(1, server.ChatBodies.Count, "no request for an empty chat");

                        cli.WriteLine("/compact");
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Compaction failed]", 20000), "failure note");

                        cli.WriteLine("/compact");
                        TestAssert.True(Program.WaitStdoutContains(cli, "[Conversation compacted]", 20000), "summarized note");
                        TestAssert.True(cli.Stdout.IndexOf("COMPACT-SUMMARY", StringComparison.Ordinal) < 0, "summary not shown");
                        TestAssert.Contains(server.LastBody, oldMarker, "failed compaction kept history");

                        cli.WriteLine("next question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-compact", 20000), "reply after compaction");
                        TestAssert.Contains(server.LastBody, "COMPACT-SUMMARY", "summary sent");
                        TestAssert.True(server.LastBody.IndexOf(oldMarker, StringComparison.Ordinal) < 0, "old history replaced");

                        // Nothing was kept, so the summary rides on the next prompt
                        // instead of being a user message of its own.
                        JArray sent = (JArray)JObject.Parse(server.LastBody)["messages"];
                        JToken lastSent = sent[sent.Count - 1];
                        TestAssert.Equal("user", (string)lastSent["role"], "prompt last");
                        string prompt = (string)lastSent["content"];
                        TestAssert.Contains(prompt, "COMPACT-SUMMARY", "summary merged into the prompt");
                        TestAssert.Contains(prompt, "next question", "prompt text kept");
                        TestAssert.True(prompt.IndexOf("COMPACT-SUMMARY", StringComparison.Ordinal)
                            < prompt.IndexOf("next question", StringComparison.Ordinal), "summary ahead of the prompt");
                        for (int i = 1; i < sent.Count; i++)
                            TestAssert.True((string)sent[i]["role"] != "user" || (string)sent[i - 1]["role"] != "user",
                                "no two user messages in a row");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            // The injector's output is taken once per chat so the system prompt (the start
            // of every request) stays byte-identical and the provider's prompt cache holds.
            TestRunner.Run("cli.context_injection_once_per_chat", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("reply-one");
                    server.EnqueueContent("reply-two");
                    server.EnqueueContent("reply-three");
                    Program.WriteCounterInjectorPackage(ws);
                    string work = Directory.CreateDirectory(Path.Combine(ws.Path, "work")).FullName;
                    File.WriteAllText(Path.Combine(ws.Path, "CLAUDE.md"), "parent instructions");
                    string instructions = Path.Combine(work, "AGENTS.md");
                    File.WriteAllText(instructions, "initial project instructions");
                    File.WriteAllText(Path.Combine(work, "CLAUDE.md"), "ignored fallback");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "snap_noop", "");

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        work))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");

                        cli.WriteLine("first question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-one", 20000), "first reply");
                        TestAssert.True(Program.WaitForPrompt(cli, 20000), "prompt after the first turn");
                        File.WriteAllText(instructions, "updated project instructions");
                        cli.WriteLine("second question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-two", 20000), "second reply");
                        TestAssert.True(Program.WaitForPrompt(cli, 20000), "prompt after the second turn");

                        List<string> bodies = server.ChatBodies;
                        TestAssert.Equal(2, bodies.Count, "two requests");
                        string sys1 = Program.SystemPromptOf(bodies[0]);
                        string sys2 = Program.SystemPromptOf(bodies[1]);
                        TestAssert.Contains(sys1, "SNAP-", "injection in the system prompt");
                        TestAssert.Contains(sys1, "initial project instructions", "workspace instructions");
                        TestAssert.Contains(sys1, "parent instructions\n\n-- " + instructions, "parent before workspace");
                        TestAssert.True(!sys1.Contains("ignored fallback"), "AGENTS.md takes precedence");
                        TestAssert.Equal(sys1, sys2, "system prompt identical across turns");
                        TestAssert.Equal("You are a test assistant.", Program.SystemPromptOf(server.TitleBodies[0]),
                            "title excludes project instructions and tool injectors");

                        cli.WriteLine("/clear");
                        cli.WriteLine("third question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reply-three", 20000), "third reply");
                        string sys3 = Program.SystemPromptOf(server.ChatBodies[2]);
                        TestAssert.Contains(sys3, "SNAP-", "injection after /clear");
                        TestAssert.True(sys3 != sys1, "new chat takes a fresh snapshot");
                        TestAssert.Contains(sys3, "updated project instructions", "reload instructions after /clear");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.compact_clears_old_tool_output", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("after-clear");
                    // ~1,300 tokens in a 2,000-token window; clearing the old output gets under 60%.
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 2000);
                    string oldOutput = "OLD-TOOL-" + new string('A', 2400);
                    string turnOutput = "TURN-TOOL-" + new string('B', 1200);
                    string chatPath = Path.Combine(ws.Path, "tools-chat.json");
                    Program.WriteToolChat(chatPath, ws.Path, oldOutput, turnOutput);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine("/load \"" + chatPath + "\"");
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-answer", 10000), "replayed");

                        cli.WriteLine("/compact");
                        TestAssert.True(Program.WaitTokensBelow(probe, 700, 10000), "token counter dropped");

                        // Under 60% with nothing left before the latest user message: no-op.
                        cli.WriteLine("/compact");

                        cli.WriteLine("next question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-clear", 20000), "reply");
                        TestAssert.Equal(1, server.ChatBodies.Count, "no summary request");
                        TestAssert.True(cli.Stdout.IndexOf("[Compacting", StringComparison.Ordinal) < 0, "no summary note");
                        string clearedNote = "[Conversation compacted]";
                        int firstNote = cli.Stdout.IndexOf(clearedNote, StringComparison.Ordinal);
                        TestAssert.True(firstNote >= 0, "cleared note");
                        TestAssert.True(cli.Stdout.IndexOf(clearedNote, firstNote + 1, StringComparison.Ordinal) > firstNote,
                            "note for the already-compact compact");
                        string body = server.LastBody;
                        TestAssert.True(body.IndexOf("OLD-TOOL-", StringComparison.Ordinal) < 0, "old output cleared");
                        TestAssert.Contains(body, "[Output cleared to save context]", "placeholder sent");
                        TestAssert.Contains(body, "Exit Code: 0", "result header kept");
                        TestAssert.Contains(body, "old_call", "old tool call kept");
                        TestAssert.Contains(body, "TURN-TOOL-", "latest turn's output kept");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.auto_compaction_clears_tool_output_first", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("after-auto-clear");
                    // ~1,270 tokens in a 1,300-token window: over the 90% trigger.
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "", null, null, null, null, null, 1300);
                    string oldOutput = "OLD-TOOL-" + new string('A', 3300);
                    string turnOutput = "TURN-TOOL-" + new string('B', 300);
                    string chatPath = Path.Combine(ws.Path, "tools-chat.json");
                    Program.WriteToolChat(chatPath, ws.Path, oldOutput, turnOutput);

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "startup ready");
                        cli.WriteLine("/load \"" + chatPath + "\"");
                        TestAssert.True(Program.WaitStdoutContains(cli, "second-answer", 10000), "replayed");

                        cli.WriteLine("next question");
                        TestAssert.True(Program.WaitStdoutContains(cli, "after-auto-clear", 20000), "reply");
                        TestAssert.True(cli.Stdout.IndexOf("compacting", StringComparison.Ordinal) < 0, "no summary note");
                        TestAssert.Contains(cli.Stdout, "[Conversation compacted - continuing...]", "cleared note");
                        TestAssert.Equal(1, server.ChatBodies.Count, "no summary request");
                        string body = server.LastBody;
                        TestAssert.True(body.IndexOf("OLD-TOOL-", StringComparison.Ordinal) < 0, "old output cleared");
                        TestAssert.Contains(body, "TURN-TOOL-", "stops once enough is freed");
                        TestAssert.Contains(body, "old_call", "tool calls kept");
                        TestAssert.Contains(body, "next question", "new message kept");

                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            foreach (bool unlimited in new[] { false, true })
            {
                TestRunner.Run(unlimited ? "cli.image_limit_unlimited" : "cli.image_limit_default", () =>
                {
                    using (FakeOpenAiServer server = new FakeOpenAiServer())
                    using (TempWorkspace ws = Program.PackageCliWorkspace())
                    {
                        server.StreamDelayMs = 0;
                        Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                        if (unlimited)
                            Program.SetSystemIniValue(ws.Path, "maxcontextimages=0");
                        using (CliProcess cli = new CliProcess(Program.CliExe(ws), "--no-banners", ws.Path))
                        using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                        {
                            probe.Start();
                            TestAssert.True(probe.WaitForReady(15000), "ready");
                            for (int i = 1; i <= 5; i++)
                            {
                                string path = Path.Combine(ws.Path, "shot" + i + ".png");
                                File.WriteAllBytes(path, new byte[] { (byte)i });
                                server.EnqueueContent("seen-" + i);
                                cli.WriteLine("/image \"" + path + "\" frame-" + i);
                                TestAssert.True(Program.WaitStdoutContains(cli, "seen-" + i, 20000), "reply");
                            }
                            string body = server.ChatBodies[4];
                            TestAssert.Contains(body, "frame-1", "old prompt retained");
                            string savedPath = Path.Combine(ws.Path, "images.json");
                            cli.WriteLine("/save \"" + savedPath + "\"");
                            var saved = Program.WaitForSavedChat(savedPath)["messages"];
                            TestAssert.True(unlimited == body.Contains("base64,AQ=="), "oldest image in request");
                            TestAssert.True(unlimited == (saved[0]["image"] != null), "oldest image in save");
                            for (int i = unlimited ? 1 : 2; i <= 5; i++)
                            {
                                string image = Convert.ToBase64String(new byte[] { (byte)i });
                                TestAssert.Contains(body, "base64," + image, "recent image " + i);
                                TestAssert.Equal(image, (string)saved[(i - 1) * 2]["image"], "saved image " + i);
                            }
                            int expected = (unlimited ? 5 : 4) * TokenEstimator.ImageTokenEstimate;
                            int tokens = probe.LastTokens();
                            TestAssert.True(tokens >= expected && tokens <= expected + 500, "image token count: " + tokens);
                            cli.WriteLine("/exit");
                            TestAssert.True(cli.WaitForExit(10000), "exit");
                        }
                    }
                });
            }

            TestRunner.Run("cli.image_counts_toward_tokens", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("seen");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    // Big enough that its base64 length would read as far more than the flat estimate.
                    byte[] blob = new byte[60000];
                    for (int i = 0; i < blob.Length; i++)
                        blob[i] = (byte)(i % 256);
                    string imagePath = Path.Combine(ws.Path, "shot.png");
                    File.WriteAllBytes(imagePath, blob);
                    int minTokens = TokenEstimator.ImageTokenEstimate;
                    int maxTokens = TokenEstimator.ImageTokenEstimate + 500;

                    using (CliProcess cli = new CliProcess(
                        Program.CliExe(ws),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/image \"" + imagePath + "\" see");
                        TestAssert.True(Program.WaitStdoutContains(cli, "seen", 20000), "reply");

                        int tokens = 0;
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(5000);
                        while (DateTime.UtcNow < deadline)
                        {
                            tokens = probe.LastTokens();
                            if (tokens >= minTokens)
                                break;
                            System.Threading.Thread.Sleep(25);
                        }
                        TestAssert.True(tokens >= minTokens, "image counted tokens=" + tokens + " min=" + minTokens);
                        TestAssert.True(tokens <= maxTokens, "image not counted by size tokens=" + tokens + " max=" + maxTokens);
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });
        }
    }
}
