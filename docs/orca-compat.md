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

- 命令：`omp acp [--plugin-dir <dir>]... [--model <m>]`；带技能时 `--plugin-dir` 指向技能目录（`pluginDirs`）；Orca 自己插件也走 `--plugin-dir`。
- env：`PI_NO_PTY=1`；`PI_CODING_AGENT_DIR`（omp agent 目录，默认 `~/.omp/agent`；支持 `PI_PROFILE`/`OMP_PROFILE` 映射到 `~/.omp/profiles/<p>/agent`）。
- 指令：`--append-system-prompt=<临时文件>`（读文件、并入系统提示）。
- 版本：`--version` 解析；`minimumVersions: ["17.0.5"]`；特性门控 18.1.9（模型选择器解析）、19.3.0（等所有 provider）等 —— **报 19.x** 走新版分支。
- 模型发现：`kind: "session"`，`listingNamesConfiguredModel: true`，`argsInSessionFolder: (dir, args) => [...args, "--session-dir", dir]`（可能带该参数列会话/模型）。
- 模型配置文件（Orca 直接读）：`PI_CODING_AGENT_DIR`（或 profile 目录）下的 `models.yml` / `models.yaml` / `config.yml` / `config.yaml`。
- 会话历史：Orca 的 `transcriptImport` / `sessionHistory` 读 omp 的会话存储（`~/.omp/agent/sessions/<编码cwd>/*.jsonl`）；v0 不写该格式 → 仅丢 Orca 的搜索/历史导入，不影响聊天。
- 技能根 / instructions / 自有 MCP 配置：Orca 有 `skillRoots`、`instructions`、`ownMcpServers` 读取逻辑（`~/.omp/agent/mcp.json`、`.mcp.json`、`.omp/mcp.json` 等）。

### 方言（QBm）必做约定

- **忙碌**：JSON-RPC error `-32003`，data 满足 `{ reason: "session_busy" }`。
- **模型切换**：Orca 发文本命令 `/model <id>`；拒绝判定：回复以 `Unknown ACP model: ` 开头；无模型：`No model selected.`；解析从版本 18.1.9 起支持选择器。
- **上下文报告 `/context`**：首行 `Context window: <N> tokens (<P>% used)`，其后每类一行 `  <name> [progressbar] <p>% <N> tokens`；类名如 `Auto-compact buf`、`Free` 会被映射。
- **压缩回执**：解析 `compaction failed: ...`、skipped、`tokensBefore`/`tokensAfter`。
- **plan 结束回复**：`planEndsReply: true`（收到 plan 更新视为本轮结束）。
- **工具卡片**：`normalizeToolUpdate`；`write` → `Write` 名称规范化。
- **失败分类**：`Provider request failed: ...`（限流/用量识别）；`authenticationRequired`；`sessionLost`；通知 `_omp/retry/end`。
- **会话转向（sessionSteering）**：live。
- **技能描述**：工具/命令名以 `skill:` 开头时取描述。

### chat UI 消费的 session/update

`agent_message_chunk`、`agent_thought_chunk`、`tool_call`、`tool_call_update`、`plan`（及 Orca 扩展的 plan 事件）、`available_commands_update`、`current_mode_update`、`config_option_update`、`session_info_update`、`usage_update`、`compaction_update`、`compaction_summary_chunk`。

### ACP 方法（最小集）

`initialize`（clientCapabilities 含 `elicitation.form`）、`session/new`（cwd、mcpServers）、`session/prompt`、`session/cancel`、`session/load`（恢复）；反向请求 `session/request_permission`（allow_once/allow_always/reject_once/reject_always）。

- 帧格式：NDJSON，每行一个 JSON-RPC 2.0 消息（源码有 "NDJSON line exceeds max" 上限）。
- 工具调用字段：`toolCallId`、`title`、`kind`（read/edit/execute/search/think/fetch/other）、`status`、`content`、`locations`（文件 chip）。

## 与 Orca 共享状态的约定

- **模型配置投影**：运行时从自己的 `config.jsonc` 生成 `~/.omp/agent/models.yml`（若 `PI_CODING_AGENT_DIR` 指向别处则写那里）。Orca 从该文件读模型列表/efforts。
- **Magpie 模型切换**：Magpie 写 `~/.omp/agent/config.yml` 的 `modelRoles`（`magpie ls` 认可）。运行时启动时读 `modelRoles.default` 作为兼容输入；与自己的 `model` 冲突时，以「后写者为准」或配置里显式 precedence（实现时定，记入 TASKS）。
- **项目内配置**：`~/.config/wait/config.jsonc` 为真源；omp 目录下只放投影/兼容输入。

## 设置示例（Orca 侧）

- `agentCmdOverrides.omp` = `D:\Project\WAIT\...\w8.exe`（或安装路径）
- `agentDefaultEnv.omp`（按需）：`PI_CODING_AGENT_DIR`
- `agentDefaultArgs.omp`（按需）：`["--no-update-check"]` 等（w8 接受并忽略未知参数）

## 待验证（spike）

1. Orca 启动 omp 时的真实 argv / env / stdin 消息（打日志，确认 `--append-system-prompt`、`--session-dir`、`--plugin-dir`、`PI_CODING_AGENT_DIR` 是否都出现）。
2. 模型列表到底走 ACP session 还是读 `models.yml`（两样都实现前，先看请求日志）。
3. Orca 对 `--plugin-dir`（Orca 自身扩展）的依赖：忽略后哪些 UI 特性缺失（预计：composer draft、ask/plan review 元数据、subagent 统计）。
4. `/context`、`/model` 解析正则的精确格式（从 orcad-server 的 `JwC`/`qwC`/`GBm`/`$Ri` 等函数再核对）。
