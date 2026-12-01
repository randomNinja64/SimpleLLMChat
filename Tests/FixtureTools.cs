using Newtonsoft.Json.Linq;
using System.IO;
using System.Text;

/// <summary>
/// A tool package for tests, in a data folder's tools\Fixture: its executable is a batch file.
/// fix_echo prints {"text":"echo-ok"}; fix_fail writes "boom" to stderr and exits 3;
/// fix_stdin echoes the JSON payload it was sent (and is backgroundable); fix_hang and fix_spin never finish;
/// fix_cwd prints its working directory; fix_image returns text "hi" with a PNG image;
/// fix_image_err returns text "captured" with a JPEG image and a curl error on stderr;
/// fix_wait (backgroundable) and fix_hold wait for &lt;name&gt;.flag beside the script, then
/// add their name as a line to waited.log there and print {"text":"released"};
/// fix_wait_image (backgroundable) does the same but returns fix_image's result;
/// fix_own_bg is fix_stdin, marked backgroundable but declaring its own run_in_background.
/// Its context injector returns "  injected-context  ".
/// </summary>
public static class FixtureTools
{
    public static void Write(string dataDir)
    {
            string dir = Path.Combine(dataDir, "tools", "Fixture");
            Directory.CreateDirectory(dir);

            File.WriteAllText(Path.Combine(dir, "fixture.cmd"), string.Join("\r\n", new[]
            {
                "@echo off",
                "if \"%~1\"==\"fix_echo\" goto do_echo",
                "if \"%~1\"==\"fix_fail\" goto do_fail",
                "if \"%~1\"==\"fix_stdin\" goto do_stdin",
                "if \"%~1\"==\"fix_own_bg\" goto do_stdin",
                "if \"%~1\"==\"fix_hang\" goto do_spin",
                "if \"%~1\"==\"fix_spin\" goto do_spin",
                "if \"%~1\"==\"inject\" goto do_inject",
                "if \"%~1\"==\"fix_cwd\" goto do_cwd",
                "if \"%~1\"==\"fix_image\" goto do_image",
                "if \"%~1\"==\"fix_image_err\" goto do_image_err",
                "if \"%~1\"==\"fix_wait\" goto do_wait",
                "if \"%~1\"==\"fix_hold\" goto do_wait",
                "if \"%~1\"==\"fix_wait_image\" goto do_wait",
                "exit 9",
                ":do_wait",
                // No child process to wait with: killing the script must end the wait.
                "if exist \"%~dp0%~1.flag\" goto wait_done",
                "goto do_wait",
                ":wait_done",
                // Calls released together append at once; cmd's >> fails while another
                // holds the file, so retry until the line is written.
                "2>nul (echo %~1>>\"%~dp0waited.log\") || goto wait_done",
                "if \"%~1\"==\"fix_wait_image\" goto do_image",
                "echo {\"text\":\"released\"}",
                "exit 0",
                ":do_image",
                "echo {\"text\":\"hi\",\"image\":{\"data\":\"QQ==\",\"mime\":\"image/png\"}}",
                "exit 0",
                ":do_image_err",
                "echo {\"text\":\"captured\",\"image\":{\"data\":\"QQ==\",\"mime\":\"image/jpeg\"}}",
                ">&2 echo curl: (23) Failed writing body",
                "exit 0",
                ":do_cwd",
                "cd",
                "exit 0",
                ":do_echo",
                "echo {\"text\":\"echo-ok\"}",
                "exit 0",
                ":do_fail",
                ">&2 echo boom",
                "exit 3",
                ":do_stdin",
                "echo STDIN:",
                "sort",
                "exit 0",
                ":do_inject",
                "echo {\"text\":\"  injected-context  \"}",
                "exit 0",
                ":do_spin",
                "goto do_spin",
                ""
            }), Encoding.ASCII);

            JArray tools = new JArray();
            tools.Add(new JObject
            {
                ["name"] = "fix_echo",
                ["description"] = "Echo {config.maxlines} lines, {config.maxlines*2} max, {config.missing}",
                ["parameters"] = new JArray(
                    new JObject
                    {
                        ["name"] = "text",
                        ["type"] = "string",
                        ["description"] = "Up to {config.maxlines}",
                        ["required"] = true
                    },
                    new JObject
                    {
                        ["name"] = "tags",
                        ["type"] = "array",
                        ["description"] = "Labels",
                        ["items"] = new JObject { ["type"] = "string" }
                    },
                    new JObject { ["name"] = "untyped" })
            });
            foreach (string name in new[] { "fix_fail", "fix_hang", "fix_spin", "fix_cwd", "fix_image", "fix_image_err" })
                tools.Add(new JObject { ["name"] = name, ["description"] = name });
            tools.Add(new JObject { ["name"] = "fix_stdin", ["description"] = "fix_stdin", ["backgroundable"] = true });
            tools.Add(new JObject { ["name"] = "fix_wait", ["description"] = "fix_wait", ["backgroundable"] = true });
            tools.Add(new JObject { ["name"] = "fix_hold", ["description"] = "fix_hold" });
            tools.Add(new JObject { ["name"] = "fix_wait_image", ["description"] = "fix_wait_image", ["backgroundable"] = true });
            tools.Add(new JObject
            {
                ["name"] = "fix_own_bg",
                ["description"] = "fix_own_bg",
                ["backgroundable"] = true,
                ["parameters"] = new JArray(new JObject { ["name"] = "run_in_background", ["description"] = "its own" })
            });
            tools.Add(new JObject { ["description"] = "no name, ignored" });

            JObject manifest = new JObject
            {
                ["executable"] = "fixture.cmd",
                ["context_injector"] = "inject",
                ["options"] = new JArray(
                    new JObject { ["name"] = "fixopt", ["default"] = "dflt" },
                    new JObject { ["name"] = "fixopt2", ["default"] = "dflt2" }),
                ["tools"] = tools
            };
            File.WriteAllText(Path.Combine(dir, "Fixture.json"), manifest.ToString(), Encoding.UTF8);
            }
}
