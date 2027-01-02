// Magpie agent plugin for WAIT (w8).
//
// WAIT keeps its user config in `~/.config/wait/config.jsonc`: JSONC in
// OpenCode v2's shape. Its `provider.<id>` entries carry `api`, `baseURL`,
// `options.apiKey` and a `models` map, and the provider's models are
// hoisted into the catalog under `<provider>/<modelId>` (see
// `src/Wait.Cli/Config/ConfigLoader.Normalize.Types.cs` and
// `ConfigLoader.Catalog.cs`). The top-level `model` must name a model that
// exists in that catalog, so Magpie writes both the selected model entry
// and the top-level `model` (`magpie/<modelId>` via `agent.prefix`).
//
// WAIT always speaks OpenAI Chat Completions to a base URL by appending
// `/chat/completions` (`src/Wait.Cli/Providers/OpenAiCompletionsClient.cs`),
// and Magpie's gateway serves every model on `/v1/chat/completions`. So the
// provider is `openai-completions` against `gateway.v1`
// (`http://127.0.0.1:<port>/v1`), with no double `/v1`.
//
// This file runs in Magpie's agent runtime (moejs), NOT Node.js or Bun:
//   - no Node APIs (fs, process, fetch, timers)
//   - no imports outside this plugin
//   - loading and connect() each get one second
// So it is a pure, dependency-free mapping with no I/O.
//
// There is deliberately no `main`/`exports` in package.json: a package
// that declares only `magpie.agent` is loaded as an agent, never as a
// provider or middleware host module (a `main` would make Magpie call
// every exported function as a plugin hook).

// Written before a Magpie model id. Magpie writes `model = prefix + id`
// (`magpie/<id>`), and WAIT resolves that against the catalog entry the
// provider model is hoisted to (`<provider>/<modelId>`).
const PREFIX = "magpie/";

// WAIT's ACP host loads the config once when `w8` starts (AcpHost.cs, before
// SessionManager is built); `session/new` reuses that config and catalog.
const NOTICE =
  "WAIT reads its config when w8 starts: restart w8 (start a new WAIT session, e.g. a new Orca chat) to use the new model.";

// Icon: the WAIT "M1" mark (gradient 8, clockwise 12 degrees, waist twist
// with a halved shadow, S2 crescent gloss) on a dark rounded tile, embedded
// as a data URL so the plugin needs no hosted HTTPS picture. Magpie decodes
// a `data:image/` URI, stores the SVG and shows it on the Agents row the
// same way a provider icon is shown (internal/provider/plugin_icon.go).
// Replace icon.svg and re-embed this string (package.json's magpie.icon
// carries the same value; tests/agent.test.mjs keeps the three in sync).
const ICON =
  "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCA2NCA2NCI+PHRpdGxlPldBSVQ8L3RpdGxlPjxkZWZzPjxsaW5lYXJHcmFkaWVudCBpZD0iZyIgZ3JhZGllbnRVbml0cz0idXNlclNwYWNlT25Vc2UiIHgxPSIyMCIgeTE9IjExIiB4Mj0iNDYiIHkyPSI1MyI+CiAgPHN0b3Agb2Zmc2V0PSIwIiBzdG9wLWNvbG9yPSIjYzZmZjRhIi8+PHN0b3Agb2Zmc2V0PSIuNSIgc3RvcC1jb2xvcj0iIzIyZjBjOCIvPjxzdG9wIG9mZnNldD0iMSIgc3RvcC1jb2xvcj0iIzdiNWNmZiIvPgo8L2xpbmVhckdyYWRpZW50PjxsaW5lYXJHcmFkaWVudCBpZD0id3NoIiBncmFkaWVudFVuaXRzPSJ1c2VyU3BhY2VPblVzZSIgeDE9IjM3LjIiIHkxPSIyNy4yIiB4Mj0iMjYuOCIgeTI9IjM2LjgiPgogIDxzdG9wIG9mZnNldD0iMCIgc3RvcC1jb2xvcj0iIzA3MDQxMCIgc3RvcC1vcGFjaXR5PSIwIi8+CiAgPHN0b3Agb2Zmc2V0PSIuMzIiIHN0b3AtY29sb3I9IiMwNzA0MTAiIHN0b3Atb3BhY2l0eT0iMC4zMSIvPgogIDxzdG9wIG9mZnNldD0iLjUiIHN0b3AtY29sb3I9IiMwNzA0MTAiIHN0b3Atb3BhY2l0eT0iMC4zOCIvPgogIDxzdG9wIG9mZnNldD0iLjY4IiBzdG9wLWNvbG9yPSIjMDcwNDEwIiBzdG9wLW9wYWNpdHk9IjAuMzEiLz4KICA8c3RvcCBvZmZzZXQ9IjEiIHN0b3AtY29sb3I9IiMwNzA0MTAiIHN0b3Atb3BhY2l0eT0iMCIvPgo8L2xpbmVhckdyYWRpZW50PjxyYWRpYWxHcmFkaWVudCBpZD0iZ2xvdyIgZ3JhZGllbnRVbml0cz0idXNlclNwYWNlT25Vc2UiIGN4PSIzMiIgY3k9IjMyIiByPSIyNyI+CiAgPHN0b3Agb2Zmc2V0PSIwIiBzdG9wLWNvbG9yPSIjMjJmMGM4IiBzdG9wLW9wYWNpdHk9Ii40NiIvPgogIDxzdG9wIG9mZnNldD0iLjU4IiBzdG9wLWNvbG9yPSIjN2I1Y2ZmIiBzdG9wLW9wYWNpdHk9Ii4xOCIvPgogIDxzdG9wIG9mZnNldD0iMSIgc3RvcC1jb2xvcj0iIzdiNWNmZiIgc3RvcC1vcGFjaXR5PSIwIi8+CjwvcmFkaWFsR3JhZGllbnQ+PHJhZGlhbEdyYWRpZW50IGlkPSJnbHRvcCIgZ3JhZGllbnRVbml0cz0idXNlclNwYWNlT25Vc2UiIGN4PSIzMCIgY3k9IjE5LjUiIHI9IjkuNSI+CiAgPHN0b3Agb2Zmc2V0PSIwIiBzdG9wLWNvbG9yPSIjOWNmY2U4IiBzdG9wLW9wYWNpdHk9Ii4yMiIvPgogIDxzdG9wIG9mZnNldD0iLjU1IiBzdG9wLWNvbG9yPSIjMTk0MDQ4IiBzdG9wLW9wYWNpdHk9Ii4yNCIvPgogIDxzdG9wIG9mZnNldD0iMSIgc3RvcC1jb2xvcj0iIzBiMDgxNCIgc3RvcC1vcGFjaXR5PSIuMDgiLz4KPC9yYWRpYWxHcmFkaWVudD48cmFkaWFsR3JhZGllbnQgaWQ9ImdsYm90IiBncmFkaWVudFVuaXRzPSJ1c2VyU3BhY2VPblVzZSIgY3g9IjMzLjUiIGN5PSI0NSIgcj0iOS41Ij4KICA8c3RvcCBvZmZzZXQ9IjAiIHN0b3AtY29sb3I9IiM3YjVjZmYiIHN0b3Atb3BhY2l0eT0iLjIyIi8+CiAgPHN0b3Agb2Zmc2V0PSIuNiIgc3RvcC1jb2xvcj0iIzFkMTUzOCIgc3RvcC1vcGFjaXR5PSIuMjQiLz4KICA8c3RvcCBvZmZzZXQ9IjEiIHN0b3AtY29sb3I9IiMwYjA4MTQiIHN0b3Atb3BhY2l0eT0iLjA4Ii8+CjwvcmFkaWFsR3JhZGllbnQ+CjxyYWRpYWxHcmFkaWVudCBpZD0idGciIGdyYWRpZW50VW5pdHM9InVzZXJTcGFjZU9uVXNlIiBjeD0iMzAuNSIgY3k9IjE5LjUiIHI9IjYuMCI+CiAgPHN0b3Agb2Zmc2V0PSIwIiBzdG9wLWNvbG9yPSIjZThmZmY1IiBzdG9wLW9wYWNpdHk9Ii4yMiIvPgogIDxzdG9wIG9mZnNldD0iMSIgc3RvcC1jb2xvcj0iIzIyZjBjOCIgc3RvcC1vcGFjaXR5PSIwIi8+CjwvcmFkaWFsR3JhZGllbnQ+CjxsaW5lYXJHcmFkaWVudCBpZD0iY2ciIGdyYWRpZW50VW5pdHM9InVzZXJTcGFjZU9uVXNlIiB4MT0iMjcuMCIgeTE9IjE5LjgiIHgyPSIzNi4yIiB5Mj0iMTguNSI+CiAgPHN0b3Agb2Zmc2V0PSIwIiBzdG9wLWNvbG9yPSIjZjVmZmVjIiBzdG9wLW9wYWNpdHk9Ii45NCIvPgogIDxzdG9wIG9mZnNldD0iLjQ4IiBzdG9wLWNvbG9yPSIjY2NmZmYyIiBzdG9wLW9wYWNpdHk9Ii42MiIvPgogIDxzdG9wIG9mZnNldD0iMSIgc3RvcC1jb2xvcj0iIzdlZmNlNCIgc3RvcC1vcGFjaXR5PSIuMTAiLz4KPC9saW5lYXJHcmFkaWVudD48L2RlZnM+PHJlY3Qgd2lkdGg9IjY0IiBoZWlnaHQ9IjY0IiByeD0iMTMiIGZpbGw9IiMwZjBhMTciLz48Y2lyY2xlIGN4PSIzMiIgY3k9IjMyIiByPSIyNyIgZmlsbD0idXJsKCNnbG93KSIvPjxnIHRyYW5zZm9ybT0icm90YXRlKDEyIDMyIDMyKSI+CjxwYXRoIGQ9Ik0zMiAzMkMyMiAyNi4yIDE3IDEzLjUgMzIgMTMuNUM0NyAxMy41IDQyIDI2LjIgMzIgMzJaIiBmaWxsPSJ1cmwoI2dsdG9wKSIvPgo8cGF0aCBkPSJNMzIgMzJDMjIgMzcuOCAxNyA1MC41IDMyIDUwLjVDNDcgNTAuNSA0MiAzNy44IDMyIDMyWiIgZmlsbD0idXJsKCNnbGJvdCkiLz4KPHBhdGggZD0iTTMyIDMyQzIyIDI2LjIgMTcgMTMuNSAzMiAxMy41QzQ3IDEzLjUgNDIgMjYuMiAzMiAzMkMyMiAzNy44IDE3IDUwLjUgMzIgNTAuNUM0NyA1MC41IDQyIDM3LjggMzIgMzJaIiBmaWxsPSJub25lIiBzdHJva2U9InVybCgjZykiIHN0cm9rZS13aWR0aD0iNi4yIiBzdHJva2UtbGluZWNhcD0icm91bmQiIHN0cm9rZS1saW5lam9pbj0icm91bmQiLz4KPHBhdGggZD0iTTM5LjU3IDI0Ljk1QzM3Ljg5IDI3LjU4IDM1LjIgMzAuMTQgMzIgMzJDMjguOCAzMy44NiAyNi4xMSAzNi40MiAyNC40MyAzOS4wNSIgZmlsbD0ibm9uZSIgc3Ryb2tlPSJ1cmwoI3dzaCkiIHN0cm9rZS13aWR0aD0iNi42IiBzdHJva2UtbGluZWNhcD0icm91bmQiLz4KPHBhdGggZD0iTTIyLjUzIDE5LjQzQzIyLjUxIDIzLjUzIDI2LjUgMjguODEgMzIgMzJDMzcuNSAzNS4xOSA0MS40OSA0MC40NyA0MS40NyA0NC41NyIgZmlsbD0ibm9uZSIgc3Ryb2tlPSJ1cmwoI2cpIiBzdHJva2Utd2lkdGg9IjYuMiIgc3Ryb2tlLWxpbmVjYXA9InJvdW5kIi8+CjxlbGxpcHNlIGN4PSIzMS40IiBjeT0iMjAuMSIgcng9IjUuNSIgcnk9IjMuNyIgZmlsbD0idXJsKCN0ZykiLz4KPHBhdGggZD0iTTI3LjEgMjAuNkMyNy4wIDE4LjQgMjkuNiAxNy4zIDMzLjIgMTcuNkMzNC45IDE3LjcgMzYuMSAxOC4yIDM2LjMgMTguOEMzNi41IDE5LjMgMzUuOSAxOS41IDM1LjIgMTkuNEMzMy42IDE5LjEgMzEuNiAxOS4yIDMwLjAgMTkuOUMyOS4wIDIwLjQgMjguNCAyMS4xIDI4LjAgMjEuNUMyNy41IDIxLjkgMjcuMSAyMS40IDI3LjEgMjAuNloiIGZpbGw9InVybCgjY2cpIi8+PC9nPjwvc3ZnPgo=";

export const agent = {
  id: "wait",
  name: "WAIT",
  // WAIT reads the user config from `~/.config/wait/config.jsonc` on every
  // OS (`ConfigLoader.ResolveHome` + `.config/wait`). The folder also holds
  // `sessions/`, so `dir` detects WAIT even when `w8` is not on PATH.
  config: "~/.config/wait/config.jsonc",
  format: "json",
  // Top-level key holding the selected model. Magpie writes
  // `magpie/<modelId>` here and puts the model's catalog entry under
  // `provider.magpie.models.<modelId>`, which WAIT hoists to the catalog id
  // `magpie/<modelId>`.
  model: "model",
  prefix: PREFIX,
  bin: "w8",
  dir: "~/.config/wait",
  aliases: ["w8"],
  // Magpie's `merge` writes each member of the objects connect() returns
  // beside the user's own members of the same key and takes only Magpie's
  // members out again on disconnect. `provider.magpie.options` keeps the
  // user's other provider options (headers, timeout) while connected, and
  // `provider.magpie.models` keeps any model entries the user added there.
  // Magpie also records the containers it had to create (`provider`,
  // `provider.magpie`, `options`, `models`) and removes them when empty on
  // disconnect, so removing the wiring leaves no `{}` residue behind.
  merge: ["provider.magpie.options", "provider.magpie.models"],
  // What Magpie's Library writes into WAIT's own files (agentplug.Places):
  //   instructions  ~/.config/wait/AGENTS.md (SystemPromptSources reads it as
  //                 the user-level instructions file)
  //   mcp           ~/.config/wait/config.jsonc, OpenCode shape
  //                 (mcp.servers.<name> / mcp.<name>; normalizer + McpServerConfig
  //                 accept Magpie's opencode format: type local|remote, command
  //                 list, environment, url, headers)
  //   skills        ~/.agents/skills (existing user-level default skill root in
  //                 ConfigLoader; only scanned once the folder exists at start)
  // Library keeps its own marker block in AGENTS.md and merges MCP entries by
  // name, leaving the rest of config.jsonc (model, provider, comments) alone.
  library: {
    instructions: "~/.config/wait/AGENTS.md",
    mcp: "~/.config/wait/config.jsonc",
    mcpFormat: "opencode",
    skills: "~/.agents/skills",
  },
  icon: ICON,
  notice: NOTICE,
};

// Positive integer token limit, or 0 when unknown. WAIT's normalizer warns
// and drops non-positive `limit.context`/`limit.output`, so unknown values
// must be omitted rather than written as 0.
function positiveInt(value) {
  if (typeof value !== "number" || !Number.isFinite(value) || value <= 0) {
    return 0;
  }
  return Math.trunc(value);
}

// A Magpie model as an entry of WAIT's `provider.magpie.models.<id>` map
// (OpenCode v2 model shape, normalized by ConfigLoader.NormalizeModel):
//   name      display name (defaults to the id)
//   limit     { context, output } only when known and positive
//   toolCall  WAIT's tool-calling switch (defaults to true anyway)
//   reasoning true when Magpie reports at least one reasoning effort tier
//   vision    when Magpie knows the model takes images
function modelEntry(model) {
  const entry = {
    name: typeof model.name === "string" && model.name !== "" ? model.name : model.id,
  };
  const context = positiveInt(model.context);
  const output = positiveInt(model.output);
  if (context > 0 || output > 0) {
    entry.limit = {};
    if (context > 0) entry.limit.context = context;
    if (output > 0) entry.limit.output = output;
  }
  entry.toolCall = true;
  entry.reasoning = Array.isArray(model.efforts) && model.efforts.length > 0;
  if (model.images === true) entry.vision = true;
  return entry;
}

// Keys Magpie writes into `~/.config/wait/config.jsonc` when a model is
// picked. Model ids may contain `/` and `.` (e.g. `auto/deepseek-v4.1-flash`);
// the id is used as a plain object key inside `provider.magpie.models`, and
// Magpie's merge expansion escapes it for the key path.
//
// `provider.magpie.options.apiKey` is returned both as the member of the
// `options` object (written beside the user's own options via merge) and as
// a leaf key. Magpie only treats the row as connected, and reports manual
// key edits, while a string-valued key equal to `gateway.key` sits in the
// file; listing the leaf keeps that check on `options.apiKey` (the key that
// actually holds the gateway key).
//
// `provider.magpie.auth` is written as `"apiKey"` because WAIT merges its
// read-only omp compat layer (`~/.omp/agent/models.yml`) under the user
// config, and omp's magpie provider says `auth: none`. WAIT's
// `ProviderAuth.ResolveApiKey` returns null for `auth: none` (even with an
// apiKey), so without this override WAIT sends no `Authorization` header;
// Magpie then cannot tie the request to the `magpie-wait` gateway key and
// falls back to the process name / "other" ("your agent" in Routing).
// Any non-"none" value enables the key; `"apiKey"` names what it is.
export function connect({ gateway, model }) {
  if (!model || typeof model.id !== "string" || model.id === "") {
    throw new Error("WAIT needs a model to write provider.magpie");
  }
  return {
    "provider.magpie.api": "openai-completions",
    "provider.magpie.baseURL": gateway.v1,
    "provider.magpie.auth": "apiKey",
    "provider.magpie.options": { apiKey: gateway.key },
    "provider.magpie.options.apiKey": gateway.key,
    "provider.magpie.models": { [model.id]: modelEntry(model) },
  };
}
