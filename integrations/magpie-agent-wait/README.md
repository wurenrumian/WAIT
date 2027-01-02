# magpie-agent-wait

A community **Magpie agent plugin** for [WAIT](../../README.md) (`w8`). It adds a WAIT row to Magpie's Agents page, without any change to Magpie's core: Magpie's agent-plugin API (`magpie.agent` in `package.json`) already covers detection, model picking, writing the gateway into the agent's config, and restoring the config on disconnect.

Planned registry name: `@magpie-community/agent-wait` (not published yet). The package name here is `magpie-agent-wait` for local installs.

## Install

From a checkout of the WAIT repository:

```sh
magpie plugin add ./integrations/magpie-agent-wait
```

The plugin has no dependencies and no `main`/`exports`: Magpie loads `wait.agent.js` only as an agent module (moejs sandbox, no Node APIs).

`agent.aliases` is `["w8"]`, so the CLI accepts `magpie w8 <model>` for the same agent.

## Detection

The row appears when either:

- `w8` is on `PATH`, or
- `~/.config/wait` holds WAIT's config or sessions (the folder Magpie checks), so a `w8` built to `out/win-x64/w8.exe` or otherwise not on `PATH` still gets a row.

## What Magpie writes

Config file: `~/.config/wait/config.jsonc` (created if missing; JSONC comments and the user's other keys are kept). Only the keys below are written:

| Key | Value |
| --- | --- |
| `model` | `magpie/<model id>` — WAIT's catalog id for `provider.magpie.models.<model id>` |
| `provider.magpie.api` | `openai-completions` |
| `provider.magpie.baseURL` | Magpie gateway `…/v1` (`gateway.v1`); WAIT posts `<baseURL>/chat/completions`, so there is no double `/v1` |
| `provider.magpie.auth` | `apiKey` — WAIT's read-only omp compat layer (`~/.omp/agent/models.yml`) gives the magpie provider `auth: none`, which makes WAIT omit `Authorization`; overriding it makes WAIT send the gateway key so Magpie records calls as agent `wait` (shown as WAIT in Routing) instead of falling back to the process name / `other` ("你的 Agent") |
| `provider.magpie.options.apiKey` | the agent's gateway key (`magpie-wait`), which names WAIT's usage in Magpie |
| `provider.magpie.models.<model id>` | `{ name, limit: { context, output }?, toolCall: true, reasoning, vision? }` |

Notes:

- `limit` is omitted when Magpie does not know the model's context/output (never written as `0`).
- `reasoning` is `true` when Magpie reports at least one reasoning effort tier; `vision` is written only when Magpie knows the model takes images.
- Model ids may contain `/` and `.` (routing groups such as `auto/deepseek-v4.1-flash`). `provider.magpie.models` is a `merge` key, so Magpie escapes the id when it builds the key path, keeps any model entries the user had under `provider.magpie.models`, and takes only its own entry out again.
- `provider.magpie.auth` overrides the omp compat layer's `auth: none` (`ProviderAuth.ResolveApiKey` returns nothing for `none`); without it WAIT sends no `Authorization` header and Magpie can only guess the caller from the process, which leaves recent calls as `other` / "你的 Agent" or the executable name instead of `wait`.
- `provider.magpie.options` is also a `merge` key: other options the user keeps there (`headers`, `timeout`, …) stay while connected.
- WAIT accepts this OpenCode v2 shape and hoists `provider.magpie.models.<id>` into its catalog as `magpie/<id>`, which is what top-level `model` points at.

## Disconnect

Pick WAIT's own model in the Agents row, or switch the row off. Magpie restores what was under each key it wrote and removes the keys and the empty containers it created (comments and the user's other keys are kept; an untouched file comes back byte-for-byte). The plugin itself writes nothing; Magpie owns every write and the per-key backup.

## Restart WAIT after a change

WAIT loads its config once when `w8` starts (its ACP host reads `config.jsonc` before any session exists), so a running `w8` keeps the old settings. After changing the model in Magpie, restart `w8` — start a new WAIT session / ACP host (for example a new Orca chat). The row's notice says the same.

## Icon

`icon.svg` is the WAIT "M1" mark: a gradient 8 (coral-orange → hot rose → violet) rotated 12° clockwise, with an over-under waist twist, a halved waist shadow and an S2 crescent gloss, as a transparent cutout with no background tile (`viewBox="9.15 9.15 45.7 45.7"`, no width/height so the container sets the size). Magpie shows it small (Agents row, Installed list) on its own surface, so the tile would only shrink the mark; the cutout matches the Orca icon and is byte-identical to `icon-orca.svg`. It is embedded as `data:image/svg+xml;base64,…` in both `agent.icon` and `package.json`'s `magpie.icon`, so no HTTPS URL is needed. Magpie stores the SVG and shows it like a provider icon.

`icon-orca.svg` is the same transparent cutout for Orca's custom ACP agent Icon URL. Orca only accepts an `https://` URL (≤1024 chars) or a `data:image/svg+xml;base64,…` URL (≤49152 chars); local absolute paths and `file://` URLs are rejected by its validator.

The full-tile mark (dark rounded tile, glow, yin-yang fills) is embedded into the built `w8.exe` via `ApplicationIcon` (`src/Wait.Cli/Assets/w8.ico`, 16–256px PNG frames), so Explorer/taskbar show it too.

To replace it: drop the new SVG in `icon.svg` (keep it identical to `icon-orca.svg` if Orca uses the same mark), base64-encode it into both `ICON` in `wait.agent.js` and `magpie.icon` in `package.json` (the test keeps the three identical), or switch both to an `https://` URL once the final icon is hosted.

## Library

The agent export declares Magpie's three Library places (`agent.library`), so WAIT appears in the Library targets for Instructions, MCP servers and Skills:

| Place | WAIT file | WAIT side |
| --- | --- | --- |
| `instructions` | `~/.config/wait/AGENTS.md` | Read as the user-level instructions file (`SystemPromptSources`), merged with project `AGENTS.md`/`WAIT.md`/`.wait/AGENTS.md` |
| `mcp` (`mcpFormat: "opencode"`) | `~/.config/wait/config.jsonc` | WAIT's config is OpenCode v2 shaped: `mcp.servers.<name>` (and the direct `mcp.<name>` alias) with `type: local\|remote`, `command` list, `environment`, `url`, `headers` |
| `skills` | `~/.agents/skills` | Existing user-level default skill root (`ConfigLoader` adds it when the folder exists) |

Magpie edits only its own entries: the instructions block between its markers in `AGENTS.md`, and the named MCP server entries in `config.jsonc` (JSONC comments and the user's other keys, including the model/provider wiring above, stay). WAIT loads config when `w8` starts, so restart `w8` after changing MCP servers or skills.

MCP layout: if `config.jsonc` already has `mcp.servers`, Magpie writes OpenCode v2 entries there (`type: local|remote`, `command` list, `environment`, `url`, `headers`). Without `mcp.servers`, Magpie writes the v1 alias `mcp.<name>` (plus `enabled: true`), which WAIT also reads and normalizes to `mcp.servers.<name>` (one deprecation warning about `enabled` at load).

## Not wired

- No `own()` model picker: WAIT's own models are whatever the user configured; Magpie lists the current one as-is.
- No `effort` field: WAIT takes reasoning effort from model variants (`provider.<p>.models.<id>.variants.<name>.effort`, selectable as `<model>:<variant>`); Magpie's agent-level effort is not written.
- No `ua`: WAIT sends no identifying `User-Agent`; Magpie counts its requests under the `magpie-wait` gateway key instead.

## Tests

```sh
node --test tests/agent.test.mjs
```

The test mimics Magpie's per-key backup → write → restore (including JSONC comment preservation and `merge` container cleanup) on a sample `config.jsonc`, plus metadata and icon consistency checks.

## License

MIT — see the repository root [`LICENSE`](../../LICENSE).
