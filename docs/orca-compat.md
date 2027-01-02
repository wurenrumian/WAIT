# Orca 兼容契约

Orca 版本基线：本机安装 **1.4.329**（`D:\Orca\resources\orcad-template\orcad-server.js` 与 `app.asar`，2026-12-31 更新后的包）；最新 release **v1.4.330**（2027-01-02）。以下契约来自直接读打包代码（1.4.327–1.4.329）与 v1.4.330 上游 PR/compare。Orca 是闭源 Electron 应用。

## Orca 的 ACP 支持现状（2026-12-30 复核）

- **22 个内置 ACP 适配器**仍在（`grok, opencode, opencode2, omp, copilot, kimi, cursor, hermes, kiro, goose, aug, kilo, mimo-code, minimax-code, gemini, droid, qwen-code, cline, devin, codebuddy, dsh, qoder-cn`）。
- **已支持自定义 ACP agent**：设置 schema 有 `customAcpAgents` 数组，注册的 `id` 直接作为 chat agent id 出现在 agent 列表（`(settings.customAcpAgents ?? []).map(m => ({ agent: m.id, displayName: m.name }))`）；也支持按 ACP Registry 条目安装自定义 ACP 运行时（落盘 `agent-runtimes/custom-acp/<registryId>`）。
- 因此 **Orca 接入只走「自定义 ACP agent」**；`agentCmdOverrides.omp` 借壳已退役（下文 omp 契约仅作历史参考）。自定义适配器 `transcriptImport: null`，也不读 omp 会话 JSONL——omp JSONL 导出不再需要。
- 限制（源码可见）：automations 里非内置 `agentId` 且非 `bot` 会报 `custom ACP agent "<id>" is only supported on bot automations.`；普通 chat 不受此限。渲染层 UI 入口（设置页文案）未在压缩的 renderer 包里核实，以实机为准。

## 自定义 ACP agent 注册（默认接入路径）

配置形状（`orcad-server.js` 设置 schema，`.strict()`）：

```jsonc
// Orca settings 的 customAcpAgents 数组元素
{
  "id": "wait",                     // ^[A-Za-z][A-Za-z0-9_-]{0,63}$，且排除保留名
  "name": "WAIT (w8)",              // ≤80 字符，显示名
  "command": "D:\\Project\\WAIT\\out\\win-x64\\w8.exe", // ≤1024
  "args": ["acp"],                  // ≤64 项，固定参数
  "env": { "WAIT_SESSION_DIR": "..." }, // 可选；变量名受限（禁 __proto__/constructor/prototype），值 ≤4096
  "fullAccessArgs": [],             // 可选 ≤32 项；未配置 permissionModes 且 fullAccess 时追加在 args 之后
  "permissionModes": {},            // 可选；定义各权限模式对应的 ACP 参数/模式
  "loginCommand": []                // 可选 ≤32 项
}
```

适配器实际行为（`KAf(e)`）：

- 启动：`command` + `[...args, ...(fullAccess && !permissionModes ? fullAccessArgs : [])]`，`env` 为配置值；**不会**注入 `--session-dir`、`--append-system-prompt`、`--plugin-dir`、`--model` 等内置参数。
- 方言：`dialect = WIt`（**通用 ACP 方言**，不是 omp 的 `vJm`）。通用方言没有 `sessionSteering`、`planEndsReply`、`normalizeToolUpdate`、`compactionReply`、`contextReport`、`modelCommand`、`promptBusy(-32003)`、`promptFailure`、`authenticationRequired`、`sessionLost` 等 omp 专用逻辑；这些只对内置 omp 适配器生效。
- 模型发现：`{ kind: "session", listingNamesConfiguredModel: false, listsOnDemand: true }` → 从 `session/new`（或 `session/load`）响应的 `models: { availableModels, currentModelId }` 读取；模型切换由 Orca 发 **标准 ACP `session/set_model`**（`{sessionId, modelId}`，响应 schema 为 looseObject，可回 `{modelId}` 或空）。
- 会话恢复：`keepsEverySession: true`，`sessionHistory.parseResumeArgs = null`（不追加 resume 参数）；会走 `session/load`（`loadSession: true` 时）。请求带 `{sessionId, cwd, mcpServers}`，响应 `models?` 可选。
- 权限：未配置 `permissionModes` 时按标准 ACP 走 `session/request_permission`（`allow_once/allow_always/reject_once/reject_always`）；`initialize` 的 `clientCapabilities` 含 `elicitation.form`。
- 会话默认存储：`w8` 不依赖 Orca 传 `--session-dir`，默认落 `~/.config/wait/sessions`（`WAIT_SESSION_DIR` 可覆盖），因此跨重启可 `session/load`。

**当前实现（T-0028 清理后）**：`w8 acp` 标准 `initialize` / `session/new` / `session/load` / `session/prompt` / `session/cancel` / `session/set_model` / `session/set_mode` + 反向 `session/request_permission`、`models` 与 `modes` 字段、扩展 `usage_update` / `compaction_update` / `session_info_update` 直接可用；方言类为 `Dialect/OrcaAcpDialect.cs`。已删除 omp 壳专用 argv（`--plugin-dir`/`--append-system-prompt`/`--session-dir`/`--model`）、live steering（`_meta.steering` 与 `_session/steering` 返回 `-32601`）、`_omp/retry/end`、`planEndsReply` 等分支；`/model` 文本回执、`/context` 进度条行、`compaction` 回执保留为稳定文本格式。`~/.omp/agent` 仅作只读配置兼容输入。

## 历史参考：omp 适配器契约（已退役，代码已于 T-0028 清理）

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
- 权限模式：`omp` 适配器在 Orca 源码里**未定义 `permissionModeConfig`**（与 `antigravity`/`kimi` 不同）；w8 自身实现 ACP `full`/`ask` 模式（`session/set_mode` + `current_mode_update`，见上文“会话模式”），自定义 ACP 通用方言下走标准 ACP，不做 omp 的权限模式映射。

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
- **文件 diff 透明性**：`tool_call` 与 `tool_call_update` 走 `AcpToolCallUpdate` 形状（ACP 字段名为 `content`，不是 `toolContent`）；`edit`/`write` 在 `content` 数组中附带完整 `{type:"diff", path, oldText?, newText}`（整文件前后文，创建文件省略 `oldText`），并始终带 `locations`（文件 chip）；`ask` 模式的权限请求 `toolCall` 同样附带 diff 预览与 `locations`。`edit` 的文本输出仍按 20 hunk/200 字符截断，只影响模型上下文与文本卡，不影响 diff 块。
- **失败分类**：`Provider request failed: ...`（限流/用量识别）；`authenticationRequired`（`-32603` 且 `data.details` 以 `No API key found for ` 开头）；`sessionLost`（`-32603` 且 `data.details` 为 `ACP cancel cleanup timed out` 或 `Unsupported ACP session: <id>`）；通知 `_omp/retry/end`。
- **会话转向（`sessionSteering: live` / `QYt`）**：仅当 `session/new` 返回 `_meta.steering.supported === true` 时启用，Orca 发扩展方法 `_session/steering`（`{ sessionId, prompt }`），期待 `{ outcome: "injected" | "promptRequired" | "failed" }`。w8 不声明 `_meta.steering`（该能力已随 T-0028 退役，`_session/steering` 返回 `-32601`；转向用 `session/cancel` + 新 prompt）。
- **技能描述**：工具/命令名以 `skill:` 开头时取描述。

### chat UI 消费的 session/update

`agent_message_chunk`、`agent_thought_chunk`、`tool_call`、`tool_call_update`、`plan`（及 Orca 扩展的 plan 事件）、`available_commands_update`、`current_mode_update`、`config_option_update`、`session_info_update`、`usage_update`、`compaction_update`、`compaction_summary_chunk`。

### ACP 方法（最小集）

`initialize`（clientCapabilities 含 `elicitation.form`）、`session/new`（cwd、mcpServers）、`session/prompt`、`session/cancel`、`session/load`（恢复）；反向请求 `session/request_permission`（allow_once/allow_always/reject_once/reject_always）。

- 帧格式：NDJSON，每行一个 JSON-RPC 2.0 消息（默认上限 16 MiB，`gDr = 16*1024*1024`）。
- 工具调用字段：`toolCallId`、`title`、`kind`（read/edit/execute/search/think/fetch/other）、`status`、`content`、`locations`（文件 chip）。
- 工具结果里的图片（`read` 图片文件、MCP image content）：`tool_call_update.content` 追加标准 ACP `{ "type": "content", "content": { "type": "image", "mimeType": "...", "data": "<base64>" } }`（文本摘要同条并存；图片是 `ImagePipeline` 准备后发给模型的同一份；单张 base64 > 8 MiB 字符不发、只留模型上下文与会话存储，trace 记 `images`）。Orca 通用 ACP 已支持该块：主进程 relay `Jnb`/`wDa`（`orcad-server.js`）把 image 块存 content store 并写入 `readImagePaths`/`outputImagePaths`，renderer `eNe`/`VnI` 渲染为图片（Orca 上限：≤20 张、总 ≤64 MiB、单张 ≤10 MiB；`storeImages` 仅历史回放关闭）。此前 w8 从未发过 image block，所以「自定义 ACP 看不到 agent 读过的图片」是 w8 侧缺失、不是 Orca 缺陷（2027-01-01 核对打包代码）。

## 与 Orca / Magpie 共享状态的约定

- **只读兼容，不覆写 `~/.omp/agent/`**：本机 `~/.omp/agent/models.yml` 与 `mcp.json` 由 Magpie 维护，`config.yml` 的 `modelRoles.default` 也由 Magpie 写入。`w8` 启动时将其作为**只读兼容输入**（`config.jsonc` 优先级更高），绝不反写 `models.yml`，避免与 Magpie 互相覆盖。
- **模型列表出口**：统一通过 ACP `session/new` 的 `models` 字段返回给 Orca（不再靠写 `models.yml` 投影）。
- **项目内配置**：`~/.config/wait/config.jsonc` 为唯一真源；omp 只读兼容目录默认 `~/.omp/agent`，可用 `PI_CODING_AGENT_DIR` 覆盖。

## 宿主断开 / 退出 / 恢复语义（T-0035）

- **关会话与停止回合**：`session/close`（请求或无 id 通知）取消在途回合和审批、写入 `session_exit` 并释放锁。要立即重新加载，等待 close 请求成功后再发 `session/load`。`session/cancel` 只停止当前回合。
- **连接仍在但界面消失**：如果宿主只隐藏 tab、既不发送关闭信号也不关闭管道，WAIT 无法区分这种情况和仍在等待用户审批的正常会话。不会用空闲时间猜测 tab 是否关闭；宿主须显式关闭会话或断开连接。
- **宿主真正退出（stdin EOF / stdout 断管 EPIPE / Ctrl+C / SIGTERM / SIGHUP）**：
  1. stdout 写失败在 `NdjsonTransport`/`JsonRpcPeer` 内部捕获并升级为 peer closed（不抛未处理异常）；stdin EOF 或信号同样关闭 peer。
  2. 取消所有活动 turn、挂起权限请求与在飞反向请求（不等待模型流完成；语义同 `session/cancel`）。
  3. `SessionManager.ShutdownAsync(≤3s)`：忽略新帧 → 取消活动 turn → 限时等待 prompt 处理收敛 → 并发 dispose 每个 `SessionRuntime`。
  4. 每个 runtime 先取消 pre-summary/idle、abort 活动 turn，随后写一次 `session_exit`（`reason:"eof"|"stdout_closed"|"signal"`，`kind:"normal"|"signal"`，带 `pendingToolCalls`）并 flush、释放 `.locks/<id>.lock`，再释放 MCP；shell/MCP 子进程由 Job Object 终止。
  5. `w8 acp` 以退出码 **0** 结束，不挂死。
- **崩溃/意外退出恢复**：工具执行前落 `tool_execution_start`，退出路径落 `session_exit`；下次 `session/load` 获取锁后自动 append-only 修复未完成 turn（补合成 `tool_result` + `aborted` assistant），下一次模型请求包含二者且不会重放中断工具；stale 锁（死 pid/过期心跳）由 load 接管，`w8 session check` 报告未完成 turn/stale 锁，`check --fix` 与 `prune` 清理 stale 锁并应用修复（活跃锁保留）。

## 设置示例（Orca 侧）

**首选（自定义 ACP agent）**：Orca 设置 → 自定义 ACP/Agent（或 settings 的 `customAcpAgents`）：

```jsonc
[{ "id": "wait", "name": "WAIT (w8)", "command": "D:\\Project\\WAIT\\out\\win-x64\\w8.exe", "args": ["acp"] }]
```

**已退役（仅历史参考）**：
- `agentCmdOverrides.omp` = `D:\Project\WAIT\...\w8.exe`（或安装路径）
- `agentDefaultEnv.omp`（按需）：`PI_CODING_AGENT_DIR`
- `agentDefaultArgs.omp`（按需）：`["--no-update-check"]` 等（w8 接受并忽略未知参数）

## w8 扩展（自定义 ACP 通用方言下）

- **会话模式 `full` / `ask`**：`session/new` 与 `session/load` 响应带 `modes: { currentModeId, availableModes:[{id:"full",name:"Full access"},{id:"ask",name:"Ask"}] }`；Orca 发 `session/set_mode { sessionId, modeId }` 切换，随后收到 `session/update { sessionUpdate:"current_mode_update", currentModeId }`。`ask` 模式下 `read/glob/grep/mcp_search/webfetch/websearch/compact` 自动放行，`edit/shell/execute/MCP/external_directory` 一律弹审批（覆盖规则里的 allow），显式 deny 与 `policies` 硬拒绝仍优先；`ask` 模式不认跨会话持久批准，`allow_always` 只在本会话生效（选项名显示 `Always allow (this session)`）。新会话/加载默认 `full`。
- **`usage_update` 实时上下文用量**：w8 在 `session/new`/`session/load` 后、每个 prompt 开始、每个模型请求发出前（估算）、模型流式生成期间（每 ≥5s 追加一次在途输出估算）、每次模型流结束（provider usage 归一化为输入总数 + 输出）、每个工具结果落盘后（估算视图 + 工具 schema）、compaction 完成后，以及 `session/set_model`/`session/set_config_option`/`/model` 成功切换模型后（上下文窗口 `size` 可能变化）主动发 `session/update` `{sessionUpdate:"usage_update", used, size}`（值不变不重复）；Orca 后端收到即翻成 `context.usage` 实时刷新，不依赖 `session/prompt` 返回。
- **`w8` 自身本地斜杠命令**：`/model`、`/context`、`/shake`、`/compact [focus]`（宿主经 `available_commands_update` 展示；斜杠命令只走本地路由，不进模型）。`/skill:<name> [args]`（含 `input.hint` + `_meta{scope,path}`）与自定义 `/<command>` 展开进 prompt。
- **上游已修（Orca v1.4.330 起）：自定义 ACP agent 的 `skill:<name>` 当 skill；本机 1.4.329 仍是旧行为**（2027-01-02 核对）：≤1.4.329 的 `GENERIC_ACP_DIALECT` 未实现 `skillDescription`，`acpSessionSlashCommand`/`kne` 把所有 `availableCommands` 一律标 `kind:"command"`，从 `/` 菜单选中 `/skill:<name>` 立刻发出整个 prompt，不能在后面追加文本（手打 `/skill:<name> 你的文字` 不触发菜单则正常），见 tmp/journal/2027-01-01.md。Orca v1.4.330（2027-01-02 发布）随 PR [#101648](https://github.com/stablyai/orca/pull/101648)（issue [#101625](https://github.com/stablyai/orca/issues/101625)）在 `GENERIC_ACP_DIALECT` 增加 `skillDescription`：`skill:` 前缀、`_meta.type=skill`、或已知 scope + `SKILL.md` 路径 → `kind:"skill"`（可插入、补参数），普通命令仍 immediate-send；w8 已广播的 `input.hint` + `_meta{scope,path}` 无需改动；升级后实机验证归 T-0058。
- **Effort 滑块 `configOptions`**：模型声明 `thinking.efforts` 时，`session/new`/`session/load` 响应与 `config_option_update` 发 `category:"thought_level"` 的 select 配置项（`id:"effort"`，值来自 efforts）；Orca 滑块改动走 `session/set_config_option`，w8 更新会话 effort（持久化到 `model_change`）并回 `config_option_update` + `{ configOptions }`；切换模型后也会刷新该配置项。
- **Initialize 能力与临时探测会话（首屏 `/` 命令与模型列表）**：`initialize` 广告 `promptCapabilities.image:true`（允许 Orca 发送图片附件）、`sessionCapabilities.delete/close`。Orca 在无 live 会话时（新对话首屏/历史会话未恢复）通过 ACP 命令发现临时 `session/new` 读取 `available_commands_update`，模型列表探测同样临时建会话；两条路径都要求 `sessionCapabilities.delete`（或 Orca 侧 disposableStorage），否则命令发现直接返回 `commands:undefined`，首屏 `/` 菜单只剩 Orca 内置项。w8 实现 `session/delete`（移除 live runtime + 删除该会话 `.jsonl`，不动共享 cwd 目录/logs/blobs）与 `session/close`（释放运行时但保留会话，之后可 `session/load` 恢复）。

## 待验证（实机，T-0001）

1. 自定义 ACP 路径：Orca UI 里注册/选择 `wait` 后的真实 argv/env、`session/new.mcpServers`、`session/set_model` 往返、`session/load` 恢复、权限弹窗（含 `ask` 模式 `session/set_mode`）与 Cancel；确认 `usage_update`/`session_info_update`/`available_commands_update` 在通用方言下照常显示；抓脱敏帧固化黄金 fixture。
2. `session/new` 返回的 `models` 在 Orca 模型下拉框的渲染与切换（自定义 ACP 走 `session/set_model`）。
3. 自定义 ACP agent 用于子代理/automations：v1.4.330 已支持 `worker-start` 监督会话（PR [#99924](https://github.com/stablyai/orca/pull/99924)）与 `orca agent launch`（PR [#99926](https://github.com/stablyai/orca/pull/99926)）；本机 1.4.329 仍拒绝，升级后实机核对。
