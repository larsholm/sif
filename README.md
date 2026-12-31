# sif

<p align="center">
  <img src="assets/sif.jpg" alt="Sif" width="720">
</p>

`sif` is a coding agent for your terminal, written in C# and built with local models in mind. Point it at LM Studio, Ollama, vLLM, or any other OpenAI-compatible endpoint, and it can read, edit, search, and run code in your project.

```sh
dotnet tool install --global sif.agent
sif
```

## Highlights

- **Stops models going in circles.** Local models sometimes repeat the same reasoning, get stuck writing the same text into a file, or rerun the same failing command. `sif` detects all of these, tells the model to change approach, and stops the turn if the same tool calls keep repeating.
- **Works until the job is done.** `/goal all tests pass` keeps the agent going turn after turn. A separate model request checks the evidence after each turn and decides whether the goal is met.
- **Fits long sessions into small context windows.** `sif` detects the model's context window where the server reports it and summarizes older history before it fills up. Large tool results are stored on disk, where the model can search them.
- **Understands C#.** Roslyn tools find symbols and report compiler errors using your real solution and project files.
- **Sees what you see in VS Code.** The companion extension shares your open file, cursor, selection, and debug console output.
- **Goes with you. (Optional)** The [hub](#hub-optional) lists the chats running on all your machines on one web page, where you can follow them, steer them, and answer approvals from your phone.
- **Checks shell commands before running them.** Every command in a line is checked, including those inside pipes, `$(...)`, and `sh -c`. Unknown commands need your approval, and destructive ones such as `git reset --hard` ask every time. File tools ask before touching anything outside your project.

`sif` also supports [MCP servers](#mcp-servers), [skills](#skills), [model profiles](#models-and-profiles), and [resuming saved chats](#saved-chats).

## Install

You need the [.NET 10 or .NET 11 SDK](https://dotnet.microsoft.com/download) and an OpenAI-compatible endpoint. `sif` targets .NET 10 and runs on .NET 11 when .NET 10 is not installed.

```sh
dotnet tool install --global sif.agent   # install
sif update                               # update
sif vscode install                       # add the VS Code extension (optional)
sif uninstall                            # remove sif, the extension, and the hub service
```

Once a day, `sif` checks where it was installed from for a newer version: nuget.org, or the GitHub branch for a source install. If it finds one, it offers to update and restart. `sif update` checks right away. On Windows, close other `sif` windows first, because files in use cannot be replaced. Set `AGENT_UPDATE_CHECK_ENABLED=false` to turn the check off, or `AGENT_AUTO_UPDATE_ENABLED=true` to update without asking.

The first time you run `sif`, a setup wizard asks for your endpoint, model, and tools. Run `sif setup` to change them later.

<details>
<summary>Install the latest <code>main</code> from source</summary>

Linux and macOS (requires `curl`, `tar`, and `zip`):

```sh
curl -fsSL https://raw.githubusercontent.com/larsholm/sif/main/install.sh | bash
```

Windows PowerShell:

```powershell
irm https://raw.githubusercontent.com/larsholm/sif/main/install.ps1 | iex
```

Both scripts also install the VS Code extension into `~/.vscode/extensions`. Set `VSCODE_EXTENSIONS` to use another directory.

</details>

## Quick Start

```sh
# Start an interactive chat
sif

# Choose an endpoint and model for this session
sif -u http://localhost:11434/v1 -m llama3.2

# Run one prompt and exit
sif complete "Explain async/await in C#"

# Read the prompt from stdin
cat prompt.txt | sif complete -
```

Common local endpoints:

| Server | Default base URL |
|--------|------------------|
| LM Studio | `http://localhost:1234/v1` |
| Ollama | `http://localhost:11434/v1` |
| vLLM | `http://localhost:8000/v1` |
| LiteLLM | `http://localhost:4000` |

## Using Chat

### Steer the agent while it works

- Type `btw <comment>` to pass on a comment at the next tool call, without interrupting.
- Type anything else to interrupt and continue the task with your new instruction.
- Press `Escape` to stop the current turn.

Press `Alt+Enter` to insert a newline in your message.

### Goals

Use `/goal <condition>` for work with an end state that can be checked:

```text
/goal all tests in sif.agent.tests pass
```

The agent starts immediately. After each turn, a separate request to the same model, without tools, judges the condition from the evidence in the conversation. The loop ends when the goal is met or judged impossible, and pauses after three turns in a row without tool use.

`/goal` shows the status and `/goal clear` stops it. `Escape` stops only the current turn and keeps the goal. Goals are saved with the chat and restored by `/resume`.

### Saved chats

Chats are saved to `~/.sif/conversations/` as you go. If `sif` exits unexpectedly, it offers to resume the unfinished chat the next time you start it in the same directory. Use `/resume` to choose any saved chat (the list shows each one's folder and the model it last used), or `/resume <id>` to open one directly.

### Commands

| Command | Description |
|---------|-------------|
| `/goal [condition\|clear]` | Set, show, or clear the goal |
| `/model` | Choose a saved profile or a model from your providers |
| `/model <name>` | Switch to a profile and start a new chat; the current one stays in `/resume` |
| `/model list` | List profiles |
| `/resume [id]` | Resume a saved chat |
| `/image [path\|clear]` | Attach an image file (or, with no path, the clipboard image) to your next message |
| `/compact` | Summarize older history now; requires the `context` tool |
| `/clear` | Clear the conversation and active goal |
| `/sys <prompt>` | Change the system prompt |
| `/context` | Show what was sent in the last model request |
| `/context help` | List commands for inspecting and trimming context |
| `/hub` | Show the connection to your [hub](#hub) |
| `/vscode` | Show the detected editor context |
| `/debug [latest\|list]` | Show recent errors |
| `/help` | Show help |
| `/quit` | Exit |

## Tools

| Tool | Default | Description |
|------|:-------:|-------------|
| `bash` | ✓ | Run shell commands, using Bash on Linux and macOS and PowerShell on Windows |
| `read` | ✓ | Read files |
| `edit` | ✓ | Replace exact text in a file |
| `write` | ✓ | Create or overwrite a file |
| `sleep` | ✓ | Wait before continuing or retrying |
| `serve` | ✓ | Serve a directory over local HTTP; requires Python |
| `context` | ✓ | Store, search, read, and summarize large results |
| `roslyn` | | Analyze C# solutions and projects |

Set the full list of tools for one session or save it:

```sh
sif --tools bash,read,edit,write,context,roslyn
sif config --set TOOLS=bash,read,edit,write,context,roslyn
```

### Shell approvals

Common development commands are allowed by default. When the agent runs an unknown one, you can allow it once, for the session, or always. `sudo` and destructive commands can only be allowed one call at a time.

### File approvals

`read`, `write`, `edit`, and `serve` work freely inside the directory you started `sif` in and in the temp directory. Anything else asks first, and you can allow that folder for the rest of the session. Paths are checked after following symlinks. Writes into a `.git` directory, where hooks and config make git run code, ask every time.

When input or output is redirected, `sif` cannot ask, so commands and file access that need approval are denied.

### C# and Roslyn

With `roslyn` enabled, the agent gets two tools that load a `.sln` or `.csproj` through MSBuild:

- `roslyn_find_symbols` finds where a class, method, property, or other symbol is declared.
- `roslyn_get_diagnostics` reports compiler errors and warnings with their locations.

If you use the VS Code extension, `sif` also includes the nearest declaration and any syntax errors when a C# file is open, even without the `roslyn` tool.

### Context and compaction

Both features need the `context` tool, which is on by default. If you set your own tool list, include it.

Tool results over 60,000 characters are stored in `~/.sif/context/`. The model receives a short handle such as `ctx_abc123` and can search or read the stored result.

Before each model request, `sif` checks the size of the conversation and summarizes older messages if needed, keeping the most recent ones. This starts at about 60% of the detected context window, up to 180,000 tokens. At 70% of that limit, `sif` asks the model once to write down its findings and remaining steps, so they carry over into the summary. Set `COMPACTION_THRESHOLD` to choose your own limit, or to `0` to turn off automatic compaction.

## Models and Profiles

Save endpoint and model combinations as profiles:

```sh
sif models add ollama --url http://localhost:11434/v1 --model llama3.2
sif models add studio --url http://localhost:1234/v1   # choose from the server's models
sif models                                             # list profiles
sif models switch                                      # search profiles and available models
sif models switch ollama                               # switch directly
sif models remove ollama
```

`sif models add` also accepts `--key`, `--compact` for a compaction threshold, and `--timeout` in seconds. The model picker marks unloaded models when LM Studio or Ollama reports their status.

### API keys

API keys are stored as plain text in `~/.sif/sif-agent.json` by default. You can move them to secure storage:

```sh
sif secure migrate
sif secure status
```

Windows uses Credential Manager (entries named `sif-agent:api-key-<provider>`). macOS uses Keychain. Linux uses libsecret through `secret-tool`, or an AES-encrypted file if that is not available. A key is only removed from the config file after it has been read back from secure storage.

## VS Code

Run `sif vscode install`, restart VS Code, and start `sif` in a new integrated terminal or with the `sif: Start Chat With Editor Context` command. Use `/vscode` in chat to check what `sif` can see.

See the [extension README](https://github.com/larsholm/sif/blob/main/sif.vscode/README.md) for its commands and settings.

## Hub (Optional)

The hub is a small web server on one of your machines. Every `sif` chat on the machines that have joined it shows up on its page, where you can read along, send messages, stop or steer the agent, and answer approval questions.

```sh
sif hub install   # on the machine that runs the hub: set a password, start it now and at boot
sif hub pair      # there too: show a one-time command for another machine
sif hub join      # on the other machine: find the hub on the local network and enter the code
```

Each machine joins once. New chats then report to the hub by themselves, and find it again on the local network if its address changes. Start `sif --no-hub` to keep a chat off it, or run `sif hub leave` to stop reporting from that machine.

- **Which chats:** those open in a terminal. A chat that you have closed cannot be continued from the hub.
- **Away from home:** use a VPN such as Tailscale instead of opening the port to the internet. `tailscale serve --bg https+insecure://localhost:7430` also gives the page a certificate that browsers trust.
- **Firewall:** the hub uses port 7430, over TCP for connections and UDP to be found. With `ufw`, run `sudo ufw allow 7430`.
- **From the page** you can use `/goal`, `/clear`, and `/compact`. Other commands, and "Allow always", are only available in the terminal.

Whoever has the password can run commands on your machines through the agent, so choose a strong one. All connections are encrypted. Because the hub makes its own certificate, browsers show a warning the first time. Machines remember that certificate when they join, and never connect to a hub with another one.

The hub needs the ASP.NET Core runtime, which comes with Microsoft's SDK but is a separate package on some Linux distributions (`aspnet-runtime` on Arch). `sif hub install` supports Linux with systemd and macOS. On Windows, keep `sif hub run` open instead; Windows machines can join any hub.

## MCP Servers

To save context, the model first sees only the name and a short description of each MCP tool. It gets the full parameters of a tool when it enables that tool.

Add servers to `~/.sif/sif-agent.json`:

```json
{
  "McpServers": {
    "filesystem": {
      "Type": "stdio",
      "Command": "npx",
      "Args": ["-y", "@modelcontextprotocol/server-filesystem", "/path/to/project"]
    },
    "remote-tools": {
      "Type": "streamableHttp",
      "Url": "https://example.com/mcp",
      "Headers": { "Authorization": "Bearer TOKEN" }
    }
  }
}
```

`Type` can be `stdio`, `http`, `streamableHttp`, or `sse`. Stdio servers also accept `Env`. Set `Disabled` to `true` to keep a server in the config without connecting to it.

## Skills

Skills are Markdown files with reusable instructions. `sif` loads them at startup from:

- `.sif/skills/` in the current directory and every parent directory
- `~/.sif/skills/`

Use either `my-skill.md` or `my-skill/SKILL.md`. The model sees each skill's name and description, and reads the file when a task matches. Set the description in front matter; without one, the first line of the file is used:

```markdown
---
description: How to write release notes. Use when preparing a release.
---
```

If the `read` tool is not enabled, the full text of every skill is added to the system prompt instead.

## Configuration

Run `sif config` to show your settings and `sif config --set KEY=value` to save one to `~/.sif/sif-agent.json`. Environment variables override saved settings, and command-line flags override both.

| Key | Flag | Description | Default |
|-----|------|-------------|---------|
| `BASE_URL` | `-u`, `--base-url` | API base URL | `http://localhost:1234/v1` |
| `API_KEY` | `-k`, `--api-key` | API key, if the endpoint needs one | - |
| `MODEL` | `-m`, `--model` | Model name | `qwen3.6-27b-autoround` |
| `TOOLS` | `--tools` | Comma-separated tools | See [Tools](#tools) |
| `MAX_TOKENS` | `-max`, `--max-tokens` | Maximum output tokens | Provider default |
| `TEMPERATURE` | `-t`, `--temperature` | Sampling temperature | Provider default |
| `MODEL_TIMEOUT_SECONDS` | `--timeout` | Model request timeout | SDK default |
| `THINKING_ENABLED` | `--thinking true\|false` | Enable and show model reasoning | `true` |
| `COMPACTION_THRESHOLD` | - | Token threshold for compaction; `0` disables it | See [Context and compaction](#context-and-compaction) |
| `LOOP_DETECTED_MESSAGE` | - | Message sent after a loop in the model's output | `You were caught in a loop, please continue` |
| `AUTO_UPDATE_ENABLED` | - | Offer to update when a chat starts | `false` |
| `AUTO_UPDATE_SOURCE` | - | NuGet feed or local package folder for updates | nuget.org |

For environment variables, add the prefix `AGENT_`, as in `AGENT_BASE_URL`.

Other flags:

| Flag | Description |
|------|-------------|
| `-p`, `--profile` | Start a chat with a saved profile and make it the active one |
| `-s`, `--system` | Set the system prompt |
| `-n`, `--no-stream` | Wait for the complete response instead of streaming it |
| `--no-hub` | Do not report this chat to the [hub](#hub) |
| `--version` | Show the installed version and exit |

## Development

```sh
dotnet test sif.agent.tests/sif.agent.tests.csproj
dotnet run --project sif.agent -- hub run --port 7431   # try the hub from your checkout
./sif.agent/build.sh install   # build and install your checkout on Linux or macOS
```

Pushing a tag such as `v1.2.3` runs the tests and publishes the package to nuget.org through GitHub Actions.

## License

MIT
