using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>Scheduled tasks through the CLI's --run-task: what it reads from task.ini, and the runs themselves.</summary>
    internal static class TaskTests
    {
        public static void Run()
        {
            TestRunner.Run("tasks.task_ini_values", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteFixtureTools(ws);
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "fix_cwd", "");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

                    // The stored prompt comes back exactly: newlines, backslashes, tabs, quotes.
                    string prompt = "Line one\nC:\\path\\to\tfile \"quoted\"";
                    WriteTask(ws.Path, "Exact", "", prompt);
                    server.EnqueueContent("ok");
                    TestAssert.Equal(0, CliProcess.Run(exe, "--run-task Exact", ws.Path, null, 30000).ExitCode, "exact prompt run");
                    JArray messages = Program.MessagesOf(server.LastBody);
                    TestAssert.Equal(prompt, (string)messages[messages.Count - 1]["content"], "prompt");

                    // The working directory is expanded when the task runs; blank means the profile folder.
                    TestAssert.Equal(Environment.GetEnvironmentVariable("TEMP").TrimEnd('\\'),
                        TaskCwd(server, ws, "workingdirectory=%TEMP%\r\n"), "expanded when used");
                    TestAssert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        TaskCwd(server, ws, ""), "blank folder: profile");
                }
            });
        }

        /// <summary>Runs a task whose model calls fix_cwd and returns the folder the tool ran in.</summary>
        private static string TaskCwd(FakeOpenAiServer server, TempWorkspace ws, string extraLines)
        {
            WriteTask(ws.Path, "Where", extraLines, "where am I");
            int before = server.ChatBodies.Count;
            server.EnqueueToolCall("fix_cwd", "call_cwd", "{}");
            server.EnqueueContent("done");
            ProcessResult r = CliProcess.Run(Path.Combine(ws.Path, "SimpleLLMChatCLI.exe"), "--run-task Where", ws.Path, null, 30000);
            TestAssert.Equal(0, r.ExitCode, "task run: " + r.Stderr);
            foreach (JToken m in Program.MessagesOf(server.ChatBodies[before + 1]))
            {
                if ((string)m["role"] == "tool")
                {
                    string content = ((string)m["content"]).Replace("\r\n", "\n");
                    return content.Substring(content.IndexOf("Output:\n", StringComparison.Ordinal) + 8).Trim().TrimEnd('\\');
                }
            }
            throw new TestFailureException("no tool result");
        }

        public static void RunCli()
        {
            TestRunner.Run("cli.run_task", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("first-run-reply");
                    server.EnqueueContent("second-run-reply");
                    server.EnqueueContent("third-run-reply");
                    server.EnqueueContent("fourth-run-reply");
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    WriteMode(ws.Path, "Research", "research-model");
                    string workDir = ws.Combine("work");
                    Directory.CreateDirectory(workDir);
                    WriteTask(ws.Path, "Daily Summary", "mode=research\r\nworkingdirectory=" + workDir + "\r\n", "Summarize\nplease");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");
                    string output = Path.Combine(ws.Path, "tasks", "Daily Summary", "responses.txt");

                    ProcessResult r = CliProcess.Run(exe, "--run-task \"daily summary\"", ws.Path, null, 30000);
                    TestAssert.Equal(0, r.ExitCode, "completed: " + r.Stderr);
                    TestAssert.Equal("", r.Stdout.Trim(), "nothing on the console");
                    string text = File.ReadAllText(output);
                    TestAssert.Contains(text, "| Daily Summary | Research ====", "header names the task and mode");
                    TestAssert.Contains(text, "first-run-reply", "reply in the file");
                    JObject body = JObject.Parse(server.ChatBodies[0]);
                    TestAssert.Equal("research-model", (string)body["model"], "the task's mode");
                    TestAssert.Contains(body["messages"].ToString(), "Summarize\\nplease", "the stored prompt, newline kept");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Daily Summary", "lastrun.ini")), "result=Completed", "run recorded");

                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    text = File.ReadAllText(output);
                    TestAssert.True(text.IndexOf("first-run-reply") >= 0 && text.IndexOf("second-run-reply") > text.IndexOf("first-run-reply"), "appended");

                    // Overwrite, to a file of the task's choosing.
                    string custom = ws.Combine("out", "summary.txt");
                    WriteTask(ws.Path, "Daily Summary", "mode=Research\r\noverwriteoutput=1\r\noutputfile=" + custom + "\r\n", "Summarize");
                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    TestAssert.Contains(File.ReadAllText(custom), "third-run-reply", "custom file, folder created");
                    CliProcess.Run(exe, "--run-task \"Daily Summary\"", ws.Path, null, 30000);
                    text = File.ReadAllText(custom);
                    TestAssert.True(text.Contains("fourth-run-reply") && !text.Contains("third-run-reply"), "replaced each run: " + text);
                    TestAssert.Equal(2, text.Split(new[] { "====" }, StringSplitOptions.None).Length - 1, "one header");
                }
            });

            TestRunner.Run("cli.run_task_failures", () =>
            {
                using (FakeOpenAiServer server = new FakeOpenAiServer())
                using (TempWorkspace ws = Program.PackageCliWorkspace())
                {
                    server.StreamDelayMs = 0;
                    Program.WriteCliIni(ws.Path, server.BaseUrl + "/v1", "", "");
                    string exe = Path.Combine(ws.Path, "SimpleLLMChatCLI.exe");

                    ProcessResult r = CliProcess.Run(exe, "--run-task Nope", ws.Path, null, 30000);
                    TestAssert.Equal(1, r.ExitCode, "unknown task");
                    TestAssert.Contains(r.Stderr, "There is no task named \"Nope\"", "said so");

                    WriteTask(ws.Path, "Orphan", "mode=Deleted\r\n", "hi");
                    r = CliProcess.Run(exe, "--run-task Orphan", ws.Path, null, 30000);
                    TestAssert.Equal(1, r.ExitCode, "missing mode fails");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Orphan", "lastrun.ini")),
                        "result=Failed: There is no mode named \"Deleted\".", "recorded");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Orphan", "responses.txt")),
                        "[Task failed: There is no mode named \"Deleted\".]", "noted in the output");
                    TestAssert.Equal(0, server.ChatBodies.Count, "nothing sent");

                    // The server refuses: the run fails with the reason.
                    WriteTask(ws.Path, "Offline", "", "hi");
                    Program.WriteCliIni(ws.Path, "http://127.0.0.1:1/v1", "", "");
                    r = CliProcess.Run(exe, "--run-task Offline", ws.Path, null, 60000);
                    TestAssert.Equal(1, r.ExitCode, "request failure fails the run");
                    TestAssert.Contains(File.ReadAllText(Path.Combine(ws.Path, "tasks", "Offline", "lastrun.ini")),
                        "result=Failed: Request to LLM Failed", "reason recorded");
                }
            });
        }

        private static void WriteMode(string dataDir, string name, string model)
        {
            string dir = Path.Combine(dataDir, "modes", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mode.ini"), "[System]\r\nmodel=" + model + "\r\n", Encoding.UTF8);
        }

        private static void WriteTask(string dataDir, string name, string extraLines, string prompt)
        {
            string dir = Path.Combine(dataDir, "tasks", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "task.ini"),
                "enabled=1\r\n" + extraLines + "prompt=" + ConfigHandler.EncodeStoredPrompt(prompt) + "\r\n",
                new UTF8Encoding(false));
        }
    }
}
