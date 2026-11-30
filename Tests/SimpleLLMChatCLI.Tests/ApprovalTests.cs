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
    /// <summary>Packaged CLI: tool approval, manual and automatic.</summary>
    internal static class ApprovalTests
    {
        public static void Run()
        {
            TestRunner.Run("cli.approval_denied_output_only", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_deny_o",
                        "{\"command\":\"echo SHOULD_NOT_RUN\"}");
                    server.EnqueueContent("WORKED_AROUND");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "run_shell_command");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "-o --no-banners please run a command",
                        ws.Path, null, 20000);
                    TestAssert.Contains(r.Stderr, "run_shell_command requires approval; skipped", "noted on stderr");
                    TestAssert.Contains(r.Stdout, "WORKED_AROUND", "the model carries on");
                    TestAssert.True(r.Stdout.IndexOf("SHOULD_NOT_RUN", StringComparison.Ordinal) < 0, "no echo");
                    TestAssert.Contains(server.ChatBodies[server.ChatBodies.Count - 1], "requires approval, which is currently unavailable", "the model is told");
                }
            });

            TestRunner.Run("cli.approval_denied_output_only_limit", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    // The default limit is 10 failed calls in a row.
                    for (int i = 0; i < 10; i++)
                        server.EnqueueToolCall("run_shell_command", "call_deny_" + i, "{\"command\":\"echo SHOULD_NOT_RUN\"}");
                    server.EnqueueContent("NOT_REACHED");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "run_shell_command");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "-o --no-banners keep trying",
                        ws.Path, null, 20000);
                    TestAssert.Contains(r.Stdout + r.Stderr, "Stopped: 10 consecutive tool calls failed", "stopped by the limit");
                    TestAssert.True((r.Stdout + r.Stderr).IndexOf("NOT_REACHED", StringComparison.Ordinal) < 0, "no further request");
                }
            });

            TestRunner.Run("cli.status_approval_deny", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_deny",
                        "{\"command\":\"echo APPROVAL_DENY_MARKER\"}");
                    server.EnqueueContent("deny-final-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "run_shell_command");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");
                        TestAssert.Equal("run_shell_command", tool, "tool");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "deny-final-ok", 20000), "final");
                        string outText = cli.Stdout;
                        TestAssert.ContainsIgnoreCase(outText, "cancelled by the user", "cancelled");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.approval_keeps_queued_command", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_queued",
                        "{\"command\":\"echo QUEUED_MARKER\"}");
                    server.EnqueueContent("queued-final-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "run_shell_command");
                    string mdPath = Path.Combine(ws.Path, "queued.json");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");
                        // A command lands on stdin ahead of the answer, as when the
                        // GUI's Save Chat is clicked mid-turn.
                        cli.WriteLine("/save \"" + mdPath + "\"");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "queued-final-ok", 20000), "final");
                        TestAssert.True(
                            cli.Stdout.IndexOf("Please enter Y or N", StringComparison.Ordinal) < 0,
                            "command not read as an answer");

                        string md = "";
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(10000);
                        while (DateTime.UtcNow < deadline)
                        {
                            if (File.Exists(mdPath))
                            {
                                md = File.ReadAllText(mdPath, Encoding.UTF8);
                                if (md.IndexOf("queued-final-ok", StringComparison.Ordinal) >= 0)
                                    break;
                            }
                            System.Threading.Thread.Sleep(50);
                        }
                        TestAssert.Contains(md, "queued-final-ok", "save ran after the turn");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.status_approval_allow", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_allow",
                        "{\"command\":\"echo APPROVAL_ALLOW_OK\"}");
                    server.EnqueueContent("allow-final-ok");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "run_shell_command");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");
                        TestAssert.Equal("run_shell_command", tool, "tool");
                        cli.WriteLine("Y");
                        TestAssert.True(Program.WaitStdoutContains(cli, "allow-final-ok", 25000), "final");
                        string allowOut = cli.Stdout;
                        TestAssert.Contains(allowOut, "[tool output]", "tool output");
                        TestAssert.ContainsIgnoreCase(allowOut, "APPROVAL_ALLOW_OK", "echo");
                        TestAssert.True(
                            allowOut.IndexOf("cancelled by the user", StringComparison.OrdinalIgnoreCase) < 0,
                            "not cancelled");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.per_tool_auto_approval_allow", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    server.SystemOneChoice = "allow";
                    server.SystemOneConfidence = 0.91;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_per_tool_auto",
                        "{\"command\":\"echo PER_TOOL_AUTO_OK\"}");
                    server.EnqueueContent("per-tool-auto-final");
                    // Also on the manual list: the per-tool Auto choice wins.
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "run_shell_command",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "");

                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners please run the command",
                        ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "[run_shell_command auto allowed, confidence 0.91]", "auto line");
                    TestAssert.ContainsIgnoreCase(r.Stdout, "PER_TOOL_AUTO_OK", "echo");
                    TestAssert.True(r.Stdout.IndexOf("Approve? (Y/N):", StringComparison.Ordinal) < 0, "no prompt");
                    TestAssert.True(server.SystemOneRequestCount >= 1, "systemone called");
                }
            });

            TestRunner.Run("cli.auto_approval_allow", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    server.SystemOneChoice = "allow";
                    server.SystemOneConfidence = 0.91;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_auto_allow",
                        "{\"command\":\"echo AUTO_ALLOW_OK\"}");
                    server.EnqueueContent("auto-allow-final");
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "");

                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners please run the command",
                        ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "[run_shell_command auto allowed, confidence 0.91]", "auto line");
                    TestAssert.ContainsIgnoreCase(r.Stdout, "AUTO_ALLOW_OK", "echo");
                    TestAssert.True(r.Stdout.IndexOf("Approve? (Y/N):", StringComparison.Ordinal) < 0, "no prompt");
                    TestAssert.True(server.SystemOneRequestCount >= 1, "systemone called");
                    TestAssert.Equal("Bearer jev-secret", server.SystemOneAuthorization, "bearer");
                    TestAssert.True(
                        server.SystemOneBody != null && server.SystemOneBody.IndexOf("\"model\"", StringComparison.Ordinal) < 0,
                        "model omitted");
                    TestAssert.Contains(server.SystemOneBody, "run_shell_command", "tool in state");
                }
            });

            TestRunner.Run("cli.auto_approval_allow_hides_confidence", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    server.SystemOneChoice = "allow";
                    server.SystemOneConfidence = 0.91;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_auto_allow_hide",
                        "{\"command\":\"echo AUTO_ALLOW_HIDE\"}");
                    server.EnqueueContent("auto-allow-hide-final");
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "",
                        false);

                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners please run the command",
                        ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.True(
                        r.Stdout.IndexOf("auto allowed", StringComparison.Ordinal) < 0,
                        "no auto line");
                    TestAssert.ContainsIgnoreCase(r.Stdout, "AUTO_ALLOW_HIDE", "echo");
                }
            });

            TestRunner.Run("cli.auto_approval_confirm", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.SystemOneChoice = "confirm";
                    server.SystemOneConfidence = 0.42;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_auto_confirm",
                        "{\"command\":\"echo AUTO_CONFIRM_SKIP\"}");
                    server.EnqueueContent("auto-confirm-final");
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "jev-latest");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args, pipeConfidence;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out pipeConfidence), "approval");
                        TestAssert.Equal("run_shell_command", tool, "tool");
                        TestAssert.Equal("0.42", pipeConfidence, "pipe confidence");
                        TestAssert.True(Program.WaitStdoutContains(cli, "Jev confidence: 0.42", 5000), "confidence");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "auto-confirm-final", 20000), "final");
                        TestAssert.ContainsIgnoreCase(cli.Stdout, "cancelled by the user", "cancelled");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.auto_approval_confirm_hides_confidence", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.SystemOneChoice = "confirm";
                    server.SystemOneConfidence = 0.42;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_auto_confirm_hide",
                        "{\"command\":\"echo AUTO_CONFIRM_HIDE\"}");
                    server.EnqueueContent("auto-confirm-hide-final");
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "jev-latest",
                        false);

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args, pipeConfidence;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out pipeConfidence), "approval");
                        TestAssert.Equal("run_shell_command", tool, "tool");
                        TestAssert.True(string.IsNullOrEmpty(pipeConfidence), "pipe confidence hidden");
                        TestAssert.True(Program.WaitStdoutContains(cli, "Approve? (Y/N):", 5000), "prompt");
                        TestAssert.True(
                            cli.Stdout.IndexOf("Jev confidence:", StringComparison.Ordinal) < 0,
                            "no confidence");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "auto-confirm-hide-final", 20000), "final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });

            TestRunner.Run("cli.auto_approval_http_error", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.SystemOneStatusCode = 500;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_auto_error",
                        "{\"command\":\"echo AUTO_ERROR_SKIP\"}");
                    server.EnqueueContent("auto-error-final");
                    Program.WriteCliIni(
                        ws.Path,
                        server.BaseUrl + "/v1",
                        "run_shell_command",
                        "",
                        "run_shell_command",
                        server.BaseUrl + "/v1/systemone",
                        "jev-secret",
                        "");

                    using (CliProcess cli = new CliProcess(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners",
                        ws.Path))
                    using (ChatPipeProbe probe = new ChatPipeProbe(cli.Id))
                    {
                        probe.Start();
                        TestAssert.True(probe.WaitForReady(15000), "ready");
                        cli.WriteLine("please run the command");
                        string tool, args;
                        TestAssert.True(probe.WaitForApproval(20000, out tool, out args, out _), "approval");
                        TestAssert.True(Program.WaitStdoutContains(cli, "Approve? (Y/N):", 5000), "prompt");
                        TestAssert.True(
                            cli.Stdout.IndexOf("Jev confidence:", StringComparison.Ordinal) < 0,
                            "no confidence");
                        cli.WriteLine("N");
                        TestAssert.True(Program.WaitStdoutContains(cli, "auto-error-final", 20000), "final");
                        cli.WriteLine("/exit");
                        TestAssert.True(cli.WaitForExit(10000), "exit");
                    }
                }
            });
        }
    }
}
