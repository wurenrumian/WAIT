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
| `provider.magpie.options.apiKey` | the agent's gateway key (`magpie-wait`), which names WAIT's usage in Magpie |
| `provider.magpie.models.<model id>` | `{ name, limit: { context, output }?, toolCall: true, reasoning, vision? }` |

Notes:

- `limit` is omitted when Magpie does not know the model's context/output (never written as `0`).
- `reasoning` is `true` when Magpie reports at least one reasoning effort tier; `vision` is written only when Magpie knows the model takes images.
- Model ids may contain `/` and `.` (routing groups such as `auto/deepseek-v4.1-flash`). `provider.magpie.models` is a `merge` key, so Magpie escapes the id when it builds the key path, keeps any model entries the user had under `provider.magpie.models`, and takes only its own entry out again.
- `provider.magpie.options` is also a `merge` key: other options the user keeps there (`headers`, `timeout`, …) stay while connected.
- WAIT accepts this OpenCode v2 shape and hoists `provider.magpie.models.<id>` into its catalog as `magpie/<id>`, which is what top-level `model` points at.

## Disconnect

Pick WAIT's own model in the Agents row, or switch the row off. Magpie restores what was under each key it wrote and removes the keys and the empty containers it created (comments and the user's other keys are kept; an untouched file comes back byte-for-byte). The plugin itself writes nothing; Magpie owns every write and the per-key backup.

## Restart WAIT after a change

WAIT loads its config once when `w8` starts (its ACP host reads `config.jsonc` before any session exists), so a running `w8` keeps the old settings. After changing the model in Magpie, restart `w8` — start a new WAIT session / ACP host (for example a new Orca chat). The row's notice says the same.

## Icon

`icon.svg` is the WAIT "M1" mark: a gradient 8 (lime → teal → violet) rotated 12° clockwise, with an over-under waist twist, a halved waist shadow and an S2 crescent gloss, on a dark rounded tile with a soft glow (`viewBox="0 0 64 64"`, no width/height so the container sets the size). It is embedded as `data:image/svg+xml;base64,…` in both `agent.icon` (the Agents row) and `package.json`'s `magpie.icon` (the Installed list), so no HTTPS URL is needed. Magpie stores the SVG and shows it like a provider icon.

A transparent, tightly cropped cutout of the same mark (`viewBox="9.15 9.15 45.7 45.7"`) is used for Orca's custom ACP agent icon, where the 14–16px icon sits on the row background without a tile.

The same full-tile mark is embedded into the built `w8.exe` via `ApplicationIcon` (`src/Wait.Cli/Assets/w8.ico`, 16–256px PNG frames), so Explorer/taskbar show it too.

`icon-orca.svg` is the transparent cutout for Orca's custom ACP agent Icon URL. Orca only accepts an `https://` URL (≤1024 chars) or a `data:image/svg+xml;base64,…` URL (≤49152 chars); local absolute paths and `file://` URLs are rejected by its validator.

To replace it: drop the new SVG in `icon.svg`, base64-encode it into both `ICON` in `wait.agent.js` and `magpie.icon` in `package.json` (the test keeps all three identical), or switch both to an `https://` URL once the final icon is hosted.

## Not wired

- No `own()` model picker: WAIT's own models are whatever the user configured; Magpie lists the current one as-is.
- No `library`: WAIT's MCP servers live in `config.jsonc` under `mcp.servers.<name>` with WAIT's own server schema, which is not Magpie's `opencode` MCP file shape; WAIT has no verified user-level instructions file or default skills directory to point Magpie's Library at. Omitting `library` means Magpie leaves the Library alone for WAIT.
- No `effort` field: WAIT takes reasoning effort from model variants (`provider.<p>.models.<id>.variants.<name>.effort`, selectable as `<model>:<variant>`); Magpie's agent-level effort is not written.
- No `ua`: WAIT sends no identifying `User-Agent`; Magpie counts its requests under the `magpie-wait` gateway key instead.

## Tests

```sh
node --test tests/agent.test.mjs
```

The test mimics Magpie's per-key backup → write → restore (including JSONC comment preservation and `merge` container cleanup) on a sample `config.jsonc`, plus metadata and icon consistency checks.

## License

MIT — see the repository root [`LICENSE`](../../LICENSE).
