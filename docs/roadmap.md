# 路线图

阶段以“能被 Orca 真正使用”为轴；每阶段结束要有可运行证据（日志/测量/命令输出），不堆桩。

**现状（截至 2027-01-01）**：M0–M4 均已实现并有测试/基准覆盖；逐项对照见 [feature-matrix](./feature-matrix.md)，待办见文末「后续」。仓库尚未把 `T-0001`（Orca 实机验收）走完。

## M0 — 冒烟与 ACP 骨架（已完成）

- `w8 acp`：全双工异步 NDJSON JSON-RPC 2.0；`initialize`（`protocolVersion: 1`、`mcpCapabilities: { http: true }`）、`session/new`（`models`/`modes`）、`session/prompt`、`session/cancel`、`session/set_model`、`session/set_mode`、`session/load`、反向 `session/request_permission`；`--version` 输出 `1.0.0`。
- 接入只走 Orca「自定义 ACP agent」（`customAcpAgents`: `command=<w8.exe 绝对路径>`, `args=["acp"]`，通用 ACP 方言）；omp 借壳已退役（T-0028 清理）。
- 已验证：NativeAOT 发布、`w8 acp` 与本机 Magpie 网关的真实流式对话、取消、权限/压缩/usage 事件。Orca UI 实机验收待 T-0001。

## M1 — 配置、多协议模型客户端、会话骨架（已完成）

- `config.jsonc` 解析（JSONC、分层合并、`permissions` last-match-wins、`$schema`、`--config` overlay、未知键忽略与 warning）；`w8 config dump/schema`。
- 只读导入 `~/.omp/agent/models.yml`、`config.yml`、`mcp.json` 作为兼容输入层（绝不覆写 Magpie 文件）。
- 多协议 SSE 流式客户端：`openai-completions`、`openai-responses`、`anthropic-messages`、`google-generative-ai`；`ModelRouter`、`auth: "none"`、`x-session-affinity`、`thinking.effort`；`max_tokens` 输出预算与 provider 错误分类；失败重试/退避（408/429/5xx 与网络异常最多 3 次，遵守 `Retry-After`）。
- 会话 JSONL v2 + reduction 框架 + `session/load` 恢复；只读入口 `w8 session list/show/export/search` 与 `wait://session/*` 选择器。
- `w8 doctor`、`w8 memory`、`w8 bench`（四场景内存基准，见 EXP-0001）。

## M2 — 工具、MCP、权限、上下文策略（已完成）

- 工具 v0/v2：`read`/`write`/`edit`/`glob`/`grep`/`shell`（OpenCode v2 参数与默认值）；Win32 原语（Job Object 进程树、原子写、WIC 缩放、ManagedSearchEngine）。
- MCP 客户端：stdio + Streamable HTTP；三源合并（`config.jsonc` > `session/new.mcpServers` > `~/.omp/agent/mcp.json`）；lazy 启动 + 空闲回收 + Job Object；权限 action `<server>_<tool>`。
- 权限：OpenCode v2 last-match-wins、基础 allow 策略、`external_directory`、`full`/`ask` 模式（`session/set_mode` + 强制审批）。
- 上下文策略：第 1 层截断/溢出落盘、第 2 层图片 1568px/500KiB/25% 淘汰、第 3/4 层 cache-aware prune/shake、跨 provider 合法消息不变量。
- 系统提示与发现：`AGENTS.md`/`WAIT.md`/`.wait/AGENTS.md`、`instructions`、`@path` 引入；`SYSTEM.md`/`SYSTEM_TEMPLATE.md`/`APPEND_SYSTEM.md` 覆盖；技能/自定义命令（T-0043）。
- 验收：多轮编辑、MCP stdio/HTTP、带图会话、>50KB 溢出 `local://N.log` 回读；内存四场景达标（EXP-0001：idle 17.57 / text 28.38 / images 61.93 / codemode 增量 23.86 MB）。

## M3 — code-mode 与体验完善（已完成）

- Jint code-mode：`mcp_search` + `code_execute`（同步 JS；纯 `JsValue` 构造 `mcp.<server>.<tool>(args)`；超时/语句/内存限额；每次子调用发 `tool_call` 并过权限）。
- MCP 工具按需暴露（T-0046）：server 工具数 > `codeMode.maxDirectToolsPerServer`（默认 12）或累计 schema token 预算 > `maxDirectSchemaTokens`（默认 8000）时只经 code-mode 暴露；`codeMode.enabled` 三态（`null`=auto、`true`、`false`）。实测 Magpie hub（67 工具）固定开销 44,591 → 6,164 tokens。
- 斜杠命令 `available_commands_update`（`/model`、`/context`、`/shake`、`/compact` + 自定义命令）；provider 错误分类与重试。
- 不实现：`plan` 事件与 `_session/steering`（omp 壳已退役；`_session/steering` 返回 `-32601`，转向用 `session/cancel` + 新 prompt）。

## M4 — soft compaction 与会话恢复（已完成）

- soft compaction：触发阈值 `window − max(16384, 15%)`（封顶 `maxTokens=690000`）、`keepRecentTokens=20000`、后台预摘要、idle compaction、用户 `/compact [focus]`、agent 主动 `compact` 工具（`focus`/`keep`/`forNext`/`notes`，`method:"agent"`，低用量跳过）。
- 会话恢复：`session/load` + reduction 回放 + append-only 崩溃修复；`compaction_update` / `compaction_summary_chunk` / 实时 `usage_update`。
- 可选未做：文本模型图片描述（原 `images.describeForTextModels`，未实现且不提供配置键）；Orca 实机压缩分隔条验收随 T-0001。

## 后续

- **T-0001** Orca 实机联调与黄金帧固化（`command` 填 `w8.exe` 的绝对路径 + `args=["acp"]`，走通普通对话、`session/set_model`、`session/load`、权限弹窗、Cancel、`/context`；抓脱敏 fixture）。
- **T-0019** 仓库基线：MIT `LICENSE`、公开 GitHub 仓库 `wurenrumian/WAIT`、CI（`.github/workflows/ci.yml`：`verify.ps1` + 插件 node 测试 + `w8.exe` artifact）已就绪；待办：npm 发布与 community registry PR。
- **T-0020** `w8 serve`：本机 HTTP/SSE 入口（`POST /rpc` + `GET /events`，loopback + bearer；方案见 `tmp/docs/plans/network-entry-points.md`）。
- **T-0016** v1：linux-x64 / osx-arm64 原语（setsid/killpg、flock、图片编解码）、`StandardAcpDialect`、ACP Registry 打包。
- **Magpie 插件**（`integrations/magpie-agent-wait`，T-0044）：上架 npm `@magpie-community/agent-wait` + `magpie-community/plugins` 的 `registry.json`（`"kind":"agent"`）；`library` 已接入（`agent.library`: instructions `~/.config/wait/AGENTS.md`、MCP `config.jsonc` 走 `opencode` 格式、skills `~/.agents/skills`，T-0059）；`own()`/`effort` 待确认；装进本机 Magpie `magpie plugin add ./integrations/magpie-agent-wait`。
- 小项（按需）：`allow_always` 跨会话持久化、MCP hub 经 Magpie 实机 `tools/call`、`agents.variants` 映射 ACP 模型列表、`mcp.timeout.catalog` 接线。
- 明确不做：`w8 mcp`（MCP server 套壳）、TUI/GUI、插件系统/TS 扩展、LSP、hashline/hash 编辑、会话树与 `/tree` 分支回放、跨会话长期记忆。

## 风险与待决

| 项 | 现状 | 处理 |
|---|---|---|
| Orca 自定义 ACP 实机验收 | 协议与方言已按 Orca 1.4.327 打包代码核对，服务端自测全绿；UI 实机未走通 | T-0001 实机 + 黄金帧 |
| 自定义 ACP 的子代理/automations | Orca 源码提示非内置 `agentId` 仅在 bot automations 可用 | 暂只作 chat 使用，观察上游 |
| 闭源 Orca 版本漂移 | 基线锁定 1.4.327 | 升级后回归；核心保持标准 ACP |
| Jint NativeAOT trim 告警 | Jint 4.19.0 产生 5 条白名单 IL 告警 | 待上游发布 `ReflectionEnabled` 版本后移除放宽 |
| 仅 win-x64 | Unix 原语（setsid/killpg/rename、flock、图片编解码）未实现 | T-0016 v1 |
| 并行测试偶发定时 flaky | STATE 记录 7 个单跑均过的定时测试 | 已限制并行集合数；后续在 CI 中观察 |
