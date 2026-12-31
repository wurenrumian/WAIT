# 配置规格（OpenCode 形状）

- 文件：`~/.config/wait/config.jsonc`（用户级）+ 项目内 `.wait/config.jsonc`（向上查找，多个逐级合并）+ `--config <file>` overlay。
- 格式：JSONC（允许注释与尾逗号）+ `$schema`（发布我们自己的 schema 供编辑器补全/校验）。
- 分层优先级（高 → 低）：managed（预留，占位） > 项目（从当前目录向上，更近层优先） > 用户 > omp/Magpie 只读兼容输入 > 默认值。对象深合并；普通数组默认替换；**`permissions` 规则数组按优先级从高到低前置拼接（高优先级层排在前面），匹配时一律先匹配先生效（first-match-wins）**。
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
| `compaction` | object | `{ auto: true, keepRecentTokens: 20000, reservePercent: 15, reserveMinTokens: 16384, maxTokens: 690000, preSummary: true, preSummaryAtPercent: 0.8 }` |
| `instructions` | array | 额外指令文件/glob 路径（默认还会读 `AGENTS.md`/`WAIT.md`） |
| `skills` | array | skills 目录（`SKILL.md` 渐进披露） |
| `commands` | array | 自定义命令 markdown 目录（可选） |
| `shell` | string/object | `"auto"`（默认）\| `"cmd"` \| `"powershell"` \| `"pwsh"` \| `"git-bash"` \| 路径；对象可带 `{ path, args, timeoutMs }` |
| `tool_output` | object | `{ maxLineChars: 768, inlineMaxBytes: 51200, headBytes: 20480, tailBytes: 20480, tailLines: 500 }` |
| `images` | object | `{ noAutoResize: false, maxDimension: 1568, maxBytes: 524288, evictionStep: 0.25, blockImages: false }` |
| `codeMode` | object | `{ enabled: false, engine: "jint", targets: "mcp", timeoutMs: 30000, memoryLimitMb: 64, maxOutputTokens: 4000 }` |
| `providers` | object | 模型提供方（见下）；支持 `openai-completions` / `openai-responses` / `anthropic-messages` / `google-generative-ai`、无鉴权（`auth: "none"`）与 `promptCacheSessionHeader` |
| `models` | object | 模型表：`id → { provider, api?, name, contextWindow, maxOutput, vision, thinking? }` |
| `websearch` | object | 占位，v0 可不实现 |
| `sessionExport` | object | `{ omp: false, root?: string }`：把 w8 会话额外导出为 omp 兼容 JSONL（见下；**已弃用**：Orca 自定义 ACP 不读该格式，计划随 T-0028 移除） |

### agents

```jsonc
"agents": {
  "build": {
    "description": "Default coding agent",
    "mode": "primary",            // primary（v0）；subagent 占位，v0 忽略不报错
    "model": "magpie/auto/deepseek-v4.1-flash",
    "system": "extra instructions…",
    "permissions": [ { "action": "edit", "resource": "**", "effect": "ask" } ]
  }
}
```

### permissions（有序规则，高优先级层置顶，先匹配先生效）

```jsonc
"permissions": [
  { "action": "read",  "resource": "**",                   "effect": "allow" },
  { "action": "edit",  "resource": "**",                   "effect": "ask"   },
  { "action": "shell", "resource": "rm -rf*",              "effect": "deny"  },
  { "action": "shell", "resource": "**",                   "effect": "ask"   },
  { "action": "mcp",   "resource": "github/*",             "effect": "allow" }
]
```

- 合并顺序：最终规则列表为 `[agent.permissions, managed, project(近→远), user, defaults]`，按序扫描，**命中第一条即生效（first-match-wins）**；这样项目级规则不会被用户级 `**` 兜底吞掉。
- `action`: `read | edit | shell | webfetch | mcp | …`（v0 实现 read/edit/shell/mcp）。
- `resource`: glob（路径、命令前缀、`<server>/<tool>`）；`effect`: `allow | ask | deny`。ask 走 ACP `session/request_permission`。
- 虚拟路径例外：当前会话自身的溢出日志 `local://<N>.log` 由 `read` 内置沙箱校验（仅限 `^\d+\.log$`），默认放行且不触发工作区外权限弹窗。

### mcp（唯一扩展点）

```jsonc
"mcp": {
  "timeout": 30000,
  "servers": {
    "github": { "type": "local",  "command": ["npx", "-y", "@modelcontextprotocol/server-github"], "environment": { "GITHUB_TOKEN": "{env:GITHUB_TOKEN}" }, "enabled": true },
    "magpie": { "type": "remote", "url": "http://127.0.0.1:3425/mcp/magpie/hub/omp", "enabled": true },
    "docs":   { "type": "remote", "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer {env:DOCS_TOKEN}" }, "enabled": false }
  }
}
```

- 传输支持：`local`（stdio 子进程）与 `remote` / `http`（Streamable HTTP，兼容 `~/.omp/agent/mcp.json` 的 `"type": "http"` 写法）。`command` / `headers` 支持 `{env:NAME}` 插值；`enabled: false` 不加载。
- 多源合并优先级（按 server 名称去重）：`config.jsonc`（`mcp.servers`） > ACP `session/new` 传入的 `mcpServers` > `~/.omp/agent/mcp.json`（及项目 `.omp/mcp.json`）只读兼容输入。这样既保证 `config.jsonc` 覆盖权，又避免 Orca `ownMcpServers` 去重导致 Magpie hub 两头漏载。

### providers / models

```jsonc
"providers": {
  "magpie": {
    "api": "openai-completions",
    "baseURL": "http://127.0.0.1:3425/v1",
    "auth": "none",
    "promptCacheSessionHeader": "x-session-affinity"
  },
  "anthropic": { "api": "anthropic-messages", "apiKeyEnv": "ANTHROPIC_API_KEY" }
},
"models": {
  "magpie/auto/deepseek-v4.1-flash": {
    "provider": "magpie",
    "api": "openai-completions",
    "name": "DeepSeek V4.1 Flash",
    "contextWindow": 1048576,
    "maxOutput": 393216,
    "vision": true,
    "thinking": { "mode": "effort", "efforts": ["low", "high", "max"] }
  },
  "magpie/auto/gpt-6.3-astra": {
    "provider": "magpie",
    "api": "openai-responses",
    "name": "GPT-6.3 Astra",
    "contextWindow": 922000,
    "maxOutput": 128000,
    "vision": true,
    "thinking": { "mode": "effort", "efforts": ["low", "medium", "high"] }
  }
}
```

- 兼容输入（只读，不回写）：启动时从 `PI_CODING_AGENT_DIR`（默认 `~/.omp/agent`）**只读导入** `models.yml`（Magpie 维护的路由模型表）和 `config.yml` 的 `modelRoles.default` 作为低优先级兼容输入；`config.jsonc` 显式配置的同名 provider/model/default 优先生效。**`w8` 不再覆写 `~/.omp/agent/models.yml`**，避免与 Magpie 互相覆盖。

### shell

```jsonc
"shell": "auto"   // 或 "cmd" | "powershell" | "pwsh" | "git-bash" | "/bin/sh" 或 { "path": "…", "args": ["-c"], "timeoutMs": 120000 }
```

### images / tool_output / compaction / codeMode

见 [上下文策略](./context-policy.md) 的默认值；三个键的字段名与默认值直接对齐 omp 文档（`images.noAutoResize`、`images.evictionStep`、`compaction.keepRecentTokens` 等），便于对照。

## 默认值（关键项）

- `model`: 无（必须配置或 `WAIT_MODEL`）
- `mcp.timeout`: 30000
- `compaction.auto`: true；`keepRecentTokens`: 20000；`preSummary`: true（达到自动压缩阈值 80% 时在 turn 结束后的空闲期后台预摘要）；`preSummaryAtPercent`: 0.8
- `shell`: auto
- `images.noAutoResize`: false；`maxDimension`: 1568；`maxBytes`: 524288；`evictionStep`: 0.25；`blockImages`: false
- `tool_output`: 见上；`read` 默认读 300 行（`read.defaultLimit`）
- `codeMode.enabled`: false
- `sessionExport.omp`: false（默认不写 `~/.omp/agent`）；`sessionExport.root`: 无（依次取 `OMP_AGENT_DIR`、`PI_CODING_AGENT_DIR`、`~/.omp/agent`）

### sessionExport（omp 兼容 JSONL，默认关闭；已弃用，待 T-0028 移除）

```jsonc
"sessionExport": {
  "omp": true,                    // 默认 false：关闭时绝不写 omp 目录
  "root": null                    // 可选覆盖 omp agent 根；null 时用 OMP_AGENT_DIR / PI_CODING_AGENT_DIR / ~/.omp/agent
}
```

- 开启后每个 turn 结束（成功/取消/失败）及会话关闭时，把当前会话整文件原子重写到 `~/.omp/agent/sessions/<编码cwd>/<timestamp>_<sessionId>.jsonl`（编码规则同 omp：临时目录 `-tmp-…`、home 下 `-…`、其他绝对路径 `--D--path--`）。
- 只重写本会话自己的导出文件；不覆盖/删除既有的其他 omp 会话文件。写失败只记 trace，不影响 turn。
- 行结构对齐 omp：`title`、`session`（version 3 / id / timestamp / cwd）、`model_change`（model）、`message`（role: `user` / `assistant` / `toolResult`，content parts: `text` / `thinking` / `toolCall` / `image`，toolCall `arguments` 为对象）、`compaction`（summary）；每条事件带 `id`/`parentId` 链。

## 与 OpenCode 的字段对照（已核对 `https://opencode.ai/config.json` v2）

- 沿用：`$schema`、`model`、`default_agent`、`agents`、`permissions`、`mcp.servers`、`compaction`、`instructions`、`commands`、`skills`、`shell`、`providers/models`、`websearch`。
- OpenCode v2 里已弃用/我们忽略：`plugin`、`provider`、`small_model`、`theme`、`keybinds`、`tui`、`formatter`、`lsp`、`share`、`watcher`、`snapshots`、`policies`、`plugin`。
- 我们新增（OpenCode 没有）：`codeMode`、`tool_output`、`images`（omp 语义照搬）、`agents[].permissions` 覆盖。
