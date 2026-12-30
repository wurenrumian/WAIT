# Orca 兼容契约

Orca 版本基线：本机 **1.4.327**（`D:\Orca\resources\orcad-template\orcad-server.js` 与 `app.asar.unpacked`，2026-12-29 发布）。Orca 是闭源 Electron 应用；以下契约来自直接读打包代码。

## Orca 的 ACP 支持现状

- **22 个内置 ACP 适配器**（硬编码 agent id，源码 `vot` 数组）：
  `grok, opencode, opencode2, omp, copilot, kimi, cursor, hermes, kiro, goose, aug(auggie), kilo, mimo-code, minimax-code, gemini, droid, qwen-code, cline, devin, codebuddy, dsh, qoder-cn`（另 `dzr` 不是 ACP）。
- agent id 是硬编码枚举；源码对未知 id 报 `"not a known agent"`。`customAgentCommand` 只用于 commit / PR / branch 单次操作，不是 chat agent。
- 插件 manifest 的 `agentHarnesses` 字段被保留且**必须为空**（`"must be empty for now"`）；插件无法注册 agent。
- **ACP Registry**（`https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json`）在本版只当**更新源**（cursor、devin 等内置 agent 的版本/二进制下载），不是安装任意新 agent 的入口。
- 上游正在做自定义 ACP（仅从搜索到的 PR/issue 片段，合并状态未验证）：`#90052`（custom ACP/CLI agents 注册）、`#90066`（自定义 ACP 子代理 + CLI webhook）、`#65748`（设置页列出 ACP Registry 并可装/更新/删）、`#76854/#76858`（内置 Custom ACP agent + `agent.configureCustomAcp` 插件 API）、`#58166`（Bots 接受 `custom-acp-*`）、issue `#73749`（要求自定义 ACP）与 `#86276`（抱怨插件不能注册标准 ACP CLI）。
- 结论：**现在只能借壳**；Orca 发布自定义 ACP 后可直接注册标准 ACP server，方言层改为通用，不再伪装。

## 为什么借 omp 的壳

- 版本门控、指令注入、技能注入、模型列表、会话历史全部已从源码摸清（见下）。
- Orca 对 omp 的指令注入只靠一个参数 `--append-system-prompt=<tempfile>`（读文件即可），技能走 `--plugin-dir`；不像 opencode2 需要 `OPENCODE_CONFIG_CONTENT` JSON 环境变量合并 + 临时 `OPENCODE_CONFIG_DIR` overlay；不像 kimi/hermes/goose/gemini/qwen/cline/copilot 往仓库里写文件。
- 本机已装 omp（`~/.omp`），Magpie 的 `ls/library/plugin` 都认 `~/.omp/agent`；替换后 Magpie 集成面不变。

### 其它壳的注入方式（对比记录）

| 壳 | 指令注入方式 | 技能 | 模型列表 | 版本门 | 评价 |
|---|---|---|---|---|---|
| **omp** | `--append-system-prompt=<file>` | `--plugin-dir`（技能目录当插件目录） | ACP session + `--session-dir` | 17.0.5 / 18.1.9 / 19.3.0 | 中等，已完全摸清 |
| opencode / opencode2 | 临时 `OPENCODE_CONFIG_DIR` overlay + env | `OPENCODE_CONFIG_CONTENT` JSON | session（v2）/命令（v1） | 1.18.31/2.0.14 | 注入协议最重 |
| grok | `sessionMeta.rules`（不落盘） | `--plugin-dir`（≥1.0.44） | ACP `initialize` | 无 | 最干净，但显示 Grok 品牌，方言 xBm 未知 |
| qoder-cn | `--append-system-prompt-file <file>` | 无 | 命令 `--list-models` 解析 | 无 | 最窄，但小众 |
| kiro | `sessionMeta.kiro.steering` | 无 | 命令解析 | 3.1.0 | 干净，命令解析 |
| copilot | 写仓库 `.github/instructions/orca.instructions.md` + env | `COPILOT_SKILLS_DIRS` | session | 1.0.88 | 污染仓库 |
| kimi / hermes / goose / gemini / qwen-code / cline | 写仓库文件（`.kimi-code/AGENTS.md`、`.hermes.md`、`.goosehints`、`GEMINI.md`、`QWEN.md`、`.cline/rules/orca.md`） | 无 | 多为命令 | 各自 | 排除 |

## omp 适配器契约（源码逐条核对）

### 启动

- 命令：`omp acp [--plugin-dir <dir>]... [--model <m>]`；核对 `lGm`/`iGm` 确认 `--plugin-dir` 主要来自 Orca 的 `skillRoots`（技能目录），而非重度依赖 Orca 自身 TS 扩展。
- env：`PI_NO_PTY=1`；`PI_CODING_AGENT_DIR`（omp agent 目录，默认 `~/.omp/agent`；支持 `PI_PROFILE`/`OMP_PROFILE` 映射到 `~/.omp/profiles/<p>/agent`）。
- 指令：`--append-system-prompt=<临时文件>`（读文件、并入系统提示）。
- 版本：`--version` 解析；`minimumVersions: ["17.0.5"]`；特性门控 18.1.9（模型选择器解析）、18.12.6（`ownMcpServers` 读取）、19.3.0（等所有 provider）等 —— **报 19.x** 走新版分支。
- 模型发现：`kind: "session"`，`listingNamesConfiguredModel: true`，`argsInSessionFolder: (dir, args) => [...args, "--session-dir", dir]`。**Orca 从 ACP `session/new` 响应的 `models`（`{ availableModels, currentModelId }`）与 `configOptions` 获取模型列表**。
- `modelConfigFiles`（`models.yml` / `models.yaml` / `config.yml` / `config.yaml`）：在 `omp` 上主要用于计算 discovery 缓存指纹（文件变动触发重新列模型），并非由 Orca 直接解析 YAML 渲染模型列表。
- 会话历史：Orca 的 `transcriptImport` / `sessionHistory` 读 omp 的会话存储（`~/.omp/agent/sessions/<编码cwd>/*.jsonl`）；v0 不写该格式 → 仅丢 Orca 的搜索/历史导入，不影响聊天。
- 自有 MCP 去重（`$Fi` / `dtP`）：版本 ≥ `18.12.6` 时，Orca 会读取 `~/.omp/agent/mcp.json` / `.omp/mcp.json` 作为 `ownMcpServers` 并在传给 `session/new` 的 `mcpServers` 里按名称去重；同时 `dtP` 会按 `agentCapabilities.mcpCapabilities.http` 过滤 HTTP MCP。因此 `w8` 需声明 `mcpCapabilities: { http: true }` 并只读兼容 `~/.omp/agent/mcp.json`。
- 权限模式：`omp` 适配器在 Orca 源码里**未定义 `permissionModeConfig`**（与 `antigravity`/`kimi` 不同），UI 切换权限模式的具体生效方式待 M0 实测记录。

### 方言（QBm）精确契约（已从源码核对正则与字段）

- **协议版本**：`initialize` 响应必须返回 `protocolVersion: 1`（整数 `1`，`Tet = 1`，否则 Orca 直接断连）。
- **忙碌**：JSON-RPC error `-32003`，data 满足 `{ reason: "session_busy" }`（配合 Orca `B2r` 重试队列）。
- **模型切换**：
  - 文本命令 `/model <id>`：成功回复必须精确匹配 `/^Model set to (\S+)\.$/`；未知模型以 `Unknown model: ` 开头；无 API key 含 `No API key`。
  - ACP RPC 拒绝：错误码 `-32603` 且 `data.details` 以 `Unknown ACP model: ` 或 `No model selected.` 开头。
- **上下文报告 `/context`（`GBm`）**：
  - 首行严格匹配 `/^Context window: (\d+) tokens \((\d+)% used\)$/u`（纯数字无逗号）。
  - 明细行严格匹配 `/^ {2}(\S.*?) +\[[\u2588\u2591]+\] +\d+% +(\d+) tokens$/u`（精确 2 个前导空格、必须用 `[█░]` 进度条，且至少一项未映射类别 token > 0；任一行不匹配整份返回 `null`）；`Auto-compact buf` 与 `Free` 会被映射。
- **压缩回执（`jwC` / `qwC`）**：成功匹配 `/^Compaction complete\. Tokens: (\d+) -> (\d+) /`（**注意末尾必须有空格**）；失败/跳过匹配 `compaction failed`、`nothing to compact` / `already compacted`。
- **plan 结束回复**：`planEndsReply: true` —— 在 `replying` 阶段收到非空 `plan` 更新会把状态切到 `wakeup-after-reply`，下一次 `tool_call` 或文本会触发新 UI 气泡边界；发送 `plan` 需避开正文中途无意拆段。
- **工具卡片**：`normalizeToolUpdate`（`UwC`）对 `$ ` 开头的 shell 输出做去重与 `exitCode` 提取（直接给结构化 `rawOutput: { stdout, stderr, exitCode }` 更稳）；`write` 带 `rawInput.path` → 规范化为 `Write`。
- **失败分类**：`Provider request failed: ...`（限流/用量识别）；`authenticationRequired`（`-32603` 且 `data.details` 以 `No API key found for ` 开头）；`sessionLost`（`-32603` 且 `data.details` 为 `ACP cancel cleanup timed out` 或 `Unsupported ACP session: <id>`）；通知 `_omp/retry/end`。
- **会话转向（`sessionSteering: live` / `QYt`）**：仅当 `session/new` 返回 `_meta.steering.supported === true` 时启用，Orca 发扩展方法 `_session/steering`（`{ sessionId, prompt }`），期待 `{ outcome: "injected" | "promptRequired" | "failed" }`；v0 未实现时不要声明 `_meta.steering`。
- **技能描述**：工具/命令名以 `skill:` 开头时取描述。

### chat UI 消费的 session/update

`agent_message_chunk`、`agent_thought_chunk`、`tool_call`、`tool_call_update`、`plan`（及 Orca 扩展的 plan 事件）、`available_commands_update`、`current_mode_update`、`config_option_update`、`session_info_update`、`usage_update`、`compaction_update`、`compaction_summary_chunk`。

### ACP 方法（最小集）

`initialize`（clientCapabilities 含 `elicitation.form`）、`session/new`（cwd、mcpServers）、`session/prompt`、`session/cancel`、`session/load`（恢复）；反向请求 `session/request_permission`（allow_once/allow_always/reject_once/reject_always）。

- 帧格式：NDJSON，每行一个 JSON-RPC 2.0 消息（默认上限 16 MiB，`gDr = 16*1024*1024`）。
- 工具调用字段：`toolCallId`、`title`、`kind`（read/edit/execute/search/think/fetch/other）、`status`、`content`、`locations`（文件 chip）。

## 与 Orca / Magpie 共享状态的约定

- **只读兼容，不覆写 `~/.omp/agent/`**：本机 `~/.omp/agent/models.yml` 与 `mcp.json` 由 Magpie 维护，`config.yml` 的 `modelRoles.default` 也由 Magpie 写入。`w8` 启动时将其作为**只读兼容输入**（`config.jsonc` 优先级更高），绝不反写 `models.yml`，避免与 Magpie 互相覆盖。
- **模型列表出口**：统一通过 ACP `session/new` 的 `models` 字段返回给 Orca（不再靠写 `models.yml` 投影）。
- **项目内配置**：`~/.config/wait/config.jsonc` 为唯一真源；如需与本机 omp 环境彻底隔离，可通过 `agentDefaultEnv.omp` 单独指定 `PI_CODING_AGENT_DIR`。

## 设置示例（Orca 侧）

- `agentCmdOverrides.omp` = `D:\Project\WAIT\...\w8.exe`（或安装路径）
- `agentDefaultEnv.omp`（按需）：`PI_CODING_AGENT_DIR`
- `agentDefaultArgs.omp`（按需）：`["--no-update-check"]` 等（w8 接受并忽略未知参数）

## 待验证（M0 spike）

1. Orca 启动 omp 时的真实 argv / env / stdin 消息（打日志，确认 `--append-system-prompt`、`--session-dir`、`--plugin-dir`、`--model`、`PI_CODING_AGENT_DIR` 与 `session/new.mcpServers` 实际内容）。
2. `session/new` 返回 `models: { availableModels, currentModelId }` 与 `configOptions`（含 effort）在 Orca UI 下拉框中的渲染细节。
3. Orca UI 切换权限模式（ask / accept-edits / auto / full-access）时对 omp 壳的实际影响（是否全在 Orca 侧拦截 `session/request_permission`）。
4. `session/request_permission` 挂起期间用户点击 Cancel（`session/cancel`）的双工取消行为。
