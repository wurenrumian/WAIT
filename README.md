# WAIT

**W**ithout **A**ny **I**nterface **T**oolkit — the `w8` command.

A headless Agent Client Protocol (ACP) runtime for Orca's chat UI. No TUI, no GUI,
no plugin system: a single stdio server with lean context handling, MCP as the
only extension surface, and a small memory budget.

- Binary: `w8` (`w8 acp` runs the ACP stdio server)
- Config: `~/.config/wait/config.jsonc` (OpenCode-shaped: JSONC, `$schema`,
  `permissions`, `mcp.servers`, …)
- Shell contract borrowed from omp (`agentCmdOverrides.omp` → `w8.exe`)

## Docs

- [Initial intent](./docs/charter.md)
- [Architecture](./docs/architecture.md)
- [Orca compatibility](./docs/orca-compat.md)
- [Config spec](./docs/config-spec.md)
- [Context policy](./docs/context-policy.md)
- [Roadmap](./docs/roadmap.md)

Process memory (state, tasks, journal) lives in [`./tmp/`](./tmp/STATE.md), not in version control.
