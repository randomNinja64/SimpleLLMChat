using Newtonsoft.Json.Linq;
using SimpleLLMChatCLI;
using SimpleLLMChatCLI.RAG;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Packaged CLI: what the chat pipe carries to the GUI.</summary>
    internal static class PipeTests
    {
        public static void Run()
        {
            TestRunner.Run("cli.status_ready", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.pipe_text_omits_you_prompt", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("dialogue:\nYou: from-model");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("hello");
                        TestAssert.True(Program.WaitStdoutContains(cli, "from-model", 20000), "reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        // The terminal gets the prompt; the pipe only the model's own "You:".
                        TestAssert.True(cli.Stdout.StartsWith("You: ", StringComparison.Ordinal), "prompt on stdout");
                        string chat = probe.ChatText();
                        TestAssert.Contains(chat, "dialogue:\nYou: from-model", "model line on pipe");
                        TestAssert.Equal(
                            chat.IndexOf("You:", StringComparison.Ordinal),
                            chat.LastIndexOf("You:", StringComparison.Ordinal),
                            "no prompt on pipe");
                    }
                }
            });

            TestRunner.Run("cli.pipe_tool_blocks_and_no_approval_prompt", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    // First call runs unprompted, second needs approval.
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_pipe_block",
                        "{\"command\":\"echo PIPE_BLOCK_OK\"}");
                    server.EnqueueContent("pipe-block-final");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        TestAssert.True(Program.WaitStdoutContains(cli, "pipe-block-final", 20000), "final");

                        // Now require approval and run it again.
                        server.EnqueueToolCall(
                            "run_shell_command",
                            "call_pipe_approve",
                            "{\"command\":\"echo PIPE_APPROVE_OK\"}");
                        server.EnqueueContent("pipe-approve-final");
                        Program.AppendCliIni(ws.Path, "\r\ntoolsrequiringapproval=run_shell_command\r\n");
                        cli.WriteLine("/reload");
                        cli.WriteLine("again please");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval on pipe");
                        TestAssert.True(Program.WaitStdoutContains(cli, "Approve? (Y/N): ", 5000), "prompt on stdout");
                        cli.WriteLine("Y");
                        TestAssert.True(Program.WaitStdoutContains(cli, "pipe-approve-final", 20000), "approved final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        // Terminal keeps the tags.
                        TestAssert.Contains(cli.Stdout, "[tool call] run_shell_command", "stdout tool call tag");
                        TestAssert.Contains(cli.Stdout, "[/tool output]", "stdout tool output tag");

                        // Pipe carries blocks as events and neither tags nor prompts as text.
                        string events = probe.ChatEvents();
                        TestLog.Detail("chat events:" + events);
                        TestAssert.Contains(events, "\nblock ToolCall run_shell_command\ntext {\"command\":\"echo PIPE_BLOCK_OK\"}", "tool call block");
                        TestAssert.Contains(events, "\nblock ToolOutput \ntext ", "tool output block");
                        TestAssert.Contains(events, "\nendblock\n", "block end");
                        string chat = probe.ChatText();
                        TestAssert.ContainsIgnoreCase(chat, "PIPE_APPROVE_OK", "approved tool output on pipe");
                        TestAssert.Contains(chat, "Run tool: run_shell_command", "approval message on pipe");
                        TestAssert.True(chat.IndexOf("Approve?", StringComparison.Ordinal) < 0, "no approval prompt on pipe");
                        TestAssert.True(chat.IndexOf("[tool", StringComparison.Ordinal) < 0, "no open tags on pipe");
                        TestAssert.True(chat.IndexOf("[/tool", StringComparison.Ordinal) < 0, "no close tags on pipe");
                    }
                }
            });

            TestRunner.Run("cli.pipe_inline_think_block", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    // 16-char stream chunks: "<think>pondering" then "</think>answer".
                    server.EnqueueContent("<think>pondering</think>answer");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("hello");
                        TestAssert.True(Program.WaitStdoutContains(cli, "answer", 20000), "reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        TestAssert.Contains(cli.Stdout, "<think>pondering</think>answer", "stdout unchanged");
                        string events = probe.ChatEvents();
                        TestLog.Detail("chat events:" + events);
                        TestAssert.Contains(events, "\nblock Thinking \ntext pondering\nendblock\ntext answer", "thinking block");
                    }
                }
            });

            TestRunner.Run("cli.pipe_reasoning_field_block", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueReasoningThenContent("mulling it over", "reasoned-answer");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--no-banners", ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("hello");
                        TestAssert.True(Program.WaitStdoutContains(cli, "reasoned-answer", 20000), "reply");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");

                        TestAssert.Contains(
                            cli.Stdout.Replace("\r\n", "\n"),
                            "[thinking]\nmulling it over\n[/thinking]\n",
                            "stdout tags");
                        string events = probe.ChatEvents();
                        TestLog.Detail("chat events:" + events);
                        TestAssert.Contains(
                            events, "\nblock Thinking \ntext mulling it over\\n\nendblock\ntext ", "thinking block");
                        string chat = probe.ChatText();
                        TestAssert.Contains(chat, "reasoned-answer", "answer on pipe");
                        TestAssert.True(chat.IndexOf("thinking]", StringComparison.Ordinal) < 0, "no tags on pipe");
                    }
                }
            });
        }
    }
}
