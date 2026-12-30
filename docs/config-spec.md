# 配置规格（OpenCode 形状）

- 文件：`~/.config/wait/config.jsonc`（用户级）+ 项目内 `.wait/config.jsonc`（向上查找，多个逐级合并）+ `--config <file>` overlay。
- 格式：JSONC（允许注释与尾逗号）+ `$schema`（发布我们自己的 schema 供编辑器补全/校验）。
- 分层优先级（高 → 低）：managed（预留，占位） > 项目（从根到当前目录逐级） > 用户 > 默认值。对象深合并；数组默认替换（`permissions` 规则数组按序拼接，后者优先）。
- 未知顶层键：忽略并 warning；`lsp`、`plugins`、`plugin`、`formatter`、`snapshots`、`watcher`、`share`、`policies` 明确忽略（可直接抄 OpenCode 配置不报错）。
- 命令：`w8 config dump [--json]` 打印最终合并结果与来源；`w8 config schema` 打印 JSON Schema。
- 环境变量可覆盖：`WAIT_CONFIG`（overlay 路径）、`WAIT_MODEL`（默认模型）等（v0 最少）。

## v0 顶层键

| 键 | 类型 | 说明 |
|---|---|---|
| `$schema` | string | schema URL/路径 |
| `model` | string | 默认模型 id（`provider/model` 或模型表中 id） |
| `default_agent` | string | 默认 agent 名（`agents` 的键） |
| `agents` | map | 见下 |
| `permissions` | array | 有序规则：`{ action, resource, effect }` |
| `mcp` | object | `mcp.servers`（map）+ `mcp.timeout`（默认 30000ms） |
| `compaction` | object | `{ auto: true, keepRecentTokens: 20000, reservePercent: 15, reserveMinTokens: 16384, maxTokens: 690000 }` |
| `instructions` | array | 额外指令文件/glob 路径（默认还会读 `AGENTS.md`/`WAIT.md`） |
| `skills` | array | skills 目录（`SKILL.md` 渐进披露） |
| `commands` | array | 自定义命令 markdown 目录（可选） |
| `shell` | string/object | `"auto"`（默认）\| `"cmd"` \| `"powershell"` \| `"pwsh"` \| `"git-bash"` \| 路径；对象可带 `{ path, args, timeoutMs }` |
| `tool_output` | object | `{ maxLineChars: 768, inlineMaxBytes: 51200, headBytes: 20480, tailBytes: 20480, tailLines: 500 }` |
| `images` | object | `{ noAutoResize: false, maxDimension: 1568, maxBytes: 524288, evictionStep: 0.25, blockImages: false }` |
| `codeMode` | object | `{ enabled: false, engine: "jint", targets: "mcp", timeoutMs: 30000, memoryLimitMb: 64, maxOutputTokens: 4000 }` |
| `providers` | object | 模型提供方（见下）；`baseURL` 默认指向 Magpie gateway 的 `/v1` 时走 OpenAI-compatible |
| `models` | object | 模型表：`id → { provider, name, contextWindow, maxOutput, vision, efforts? }` |
| `websearch` | object | 占位，v0 可不实现 |

### agents

```jsonc
"agents": {
  "build": {
    "description": "Default coding agent",
    "mode": "primary",            // primary | subagent
    "model": "magpie/auto",
    "system": "extra instructions…",
    "permissions": [ { "action": "edit", "resource": "**", "effect": "ask" } ]
  }
}
```

### permissions（有序规则，先匹配先生效）

```jsonc
"permissions": [
  { "action": "read",  "resource": "**",                   "effect": "allow" },
  { "action": "edit",  "resource": "**",                   "effect": "ask"   },
  { "action": "shell", "resource": "rm -rf*",              "effect": "deny"  },
  { "action": "shell", "resource": "**",                   "effect": "ask"   },
  { "action": "mcp",   "resource": "github/*",             "effect": "allow" }
]
```

- `action`: `read | edit | shell | webfetch | mcp | …`（v0 实现 read/edit/shell/mcp）。
- `resource`: glob（路径、命令前缀、`<server>/<tool>`）；`effect`: `allow | ask | deny`。ask 走 ACP `session/request_permission`。

### mcp（唯一扩展点）

```jsonc
"mcp": {
  "timeout": 30000,
  "servers": {
    "github": { "type": "local", "command": ["npx", "-y", "@modelcontextprotocol/server-github"], "environment": { "GITHUB_TOKEN": "{env:GITHUB_TOKEN}" }, "enabled": true },
    "docs":   { "type": "remote", "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer {env:DOCS_TOKEN}" }, "enabled": false }
  }
}
```

- `command` 可引用 `{env:NAME}` 插值；`enabled:false` 不加载。启动为子进程（stdio）或 HTTP；lazy + 空闲回收；每个 server 独立权限与超时。

### providers / models

```jsonc
"providers": {
  "magpie": { "type": "openai-compatible", "baseURL": "http://127.0.0.1:<port>/v1", "apiKeyEnv": "MAGPIE_API_KEY" },
  "anthropic": { "type": "anthropic", "apiKeyEnv": "ANTHROPIC_API_KEY" }
},
"models": {
  "magpie/auto": { "provider": "magpie", "name": "Auto", "contextWindow": 200000, "maxOutput": 16000, "vision": true }
}
```

- 投影：`w8` 启动时生成 `~/.omp/agent/models.yml`（或 `PI_CODING_AGENT_DIR` 下）供 Orca 模型选择器读取；格式对齐 omp（见 orca-compat.md）。
- 兼容输入：读 `~/.omp/agent/config.yml` 的 `modelRoles.default`（Magpie 写入）作为模型选择的兼容来源。

### shell

```jsonc
"shell": "auto"   // 或 "cmd" | "powershell" | "pwsh" | "git-bash" | "/bin/sh" 或 { "path": "…", "args": ["-c"], "timeoutMs": 120000 }
```

### images / tool_output / compaction / codeMode

见 [上下文策略](./context-policy.md) 的默认值；三个键的字段名与默认值直接对齐 omp 文档（`images.noAutoResize`、`images.evictionStep`、`compaction.keepRecentTokens` 等），便于对照。

## 默认值（关键项）

- `model`: 无（必须配置或 `WAIT_MODEL`）
- `mcp.timeout`: 30000
- `compaction.auto`: true；`keepRecentTokens`: 20000
- `shell`: auto
- `images.noAutoResize`: false；`maxDimension`: 1568；`maxBytes`: 524288；`evictionStep`: 0.25；`blockImages`: false
- `tool_output`: 见上；`read` 默认读 300 行（`read.defaultLimit`）
- `codeMode.enabled`: false

## 与 OpenCode 的字段对照（已核对 `https://opencode.ai/config.json` v2）

- 沿用：`$schema`、`model`、`default_agent`、`agents`、`permissions`、`mcp.servers`、`compaction`、`instructions`、`commands`、`skills`、`shell`、`providers/models`、`websearch`。
- OpenCode v2 里已弃用/我们忽略：`plugin`、`provider`、`small_model`、`theme`、`keybinds`、`tui`、`formatter`、`lsp`、`share`、`watcher`、`snapshots`、`policies`、`plugin`。
- 我们新增（OpenCode 没有）：`codeMode`、`tool_output`、`images`（omp 语义照搬）、`agents[].permissions` 覆盖。
