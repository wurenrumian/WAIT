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

// Provisional icon: the "w8" draft (monochrome, currentColor), embedded as
// a data URL so the plugin needs no hosted HTTPS picture. Magpie decodes a
// `data:image/` URI, stores the SVG and shows it on the Agents row the same
// way a provider icon is shown (internal/provider/plugin_icon.go). Replace
// icon.svg and re-embed this string (package.json's magpie.icon carries the
// same value; tests/agent.test.mjs keeps the three in sync).
const ICON =
  "data:image/svg+xml;base64,PHN2ZyBmaWxsPSJjdXJyZW50Q29sb3IiIGhlaWdodD0iMWVtIiBzdHlsZT0iZmxleDpub25lO2xpbmUtaGVpZ2h0OjEiIHZpZXdCb3g9IjAgMCAzMiAzMiIgd2lkdGg9IjFlbSIgeG1sbnM9Imh0dHA6Ly93d3cudzMub3JnLzIwMDAvc3ZnIj48dGl0bGU+V0FJVDwvdGl0bGU+PHBhdGggZD0iTTMgOGwzLjYgMTVMMTAuNiAxM2w0IDEwTDE4LjIgOCIgZmlsbD0ibm9uZSIgc3Ryb2tlPSJjdXJyZW50Q29sb3IiIHN0cm9rZS13aWR0aD0iMyIgc3Ryb2tlLWxpbmVjYXA9InJvdW5kIiBzdHJva2UtbGluZWpvaW49InJvdW5kIj48L3BhdGg+PGNpcmNsZSBjeD0iMjQuNiIgY3k9IjEyLjMiIHI9IjMuNCIgZmlsbD0ibm9uZSIgc3Ryb2tlPSJjdXJyZW50Q29sb3IiIHN0cm9rZS13aWR0aD0iMi42Ij48L2NpcmNsZT48Y2lyY2xlIGN4PSIyNC42IiBjeT0iMjEuNiIgcj0iMy45IiBmaWxsPSJub25lIiBzdHJva2U9ImN1cnJlbnRDb2xvciIgc3Ryb2tlLXdpZHRoPSIyLjYiPjwvY2lyY2xlPjwvc3ZnPgo=";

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
export function connect({ gateway, model }) {
  if (!model || typeof model.id !== "string" || model.id === "") {
    throw new Error("WAIT needs a model to write provider.magpie");
  }
  return {
    "provider.magpie.api": "openai-completions",
    "provider.magpie.baseURL": gateway.v1,
    "provider.magpie.options": { apiKey: gateway.key },
    "provider.magpie.options.apiKey": gateway.key,
    "provider.magpie.models": { [model.id]: modelEntry(model) },
  };
}
