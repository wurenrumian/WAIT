---
tags: [feature-matrix, roadmap]
---

# 特性实现对照表（OpenCode v2 / omp / Orca ACP）

状态标记：✅ 已实现并有测试/实测 · 🟡 部分实现（有已知缺口）· ⬜ 未实现（有计划）· ❌ 明确不做
来源基线：配置/权限/工具 → OpenCode v2；上下文 → omp；协议 → ACP + Orca 自定义 ACP；会话 → 自定（omp v3 信封 + OpenCode Message/Part 分类）。草稿持续更新，最终状态以实测为准。

## 1. 协议与交互入口

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| ACP over stdio（JSON-RPC 全双工 NDJSON，NativeAOT） | ✅ | `w8 acp` | T-0001 |
| `session/new` / `session/prompt` / `session/load` / `session/cancel` / `session/set_model` / `session/close` / `session/delete` | ✅ | Orca 方言已适配；`initialize` 广告 `promptCapabilities.image` 与 `sessionCapabilities.delete/close`；`session/delete` 删除会话日志（独占锁检查，持锁返回 session_busy），`session/close` 释放运行时但保留会话可再 `session/load`；运行时生命周期 Active→Closing（拒绝新回合/取消）→Sealed（store 锁内单次 session_exit+flush 并封闭写入）→Closed（释放会话锁后才慢清理 MCP）；并发 close 共享完成结果；本地 `/context` `/model` `/shake` `/compact` 不落用户消息（展开成功的 skill/自定义命令仍作为普通消息，失败只本地报错） | T-0001/T-0054/T-0055 |
| `session/request_permission` 审批与取消传播 | ✅ | 会话级 `allow_always`/`reject_always`；full 模式配置 `ask` 的 `allow_always` 按工作区 + (action, tool) 持久化到用户目录 `~/.config/wait/always-allow.json`（旧项目 `.wait/always-allow.json` 忽略）；`ask` 模式强制审批不认跨会话批准，`allow_always` 仅当前会话 | T-0010/T-0050/T-0066 |
| 工作区快照（每 session cwd 独立配置/模型目录/权限/shell/skills/commands/内置工具；共享传输与平台原语） | ✅ | `AcpHost` workspace factory + `SessionManager` 按 cwd 解析；`session/load` cwd 与 header 不一致返回 `-32602`；重新加载取最新配置；无跨会话快照缓存 | T-0066/后续 |
| 取消先于回合登记竞态 | ✅ | 请求处理器在 reader loop 同步启动：`session/prompt` 先登记 turn 再异步等待；`session/cancel` 紧随 prompt 到达仍取消当轮且不泄漏到下一轮 | 后续 |
| ACP 模式 `full`（默认）/ `ask`（`session/set_mode` + `current_mode_update`；ask 对 edit/shell/execute/MCP/external_directory 强制审批） | ✅ | `read/glob/grep/mcp_search/webfetch/websearch` 在 ask 自动放行；显式 deny 与 `policies` 硬拒绝优先；ask 不认跨会话/跨模式批准（`allow_always` 会话内有效）；load 默认 full | T-0038/T-0066 |
| Orca 自定义 ACP agent 注册（`customAcpAgents`，不再借壳 omp） | 🟡 | 服务端 schema 已确认；实机注册/黄金帧待验证 | T-0001 |
| omp 借壳模式（argv `--plugin-dir` 等、`_session/steering`、`planEndsReply`） | ❌ | 已退役并清理（T-0028） | T-0028 |
| 流式 `compaction_update` / `compaction_summary_chunk` | ✅ | 对应 omp `qwC` 回执 | T-0014 |
| 实时 `usage_update`（回合中按模型 step/流式生成进度(≥5s 估算)/工具结果/compaction/模型切换推送，Orca 即时刷新 `context.usage`） | ✅ | 值不变去重；`used` = 归一化 input + output（cache 明细不重复加）；窗口取 `ContextWindow`；请求发出前补发估算；`/context` 与锚点估算共用 | T-0037/T-0057 |
| `_session/steering` live steering | ❌ | omp 专用；已删除，未知方法返回 -32601；通用 ACP 用 `session/cancel` + 新 prompt | T-0028 |
| `w8 serve` 与 `w8 run --attach` | ✅ | `/v1/*` HTTP/SSE；发起 prompt 的连接断开即取消并封存，独立事件订阅断开不影响任务 | T-0069/T-0070/T-0073 |
| `w8 mcp`（把 WAIT 套成 MCP server） | ❌ | 用户否决：agent 宿主已有 MCP | — |
| ACP Registry 打包 / 跨平台入口 | ⬜ | v1 | T-0016 |

## 2. 模型与 Provider

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| `openai-completions` / `openai-responses` / `anthropic-messages` / `google-generative-ai` SSE 客户端 | ✅ | `Providers/*` | T-0003 |
| `ModelRouter` 多 provider/模型选择、`x-session-affinity`、`auth:none`、`{env:}` 替换 | ✅ | | T-0003 |
| omp/Magpie 配置只读兼容层（Completions 路径） | ✅ | `AUTO` 别名、`{env:}` | T-0002 |
| 请求 `max_tokens` 适配剩余窗口（下限 1024） | ✅ | `Providers/OutputBudget.cs` | T-0023 |
| Provider 错误分类（认证/限流/上下文溢出/可重试） | ✅ | `Providers/ProviderErrors.cs` | T-0023 |
| 流式 thinking/reasoning、tool call 增量、usage 采集 | ✅ | 四协议各自映射；usage 归一化为输入总数（Anthropic 合并 cache read/write，余协议已含缓存） | T-0003 |
| Anthropic/Google 默认 baseUrl 自动补 `/v1/messages`、`/v1beta` | ✅ | | T-0003 |
| Provider 失败重试/退避 | ✅ | `Providers/ProviderTransport.cs`：可重试状态（408/429/5xx）、超时与网络异常最多 3 次尝试；遵守 `Retry-After`/`retry-after-ms`（上限 30s），否则 100ms 起指数退避；流中断不重试（仅封装为可重试错误）；`TimeProvider` 可注入供测试免等待。流结束必须由协议终止信号确认（Completions finish_reason / Responses completed\|incomplete / Anthropic message_delta\|message_stop / Google finishReason），缺失即报错且不执行截断/不完整工具调用；内部首事件 5min / 空闲 2min（per-read 计时，宿主写入不计空闲） | T-0023 |
| provider/model/agents 配置形状对齐 OpenCode v2（providers map、options/headers、limit、compatibility、variants、agent hidden/disable/variant/tools/permission） | ✅ | 解析并暴露到 ResolvedProvider/Model 与 `AvailableAgents()`；`models.variants` 中带 `effort`/`reasoningEffort` 的启用变体以 `<model>:<variant>` 暴露到 ACP 模型列表并应用到请求，`agent.variant` 作为初始默认；`thinking.efforts` 经 ACP `configOptions`（`thought_level` select）接 Orca effort 滑块，`session/set_config_option` 生效并持久化到 `model_change`；`compatibility`/`options`/`verbosity`/`thinkingBudget` 仍仅解析 | T-0032/T-0050/T-0054 |

## 3. 工具

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| `read`（2000 行 / 50 KiB 分页 / 单行 2000 字符截断 / 目录列表 / 图片 / `local://` 溢出日志） | ✅ | 对齐 OpenCode v2 参数与默认 | T-0031 |
| ACP 文件透明性：`locations` + 完整 `diff` 内容块（edit/write 全文 old/new）+ 权限预览 diff | ✅ | 对齐 OpenCode ACP `ToolCallContent::Diff`；16 MiB 帧以下设 8 MiB diff 上限，超限回退纯文本 | 2026-12-31 |
| ACP 工具展示预算（最终 JSON 帧 ≤12 MiB，超限依次省略图片/rawOutput/文本 diff，保留身份/状态/摘要；权限预览截断明示；顶层与子调用统一图片预处理） | ✅ | `ToolDisplayBudget`；未超限不改变帧；模型视图与存储不受展示裁剪影响 | 后续 |
| `write` / `edit`（`oldString`/`newString`/`replaceAll`，保留 snake 别名） | ✅ | 精确字符串替换，无模糊匹配 | T-0031 |
| `glob`（`pattern`/`path`/`hidden`/`limit`，独立权限 action） | ✅ | | T-0031 |
| `grep`（`pattern`/`path`/`include`/`context`/`literal`/`caseSensitive`/`limit`，独立权限 action） | ✅ | | T-0031 |
| `shell`（一次性命令、`timeout`、`workdir`、Job Object 杀进程树） | ✅ | 不提供持久 shell 会话；`auto` 在 Windows 上 `pwsh`→`git-bash`→`powershell`→`cmd` | T-0031/T-0007 |
| hashline / hash 编辑（omp read/edit 行哈希锚点） | ❌ | 用户明确不做；`edit` 只做精确替换 | — |
| MCP 客户端（stdio + Streamable HTTP、三源去重、**首个真实模型回合才连接**、空闲回收、`<server>/<tool>`） | ✅ | 离线 mock 测试；Magpie hub 实机连接已测（67 工具加载并按需延迟），`tools/call` 经 hub 实机调用待补；`tools/call` 仅在能证明未发出时重连重试一次；已发出后断流/空响应/不可解析返回 `result_unknown`（不自动重放，下次独立调用重连），协议错误/超时/取消保留原类别不重放；`session/new`/本地 slash/临时探测会话不启动 MCP；`structuredContent` 保留在 `RawOutput` 并为纯结构化结果生成 ≤16 KiB 文本回退 | T-0009/后续 |
| MCP 权限 action `<server>_<tool>` / resource `*` | ✅ | 对齐 OpenCode v2；stdio 启动传 `cwd`；子调用 action 用工具自身 action | T-0030 |
| code-mode：`mcp_search` + `code_execute`（Jint 4.19.0 沙箱，同步 JS，超时/语句/内存限额） | ✅ | 子调用走权限/ACP 事件、不落盘 tool_result | T-0013 |
| MCP 工具按需暴露（server 工具数 > `codeMode.maxDirectToolsPerServer`=12 或 schema token 预算 > `maxDirectSchemaTokens`=8000 时只经 `mcp_search`+`code_execute` 暴露；`codeMode.enabled:false` 全直接；`enabled` 三态 auto/true/false） | ✅ | 对齐 omp namespace 折叠 / OpenCode Code Mode；Magpie hub 67 工具实测固定开销 44,591→6,164 tokens（Tools 42,461→4,028）；隐藏工具顶层直调返回 Unknown tool | T-0046 |
| `skill://` 资源、技能渐进披露、自定义命令（`command` map + 目录，模板优先） | ✅ | `command://` 资源未实现（不需要）；`/skill:<name>` 与自定义 `/<command>` 展开进 prompt，`available_commands_update` 广告 `skill:<name>`（带 `input.hint:"[arguments]"` 与 `_meta{scope,path}`）与自定义命令；Orca ≤1.4.329 的通用方言（GENERIC_ACP_DIALECT）不认 `_meta`/`skill:` 前缀，所有命令一律 kind=command → 菜单选中即发送，无法追加文本（手打 `/skill:<name> 参数` 正常）；v1.4.330（PR #101648，issue #101625）已识别 `skill:` 前缀 / `_meta{scope,path→SKILL.md}` 为 `kind:"skill"`（插入可补参数），w8 无需改，见 [Orca 兼容](./orca-compat.md)「已知限制」；默认技能 roots 含 `~/.agents/skills`、`<cwd>/.wait/skills`、`<cwd>/.agents/skills`（存在时）；标题取原始输入；`command.agent/model/subtask` 仅元数据 | T-0018/T-0053/T-0054/T-0055 |
| 系统提示（模板化渲染 + cwd/shell/工具说明/技能/命令/MCP/内部 URL；指令文件用户全局 → 项目祖先 `AGENTS.md`/`WAIT.md`/`.wait/AGENTS.md` → `instructions`，`@path` 引入；`SYSTEM.md`/`SYSTEM_TEMPLATE.md`/`APPEND_SYSTEM.md` 覆盖；尾部 `<project-context>` 块） | ✅ | 对齐 omp 机制（T-0043）；内容按 w8 工具集/能力改写；无 CLAUDE.md/`.agents`/rules/plan 等 omp 扩展 | T-0043 |
| `webfetch`（OpenCode 兼容：`url`/`format` markdown\|text\|html/`timeout`，HTML→markdown/text、charset 解码、2MiB/100k 字符截断，只读） | ✅ | 权限 action `webfetch`，resource=URL；2MB/100k 上限；仅 http/https | T-0038 |
| `websearch`（`query`/`numResults`；默认 DuckDuckGo HTML 无 key，可选 Exa/Tavily `websearch.provider/apiKey/endpoint`；`websearch.enabled:false` 不注册） | ✅ | 权限 action `websearch`，resource=query；`{env:}` 注入 key | T-0038 |
| `compact`（agent 主动请求压缩：`focus`/`keep`/`forNext`/`notes`） | ✅ | 工具只登记请求，下一模型步开头以 `method:"agent"` 执行；`notes` 原样保留在摘要后并可被下次压缩吸收；每 turn 一次；低于自动阈值一半直接跳过并提示继续；工具描述/system prompt 写明何时不要调用 | T-0045 |
| 前台工具运行进度（`ToolUpdate` 进度快照：阶段/耗时/输出量；250 ms 合并、静默 5 s 刷新；终态前停报；不落盘不进模型） | ✅ | `ShellTool` 接 `IProcessRunner` 行回调 → `IToolProgress` → `ToolProgressReporter`；ACP 卡片标题 + `in_progress` 更新，HTTP `RuntimeEvent` 附 `stage/elapsedMs/lines/bytes/preview`；`runtime.toolProgress.preview:true` 才带脱敏尾部预览（≤4 KiB）；无进度宿主不建计时器/缓冲 | T-0081 |
| 只读 `task` 子代理（`join`：并行、默认等待、聚合结果按输入顺序；每项 2 KiB/整批 8 KiB，大量溢出 `local://N.log`） | ✅ | `runtime.subagents` 显式启用；角色取受信层（项目层只能收窄）；固定只读工具集 `{read,glob,grep}` ∩ 父可见 ∩ 角色允许；独立内存循环、无父历史/技能/MCP/CodeMode/网络/写入/再派发；父子权限分判取更严，`ask` 返回 `approval_required`；`RunSupervisor`+`SubagentScheduler`（全局 4、每会话并发、回合预算、超时、取消/宽限 Interrupted）；根日志 `run_batch`/`run_terminal` 与重载补 `interrupted`；HTTP 发 `run_started/run_progress/run_finished`；`background` 模式未开放 | T-0082 |
| `todo` 工具 / 后台 task 工具 / `apply_patch` | ❌ | omp 的整套工具不移植（用户指示：没用的 tools 去掉）；网络工具只做 `webfetch`/`websearch`；`task` 仅按上的只读 join 形态提供，不做后台与 `run_wait`/`run_cancel` | — |
| `wait://session/*` 只读会话选择器 | ✅ | read/grep 读取渲染 transcript（offset/limit/literal/caseSensitive/context/limit），权限 resource 保持原始 URI | T-0029 |

## 4. 上下文管理（对标 omp）

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| L1 工具输出截断与溢出落盘（`local://N.log`、head/tail、行钳制、`max_lines`/`max_bytes`） | ✅ | `Context/ToolOutputTruncator.cs` | T-0011/T-0030 |
| L2 图片缩放/转 JPEG/字节上限/逐出 | ✅ | WIC codec；超限时按张淘汰（`dropPartKinds: ["image:<n>"]`，原始消息 ID + 原始附件序号，重复 blob 按位置区分，旧整消息 `image` 仍兼容）；逐出时请求视图追加省略数量与保留顺序提示 | T-0011 |
| L3 冷恢复 shake（默认 200k、300s 或冷切模，净省 ≥40%）与 L4 手动 `/shake` | ✅ | `ReductionPlanner`、`SessionRuntime` | T-0011/T-0071 |
| Token 估算（ASCII/非 ASCII 启发式 + framing + provider usage 锚定） | ✅ | `Context/ContextTokenEstimator.cs`；compaction/reduction/system 变化失效回退 | T-0011/T-0025 |
| 自动阈值压缩 + 手动 `/compact [focus]` + `keepRecentTokens` | ✅ | | T-0014 |
| agent 主动 `compact` 工具 + 每次请求尾部 `<context-usage>` 提示 + 触发指引 | ✅ | 与手动/自动共用同一压缩管线；`method:"agent"`；`focus`/`keep`/`forNext` 进入摘要提示，`notes` 原样保留在摘要消息后；连续 3 次相同工具调用+结果追加临时 `<tool-loop-hint>`（不落盘、不自动终止） | T-0045/后续 |
| 后台预摘要（80% 预警、下轮零模型接入） | ✅ | | T-0014 |
| 压缩切点不拆 `tool_use`/`tool_result` + split-turn 双摘要 + 落盘前配对校验 | ✅ | `Context/CompactionPlanner.cs`；切点/配对/回退测试 | T-0022 |
| 溢出/length 恢复、压缩进度门与冷却、摘要分窗折叠/`<previous-summary>`/输出上限、`<files>` 段 | ✅ | `Context/SummaryBuilder.cs` + `SessionRuntime` 恢复路径 | T-0026 |
| provider usage 锚定估算与空闲 30min flush | ✅ | `Context/ContextTokenEstimator.cs`、`TimeProvider` 注入 | T-0025 |
| 手动 shake（fence/大入参折叠、16k/4k 预设）、`skill://` 读保护 | ✅ | `ReductionPlanner`、`ReductionReplayer`、`ToolOutputTruncator` | T-0027 |
| omp 专有上下文机制（`context_notes`/`new_context`/`history://full`/snapcompact/spotlight/remote/tree） | ❌ | 只搬机制不搬工具/路由 | — |

## 5. 会话

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| JSONL v2（header/version/id/timestamp/cwd/title/model；消息 parts+usage+stopReason；model_change/title_change/model_usage；compaction firstKeptEntryId；blob 外置 sha256；T-0035 增 `tool_execution_start`/`session_exit`） | ✅ | `SessionStore` + `SessionBlobStore` + `SessionRepair` | T-0033/T-0035 |
| v1 既有会话读取兼容 | ✅ | `LegacySessionLogEntry` | T-0033 |
| append-only reduction 重放 + 不变量校验 | ✅ | `ReductionReplayer` | T-0004 |
| 压缩后视图重建（`BuildRawMessages` 应用最新 compaction） | ✅ | | T-0033 |
| `w8 session list/show/export [--json]` 与 `wait://session/current` | ✅ | table/`--json`/`--raw`/`--limit`/`--format`/`--output`；show/list `--json` 含 `toolCalls{total,byTool,byKind}` 统计（按 ACP kind）；坏 JSONL 行 warning | T-0029/T-0057 |
| 会话锁文件（防并行写冲突/stale 锁清理） | ✅ | `<root>/.locks/<id>.lock`；Runtime open/load 加锁、Dispose 释放、60s 心跳/死 pid 接管；`check`/`check --fix`/`prune` 清理 stale 锁（活跃锁保留） | T-0034/T-0035 |
| `w8 session rename/rm/prune/check/search`（`.trash/` 软删、`--purge`/`--dry-run`/`--yes`、retention、孤儿 logs/blobs、`check --fix`→`.corrupt/`） | ✅ | 软删保留 meta.json；`check` 校验 header v2/id/父链/角色；`sessions` 配置 + `pruneOnStart`；prune 保留期内回收站日志与本次计划软删会话继续保护附件引用，扫描不完整跳过该目录并 warning，执行前重扫引用；`freedBytes`（实际释放）/`trashedBytes`（移入回收站逻辑字节）分开 | T-0034/后续 |
| 崩溃/宿主退出韧性（`tool_execution_start`/`session_exit` 条目、未完成 turn 修复、有界优雅退出、stdout 断管不崩、后台服务不离线） | ✅ | 关闭路径 ≤3s 有界收敛并退出码 0；关闭/删除共享同一独占锁检查；`SessionStore.Seal` 在写锁内追加唯一 session_exit、flush、封闭后续写入并关句柄（超时退出把未完成工具调用 ID 记入 pendingToolCalls）；加载已有会话先取写锁再读修复快照；加载/`check --fix` 用同一 append-only 修复（合成 tool_result + aborted assistant，幂等）；stdin 未 EOF 不空闲退出；MCP/shell 子进程经 Job Object 清理 | T-0035 |
| omp 会话 JSONL 导出 | ❌ | 已退役（v2 方案取代） | T-0033 |
| 会话树/分支（branch/fork） | ❌ | v0 不提供 | — |

## 6. 配置与权限

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| JSONC 配置分层合并、`{env:}` 替换、`config dump/schema`、只读兼容层 | ✅ | | T-0002 |
| 权限 last-match-wins 合并顺序（base→user→project→overlay→agent→managed）、`*`/`?` 整值匹配、shell 尾随 ` *`、`~`/`$HOME` 展开 | ✅ | shell 复合命令按段求值（最严胜；allow 不跨控制运算符；替换内命令与 `NAME=value` 前缀对 deny/ask 可见；无法切分不自动放行） | T-0030 |
| `policies` 硬拒绝最小子集（`tool.use`，allow/deny，在权限与保存批准之后，逐段检查 shell，防项目绕过 user/managed） | ✅ | 层序 `project→user→overlay→managed`（更宽/更高权威最后）；`allow` 仅抬升更早策略 `deny`；非法/不支持规则 warning 忽略 | T-0066 |
| OpenCode 基础策略（`*/* allow`、`read *.env ask`、`*.env.example allow`） | ✅ | 默认行为由 ask 变为 allow；`max_lines` 已接入截断 | T-0030 |
| MCP `disabled` + timeout 对象、`mcp.<name>` 别名 | ✅ | `catalog` timeout 已接入 tools/list（缺省回退 execution）；stdio cwd 已传 | T-0030/T-0050 |
| compaction 键映射（`auto`/`background`/`buffer`/`keep.tokens`/`reserved`）、tool_output（`max_lines`/`max_bytes`） | ✅ | | T-0030 |
| 文件搜索顺序（直接文件远→近、`.wait` 目录远→近、用户级、managed） | ✅ | | T-0030 |
| 权限动作表：`read`/`edit`/`glob`/`grep`/`shell`/`execute`/`webfetch`/`websearch`/`compact`/MCP `<server>_<tool>`/`external_directory`/`subagent` | ✅ | `external_directory` 已接入 Read/Edit/Write 权限前置检查；MCP 子调用用 `IMcpTool` 判定；`ask` 模式 `compact`/`mcp_search` 自动放行；`subagent` 在 `task` 整批校验后按角色名逐项检查（审批只展示角色/模型/范围/任务摘要） | T-0030/T-0038/T-0045/T-0082 |
| `codeMode` 配置（`enabled` 三态 null=auto/true/false、`targets`、`timeoutMs`、`memoryLimitMb`、`maxOutputTokens`、`maxDirectToolsPerServer=12`、`maxDirectSchemaTokens=8000`） | ✅ | 负阈值归一化为 0（不限）；`w8 config schema` 暴露全部键 | T-0046 |
| `w8 acp --untrusted-project`（单次忽略项目配置、指令、技能、命令、MCP；用户/overlay/managed 仍加载） | ✅ | 不保存信任状态；不做首次询问/信任 UI；默认仍信任项目（用户确认） | T-0066 |
| 审批 `allow_always`/`reject_always` 会话级缓存 | ✅ | full 模式 `allow_always` 同时持久化到用户目录；`ask` 模式强制审批仅当前会话；`reject_always` 仅会话 | T-0010/T-0066 |
| 审批规则跨会话持久化（OpenCode `permission` 保存） | ✅ | `allow_always` 按规范化工作区 + (action, tool) 写入 `~/.config/wait/always-allow.json`（不写回 `config.jsonc` 规则，旧项目 `.wait/always-allow.json` 不生效）；`reject_always` 不持久化 | T-0050/T-0066 |
| commands/skills/agents/providers/instructions 配置形状对齐 OpenCode v2 | ✅ | command map/template、skills paths+disable、instructions glob/`~`/`{env}`；旧数组形状保留 warning | T-0032 |
| `sessions` 配置（retentionDays / maxPerDirectory / maxTotalMB / trashRetentionDays / pruneOnStart） | ✅ | schema/dump 已接入；非正数归一化；pruneOnStart 在进入 ACP 前执行 | T-0034 |

## 7. CLI / 运维 / 平台

| 特性 | 状态 | 说明 | 任务 |
|---|---|---|---|
| `w8 acp` / `w8 config dump|schema` / `w8 doctor` / `w8 memory [--json]` / `w8 bench` | ✅ | | T-0005/T-0015 |
| `w8 session` 子命令（list/show/export/rename/rm/prune/check/search） | ✅ | JSON 走 source-gen `SessionCliJsonContext`，NativeAOT 清洁 | T-0029/T-0034 |
| `scripts/verify.ps1`（测试 + AOT 发布告警白名单 + 冒烟） | ✅ | 发布到 `out/verify/win-x64`，不覆盖运行中的 `out/win-x64/w8.exe`；CI 上传同一发布物 | T-0019 |
| NativeAOT win-x64 单文件发布（`out/win-x64/w8.exe`） | ✅ | 仅 Jint 内部 5 条 IL 告警（白名单），Wait.Cli 自身 0 告警；`models.<id>.vision`/`toolCall` 能力进入请求组装（vision=false 只投影发送视图不改存储；toolCall=false 不发 tools schema 并重建缓存） | T-0019 |
| 内存基准四场景（idle/text/images/codemode，预算 40/200/120/30 MB） | ✅ | EXP-0001 实测全过 | T-0015 |
| Win32 原语（Job Object 进程树、原子写、WIC 缩放、ManagedSearchEngine） | ✅ | `[DllImport]` + COM vtable；AOT 通过；ManagedSearchEngine `glob`/`grep` 改为按 ordinal 全路径有序的惰性 min-heap 枚举（小 `maxResults` 早停，保持忽略规则/二进制跳过/上下文行/顺序）；`SessionStore.OpenPath` 压缩重载一致性回归（标题/模型/effort/边界与管理员完整读取一致；压缩前历史峰值待先测量再优化） | T-0007/后续 |
| 跨平台原语与打包（Windows `.exe` setup + zip / Linux `.deb` + `.rpm` / macOS Apple Silicon `osx-arm64`） | ✅ | `PlatformServices` 工厂；Unix `PosixProcessRunner`（`posix_spawnp` + `POSIX_SPAWN_SETPGROUP` + `kill(-pgid)`）、`MacImageIoCodec`（ImageIO/CoreGraphics）、`StbImageCodec`（Linux 纯托管零 `.so` 依赖）、Unix `ShellResolver`（POSIX `$SHELL`→`bash`→`zsh`→`/bin/sh`）、`scripts/verify.sh`、Inno Setup `packaging/windows/wait.iss`、`packaging/nfpm.yaml`、三平台 CI + `release.yml`（AlmaLinux 9 glibc 2.34 基线容器） | T-0016 |
| 按需 C++ 核心（C ABI，仅当基准超标） | ⬜ | 条件触发 | T-0008 |
| `LICENSE` 定稿 | ✅ | MIT（根 `LICENSE` + 插件 `package.json`/README 同步） | T-0019 |

## 8. 来源与任务索引

- 对标基线：[benchmark-targets](./tmp/docs/memory/benchmark-targets.md)（OpenCode v2 / omp / 会话格式）
- omp 上下文对照：[omp-context-comparison](./tmp/docs/research/omp-context-comparison.md)、[port-omp-context](./tmp/docs/plans/port-omp-context.md)
- 会话管理：[session-management](./tmp/docs/plans/session-management.md)
- 韧性与矩阵：[resilience-and-feature-matrix](./tmp/docs/plans/resilience-and-feature-matrix.md)
- 任务清单：`./tmp/TASKS.md`、过程状态 `./tmp/STATE.md`
