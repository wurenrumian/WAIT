<p align="center"><img src="integrations/magpie-agent-wait/icon.svg" width="120" alt="WAIT"></p>

<h1 align="center">WAIT</h1>

<p align="center">A quiet, native agent runtime — the <code>w8</code> command.<br>Launch it and it waits on stdio or loopback HTTP, keeping memory and context small.</p>

<p align="center">
  <a href="https://github.com/wurenrumian/WAIT/releases/latest">Download</a> ·
  <a href="docs/architecture.md">Architecture</a> ·
  <a href="docs/config-spec.md">Config</a> ·
  <a href="docs/orca-compat.md">Orca</a> ·
  <a href="integrations/magpie-agent-wait/README.md">Magpie plugin</a>
</p>

WAIT is a headless coding-agent runtime for Windows, macOS and Linux, written in C# on .NET 10 NativeAOT and shipped as a single native executable (`w8`) — no Node/Bun runtime, no Electron, no TUI, no GUI and no plugin system. The name is literal: a host spawns `w8 acp`, and it waits on stdio for Agent Client Protocol (ACP) requests. What it deliberately leaves out is everything that belongs in the host or in external MCP servers: no terminal renderer, no LSP or tree-sitter AST engine, no browser automation, no SQLite database and no JavaScript extension API.

It is built primarily as a custom ACP agent for Orca's chat UI, and also exposes a loopback HTTP/SSE server (`w8 serve`) and a headless CLI (`w8 run`) over the same core runtime. On Windows, idle working set is around 18 MB and a typical text turn stays under 30 MB (~62 MB peak with images), an order of magnitude below TypeScript-based harnesses.

## Features

- **ACP over stdio**: `w8 acp` runs a full-duplex NDJSON JSON-RPC 2.0 server on stdin/stdout (diagnostics go to stderr or a trace file, never stdout). Supports `initialize`, `session/new`, `session/load`, `session/prompt`, `session/cancel`, `session/set_model`, `session/set_mode` (`full` / `ask`), `session/set_config_option` (reasoning effort slider), `session/close`, `session/delete`, reverse `session/request_permission`, and live `usage_update`, `compaction_update`, `available_commands_update` and `session_info_update` frames.
- **Local HTTP/SSE and headless CLI**: `w8 serve` exposes `/v1/*` on loopback by default (`127.0.0.1:8787`), with optional bearer-token auth and explicit `--allow-remote` opt-in. `w8 run` executes prompts in `text`, `json` or `jsonl` format, either against an ephemeral in-process server or attached to a running `w8 serve` (`--attach`). Disconnecting an active prompt cancels the turn and closes the session cleanly for later reload; disconnecting an event subscriber does not cancel running work.
- **Multi-provider streaming**: native SSE clients for OpenAI Completions (`/v1/chat/completions`), OpenAI Responses (`/v1/responses`), Anthropic Messages (`/v1/messages`) and Google Generative AI, configured in OpenCode v2 `provider` / `models` shape. Supports reasoning effort variants (`<model>:<variant>`), prompt-cache session affinity headers and read-only import of `~/.omp/agent/models.yml`, `config.yml` and `mcp.json` for Magpie compatibility without writing back to them.
- **Layered context management**: sessions are stored as append-only v2 JSONL files with content-addressed image blobs (`blobs/<sha256>`); original messages are never rewritten. Built-in output bounds paginate `read` (2,000 lines / 50 KiB), spill tool outputs over 50 KiB to `local://N.log`, auto-resize images to 1568 px / 500 KiB and evict oldest images in 25% steps, reclaim stale tool outputs on cold resume without calling a model, support manual `/shake`, and run soft compaction automatically (with background pre-summary), on `/compact`, or via the model's `compact` tool.
- **MCP and Code Mode**: connects to both stdio subprocess and Streamable HTTP MCP servers, lazily initialized on the first real model turn with idle reaping for stdio servers. Small servers expose `<server>/<tool>` directly; servers exceeding the tool-count (12) or schema-token (8,000) budget stay deferred behind `mcp_search` and a sandboxed Jint `code_execute` runtime (`mcp.<server>.<tool>(args)`) so large hubs do not consume prompt context.
- **Permissions and hard policies**: OpenCode v2 last-match-wins `permissions` merged across base policy, user, project, overlay, agent and managed layers, plus `policies` (`tool.use`) that only tighten and cannot be relaxed by a project or saved approval. Compound shell commands are segmented across `&&`, `||`, `;`, `|`, subshells, wrappers and leading assignments so an `allow` rule cannot leak across operators. Workspace-scoped `allow_always` lives in `~/.config/wait/always-allow.json`; `--untrusted-project` ignores project config, instructions, skills, commands and MCP servers for a single run.
- **Built-in tools and native primitives**: `read`, `write`, `edit` (exact string replacement with full-file diffs), `glob`, `grep`, `shell`, `webfetch`, `websearch`, `compact`, `mcp_search`, `code_execute`, and opt-in `task`. Platform backends are compiled per OS without external runtime dependencies — Win32 Job Objects and WIC on Windows, `posix_spawnp` process groups and `ImageIO` on macOS, `posix_spawnp` process groups and `StbImageSharp` on Linux. `shell: "auto"` prefers `pwsh` → Git Bash → `powershell` → `cmd` on Windows, and a POSIX `$SHELL` → `bash` → `zsh` → `/bin/sh` on Unix, terminating the whole process tree on cancel or timeout.
- **Read-only subagents**: when explicitly enabled in trusted config (`runtime.subagents`), the `task` tool dispatches bounded parallel read-only runs restricted to `{read, glob, grep}` inside the workspace, isolated from parent history and credentials, with separate per-session and process-level concurrency caps.
- **Instructions, skills and slash commands**: Jinja-subset prompt templates (`SYSTEM.md`, `SYSTEM_TEMPLATE.md`, `APPEND_SYSTEM.md`), cascading `AGENTS.md` / `WAIT.md` discovery with `@path` includes, `SKILL.md` skills (`/skill:<name>`), custom slash commands from config or markdown files, and built-in local commands (`/model`, `/context`, `/shake`, `/compact`).
- **Crash recovery and session CLI**: `tool_execution_start` and `session_exit` audit entries plus per-session lock files let `session/load` and `w8 session check --fix` repair interrupted turns idempotently without replaying interrupted tools. `w8 session` provides `list`, `show`, `export`, `search`, `rename`, `rm`, `prune` and `check`; `read` and `grep` also accept read-only `wait://session/current` and `wait://session/<id>` selectors.

## Quick start

### Configuration

Create `~/.config/wait/config.jsonc` (JSONC with comments, trailing commas and `{env:VAR}` interpolation):

```jsonc
{
  "$schema": "https://raw.githubusercontent.com/wurenrumian/WAIT/main/config.schema.json",
  "model": "openai/gpt-5",
  "provider": {
    "openai": {
      "api": "openai-responses",
      "baseURL": "https://api.openai.com/v1",
      "options": {
        "apiKey": "{env:OPENAI_API_KEY}"
      },
      "models": {
        "gpt-5": {
          "name": "GPT-5",
          "limit": { "context": 400000, "output": 128000 },
          "toolCall": true,
          "reasoning": true,
          "vision": true
        }
      }
    }
  }
}
```

Inspect the merged config and environment with:

```sh
w8 doctor
w8 config dump
```

### Orca and Magpie

Register `w8` in Orca as a custom ACP agent (`customAcpAgents` in Orca settings):

```jsonc
{
  "id": "wait",
  "name": "WAIT (w8)",
  "command": "w8",
  "args": ["acp"]
}
```

For Orca's custom agent icon, use `https://raw.githubusercontent.com/wurenrumian/WAIT/main/integrations/magpie-agent-wait/icon-orca.svg` with monochrome off. If you use Magpie to route models, instructions, MCP servers and skills, install the included community agent plugin:

```sh
magpie plugin add ./integrations/magpie-agent-wait
```

### Headless CLI and local server

```sh
# One-shot prompt against an ephemeral in-process server
w8 run "Summarize the test failures in this repo"

# Persistent loopback HTTP/SSE server + attached client
w8 serve --addr 127.0.0.1:8787 --token env:WAIT_SERVER_TOKEN
w8 run --attach http://127.0.0.1:8787 --format jsonl "List TODO items under src/"
```

## Install

Download the latest build from [Releases](https://github.com/wurenrumian/WAIT/releases/latest). Every release is built from its tag by the release workflow.

- **Windows (x64)**: `wait-setup-v<version>-win-x64.exe` installs for the current user with optional `PATH` registration (no administrator rights required). `wait-v<version>-win-x64.zip` is a portable build.
- **macOS (Apple Silicon)**: `wait-v<version>-osx-arm64.tar.gz`. The binary is not Apple-notarized yet, so clear quarantine after extracting if downloaded via a browser: `xattr -d com.apple.quarantine ./w8`.
- **Linux (x64 / arm64)**: `wait_<version>_amd64.deb` / `arm64.deb` (`sudo apt install ./wait_<version>_amd64.deb`), `wait-<version>-1.x86_64.rpm` / `aarch64.rpm` (`sudo dnf install ./wait-<version>-1.x86_64.rpm`), or the portable `wait-v<version>-linux-x64.tar.gz` / `linux-arm64.tar.gz`. Linux builds are compiled inside AlmaLinux 9 (glibc 2.34+) so they run across Ubuntu 22.04+, Debian 12+, Fedora 38+, RHEL/Alma/Rocky 9+ and openSUSE.

Windows is the platform WAIT is developed and used on daily. Linux and macOS builds are compiled and smoke-tested by CI; if something looks wrong on either, an issue with `w8 doctor` output is welcome.

### Verify a download

Each release publishes `SHA256SUMS.txt`. On Windows:

```powershell
Get-FileHash .\wait-setup-v0.1.0-win-x64.exe -Algorithm SHA256
```

On macOS or Linux:

```sh
sha256sum -c SHA256SUMS.txt --ignore-missing
```

### Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) plus the platform's NativeAOT C/C++ linker toolchain (Visual Studio C++ Build Tools on Windows, `clang` + `zlib` headers on Linux, Xcode Command Line Tools on macOS).

```sh
git clone https://github.com/wurenrumian/WAIT.git
cd WAIT

# Windows (win-x64)
pwsh -NoProfile -File scripts/verify.ps1   # tests + NativeAOT publish to out/verify/win-x64/w8.exe

# Linux / macOS
./scripts/verify.sh                        # tests + NativeAOT publish to out/verify/<rid>/w8
```

To publish directly without running the full verification suite:

```sh
dotnet publish src/Wait.Cli/Wait.Cli.csproj -c Release -r win-x64 -o out/win-x64
```

## Development

```sh
dotnet build WAIT.slnx                                     # zero warnings
dotnet test WAIT.slnx                                      # full xUnit suite
pwsh -NoProfile -File scripts/verify.ps1                   # tests + NativeAOT + smoke (Windows)
./scripts/verify.sh                                        # tests + NativeAOT + smoke (Linux/macOS)
pwsh -NoProfile -File scripts/bench-memory.ps1             # four-scenario memory benchmark
node --test integrations/magpie-agent-wait/tests/agent.test.mjs
```

Day to day, filter tests with `dotnet test WAIT.slnx --filter "FullyQualifiedName~Session"`. Run `scripts/verify.ps1` (or `scripts/verify.sh`) before releasing to verify NativeAOT trimming produces no new `IL2xxx`/`IL3xxx` warnings outside Jint's unused CLR-interop paths.

Layout:

| Path | |
|---|---|
| `src/Wait.Cli/Cli` | command dispatch (`acp`, `serve`, `run`, `config`, `doctor`, `memory`, `bench`, `session`) and argument parsing |
| `src/Wait.Cli/Protocol`, `Transport` | ACP JSON-RPC 2.0 message models (source-generated JSON), full-duplex NDJSON framing, trace logging |
| `src/Wait.Cli/Dialect` | Orca custom ACP dialect helpers and formatting |
| `src/Wait.Cli/Config` | layered JSONC config loader, schema validation, OpenCode v2 normalization, omp compat reader, permission and policy engines |
| `src/Wait.Cli/Session` | session runtime, append-only JSONL store, locks, crash repair, tool pipeline, subagents, prompt templates, slash commands, session admin |
| `src/Wait.Cli/Context` | tool output truncation and overflow logs, image pipeline, token estimation, reduction planner, compaction and summaries |
| `src/Wait.Cli/Providers` | SSE clients for OpenAI Completions, OpenAI Responses, Anthropic Messages and Google Generative AI |
| `src/Wait.Cli/Tools` | built-in tools (`read`, `write`, `edit`, `glob`, `grep`, `shell`, `webfetch`, `websearch`, `compact`), MCP client, Jint Code Mode, skills and commands |
| `src/Wait.Cli/Runtime`, `Server` | shared runtime host, event hub, permission broker, loopback HTTP/SSE server and control client |
| `src/Wait.Cli/Platform` | per-OS process runners (Win32 Job Object / `posix_spawnp`), image codecs (WIC / ImageIO / StbImage), atomic file store, search engine, shell resolver |
| `tests/Wait.Tests` | unit, protocol, concurrency, HTTP/SSE and regression test suite |
| `integrations/magpie-agent-wait` | Magpie community agent plugin and transparent SVG icons |
| `packaging/`, `scripts/` | Inno Setup installer, nFPM `.deb`/`.rpm` config, verification and memory-benchmark scripts |
| `docs/` | charter, architecture, Orca contract, config spec, context policy, session CLI, feature matrix and roadmap |

## Environment variables

| Variable | |
|---|---|
| `WAIT_CONFIG` | Overlay config file path (same layer as `--config`). |
| `WAIT_MANAGED_CONFIG` | Highest-priority managed config file path. |
| `WAIT_MODEL` | Override the default model id. |
| `WAIT_SESSION_DIR` | Override the session storage root (default `~/.config/wait/sessions`). |
| `WAIT_SERVER_URL` | Default `--attach` server URL for `w8 run`. |
| `WAIT_SERVER_TOKEN` | Default `--token` value (or `env:VAR`) for `w8 run`. |
| `WAIT_TRACE_FILE` | Write structured JSONL diagnostic trace events to this file. |
| `PI_CODING_AGENT_DIR` | Override the read-only omp compatibility directory (default `~/.omp/agent`). `OMP_PROFILE` / `PI_PROFILE` select `~/.omp/profiles/<profile>/agent`. |

## Docs

- [Charter](docs/charter.md) — initial intent, scope and non-goals
- [Architecture](docs/architecture.md) — process model, platform backends, memory discipline and Code Mode
- [Orca compatibility](docs/orca-compat.md) — custom ACP registration, capabilities and lifecycle semantics
- [Config spec](docs/config-spec.md) — OpenCode v2 schema, merge layers, permissions, policies and WAIT extensions
- [Context policy](docs/context-policy.md) — five-layer context reduction, image eviction and soft compaction
- [Session CLI](docs/session-cli.md) — `w8 session` commands, locks and `wait://session/*` selectors
- [Feature matrix](docs/feature-matrix.md) — implementation status by capability
- [Roadmap](docs/roadmap.md) — milestones and remaining work

## License

[MIT](LICENSE)
