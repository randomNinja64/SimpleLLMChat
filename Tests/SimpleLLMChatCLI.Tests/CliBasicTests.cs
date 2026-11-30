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
    /// <summary>Packaged CLI: arguments, requests, and the basic tool loop.</summary>
    internal static class CliBasicTests
    {
        public static void Run()
        {
            TestRunner.Run("cli.bad_reasoning_effort", () =>
            {
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--reasoning-effort nope",
                        ws.Path, null, 15000);
                    TestAssert.ContainsIgnoreCase(r.Stderr + r.Stdout, "Invalid reasoning effort", "error");
                }
            });

            TestRunner.Run("cli.missing_image_path", () =>
            {
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--image",
                        ws.Path, null, 15000);
                    TestAssert.ContainsIgnoreCase(r.Stderr + r.Stdout, "requires a file path", "error");
                }
            });

            TestRunner.Run("cli.fake_openai_output_only", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.FixedReply = "canned-reply-ok";
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "-o --no-banners ping",
                        ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "canned-reply-ok", "reply");
                }
            });

            TestRunner.Run("cli.llmserver_trailing_slash", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.FixedReply = "slash-reply-ok";
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1/", "", "");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "-o --no-banners ping",
                        ws.Path, null, 20000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "slash-reply-ok", "reply");
                }
            });

            TestRunner.Run("cli.sse_error_field", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.StreamChunkChars = 16;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

                    server.EnqueueContent("error");
                    ProcessResult word = CliProcess.Run(exe, "-o --no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, word.ExitCode, "word exit");
                    TestAssert.Contains(word.Stdout, "error", "word kept");
                    TestAssert.True(word.Stdout.IndexOf("[API Error]", StringComparison.Ordinal) < 0, "word not an api error");

                    server.EnqueueContent("an error occurred");
                    ProcessResult phrase = CliProcess.Run(exe, "-o --no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, phrase.ExitCode, "phrase exit");
                    TestAssert.Contains(phrase.Stdout, "an error occurred", "phrase kept");
                    TestAssert.True(phrase.Stdout.IndexOf("[API Error]", StringComparison.Ordinal) < 0, "phrase not an api error");

                    server.EnqueueContentWithNullError("beside-null");
                    ProcessResult nulled = CliProcess.Run(exe, "-o --no-banners ping", ws.Path, null, 20000);
                    TestAssert.Equal(0, nulled.ExitCode, "null error exit");
                    TestAssert.Contains(nulled.Stdout, "beside-null", "null error still streams");
                    TestAssert.True(nulled.Stdout.IndexOf("[API Error]", StringComparison.Ordinal) < 0, "null error not an api error");

                    server.EnqueueApiError("nope");
                    ProcessResult failed = CliProcess.Run(exe, "-o --no-banners ping", ws.Path, null, 20000);
                    TestAssert.Contains(failed.Stdout, "[API Error]", "api error shown");
                    TestAssert.Contains(failed.Stdout, "nope", "api error body");
                }
            });

            TestRunner.Run("cli.tool_call_disabled", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_disabled",
                        "{\"command\":\"echo DISABLED_PATH\"}");
                    server.EnqueueContent("disabled-path-final");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners call a tool",
                        ws.Path, null, 25000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.ContainsIgnoreCase(r.Stdout, "disabled by configuration", "disabled");
                    TestAssert.Contains(r.Stdout, "disabled-path-final", "final");
                }
            });

            TestRunner.Run("cli.tool_loop_echo", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    if (!Program.ShellToolsPackaged(ws))
                        TestRunner.Skip("tools/ShellTools not packaged beside CLI test host");

                    server.StreamDelayMs = 0;
                    server.EnqueueToolCall(
                        "run_shell_command",
                        "call_echo",
                        "{\"command\":\"echo TOOL_LOOP_OK\"}");
                    server.EnqueueContent("tool-loop-final");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "run_shell_command", "");
                    ProcessResult r = CliProcess.Run(
                        Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"),
                        "--no-banners run echo",
                        ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "exit");
                    TestAssert.Contains(r.Stdout, "[tool call] run_shell_command", "tool call");
                    TestAssert.Contains(r.Stdout, "[tool output]", "tool output");
                    TestAssert.ContainsIgnoreCase(r.Stdout, "TOOL_LOOP_OK", "echo");
                    TestAssert.Contains(r.Stdout, "tool-loop-final", "final");
                    TestAssert.Equal(0, server.SystemOneRequestCount, "no systemone");
                }
            });
        }
    }
}
