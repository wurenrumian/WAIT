// Behavioral tests for the WAIT Magpie agent plugin.
//
// Run with: node --test tests/agent.test.mjs
//
// Magpie's agent-plugin runtime (internal/agentplug + internal/agent/plugged.go)
// is not available to Node, so this file carries a small but faithful mimic of
// the parts the plugin relies on:
//   - JSONC text edits that keep comments and layout (internal/edit json.go):
//     insert/patch key paths, delete key paths, collapse a now-empty parent to {}
//   - per-key stash -> write -> restore, `merge` key expansion, and the
//     empty-container cleanup recorded for `merge` keys (plugged.go)
// The mimic mirrors the current Go implementation so the round-trip assertions
// (especially byte-identical restore) mean what Magpie actually does.

import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, existsSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { agent, connect } from "../wait.agent.js";

const HERE = dirname(fileURLToPath(import.meta.url));
const PLUGIN_DIR = resolve(HERE, "..");
const PKG_PATH = resolve(PLUGIN_DIR, "package.json");
const pkg = JSON.parse(readFileSync(PKG_PATH, "utf8"));
const agentSource = readFileSync(resolve(PLUGIN_DIR, "wait.agent.js"), "utf8");
// Normalize checkout line endings: the embedded base64 encodes the LF version
// of icon.svg, and Windows checkouts turn it into CRLF.
const iconSvg = readFileSync(resolve(PLUGIN_DIR, "icon.svg"), "utf8").replace(/\r\n/g, "\n");
const expectedIcon = `data:image/svg+xml;base64,${Buffer.from(iconSvg).toString("base64")}`;

const GATEWAY = { url: "http://127.0.0.1:3425", v1: "http://127.0.0.1:3425/v1", key: "magpie-wait" };

// ---------------------------------------------------------------------------
// Minimal JSONC editor mirroring internal/edit/json.go (insertKey, setJSONBytes,
// delJSONBytes) closely enough for the key paths this plugin writes.
// ---------------------------------------------------------------------------

function stripJsonc(text) {
  const out = text.split("");
  let i = 0;
  while (i < text.length) {
    const c = text[i];
    if (c === '"') {
      i++;
      while (i < text.length) {
        if (text[i] === "\\") {
          i += 2;
          continue;
        }
        if (text[i] === '"') {
          i++;
          break;
        }
        i++;
      }
      continue;
    }
    if (c === "/" && text[i + 1] === "/") {
      while (i < text.length && text[i] !== "\n") {
        out[i] = " ";
        i++;
      }
      continue;
    }
    if (c === "/" && text[i + 1] === "*") {
      out[i] = " ";
      out[i + 1] = " ";
      i += 2;
      while (i < text.length && !(text[i] === "*" && text[i + 1] === "/")) {
        if (text[i] !== "\n") out[i] = " ";
        i++;
      }
      if (i < text.length) {
        out[i] = " ";
        out[i + 1] = " ";
        i += 2;
      }
      continue;
    }
    i++;
  }
  const blanked = out.join("");
  const result = blanked.split("");
  i = 0;
  while (i < blanked.length) {
    if (blanked[i] === '"') {
      i++;
      while (i < blanked.length) {
        if (blanked[i] === "\\") {
          i += 2;
          continue;
        }
        if (blanked[i] === '"') {
          i++;
          break;
        }
        i++;
      }
      continue;
    }
    if (blanked[i] === ",") {
      let j = i + 1;
      while (j < blanked.length && /\s/.test(blanked[j])) j++;
      if (blanked[j] === "}" || blanked[j] === "]") result[i] = " ";
    }
    i++;
  }
  return result.join("");
}

function parseJsonc(text) {
  return JSON.parse(stripJsonc(text));
}

function parseTree(text) {
  let i = 0;
  const ws = () => {
    while (i < text.length && /\s/.test(text[i])) i++;
  };
  function readString() {
    const start = i;
    i++;
    while (i < text.length) {
      if (text[i] === "\\") {
        i += 2;
        continue;
      }
      if (text[i] === '"') {
        i++;
        return JSON.parse(text.slice(start, i));
      }
      i++;
    }
    throw new Error("unterminated string");
  }
  function parseValue() {
    ws();
    const start = i;
    const c = text[i];
    if (c === "{") {
      i++;
      const members = [];
      ws();
      if (text[i] === "}") {
        i++;
        return { type: "object", start, end: i, members };
      }
      for (;;) {
        ws();
        if (text[i] === "}") {
          i++;
          return { type: "object", start, end: i, members };
        }
        const keyStart = i;
        const key = readString();
        const keyEnd = i;
        ws();
        if (text[i] !== ":") throw new Error(`expected ':' at ${i}`);
        i++;
        ws();
        const valueStart = i;
        const node = parseValue();
        members.push({ key, keyStart, keyEnd, valueStart, valueEnd: node.end, node });
        ws();
        if (text[i] === ",") {
          i++;
          continue;
        }
        if (text[i] === "}") {
          i++;
          return { type: "object", start, end: i, members };
        }
        throw new Error(`expected ',' or '}' at ${i}`);
      }
    }
    if (c === "[") {
      i++;
      ws();
      if (text[i] === "]") {
        i++;
        return { type: "array", start, end: i };
      }
      for (;;) {
        ws();
        if (text[i] === "]") {
          i++;
          return { type: "array", start, end: i };
        }
        parseValue();
        ws();
        if (text[i] === ",") {
          i++;
          continue;
        }
        if (text[i] === "]") {
          i++;
          return { type: "array", start, end: i };
        }
        throw new Error(`expected ',' or ']' at ${i}`);
      }
    }
    if (c === '"') {
      readString();
      return { type: "string", start, end: i };
    }
    while (i < text.length && !/[\s,}\]]/.test(text[i])) i++;
    return { type: "primitive", start, end: i };
  }
  return parseValue();
}

// splitPath / unescapeKey / gjson.Escape, as internal/edit/json.go and
// gjson use them for key paths.
function splitPath(keyPath) {
  const parts = [];
  let start = 0;
  for (let i = 0; i < keyPath.length; i++) {
    if (keyPath[i] === "\\") {
      i++;
      continue;
    }
    if (keyPath[i] === ".") {
      parts.push(keyPath.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(keyPath.slice(start));
  return parts;
}

function unescapeKey(part) {
  let out = "";
  for (let i = 0; i < part.length; i++) {
    if (part[i] === "\\" && i + 1 < part.length) i++;
    out += part[i];
  }
  return out;
}

function gjsonEscape(comp) {
  let out = "";
  for (const ch of comp) {
    const c = ch.codePointAt(0);
    const safe =
      (c >= 97 && c <= 122) ||
      (c >= 65 && c <= 90) ||
      (c >= 48 && c <= 57) ||
      c <= 32 ||
      c > 126 ||
      c === 95 ||
      c === 45 ||
      c === 58;
    out += safe ? ch : "\\" + ch;
  }
  return out;
}

class RawText {
  constructor(text) {
    this.text = text;
  }
}

function lookup(tree, parts) {
  let node = tree;
  let member = null;
  for (const part of parts) {
    if (!node || node.type !== "object") return null;
    member = node.members.find((m) => m.key === unescapeKey(part));
    if (!member) return null;
    node = member.node;
  }
  return { node, member };
}

function rawAt(raw, keyPath) {
  if (raw.trim() === "") return null;
  const stripped = stripJsonc(raw);
  let tree;
  try {
    tree = parseTree(stripped);
  } catch {
    return null;
  }
  const hit = lookup(tree, splitPath(keyPath));
  if (!hit) return null;
  return raw.slice(hit.node.start, hit.node.end);
}

function stringAt(raw, keyPath) {
  const value = rawAt(raw, keyPath);
  if (value === null) return "";
  try {
    const parsed = JSON.parse(value);
    return typeof parsed === "string" ? parsed : "";
  } catch {
    return "";
  }
}

function lineIndent(raw, pos) {
  const start = raw.lastIndexOf("\n", Math.max(0, pos - 1)) + 1;
  let i = start;
  while (i < raw.length && (raw[i] === " " || raw[i] === "\t")) i++;
  return raw.slice(start, i);
}

function indentUnit(raw, pos, base) {
  const nl = raw.indexOf("\n", pos);
  if (nl >= 0) {
    const next = lineIndent(raw, nl + 1);
    if (next.length > base.length && next.startsWith(base)) return next.slice(base.length);
  }
  if (base.includes("\t") || raw.includes("\n\t")) return "\t";
  return "  ";
}

function prettyValue(value, prefix, unit) {
  if (value instanceof RawText) return value.text;
  const text = JSON.stringify(value, null, unit);
  return text.replace(/\n/g, "\n" + prefix);
}

function formatAt(raw, pos, value) {
  if (value instanceof RawText) return value.text;
  if (!raw.includes("\n")) return JSON.stringify(value);
  const base = lineIndent(raw, pos);
  const unit = indentUnit(raw, pos, base);
  return prettyValue(value, base, unit);
}

function nest(parts, value) {
  let out = value;
  for (let i = parts.length - 1; i >= 0; i--) out = { [unescapeKey(parts[i])]: out };
  return out;
}

function matchBrace(text, open) {
  let depth = 0;
  let inString = false;
  for (let i = open; i < text.length; i++) {
    const c = text[i];
    if (inString) {
      if (c === "\\") i++;
      else if (c === '"') inString = false;
      continue;
    }
    if (c === '"') inString = true;
    else if (c === "{") depth++;
    else if (c === "}") {
      depth--;
      if (depth === 0) return i;
    }
  }
  return -1;
}

function insertKey(raw, stripped, open, key, value) {
  const close = matchBrace(stripped, open);
  if (close < 0) throw new Error("no enclosing object");
  const k = JSON.stringify(key);
  const pretty = raw.includes("\n");
  const emptyRaw = raw.slice(open + 1, close).trim() === "";
  const hasMembers = stripped.slice(open + 1, close).trim() !== "";
  if (!pretty) {
    const v = value instanceof RawText ? value.text : JSON.stringify(value);
    let ins = k + ":" + v;
    if (hasMembers) ins += ",";
    return raw.slice(0, open + 1) + ins + raw.slice(open + 1);
  }
  const base = lineIndent(raw, open);
  const unit = indentUnit(raw, open, base);
  const child = base + unit;
  const kv = child + k + ": " + prettyValue(value, child, unit);
  if (emptyRaw) {
    return raw.slice(0, open) + "{\n" + kv + "\n" + base + "}" + raw.slice(close + 1);
  }
  if (!hasMembers) {
    return raw.slice(0, open + 1) + "\n" + kv + raw.slice(open + 1);
  }
  return raw.slice(0, open + 1) + "\n" + kv + "," + raw.slice(open + 1);
}

function setOne(raw, keyPath, value) {
  if (raw.trim() === "") raw = "{}\n";
  const stripped = stripJsonc(raw);
  const parts = splitPath(keyPath);
  const tree = parseTree(stripped);
  for (let i = parts.length; i >= 1; i--) {
    const hit = lookup(tree, parts.slice(0, i));
    if (!hit) continue;
    if (i === parts.length || hit.node.type !== "object") {
      const replacement = formatAt(raw, hit.node.start, nest(parts.slice(i), value));
      return raw.slice(0, hit.node.start) + replacement + raw.slice(hit.node.end);
    }
    return insertKey(raw, stripped, hit.node.start, unescapeKey(parts[i]), nest(parts.slice(i + 1), value));
  }
  return insertKey(raw, stripped, tree.start, unescapeKey(parts[0]), nest(parts.slice(1), value));
}

function delOne(raw, keyPath) {
  if (raw.trim() === "") return raw;
  let out = raw;
  let stripped = stripJsonc(out);
  const tree = parseTree(stripped);
  const parts = splitPath(keyPath);
  const hit = lookup(tree, parts);
  if (!hit || hit.node.start === 0) return out;

  const a = hit.member.keyStart;
  const b = hit.node.end;
  const isWs = (c) => c === " " || c === "\t" || c === "\n" || c === "\r";
  const pastLineEnd = (text, idx) => {
    if (text.startsWith("\r\n", idx)) return idx + 2;
    if (text[idx] === "\n") return idx + 1;
    return idx;
  };
  const ls = out.lastIndexOf("\n", Math.max(0, a - 1)) + 1;
  const alone = out.slice(ls, a).trim() === "";
  let j = b;
  while (j < stripped.length && isWs(stripped[j])) j++;

  if (j < stripped.length && stripped[j] === ",") {
    let from = a;
    let to = j + 1;
    if (alone) {
      from = ls;
      to = pastLineEnd(out, to);
    }
    out = out.slice(0, from) + out.slice(to);
  } else {
    // Last member: drop its own trailing comma (if JSONC has one) first.
    let t = b;
    while (t < stripped.length && isWs(stripped[t])) t++;
    if (t < stripped.length && stripped[t] === ",") {
      out = out.slice(0, t) + out.slice(t + 1);
      stripped = stripJsonc(out);
    }
    let from = a;
    let to = b;
    if (alone) {
      from = ls;
      let e = to;
      while (e < out.length && (out[e] === " " || out[e] === "\t")) e++;
      const p = pastLineEnd(out, e);
      if (p > e) to = p;
    }
    out = out.slice(0, from) + out.slice(to);
    let k = a;
    while (k > 0 && isWs(stripped[k - 1])) k--;
    if (k > 0 && stripped[k - 1] === ",") {
      out = out.slice(0, k - 1) + out.slice(k);
    }
  }

  // Collapse a now-empty parent object to {}.
  const s2 = stripJsonc(out);
  let parent;
  if (parts.length > 1) {
    const ph = lookup(parseTree(s2), parts.slice(0, -1));
    parent = ph ? ph.node : null;
  } else {
    parent = parseTree(s2);
  }
  if (parent && parent.type === "object" && parent.members.length === 0) {
    const open = parent.start;
    const close = parent.end - 1;
    if (close > open && out.slice(open + 1, close).trim() === "") {
      out = out.slice(0, open) + "{}" + out.slice(close + 1);
    }
  }
  return out;
}

function delKeys(raw, paths) {
  let out = raw;
  for (const path of paths) out = delOne(out, path);
  return out;
}

function setKeys(raw, kvs) {
  let out = raw;
  for (const kv of kvs) out = setOne(out, kv.path, kv.value);
  return out;
}

// ---------------------------------------------------------------------------
// Mimic of internal/agent/plugged.go for a JSON config with `model` and merge keys.
// ---------------------------------------------------------------------------

const ABSENT = Symbol("absent");

function merged(out, merge) {
  const kvs = [];
  for (const m of merge) {
    const v = out[m];
    if (v && typeof v === "object" && !Array.isArray(v)) {
      delete out[m];
      for (const k of Object.keys(v).sort()) {
        kvs.push({ path: `${m}.${gjsonEscape(k)}`, value: v[k] });
      }
    }
  }
  return kvs;
}

function madeContainers(text, merge) {
  const out = [];
  for (const m of merge) {
    const parts = m.split(".");
    for (let i = 1; i <= parts.length; i++) {
      const k = parts.slice(0, i).join(".");
      if (rawAt(text, k) === null && !out.includes(k)) out.push(k);
    }
  }
  return out;
}

function newState() {
  return { had: new Map(), made: [], ref: "", mark: "", value: "", wrote: {}, wired: false };
}

function put(st, text, kvs) {
  const wrote = new Set();
  for (const kv of kvs) {
    wrote.add(kv.path);
    if (st.had.has(kv.path)) continue;
    const raw = rawAt(text, kv.path);
    st.had.set(kv.path, raw === null ? ABSENT : raw);
  }
  const del = [];
  const restored = [];
  for (const k of [...st.had.keys()].sort()) {
    if (wrote.has(k)) continue;
    const v = st.had.get(k);
    if (v === ABSENT) del.push(k);
    else restored.push({ path: k, value: new RawText(v) });
    st.had.delete(k);
  }
  text = delKeys(text, del);
  return setKeys(text, [...kvs, ...restored]);
}

function restore(st, text) {
  const del = [];
  const restored = [];
  for (const k of [...st.had.keys()].sort()) {
    const v = st.had.get(k);
    if (v === ABSENT) del.push(k);
    else restored.push({ path: k, value: new RawText(v) });
  }
  st.had.clear();
  text = delKeys(text, del);
  text = setKeys(text, restored);
  for (let i = st.made.length - 1; i >= 0; i--) {
    const raw = rawAt(text, st.made[i]);
    if (raw !== null && isEmptyObject(raw)) text = delKeys(text, [st.made[i]]);
  }
  st.made = [];
  return text;
}

function isEmptyObject(raw) {
  try {
    const v = parseJsonc(raw);
    return v !== null && typeof v === "object" && !Array.isArray(v) && Object.keys(v).length === 0;
  } catch {
    return false;
  }
}

function stillWired(text, st, gatewayKey) {
  if (st.mark === "") return true;
  const v = stringAt(text, st.mark);
  return v !== "" && (v === st.value || v === gatewayKey || v === "magpie-wait");
}

// Magpie's wire(false, modelId): call connect(), expand merge keys, write
// connect's keys plus `model = prefix + ref`, stash what each key held first.
function wire(st, text, { model, gatewayKey = GATEWAY.key, prefix = agent.prefix, merge = agent.merge }) {
  const out = connect({ gateway: GATEWAY, model, models: [model] });
  const was = st.wired && stillWired(text, st, gatewayKey);
  const kvs = merged(out, merge);
  delete out["model"];
  kvs.push({ path: "model", value: prefix + model.id });
  let mark = "";
  const strs = {};
  for (const k of Object.keys(out).sort()) {
    kvs.push({ path: k, value: out[k] });
    if (typeof out[k] === "string") {
      strs[k] = out[k];
      if (out[k] === gatewayKey && mark === "") mark = k;
    }
  }
  if (!was) {
    st.had = new Map();
    st.made = madeContainers(text, merge);
  }
  const next = put(st, text, kvs);
  st.ref = model.id;
  st.mark = mark;
  st.value = gatewayKey;
  st.wrote = strs;
  st.wired = true;
  return next;
}

function unwire(st, text) {
  const next = restore(st, text);
  st.ref = "";
  st.mark = "";
  st.value = "";
  st.wrote = {};
  st.wired = false;
  return next;
}

function leafPaths(value, prefix = "") {
  const out = [];
  if (value && typeof value === "object" && !Array.isArray(value)) {
    for (const [k, v] of Object.entries(value)) {
      const path = prefix ? `${prefix}.${k}` : k;
      out.push(...leafPaths(v, path));
    }
  } else {
    out.push(prefix);
  }
  return out;
}

// ---------------------------------------------------------------------------
// Test fixtures
// ---------------------------------------------------------------------------

const USER_CONFIG = `{
  // WAIT user config — hand-edited
  "$schema": "https://wait.example/config.schema.json",
  "model": "openai/gpt-5",
  "provider": {
    /* user's own provider, untouched by Magpie */
    "openai": {
      "api": "openai-completions",
      "options": { "apiKey": "sk-user" }
    }
  },
  "permissions": [
    { "action": "read", "resource": "*", "effect": "allow" },
  ]
}
`;

const FRESH_CONFIG = `{
  // fresh WAIT config (no provider block yet)
  "model": "openai/gpt-5",
  "permissions": [
    { "action": "read", "resource": "*", "effect": "allow" }
  ]
}
`;

const MAGPIE_PROVIDER_CONFIG = `{
  // user already configured provider.magpie by hand
  "model": "openai/gpt-5",
  "provider": {
    "magpie": {
      "options": {
        "headers": { "X-Mine": "1" }
      },
      "models": {
        "mine/own": { "name": "Mine" }
      }
    }
  }
}
`;

const CLAUDE = {
  id: "anthropic/claude-sonnet-4-5",
  name: "Claude Sonnet 4.5",
  context: 200000,
  output: 64000,
  images: true,
  efforts: ["low", "high"],
};

const ROUTING_GROUP = {
  id: "auto/deepseek-v4.1-flash",
  name: "DeepSeek V4.1 Flash",
  context: 1048576,
  output: 393216,
  images: false,
  efforts: ["low", "high", "max"],
};

// ---------------------------------------------------------------------------
// Metadata & icon
// ---------------------------------------------------------------------------

test("package.json declares the agent plugin and matches the module's icon", () => {
  assert.equal(pkg.name, "magpie-agent-wait");
  assert.equal(pkg.version, "0.1.0");
  assert.equal(pkg.type, "module");
  assert.equal(pkg.license, "MIT");
  const rootLicense = readFileSync(resolve(PLUGIN_DIR, "../../LICENSE"), "utf8");
  assert.ok(rootLicense.startsWith("MIT License"), "repository root LICENSE is MIT");
  for (const kw of ["magpie", "magpie-plugin", "agent", "wait"]) {
    assert.ok(pkg.keywords.includes(kw), `keywords include ${kw}`);
  }
  assert.equal(pkg.scripts.test, "node --test tests/agent.test.mjs");
  assert.equal(pkg.dependencies, undefined);

  assert.equal(pkg.magpie.name, "WAIT");
  assert.equal(pkg.magpie.agent, "./wait.agent.js");
  assert.equal(pkg.magpie.icon, expectedIcon);
  assert.equal(agent.icon, expectedIcon);
  assert.ok(iconSvg.includes("<svg") && iconSvg.includes("viewBox=\"9.15 9.15 45.7 45.7\""));
  // Transparent cutout: no background tile, so the mark sits directly on the
  // Agents row / Installed list surface at 16-20px.
  assert.ok(!iconSvg.includes("<rect"));
  assert.equal(
    iconSvg,
    readFileSync(resolve(PLUGIN_DIR, "icon-orca.svg"), "utf8").replace(/\r\n/g, "\n"),
  );

  for (const lang of ["en", "zh"]) {
    const summary = pkg.magpie.summary[lang];
    assert.equal(typeof summary, "string");
    assert.ok(summary.length > 0 && Buffer.byteLength(summary) <= 300);
  }

  // magpie.agent resolves relative to the package directory and is a file.
  const agentFile = resolve(PLUGIN_DIR, pkg.magpie.agent);
  assert.ok(existsSync(agentFile));
  assert.equal(agentFile, resolve(PLUGIN_DIR, "wait.agent.js"));

  // No main/exports: Magpie loads the package only as an agent module, not
  // as a provider/middleware host module.
  assert.equal(pkg.main, undefined);
  assert.equal(pkg.exports, undefined);

  // moejs sandbox: no Node APIs or imports.
  assert.doesNotMatch(agentSource, /^\s*import\b/m);
  assert.doesNotMatch(agentSource, /\brequire\s*\(/);
  assert.doesNotMatch(agentSource, /\bnode:/);
  assert.doesNotMatch(agentSource, /\bprocess\./);
});

test("agent declaration matches WAIT's contract", () => {
  assert.equal(agent.id, "wait");
  assert.match(agent.id, /^[a-z0-9][a-z0-9._-]{0,63}$/);
  assert.equal(agent.name, "WAIT");
  assert.equal(agent.config, "~/.config/wait/config.jsonc");
  assert.equal(agent.format, "json");
  assert.equal(agent.model, "model");
  assert.equal(agent.prefix, "magpie/");
  assert.equal(agent.bin, "w8");
  assert.equal(agent.dir, "~/.config/wait");
  assert.deepEqual(agent.aliases, ["w8"]);
  for (const alias of agent.aliases) {
    assert.match(alias, /^[a-z0-9][a-z0-9._-]{0,63}$/);
    assert.notEqual(alias, agent.id);
  }
  assert.deepEqual(agent.merge, ["provider.magpie.options", "provider.magpie.models"]);
  assert.deepEqual(agent.library, {
    instructions: "~/.config/wait/AGENTS.md",
    mcp: "~/.config/wait/config.jsonc",
    mcpFormat: "opencode",
    skills: "~/.agents/skills",
  });
  assert.match(agent.notice, /restart/i);
  assert.match(agent.notice, /new .*session/i);
  assert.match(agent.notice, /w8/);

  // Paths are portable: ~ only, no drive letters or /home/.
  assert.doesNotMatch(agent.config, /^[A-Za-z]:/);
  assert.doesNotMatch(agent.dir, /^[A-Za-z]:/);
  assert.doesNotMatch(agent.config, /^\/home\//);

  // No own() export: Magpie lists WAIT's own model as it is.
  assert.equal(typeof connect, "function");
});

// ---------------------------------------------------------------------------
// connect()
// ---------------------------------------------------------------------------

test("connect writes the gateway and selected model entry for a normal model", () => {
  const out = connect({ gateway: GATEWAY, model: CLAUDE, models: [CLAUDE] });
  assert.deepEqual(Object.keys(out).sort(), [
    "provider.magpie.api",
    "provider.magpie.auth",
    "provider.magpie.baseURL",
    "provider.magpie.models",
    "provider.magpie.options",
    "provider.magpie.options.apiKey",
  ]);
  assert.equal(out["provider.magpie.api"], "openai-completions");
  assert.equal(out["provider.magpie.baseURL"], GATEWAY.v1);
  // WAIT's omp compat layer has `auth: none` for magpie; override it so the
  // gateway key is sent and Magpie attributes calls to the `wait` agent.
  assert.equal(out["provider.magpie.auth"], "apiKey");
  assert.deepEqual(out["provider.magpie.options"], { apiKey: GATEWAY.key });
  assert.equal(out["provider.magpie.options.apiKey"], GATEWAY.key);
  assert.deepEqual(out["provider.magpie.models"], {
    "anthropic/claude-sonnet-4-5": {
      name: "Claude Sonnet 4.5",
      limit: { context: 200000, output: 64000 },
      toolCall: true,
      reasoning: true,
      vision: true,
    },
  });
  // The plugin never returns the top-level `model` key: Magpie writes it as prefix + id.
  assert.equal(out.model, undefined);
});

test("connect keeps a routing-group id intact as the models map key", () => {
  const out = connect({ gateway: GATEWAY, model: ROUTING_GROUP, models: [ROUTING_GROUP] });
  const models = out["provider.magpie.models"];
  assert.deepEqual(Object.keys(models), ["auto/deepseek-v4.1-flash"]);
  assert.deepEqual(models["auto/deepseek-v4.1-flash"], {
    name: "DeepSeek V4.1 Flash",
    limit: { context: 1048576, output: 393216 },
    toolCall: true,
    reasoning: true,
  });
  assert.equal(models["auto/deepseek-v4.1-flash"].vision, undefined);
  // Magpie's merge expansion escapes the id for the key path.
  assert.equal(gjsonEscape(ROUTING_GROUP.id), "auto\\/deepseek-v4\\.1-flash");
});

test("connect omits limit when context/output are unknown and never writes 0", () => {
  const bare = connect({
    gateway: GATEWAY,
    model: { id: "local/llama-3", name: "Llama 3" },
    models: [],
  });
  const entry = bare["provider.magpie.models"]["local/llama-3"];
  assert.deepEqual(entry, { name: "Llama 3", toolCall: true, reasoning: false });
  assert.equal("limit" in entry, false);
  assert.equal("vision" in entry, false);

  const partial = connect({
    gateway: GATEWAY,
    model: { id: "local/qwen", name: "Qwen", context: 32768, output: 0, contextWindow: 999 },
    models: [],
  });
  assert.deepEqual(partial["provider.magpie.models"]["local/qwen"].limit, { context: 32768 });

  const onlyOutput = connect({
    gateway: GATEWAY,
    model: { id: "local/small", name: "Small", output: 4096 },
    models: [],
  });
  assert.deepEqual(onlyOutput["provider.magpie.models"]["local/small"].limit, { output: 4096 });

  const negative = connect({
    gateway: GATEWAY,
    model: { id: "local/weird", name: "Weird", context: -1, output: null },
    models: [],
  });
  assert.equal("limit" in negative["provider.magpie.models"]["local/weird"], false);

  // Name falls back to the id.
  const unnamed = connect({ gateway: GATEWAY, model: { id: "local/no-name" }, models: [] });
  assert.equal(unnamed["provider.magpie.models"]["local/no-name"].name, "local/no-name");
});

test("connect throws without a model instead of writing a broken entry", () => {
  assert.throws(() => connect({ gateway: GATEWAY }), /needs a model/);
  assert.throws(() => connect({ gateway: GATEWAY, model: { id: "" } }), /needs a model/);
});

test("connect answers well under a second", () => {
  const started = performance.now();
  connect({ gateway: GATEWAY, model: ROUTING_GROUP, models: [ROUTING_GROUP] });
  assert.ok(performance.now() - started < 1000);
});

// ---------------------------------------------------------------------------
// Magpie round-trip: connect -> switch -> disconnect on JSONC configs
// ---------------------------------------------------------------------------

test("connect adds provider.magpie + model entry and disconnect restores the user's JSONC byte-for-byte", () => {
  const st = newState();
  const before = parseJsonc(USER_CONFIG);
  let text = wire(st, USER_CONFIG, { model: CLAUDE });

  const after = parseJsonc(text);
  // User content kept, comments intact.
  assert.equal(after.$schema, before.$schema);
  assert.deepEqual(after.provider.openai, before.provider.openai);
  assert.deepEqual(after.permissions, before.permissions);
  assert.ok(text.includes("// WAIT user config — hand-edited"));
  assert.ok(text.includes("/* user's own provider, untouched by Magpie */"));
  assert.ok(text.includes("sk-user"));

  // Magpie's keys written.
  assert.equal(after.model, "magpie/anthropic/claude-sonnet-4-5");
  assert.equal(after.provider.magpie.api, "openai-completions");
  assert.equal(after.provider.magpie.baseURL, GATEWAY.v1);
  assert.equal(after.provider.magpie.auth, "apiKey");
  assert.equal(after.provider.magpie.options.apiKey, GATEWAY.key);
  assert.deepEqual(after.provider.magpie.models[CLAUDE.id], {
    name: "Claude Sonnet 4.5",
    limit: { context: 200000, output: 64000 },
    toolCall: true,
    reasoning: true,
    vision: true,
  });

  // No writes outside the returned keys: every new leaf path is under provider.magpie.
  const beforeLeaves = new Set(leafPaths(before));
  for (const path of leafPaths(after)) {
    if (beforeLeaves.has(path)) continue;
    assert.ok(path.startsWith("provider.magpie."), `unexpected new key ${path}`);
  }
  // Connected state: Magpie marks the row connected by a string key holding the gateway key.
  assert.equal(st.mark, "provider.magpie.options.apiKey");
  assert.equal(stillWired(text, st, GATEWAY.key), true);
  assert.deepEqual(Object.keys(st.wrote).sort(), [
    "provider.magpie.api",
    "provider.magpie.auth",
    "provider.magpie.baseURL",
    "provider.magpie.options.apiKey",
  ]);

  // Disconnect puts every key back and removes the containers Magpie made.
  const restored = unwire(st, text);
  assert.equal(restored, USER_CONFIG);
  assert.equal(st.wired, false);
  assert.equal(st.mark, "");
  assert.equal(st.had.size, 0);
  assert.equal(st.made.length, 0);
});

test("switch replaces the selected model and its entry, then disconnect restores the original file", () => {
  const st = newState();
  let text = wire(st, USER_CONFIG, { model: CLAUDE });
  text = wire(st, text, { model: ROUTING_GROUP });

  const after = parseJsonc(text);
  assert.equal(after.model, "magpie/auto/deepseek-v4.1-flash");
  assert.deepEqual(Object.keys(after.provider.magpie.models), [ROUTING_GROUP.id]);
  assert.deepEqual(after.provider.magpie.models[ROUTING_GROUP.id], {
    name: "DeepSeek V4.1 Flash",
    limit: { context: 1048576, output: 393216 },
    toolCall: true,
    reasoning: true,
  });
  assert.deepEqual(after.provider.openai, parseJsonc(USER_CONFIG).provider.openai);
  assert.ok(text.includes("// WAIT user config — hand-edited"));
  assert.equal(stillWired(text, st, GATEWAY.key), true);

  const restored = unwire(st, text);
  assert.equal(restored, USER_CONFIG);
});

test("disconnect on a config with no provider block leaves no empty containers", () => {
  const st = newState();
  let text = wire(st, FRESH_CONFIG, { model: ROUTING_GROUP });

  const after = parseJsonc(text);
  assert.equal(after.model, "magpie/auto/deepseek-v4.1-flash");
  assert.equal(after.provider.magpie.api, "openai-completions");
  assert.equal(after.provider.magpie.baseURL, GATEWAY.v1);
  assert.equal(after.provider.magpie.options.apiKey, GATEWAY.key);
  assert.deepEqual(after.provider.magpie.models[ROUTING_GROUP.id], {
    name: "DeepSeek V4.1 Flash",
    limit: { context: 1048576, output: 393216 },
    toolCall: true,
    reasoning: true,
  });
  assert.ok(text.includes("// fresh WAIT config (no provider block yet)"));
  assert.deepEqual(after.permissions, parseJsonc(FRESH_CONFIG).permissions);

  const restored = unwire(st, text);
  assert.equal(restored, FRESH_CONFIG);
});

test("the user's own provider.magpie options and model entries stay while connected and come back untouched", () => {
  const st = newState();
  let text = wire(st, MAGPIE_PROVIDER_CONFIG, { model: CLAUDE });

  const after = parseJsonc(text);
  assert.deepEqual(after.provider.magpie.options, { headers: { "X-Mine": "1" }, apiKey: GATEWAY.key });
  assert.deepEqual(after.provider.magpie.models["mine/own"], { name: "Mine" });
  assert.deepEqual(after.provider.magpie.models[CLAUDE.id], {
    name: "Claude Sonnet 4.5",
    limit: { context: 200000, output: 64000 },
    toolCall: true,
    reasoning: true,
    vision: true,
  });
  assert.ok(text.includes("// user already configured provider.magpie by hand"));

  text = wire(st, text, { model: ROUTING_GROUP });
  const switched = parseJsonc(text);
  assert.deepEqual(Object.keys(switched.provider.magpie.models).sort(), ["mine/own", ROUTING_GROUP.id].sort());

  const restored = unwire(st, text);
  assert.equal(restored, MAGPIE_PROVIDER_CONFIG);
});

test("picking WAIT's own model (or leaving magpie) never touches the user's model and file", () => {
  // Magpie only calls the plugin's connect() for its own models; for the
  // agent's own model it restores whatever was stashed (nothing here) and
  // leaves the user's model value alone. The plugin also exports no own().
  const st = newState();
  const untouched = unwire(st, USER_CONFIG);
  assert.equal(untouched, USER_CONFIG);
  assert.equal(parseJsonc(untouched).model, "openai/gpt-5");
  assert.deepEqual(parseJsonc(untouched).provider, parseJsonc(USER_CONFIG).provider);
  assert.equal(st.had.size, 0);
  assert.equal(st.made.length, 0);
});

test("a manual edit of the gateway key is noticed by Magpie's connected check", () => {
  const st = newState();
  const text = wire(st, USER_CONFIG, { model: CLAUDE });
  const edited = text.replace(GATEWAY.key, "user-typed-key");
  assert.equal(stillWired(edited, st, GATEWAY.key), false);
});
