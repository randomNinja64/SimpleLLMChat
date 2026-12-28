<p align="center">
	<img src="SimpleLLMChatGUI/sllmc.ico" alt="SLLMC Icon" width="120" />
</p>
<h3 align="center">SimpleLLMChat</h3>
<p align="center"><em>AI Chatbot/Agent for Windows XP+</em></p>

<div align="center">
<table>
  <tr>
    <td align="center"><img src="screenshots/gui.png" alt="SimpleLLMChat GUI"><br><sub>The GUI application</sub></td>
    <td align="center"><img src="screenshots/tasks.png" alt="Scheduled tasks window"><br><sub>Scheduled tasks</sub></td>
    <td align="center"><img src="screenshots/cli.png" alt="SimpleLLMChat CLI"><br><sub>The CLI application</sub></td>
  </tr>
</table>
</div>

## About

SimpleLLMChat is a lightweight C# CLI and GUI application that makes LLMs accessible on both legacy and modern Windows systems. The software is designed to work with OpenAI-compatible endpoints and can be extended via a tool system.

## Features
- **ChatGPT Account Support** - ChatGPT Plus and Pro accounts can be used for chat.
- **Concurrent Sessions** - Multiple agent/chat sessions can be run simultaneously via the GUI.
- **Customizable GUI** - The GUI's colors and fonts can be customized.
- **Image Support** - Images can be passed to supported models via both the CLI and GUI.
- **Markdown Rendering** - The GUI can render Markdown formatting for easier reading.
- **Mermaid Diagrams** - The GUI can render the following types of Mermaid diagrams: flowcharts, sequence diagrams, state diagrams, class diagrams, entity relationship diagrams, pie charts, and XY charts (bar and line).
- **MCP** - Tools provided by MCP servers can be used within the application.
- **Multiple Agents/Profiles** - Multiple agents/profiles can be created, each with their own system prompt, tool settings, and data folders. For more information, see [Modes](#modes).
- **OpenAI-Compatible Endpoint Support** - In addition to OpenAI, any service/server offering the OpenAI v1 chat endpoint can be used, including [llama.cpp](https://github.com/ggerganov/llama.cpp) and [LM Studio](https://lmstudio.ai/).
- **Retrieval Augmented Generation (RAG)** - Retrieve information from documents via a local knowledge folder (see [Configuration](#configuration)).
- **Scheduled Tasks** - The application can work with the Windows Task Scheduler to run prompts at a scheduled time or at a specified interval. For more information, see [Scheduled Tasks](#scheduled-tasks).
- **Script-Friendly** - Output without tool calls, tool outputs, and reasoning can be piped out of the CLI using the `-o` or `--output-only` flag. **Note**: Tool calls requiring manual approval will automatically be denied.
- **Tools** - A modular, extensible tool system is available. For information about the included tools, see [Tools](#tools).

## Requirements

- Access to the OpenAI API, a compatible LLM server, or a [ChatGPT Plus/Pro account](#chatgpt-accounts)
  - **Note**: If your server or endpoint requires modern TLS that the OS does not support, a `curl.exe` and `curl-ca-bundle.crt` can be placed in the same folder as the application executable as a fallback (already included in the XP release build).
- Windows XP (SP3 recommended) or later

## Setup

To use the application, download and extract the appropriate build for your system from the Releases page (builds ending in -XP are recommended for Windows XP systems).

On first launch of `SimpleLLMChatGUI.exe`, if `globalsettings.ini` does not exist in the user data folder, a setup wizard walks through all available settings. Settings can also be changed later via Options.

By default, user data is stored in `%APPDATA%\SimpleLLMChat`. To change the folder user data is stored in, launch `SimpleLLMChatCLI.exe` or `SimpleLLMChatGUI.exe` with `--data-dir "<path>"`.

Once configured, the software can be used via the `SimpleLLMChatCLI.exe` or `SimpleLLMChatGUI.exe` executables.

## Building

The project can be built via the included `build.bat` script (Visual Studio/Visual Studio Build Tools/MSBuild required).

Alternatively, the project can be built using the `SimpleLLMChat.sln` file directly in Visual Studio.

Both methods require the .NET 4.0 Targeting Pack to be installed.

**Note**: Builds generated using these methods include only the core executables by default. Optional binaries (`7za.exe`, `grep.exe` and its DLLs, `curl.exe`, `curl-ca-bundle.crt`, `yt-dlp.exe`) are packaged when present under `deps\` or can be manually placed beside the matching tool's executable. Optional binaries are specified in [Tools](#tools). Third-party license texts placed under `THIRD_PARTY_LICENSES\` (gitignored; keep the folder via `.gitkeep`) are copied into the release folder as `THIRD_PARTY_LICENSES\` when present.

## Tests

Test projects live under `Tests\` and are not included in release builds. To build and run tests, from the repo root, run:

```
build-tests.bat
run-tests.bat
```

`build-tests.bat` builds the product and test suites. `run-tests.bat` runs every suite (or one suite when a name is passed, e.g. `run-tests.bat FileTools`) and writes logs under `Tests\logs\`.

**Note**: For cases that need external executables (7za, grep, cURL, YT-DLP), either put them in `deps\` before `build-tests.bat`, or place them beside the matching tool executable before `run-tests.bat`.

## Configuration

On first use, if `globalsettings.ini` does not exist, the GUI setup wizard creates it. Settings can be changed later via Options or by editing the INI manually in the user data folder.

### Modes

SimpleLLMChat can be set up with multiple independent agent modes. Modes are stored as subfolders of `<user data folder>\modes\`; a mode's name is the same as the subfolder's name. Each mode has a `mode.ini` file and its own data folders (knowledge, skills, and memory (as applicable)). One mode is created upon first launch, Default. This mode cannot be renamed or deleted and stores the default settings used either for chat or for creating other modes.

Below is a reference of the available INI keys within the application's setting files. Settings marked *(mode)* are referenced from an individual mode's `mode.ini` file. Other settings are read from `globalsettings.ini`. Additionally, all tool-specific configuration options are read from a mode's `mode.ini`.

The options available within the INI files are as follows:

**Appearance**
- `alwaysontop`: Enables/disables keeping the chat window over other windows (`1` or `0`, default off)
- `assistantname` *(mode)*: Display name for assistant responses (default `LLM`)
- `codeblockfontfamily`: Font used for rendering code blocks in the GUI
- `customfontfamily`: Font used for all non-code block text in the GUI
- `fontsize`: Font size for chat and input text
- `markdownparsing`: Enables/disables Markdown rendering in the GUI (`1` or `0`)
- `mermaiddiagrams` Enables/disabled Mermaid diagram rendering in the GUI (`1` or `0`)
- `showchatstatus`: Shows a status message when context is retrieved from previous chats (`1` or `0`, default on)
- `showdocstatus`: Shows a status message when context is retrieved from RAG documents (`1` or `0`, default on)
- `showjevconfidence`: Show/Hide automatic tool approval confidence level (`1` or `0`, default `1`)
- `thinkingdisplay`: Model reasoning appearance (`shown`, `collapsed`, or `hidden`; default `collapsed`). Hidden shows a short `[thought for N seconds]` stub instead of the full reasoning.
- `toolcalldisplay`: Model tool call appearance (`shown`, `collapsed`, or `hidden`; default `collapsed`). Hidden shows an expanded tool-call header with the tool name only (no arguments).
- `tooloutputdisplay`: Tool result appearance (`shown`, `collapsed`, or `hidden`; default `shown`). Hidden shows `[tool output]` with the exit code only.

**RAG**
- `ragchathistory` *(mode)*: Enables retrieving context from previous chat sessions within the current directory (`1` or `0`, default off).
- `ragenabled` *(mode)*: Enables RAG (`1` or `0`, default off)
- `ragallowedextensions` *(mode)*: Comma-separated file extensions to index (blank = built-in defaults, provided below)
  - Allowed formats: `.md`, `.markdown`, `.txt`, `.rst`, `.csv`, `.json`, `.xml`, `.yaml`, `.yml`, `.toml`, `.ini`, `.html`, `.htm`, `.css`, `.cs`, `.py`, `.js`, `.ts`, `.tsx`, `.jsx`, `.java`, `.go`, `.rs`, `.c`, `.h`, `.cpp`, `.hpp`, `.rb`, `.php`, `.sql`, `.sh`, `.ps1`, `.bat`
- `indexchunkoverlap`: Chunk overlap in lines (default `10`)
- `indexchunklines`: Chunk size in lines (default `60`)
- `embeddingsprovider`: Provider to use for embeddings (see [Providers](#providers)).
- `embeddingsmodel`: Embeddings model name (required)
- `ragknowledgepath` *(mode)*: Knowledge folder path (`<mode folder>\knowledge` by default)
- `ragmaxsnippetlength`: Max characters per chunk for embedding/injection (default `2000`)
- `ragmaxresults` *(mode)*: Number of chunks to retrieve per search. Applies per category (`ragmaxresults` document chunks and `ragmaxresults` previous chat chunks, if enabled) (default `5`)
- `ragretrievemode` *(mode)*: When to retrieve information from knowledge (`everyturn` or `newchat`) (default: `newchat`)

**Providers**

- `provider.<name>.type`: API type (types: **OpenAI-compatible Chat Completions** (`chat-completions`), **OpenAI-compatible Responses** (`responses`), **ChatGPT Account** (`chatgpt`); default `chat-completions`)
- `provider.<name>.llmserver`: Server URL (e.g. `http://127.0.0.1:8080/v1`)
- `provider.<name>.apikey`: API key (if required)

#### ChatGPT Accounts

ChatGPT (Plus/Pro) accounts can also be used for chat.

**Note**: Only chat is supported via ChatGPT accounts. For RAG, a separate embeddings provider is required.

To use the software with ChatGPT:

1. Create a new provider. Name the provider as desired.
2. Set **Provider Type** to **ChatGPT Account (Plus/Pro)**.
3. Select **Sign In** and complete the OAuth flow in your browser.
4. Return to SimpleLLMChat and select the created provider and a model for your desired chat mode.

**System**
- `chathistorylimit`: Number of previous chat sessions to keep (per working directory); oldest chats deleted first; stored in `<user data folder>\chats` by default.
- `contextWindowSize` *(mode)*: If known, can be set here to enable automatic context summarization when context fills (default `0`; off)
- `chattitlesbymodel`: If enabled, titles are generated by your LLM. Otherwise, titles are generated by your first message. (`1` or `0`, default on)
- `maxcontextimages`: Number of most recent images to keep in a chat's context (default: `4`; `0` = unlimited)
- `maxsessions`: Number of chats to keep open at once in the GUI (default: `4`; minimum `1`)
- `provider` *(mode)*: Provider name (e.g. `HomeServer`)
- `model` *(mode)*: Model name to use for text generation (if supported by the endpoint)
- `reasoningeffort` *(mode)*: Reasoning effort (`none`, `minimal`, `low`, `medium`, `high`, `xhigh`; blank = API default)
- `sysprompt` *(mode)*: System prompt for the LLM

**Tools**
- `autoapprovaltools` *(mode)*: Comma-separated list of tools that request approval from a Jev-compatible endpoint before running
- `jevapikey`: API key if required for your Jev-compatible server
- `jevbaseurl`: Full URL for a Jev-compatible server (e.g. `http://127.0.0.1:8080/v1/systemone` if you're using llama.cpp)
- `jevmodel`: Model to use (if supported by your endpoint)
- `maxbackgroundjobs` *(mode)*: Maximum number of concurrent background tool calls a chat can run (default `4`; `0` = off)
- `maxconsecutivefailedtoolcalls` *(mode)*: Maximum number of tool calls that can fail in a row before a session is halted (default `10`; `0` = off)
- `tools` *(mode)*: Comma-separated list of tools the AI is allowed to use
- `toolsrequiringapproval` *(mode)*: Comma-separated list of tools that require manual approval for the AI to use.
- `tooltimeout.<toolname>` *(mode)*: Timeout for that tool call, in seconds; `0` means no timeout.

Tool-specific configuration options for the included tools are available in the [Tools](#tools) section.

### Project Instructions (AGENTS.md/CLAUDE.md)

SimpleLLMChat supports loading instructions from `AGENTS.md` or, as a fallback, `CLAUDE.md`. The agent looks for these files in the working directory and its parent directories up to the root of the current drive and injects them into context.

### Scheduled Tasks

Scheduled tasks are stored, similarly to modes, in subfolders of `<user data folder>\tasks\`. Each task folder contains its `task.ini` (explained below), `lastrun.ini` (file containing the time and result of the last task run), and, by default, `responses.txt` (response log).

Task information is defined in `task.ini`. The GUI uses this information to register a task with the Windows Task Scheduler.

**Note**: Editing `task.ini` will change a task's prompt, mode, working directory, and logging settings on its next run but will not change its schedule or enabled/disabled state. Saving the task via the GUI will reregister the task with Task Scheduler and apply any changes.

Tasks themselves run the same as if you ran the prompt via `SimpleLLMChatCLI.exe -o` using the mode and working folder set in `task.ini`.

- `enabled`: Enables a task getting registered with the Windows Task Scheduler (`1` or `0`; `1` by default)
- `interval`: Numeric value stored for how often a task runs (i.e. every `<interval>` `<unit>`)
- `mode`: Agent profile/mode to run a task as (default: `Default`)
- `monthday`: Day of the month to run a task
- `monthweek`: Week of the month that a monthly task runs in (`first`, `second`, `third`, `fourth`, `last`)
- `monthweekday`: Day of the week that a monthly task runs on
- `outputfile`: File where response logs will be stored for the task
- `overwriteoutput`: Overwrites the response log with a fresh file (`1` or `0`; `0` by default)
- `prompt`: Prompt to send to the model for the task
- `schedule`: How a task is triggered (`repeat` to run at an interval, `once` to run once at `start`, `atlogon` to run at every Windows logon)
- `start`: Date and time the schedule begins, in the format `yyyy-MM-ddTHH:mm` (system time in 24-hour format; i.e `2026-12-01T20:00`)
- `unit`: Time unit for `interval` (`minutes`, `hours`, `days`, `weeks`, or `months`)
- `workingdirectory`: Folder that the task runs in (folder that the CLI is launched from); environment variables are expanded

## Usage

**GUI**: To launch the GUI interface, open `SimpleLLMChatGUI.exe`.

- To adjust settings, select `Options`. Global settings can be found under "Application". Mode-specific settings (provider, model, reasoning effort, name, prompt, RAG, tools, and tool-specific settings) are found within their respective tree branch under "Modes".
- To select a mode/profile, use the dropdown at the lower left. A mode change will apply as soon as possible (i.e. after generation is complete).
- To add a custom mode, press `Add Mode...` in Options. Modes can be renamed or deleted via their page or via the context menu.
- To attach an image, press the image attachment button (camera icon) and choose a file using the file picker.
- To save/view an image in the chat, click the image preview to open the image viewer.
- To start a new chat, press `New Chat`.
- To open a previous chat, press the history button icon in the upper left and select a chat in the sidebar.
- To manage history, open the sidebar with the history button. Chats can be exported or deleted via the context menu. In the same context menu, chats can be imported.
- To manage scheduled prompts/tasks, press the clock button to the left of `Options`.
- To set a working directory, create a shortcut to `SimpleLLMChatGUI.exe` and set its "Start in" directory to that folder.
- To send a message, type it into the input box and press `Enter` or `Send`. To create multi-line messages, press `Shift+Enter`.
- To cancel the currently generating response, press `Stop` (shown while generating).

**CLI**: To run the CLI in interactive/REPL mode, open `SimpleLLMChatCLI.exe` directly or from a terminal.

Interactive mode provides the following commands:
- `/buildindex`: Reconciles the knowledge index (adds/updates/removes changed files)
- `/clear`: Clears chat context
- `/clearindex`: Clears the on-disk knowledge index
- `/compact`: Compacts the conversation to reduce context usage.
- `/exit`: Exits the application
- `/image`: Sends an image to the model alongside the next message, used as `/image "path" prompt`
- `/import <path>`: Loads a chat, copying it into your current working directory.
- `/load <path>`: Loads a chat, changes your working directory to its working directory, and sets the mode to its mode.
- `/mode [name]`: Switches to the named mode (see [Modes](#modes)); `/mode` alone switches to `Default`.
- `/reasoning`: Sets reasoning effort for supported models (`none`, `minimal`, `low`, `medium`, `high`, `xhigh`); `/reasoning` alone uses the API default
- `/reload`: Reloads configuration in place (doesn't clear chat)
- `/save <path>`: Saves the chat as JSON
- `Ctrl+C` - Stop the currently generating response

The application can also be used in a non-interactive mode.

For a single prompt, use `SimpleLLMChatCLI.exe <prompt>`.

To pass in an image alongside a prompt, use `SimpleLLMChatCLI.exe --image <path> <prompt>`.

CLI mode provides the following additional flags:
- `--no-banners`: Suppresses instructional prompts
- `-o`, `--output-only`: Outputs only the model's response text (no thinking, tool-call, or tool-output UI). Tools that do not require approval still run silently. If the model calls a tool that requires approval, the call does not run and is recorded as a failed tool call.
- `--mode <name>`: Sets the mode used to start the session (default `Default`)
- `--run-task <name>`: Runs a scheduled task on demand
- `--reasoning-effort`: Sets initial reasoning effort for supported models (`none`, `minimal`, `low`, `medium`, `high`, `xhigh`)

To manually set the user data folder for both GUI and CLI modes, run the appropriate executable with `--data-dir "<path>"`.

## Tools

### Background Tool Calls

Some included tools, `download_file`, `download_video`, `extract_file`, `run_python_script`, and `run_shell_command`, can be run in the background if requested by the model. Responses from tools running in the background are sent to the model once the tool call is complete. Background tool calls are only enabled if `maxbackgroundjobs` is greater than 0.

Third-party tools can run in the background if allowed to by their manifests. For more information, see [SimpleLLMChat-Tool-SDK](https://github.com/randomNinja64/SimpleLLMChat-Tool-SDK).

### Context Injectors

Context injectors are a feature of tool packages that allows them to append context to the system prompt. They run once when a chat starts (and again after it is cleared, loaded, compacted, or its enabled tools change), so the system prompt stays the same between turns and the server's prompt cache is reused.

### MCP Tools

Tools made available by MCP servers (over HTTP(S) or stdio) can be added in the **Options > Application > MCP** pane. Click **Test/Refresh Tools** to cache/update the list of available tools so that they can be enabled/disabled (disabled by default) via per-mode tool settings in the same way as non-MCP tools. For servers requiring OAuth, click **Authenticate** to set up OAuth.

MCP servers can be manually managed via `mcp.json` and `mcp-oauth-tokens.json` stored in the user data folder.

### Tool Packages

SimpleLLMChat includes the following 7 tool packages:

- File Tools
  - Tools
    - `copy_file`: Copies a file from one location to another
    - `delete_file`: Deletes a file from the file system
    - `edit_file`: Replaces exact text in an existing file via one or more old_string/new_string edits
    - `extract_file`: Extracts an archive to a destination directory
    - `grep_search`: Recursively searches files for a regex pattern
    - `list_directory`: Lists all files and subdirectories in a given directory
    - `move_file`: Moves a file from one location to another
    - `read_file`: Reads the contents of a local file
    - `write_file`: Writes contents to a local file
  - Configuration Options
    - `maxReadLines`: Max number of lines that the AI can read from a file at a time (default: `500`)
    - `maxFileContentLength`: Maximum number of characters to read from a file or return from `grep_search` (default: `10000`)
  - Dependencies
    - `7za.exe`: used to extract archives
    - `grep.exe` (+ `libiconv2.dll`, `libintl3.dll`, `pcre3.dll`, `regex2.dll`): used by `grep_search` (GnuWin32 GNU grep)
- Memory Tools
  - Tools
    - `delete_memory`: Deletes a saved memory entry
    - `list_memories`: Lists the names of all saved memory entries
    - `recall_memory`: Reads a saved memory entry
    - `save_memory`: Saves or updates a memory entry
    - `search_memories`: Searches all memory entries by keyword
  - Configuration Options
    - `memoriesDirectory`: Directory for memory `.md` files (default: `<mode folder>\memories`)
    - `maxContentLength`: Maximum length of a memory entry (in characters) (default: `2000`)
    - `maxMemories`: Maximum number of memories to store (default: `50`)
  - Context Injector
    - `get_memory_context`: Creates a summary of saved memories to be injected into the system prompt
- Python Tools
  - Tools
    - `run_python_script`: Creates and executes a Python script
  - Dependencies
    - Python must be installed and available on PATH.
- Shell Tools
  - Tools
    - `run_shell_command`: Executes a shell command
- Desktop Tools
  - Tools
    - `list_windows`: Lists visible top-level windows; optional `window_title` filter. Use for browsing or disambiguation — other tools accept `window_title` directly.
    - `list_controls`: Lists controls with element indices (`#N`), roles and capture-relative rects (`@x,y` same space as a window screenshot)
    - `navigate`: Pointer/focus — `click`, `double_click`, `scroll`, `focus` (target via `element`, `hwnd`, or `x`/`y`); `drag` with start (`element` or `x`/`y`) and end (`to_element` or `to_x`/`to_y`); optional `modifiers` (`ctrl`/`shift`/`alt`/`win`) on click/drag. `x`/`y` use the same pixel space as `screenshot` for that scope (window image if `hwnd`/`window_title` is set; desktop image if not).
    - `set_control_text`: Sets text in a control (target via `element` or `hwnd`)
    - `send_keys`: Sends text or keystrokes to the foreground window
    - `screenshot`: Capture a window or the virtual desktop as JPEG; click with `navigate` using image `x`/`y` and the same scope
  - Configuration Options
    - `maxTreeDepth`: Maximum depth when listing control trees (default: `8`)
    - `maxControls`: Maximum number of controls returned per query (default: `80`)
  - Context Injector
    - `get_desktop_context`: Injects a one-line summary of open windows (up to 5 titles, then "and N more")
- Skill Tools
  - Tools
    - `create_skill`: Creates a new agent skill
    - `edit_skill`: Updates an existing agent skill (description and/or instructions; omitted fields unchanged)
    - `edit_skill_file`: Creates or overwrites a supporting file under an existing skill (e.g. scripts, references)
    - `remove_skill`: Deletes an agent skill
    - `view_skill`: Loads a skill's full `SKILL.md`, absolute path to the skill folder, and relative paths for linked files (optional `relative_path` loads one relative file)
  - Configuration Options
    - `skillsDirectory`: Directory to scan recursively for skill folders (folders containing 'SKILL.md') (default: `<mode folder>\skills`)
    - `selfImprovement`: Enables/disables automatic skill creation/updates for non-trivial procedures (default: `1`)
  - Context Injector
    - `get_skills_context`: Injects the skills directory path, skill names and descriptions, and instructions to load matching skills via `view_skill`, run scripts as shell commands under the skill root, and author skills with `create_skill` / `edit_skill` / `edit_skill_file` / `remove_skill`. When self-improvement is enabled, instructions are injected to tell the agent to create/update skills when non-trivial procedures are completed successfully.
- Web Tools
  - Tools
    - `download_file`: Downloads a file using cURL
    - `download_video`: Downloads an online video using YT-DLP and saves it to an optional `directory` (defaults to the user's desktop)
    - `read_website`: Reads a webpage as Title/Description, body text (image alt+src kept), and a Links section with a configurable cap
    - `get_image`: Fetches a PNG, JPG, or GIF image file (up to 10 MiB) by URL to display in chat or send to model for analysis
    - `run_web_search`: Searches the web using SearXNG, with Firecrawl (self-hosted then official), DDG, and Wiby as fallbacks
  - Configuration Options
    - `maxSearchResults`: Maximum number of search results to retrieve (default: `20`)
    - `maxWebContentLength`: Maximum number of characters to return when reading a webpage (default: `10000`; `0` = no limit)
    - `maxLinks`: Maximum number of unique links to include at the end of a webpage read (default: `40`)
    - `FirecrawlEndpoint`: Firecrawl API base URL (e.g. `http://localhost:3002`). If set, `read_website` will attempt to use it to view page content. (default: none)
    - `FirecrawlApiKey`: Firecrawl API key (optional) (default: none)
    - `SearXNGInstance`: SearXNG instance to use for running web searches (must support JSON API) (default: none)
    - `userAgent`: User agent to use when making web requests (default: `Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/151.0.0.0 Safari/537.36`)
  - Dependencies
    - `curl-ca-bundle.crt`: used for cURL
    - `curl.exe`:  used to download web content
    - `yt-dlp.exe`: used to download online videos


**Note**: Dependencies should be placed alongside tool executables. The release builds already include these dependencies, with the exclusion of Python.

Third-party tools can be installed by extracting them into the `tools` folder. For more information on developing/distributing custom tools, see [SimpleLLMChat-Tool-SDK](https://github.com/randomNinja64/SimpleLLMChat-Tool-SDK)

## Credits

Thank you to the following for all of their contributions:

- [LoRd_MuldeR](https://github.com/lordmulder/cURL-build-win32) for the cURL builds for XP
- [myamano4](https://mininet.neocities.org) for the icon
- [nicolaasjan](https://github.com/nicolaasjan) for the YT-DLP builds for XP
