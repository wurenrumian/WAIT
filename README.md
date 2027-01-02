# WAIT

[![CI](https://github.com/wurenrumian/WAIT/actions/workflows/ci.yml/badge.svg)](https://github.com/wurenrumian/WAIT/actions/workflows/ci.yml)

A pure agent runtime — the `w8` command. The name is literal: the host launches
it and it waits on stdio for requests.

A pure Agent Client Protocol (ACP) runtime for Orca's chat UI. No TUI, no GUI,
no plugin system: a single stdio server with lean context handling, MCP as the
only extension surface, and a small memory budget.

- Binary: `w8` (`w8 acp` runs the ACP stdio server; also `config`, `doctor`, `memory`, `bench`, `session` subcommands)
- Platforms: Windows x64 (`w8-setup-vX.Y.Z-win-x64.exe` installer + portable `.zip`), Linux x64/arm64 (`.deb`, `.rpm`, `.tar.gz`), macOS Apple Silicon (`osx-arm64` `.tar.gz`)
- Config: `~/.config/wait/config.jsonc` (OpenCode-shaped: JSONC, `$schema`,
  `permissions`, `mcp.servers`, …)
- Orca integration: register as a custom ACP agent (`command=<path-to-w8>`, `args=["acp"]`; transparent icon URL `https://raw.githubusercontent.com/wurenrumian/WAIT/main/integrations/magpie-agent-wait/icon-orca.svg`, `iconMonochrome` off);
  the legacy omp shell path is retired
- Local HTTP/SSE: `w8 serve` and `w8 run --attach`. Disconnecting an active prompt cancels the turn and closes the session for later reload. Disconnecting an event subscriber does not cancel work. No TUI, GUI, or MCP server wrapper.
- Integrations: Magpie community agent plugin in [`integrations/magpie-agent-wait`](./integrations/magpie-agent-wait/README.md)

## Install / Release

Tagged releases (`v*`) build native AOT binaries and packages via GitHub Actions:

- **Windows (x64)**: run `w8-setup-vX.Y.Z-win-x64.exe` (Inno Setup installer; supports per-user install and optional `PATH` registration), or extract `w8-vX.Y.Z-win-x64.zip`.
- **Debian / Ubuntu (`.deb`)**: `sudo apt install ./wait_X.Y.Z_amd64.deb` (or `arm64`). Installs `/usr/bin/w8`.
- **Fedora / RHEL / Rocky / Alma / openSUSE (`.rpm`)**: `sudo dnf install ./wait-X.Y.Z-1.x86_64.rpm` (or `aarch64`). Installs `/usr/bin/w8`.
- **macOS (Apple Silicon / M-series)**: extract `w8-vX.Y.Z-osx-arm64.tar.gz` and place `w8` on your `PATH` (e.g. `/usr/local/bin/w8`). If downloaded via browser without Apple notarization, clear quarantine first: `xattr -d com.apple.quarantine ./w8`.

## Docs

- [Initial intent](./docs/charter.md)
- [Architecture](./docs/architecture.md)
- [Orca compatibility](./docs/orca-compat.md)
- [Config spec](./docs/config-spec.md)
- [Context policy](./docs/context-policy.md)
- [Feature matrix](./docs/feature-matrix.md)
- [Session CLI](./docs/session-cli.md)
- [Roadmap](./docs/roadmap.md)

Process memory (state, tasks, journal) lives in [`./tmp/`](./tmp/STATE.md), not in version control.
