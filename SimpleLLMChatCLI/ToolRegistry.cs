using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SimpleLLMChatCLI
{
    public class ToolRegistry : IDisposable
    {
        public class ToolCall
        {
            public string Id;
            public string Name;
            public string Arguments;

            public ToolCall()
            {
                Id = "";
                Name = "";
                Arguments = "";
            }
        }

        public struct ToolParameterInfo
        {
            public string Name;
            public string Type;
            public string Description;
            public bool Required;
            public JObject Items;
        }

        public struct ToolDefinition
        {
            public string Name;
            public string Description;
            public List<ToolParameterInfo> Parameters;
            public string ExecutablePath;
            public bool Backgroundable;
            internal McpServer Server;
            internal JObject Schema;
            internal string RemoteName;
        }

        // Added to backgroundable tools' schemas, and taken out of their arguments before they run.
        public const string RunInBackgroundArgument = "run_in_background";

        /// <summary>Set by interactive chats; -o and --run-task runs have nowhere for a result to go.</summary>
        public bool AllowBackground { get; set; }

        private readonly Dictionary<string, ToolDefinition> Tools = new Dictionary<string, ToolDefinition>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<McpServer, McpClient> connections = new Dictionary<McpServer, McpClient>();

        public void Dispose() => CloseConnections();

        internal void CloseConnections()
        {
            foreach (var client in connections.Values) client.Dispose();
            connections.Clear();
        }

        // Context injectors declared by manifests via the "context_injector" field (executablePath -> commandName).
        private readonly Dictionary<string, string> contextInjectorsByExecutable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Default values for options declared in manifests, keyed by lowercase name
        private readonly Dictionary<string, string> optionDefaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Config values to pass to tool executables
        private readonly ConfigHandler config;

        // Where tools run (the workspace): the folder this process was started in (the
        // shell's folder, or a shortcut's "Start in"), or the user's profile folder when
        // that is just the app folder.
        private static readonly string StartDirectory = DefaultWorkingDirectory(
            Environment.CurrentDirectory,
            AppDomain.CurrentDomain.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        /// <summary>
        /// <paramref name="startDirectory"/>, unless it is <paramref name="appDirectory"/>
        /// (what launching from Explorer or a default shortcut gives), where tools would work
        /// among the app's own files; then <paramref name="profileDirectory"/>.
        /// </summary>
        public static string DefaultWorkingDirectory(string startDirectory, string appDirectory, string profileDirectory)
        {
            string start = ChatWorkspace.Normalize(startDirectory);
            if (ChatWorkspace.SamePath(start, appDirectory)
                && !string.IsNullOrEmpty(profileDirectory) && Directory.Exists(profileDirectory))
                return ChatWorkspace.Normalize(profileDirectory);
            return start;
        }

        public ToolRegistry(ConfigHandler config)
        {
            this.config = config;
        }

        /// <summary>
        /// Clears loaded tools, context injectors, and option defaults so they can be reloaded.
        /// </summary>
        public void Clear()
        {
            CloseConnections();
            Tools.Clear();
            contextInjectorsByExecutable.Clear();
            optionDefaults.Clear();
        }

        /// <summary>
        /// Scans a directory for *.json tool manifests and loads all tool definitions.
        /// </summary>
        public void LoadToolsFromDirectory(string toolsDir)
        {
            foreach (string jsonFile in ManifestScanner.GetManifestFiles(toolsDir))
            {
                try
                {
                    LoadManifest(jsonFile);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        "Skipping tool manifest '" + jsonFile + "': " + ex.Message);
                }
            }
            if (config == null) return;
            try
            {
                var enabled = config.GetList(AppSettings.EnabledTools);
                foreach (var server in new McpConfig(AppPaths.DataRoot).Servers)
                {
                    if (!enabled.Exists(n => n.StartsWith(server.Name + "__", StringComparison.OrdinalIgnoreCase))) continue;
                    try
                    {
                        JArray tools = server.Cached();
                        if (tools.Count == 0)
                        {
                            var discovery = new McpClient(server);
                            tools = discovery.Run(30, discovery.Discover);
                            connections[server] = discovery;
                        }
                        foreach (JObject tool in tools)
                        {
                            string remote = (string)tool["name"];
                            string id = server.ToolId(remote);
                            if (Tools.ContainsKey(id)) continue;
                            Tools[id] = new ToolDefinition {
                                Name = id, RemoteName = remote, Server = server,
                                Schema = (JObject)tool["inputSchema"], Description = (string)tool["description"] ?? remote,
                                Parameters = new List<ToolParameterInfo>()
                            };
                        }
                    }
                    catch (Exception ex) { Console.Error.WriteLine("MCP " + server.Name + ": " + ex.Message); }
                }
            }
            catch (Exception) { Console.Error.WriteLine("Check the MCP server definitions in mcp.json."); }
        }

        /// <summary>
        /// Replaces {config.key} placeholders in text with actual config values.
        /// Also handles {config.key*N} for simple multiplication.
        /// </summary>
        private string ReplacePlaceholders(string text)
        {
            if (string.IsNullOrEmpty(text) || config == null)
                return text;

            return Regex.Replace(text, @"\{config\.(\w+?)(?:\*(\d+))?\}", match =>
            {
                string key = match.Groups[1].Value;
                string value = config.GetConfigValue(key);
                if (string.IsNullOrEmpty(value))
                    optionDefaults.TryGetValue(key, out value); // option not in the INI yet
                if (string.IsNullOrEmpty(value))
                    return match.Value; // Leave unresolved placeholders as-is

                if (match.Groups[2].Success)
                {
                    int multiplier;
                    int intValue;
                    if (int.TryParse(match.Groups[2].Value, out multiplier) && int.TryParse(value, out intValue))
                        return (intValue * multiplier).ToString();
                }

                return value;
            });
        }

        private void LoadManifest(string jsonFilePath)
        {
            string json = File.ReadAllText(jsonFilePath, Encoding.UTF8);
            JObject manifest = JObject.Parse(json);

            string executable = (string)manifest["executable"] ?? "";
            string manifestDir = Path.GetDirectoryName(jsonFilePath);
            string executablePath = Path.Combine(manifestDir, executable);

            string contextInjectorCommand = (string)manifest["context_injector"];
            if (!string.IsNullOrEmpty(contextInjectorCommand))
                contextInjectorsByExecutable[executablePath] = contextInjectorCommand;

            JArray toolsArray = manifest["tools"] as JArray;
            if (toolsArray == null)
                return;

            // Load option defaults from manifest
            JArray optionsArray = manifest["options"] as JArray;
            if (optionsArray != null)
            {
                foreach (JObject optObj in optionsArray)
                {
                    string optName = (string)optObj["name"];
                    string optDefault = (string)optObj["default"];
                    if (!string.IsNullOrEmpty(optName) && optDefault != null)
                        optionDefaults[optName] = optDefault;
                }
            }

            foreach (JObject toolObj in toolsArray)
            {
                string name = (string)toolObj["name"];
                if (string.IsNullOrEmpty(name))
                    continue;

                ToolDefinition def = new ToolDefinition
                {
                    Name = name,
                    Description = ReplacePlaceholders((string)toolObj["description"] ?? ""),
                    ExecutablePath = executablePath,
                    Parameters = new List<ToolParameterInfo>(),
                    Backgroundable = toolObj["backgroundable"]?.Value<bool>() ?? false
                };

                JArray paramsArray = toolObj["parameters"] as JArray;
                if (paramsArray != null)
                {
                    foreach (JObject paramObj in paramsArray)
                    {
                        def.Parameters.Add(new ToolParameterInfo
                        {
                            Name = (string)paramObj["name"] ?? "",
                            Type = (string)paramObj["type"] ?? "string",
                            Description = ReplacePlaceholders((string)paramObj["description"] ?? ""),
                            Required = paramObj["required"]?.Value<bool>() ?? false,
                            Items = paramObj["items"] as JObject
                        });
                    }
                }

                // A tool with its own parameter of that name keeps it, and runs in the foreground.
                if (def.Parameters.Exists(p => p.Name == RunInBackgroundArgument))
                    def.Backgroundable = false;

                Tools[name] = def;
            }
        }

        public string GetToolDescription(string toolName)
        {
            ToolDefinition def;
            Tools.TryGetValue(toolName ?? string.Empty, out def);
            return def.Description ?? string.Empty;
        }

        /// <summary>
        /// Builds the OpenAI-compatible tools JSON array for the given enabled tool names.
        /// </summary>
        public JArray BuildToolsArray(List<string> enabledTools)
        {
            JArray toolsArray = new JArray();

            foreach (string toolName in enabledTools)
            {
                ToolDefinition def;
                if (!Tools.TryGetValue(toolName, out def))
                    continue;

                JObject props = new JObject();
                JArray required = new JArray();

                foreach (var param in def.Parameters)
                {
                    JObject propObj = new JObject
                    {
                        ["type"] = param.Type,
                        ["description"] = param.Description
                    };
                    if (param.Items != null)
                        propObj["items"] = param.Items;
                    props[param.Name] = propObj;

                    if (param.Required)
                        required.Add(param.Name);
                }

                if (OffersBackground(def))
                {
                    props[RunInBackgroundArgument] = new JObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Run in the background; the output is sent to you when it finishes."
                    };
                }

                JObject parameters = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = required
                };

                JObject func = new JObject
                {
                    ["name"] = def.Name,
                    ["description"] = def.Description,
                    ["parameters"] = def.Schema ?? parameters
                };

                JObject tool = new JObject
                {
                    ["type"] = "function",
                    ["function"] = func
                };

                toolsArray.Add(tool);
            }

            return toolsArray;
        }

        /// <summary>
        /// Calls each package's context injector for packages that have at least
        /// one enabled tool, and returns all non-empty results for injection into the system prompt.
        /// </summary>
        public List<string> GetContextInjections(List<string> enabledTools)
        {
            var results = new List<string>();

            if (enabledTools == null || enabledTools.Count == 0 || contextInjectorsByExecutable.Count == 0)
                return results;

            // Determine which executables are active (have at least one enabled tool).
            var activeExecutables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string toolName in enabledTools)
            {
                ToolDefinition def;
                if (Tools.TryGetValue(toolName, out def) && !string.IsNullOrEmpty(def.ExecutablePath))
                    activeExecutables.Add(def.ExecutablePath);
            }

            foreach (var kvp in contextInjectorsByExecutable)
            {
                if (!activeExecutables.Contains(kvp.Key))
                    continue;

                string output = InvokeContextProvider(kvp.Key, kvp.Value);
                if (!string.IsNullOrWhiteSpace(output))
                    results.Add(output.Trim());
            }

            return results;
        }

        private string InvokeContextProvider(string executablePath, string commandName)
        {
            try
            {
                ToolProcessResult result = RunToolProcess(
                    executablePath, commandName, BuildStdinPayload(null), 0, ResolveWorkingDirectory(), null);
                if (result.TimedOut)
                    return null;

                string text;
                string imageBase64;
                string imageMime;
                ToolResultParser.Parse(result.Stdout, out text, out imageBase64, out imageMime);
                return text;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    "Context provider '" + commandName + "' failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Builds the stdin JSON shared by tool calls and context injectors:
        /// <c>{ "arguments": ..., "config": { optionDefaults + settings } }</c>.
        /// </summary>
        private string BuildStdinPayload(string argumentsJson)
        {
            JObject stdinPayload = new JObject();
            stdinPayload["arguments"] = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JObject()
                : JToken.Parse(argumentsJson);

            JObject configObj = new JObject();
            foreach (var kvp in optionDefaults)
                configObj[kvp.Key] = kvp.Value;
            foreach (var kvp in config.GetAllValues())
                configObj[kvp.Key] = kvp.Value;
            // Tools keep their default data folders (memories, skills) in the mode's folder.
            configObj["dataDirectory"] = config.DataDirectory;
            stdinPayload["config"] = configObj;

            return stdinPayload.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// A loaded chat's workspace, which wins over the setting for that session so
        /// the chat continues where it was made. Null for a new chat.
        /// </summary>
        public string WorkingDirectoryOverride { get; set; }

        /// <summary>
        /// The folder tools run in: <see cref="WorkingDirectoryOverride"/> when set and
        /// still there, else the folder the process started in (see
        /// <see cref="DefaultWorkingDirectory"/>).
        /// </summary>
        public string ResolveWorkingDirectory()
        {
            if (!string.IsNullOrEmpty(WorkingDirectoryOverride) && Directory.Exists(WorkingDirectoryOverride))
                return WorkingDirectoryOverride;
            return StartDirectory;
        }

        private class ToolProcessResult
        {
            public string Stdout;
            public string Stderr;
            public int ExitCode;
            public bool TimedOut;
        }

        /// <summary>
        /// Spawns a tool executable in the working directory with JSON on stdin. Always
        /// drains stdout and stderr so a chatty tool cannot deadlock the host. timeoutMs
        /// of 0 waits indefinitely. With <paramref name="started"/> (a background job) the
        /// turn's Stop doesn't reach the process: the job gets it to kill instead.
        /// </summary>
        private static ToolProcessResult RunToolProcess(
            string executablePath, string arguments, string stdinData, int timeoutMs,
            string workingDirectory, Action<Process> started)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments ?? "",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using (Process process = Process.Start(psi))
            {
                if (started != null)
                    started(process);
                else
                    Cancel.OnAbort(process.Kill);
                process.StandardInput.Write(stdinData ?? "");
                process.StandardInput.Close();

                var stdoutTask = Task.Factory.StartNew(() => process.StandardOutput.ReadToEnd());
                var stderrTask = Task.Factory.StartNew(() => process.StandardError.ReadToEnd());

                bool exited;
                if (timeoutMs > 0)
                    exited = process.WaitForExit(timeoutMs);
                else
                {
                    process.WaitForExit();
                    exited = true;
                }

                // Stopped: like a timeout, don't wait on output a child may still hold open.
                if (!exited || (started == null && Cancel.Requested))
                {
                    try { process.Kill(); } catch { }
                    try { process.WaitForExit(2000); } catch { }
                    return new ToolProcessResult
                    {
                        TimedOut = true,
                        ExitCode = -1,
                        Stdout = "",
                        Stderr = ""
                    };
                }

                return new ToolProcessResult
                {
                    Stdout = stdoutTask.Result ?? "",
                    Stderr = stderrTask.Result ?? "",
                    ExitCode = process.ExitCode,
                    TimedOut = false
                };
            }
        }

        /// <summary>A tool call's result as the model gets it: the formatted output, exit code, and any image.</summary>
        public sealed class ToolResult
        {
            public string Content;
            public int ExitCode;
            public string Image;
            public string ImageMime;

            public ToolResult(string name, string output, int exitCode, string image = null, string mime = null)
            {
                Image = ImageEncoder.Prepare(image, ref mime, ref output);
                ImageMime = mime;
                Content = FormatCommandResult(name, output, exitCode);
                ExitCode = exitCode;
            }

            /// <summary>A call that did not run, or could not finish: exit code -1.</summary>
            public static ToolResult Failed(string name, string output)
            {
                return new ToolResult(name, output, -1);
            }
        }

        private ToolResult ExecuteMcp(ToolDefinition def, string arguments, int seconds)
        {
            McpClient client;
            bool connect = !connections.TryGetValue(def.Server, out client);
            if (connect) connections[def.Server] = client = new McpClient(def.Server);
            JObject reply;
            try
            {
                Cancel.OnAbort(client.Dispose);
                reply = client.Run(seconds, () => {
                    if (connect) client.Discover();
                    return client.Call(def.RemoteName, arguments);
                });
            }
            catch
            {
                connections.Remove(def.Server);
                throw;
            }
            finally { Cancel.OnAbort(() => { }); }
            var text = new StringBuilder();
            string image = null, mime = null;
            foreach (JObject block in reply["content"] as JArray ?? new JArray())
            {
                if ((string)block["type"] == "text") text.AppendLine((string)block["text"]);
                else if ((string)block["type"] == "image" && image == null)
                {
                    image = (string)block["data"];
                    mime = (string)block["mimeType"];
                }
            }
            if (reply["structuredContent"] != null)
            {
                string json = reply["structuredContent"].ToString(Newtonsoft.Json.Formatting.None);
                if (text.ToString().Trim() != json) text.AppendLine(json);
            }
            return new ToolResult(def.Name, text.ToString(), (bool?)reply["isError"] == true ? 1 : 0, image, mime);
        }

        /// <summary>A finished tool process's result: its stdout (text and any image), and stderr.</summary>
        private static ToolResult FromProcess(string name, ToolProcessResult process)
        {
            string text, image, mime;
            ToolResultParser.Parse(process.Stdout, process.Stderr, out text, out image, out mime);
            return new ToolResult(name, text, process.ExitCode, image, mime);
        }

        /// <summary>
        /// Executes a tool by spawning its executable with the tool name as argv[1]
        /// and passing argument JSON + config via stdin.
        /// </summary>
        public ToolResult ExecuteToolCall(string toolName, string arguments)
        {
            ToolDefinition def;
            if (!Tools.TryGetValue(toolName, out def))
                return new ToolResult(toolName, "error: unknown tool '" + toolName + "'.", 1);

            try
            {
                int timeoutSecs;
                int.TryParse(config.GetConfigValue("tooltimeout." + toolName.ToLowerInvariant()), out timeoutSecs);
                if (def.Server != null) return ExecuteMcp(def, arguments, timeoutSecs);
                ToolProcessResult result = RunToolProcess(def.ExecutablePath, toolName, BuildStdinPayload(ToolArguments(def, arguments)),
                    timeoutSecs > 0 ? timeoutSecs * 1000 : 0, ResolveWorkingDirectory(), null);

                if (result.TimedOut)
                    return ToolResult.Failed(toolName, "error: tool call timed out after " + timeoutSecs + " second(s).");
                return FromProcess(toolName, result);
            }
            catch (Exception ex)
            {
                return ToolResult.Failed(toolName, "error: " + ex.Message);
            }
        }

        private bool OffersBackground(ToolDefinition def)
        {
            return def.Backgroundable && AllowBackground && config.Get(AppSettings.MaxBackgroundJobs) > 0;
        }

        /// <summary>True when the call sets <see cref="RunInBackgroundArgument"/> and its tool is offered it.</summary>
        public bool RunsInBackground(string toolName, string arguments)
        {
            ToolDefinition def;
            if (!Tools.TryGetValue(toolName ?? "", out def) || !OffersBackground(def))
                return false;

            JToken flag;
            try
            {
                flag = JObject.Parse(arguments)[RunInBackgroundArgument];
            }
            catch (Exception)
            {
                return false;
            }
            if (flag == null)
                return false;
            // Some models send "true" as a string.
            return flag.Type == JTokenType.Boolean
                ? flag.Value<bool>()
                : string.Equals(flag.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// A call to run as a background job (see <see cref="RunsInBackground"/>). What it
        /// needs is read now, since settings can change while it runs.
        /// </summary>
        public BackgroundCall PrepareBackgroundCall(string toolName, string arguments)
        {
            ToolDefinition def = Tools[toolName];
            return new BackgroundCall(toolName, def.ExecutablePath,
                BuildStdinPayload(ToolArguments(def, arguments)), ResolveWorkingDirectory());
        }

        /// <summary>
        /// The arguments a tool gets: the model's, less <see cref="RunInBackgroundArgument"/>
        /// for a backgroundable tool. That one tells SimpleLLMChat how to run the call; the
        /// tool gets only the parameters it declared.
        /// </summary>
        private static string ToolArguments(ToolDefinition def, string arguments)
        {
            if (!def.Backgroundable || string.IsNullOrWhiteSpace(arguments))
                return arguments;
            try
            {
                JObject parsed = JObject.Parse(arguments);
                if (parsed.Remove(RunInBackgroundArgument))
                    return parsed.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception)
            {
                // Not an object: passed on as it is, and fails as it would have.
            }
            return arguments;
        }

        /// <summary>A tool call run on a job's thread: no timeout, and only <see cref="Kill"/> stops it.</summary>
        public sealed class BackgroundCall
        {
            private readonly string _name;
            private readonly string _executablePath;
            private readonly string _stdin;
            private readonly string _workingDirectory;
            private readonly object _lock = new object();
            private Process _process;
            private bool _killed;

            internal BackgroundCall(string name, string executablePath, string stdin, string workingDirectory)
            {
                _name = name;
                _executablePath = executablePath;
                _stdin = stdin;
                _workingDirectory = workingDirectory;
            }

            public ToolResult Run()
            {
                try
                {
                    return FromProcess(_name, RunToolProcess(_executablePath, _name, _stdin, 0, _workingDirectory, Started));
                }
                catch (Exception ex)
                {
                    return ToolResult.Failed(_name, "error: " + ex.Message);
                }
            }

            /// <summary>Kills the tool's process, now or as soon as it starts.</summary>
            public void Kill()
            {
                lock (_lock)
                {
                    _killed = true;
                    if (_process != null)
                        try { _process.Kill(); } catch { }
                }
            }

            private void Started(Process process)
            {
                lock (_lock)
                {
                    _process = process;
                    if (_killed)
                        try { process.Kill(); } catch { }
                }
            }
        }

        /// <summary>
        /// Formats tool output consistently.
        /// </summary>
        public static string FormatCommandResult(string command, string output, int exitCode)
        {
            return "Command: " + command + "\nExit Code: " + exitCode + "\nOutput:\n" + output;
        }
    }
}
