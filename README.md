# WAIT

[![CI](https://github.com/wurenrumian/WAIT/actions/workflows/ci.yml/badge.svg)](https://github.com/wurenrumian/WAIT/actions/workflows/ci.yml)

A pure agent runtime — the `w8` command. The name is literal: the host launches
it and it waits on stdio for requests.

A pure Agent Client Protocol (ACP) runtime for Orca's chat UI. No TUI, no GUI,
no plugin system: a single stdio server with lean context handling, MCP as the
only extension surface, and a small memory budget.

- Binary: `w8` (`w8 acp` runs the ACP stdio server; also `config`, `doctor`, `memory`, `bench` subcommands)
- Config: `~/.config/wait/config.jsonc` (OpenCode-shaped: JSONC, `$schema`,
  `permissions`, `mcp.servers`, …)
- Orca integration: register as a custom ACP agent (`command=D:\Project\WAIT\out\win-x64\w8.exe` — absolute path to `w8.exe`, `args=["acp"]`; transparent icon URL `https://raw.githubusercontent.com/wurenrumian/WAIT/main/integrations/magpie-agent-wait/icon-orca.svg`, `iconMonochrome` off);
  the legacy omp shell path is retired
- Other entry points: local HTTP/SSE mode (`w8 serve`) is planned for later; no TUI, no GUI, no MCP server wrapper
- Integrations: Magpie community agent plugin in [`integrations/magpie-agent-wait`](./integrations/magpie-agent-wait/README.md)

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
