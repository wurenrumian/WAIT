# 路线图

阶段以“能被 Orca 真正使用”为轴；每阶段结束要有可运行证据（日志/测量/命令输出），不堆桩。

## M0 — 冒烟 spike（最小 ACP stub）

目标：证明 w8 能以 `omp` 的壳被 Orca 拉起并完成一轮流式回复与双向取消。

- 实现最小 `w8 acp`：全双工异步 NDJSON JSON-RPC 2.0 帧环；`initialize`（返回 `protocolVersion: 1`、`mcpCapabilities: { http: true }`）、`session/new`（返回 `models` 字段）、`session/prompt`、`session/cancel`；`session/update` 发 `agent_message_chunk`；`session/request_permission` 反向请求。
- Orca 设置 `agentCmdOverrides.omp` 指向 stub；把实际收到的 argv/env/stdin 消息落日志；核对 `--append-system-prompt`、`--plugin-dir`、`--session-dir`、`--model`、`session/new.mcpServers` 及 Orca 权限模式切换行为。
- `--version` 输出 `19.x`；验证 Orca 模型选择器从 `session/new` 读取 `models` 的渲染效果。
- 测量 NativeAOT 空载内存（`w8 memory` + 任务管理器）。

验收：Orca chat 里发一句话能收到流式文本；权限挂起时点 Cancel 不死锁；日志证明协议闭环；空载内存 ≤ 40 MB。

## M1 — 配置、多协议模型客户端、会话骨架

- `config.jsonc` 解析（JSONC、分层合并、`permissions` 高优先级置顶 + first-match-wins、未知键忽略、`$schema`、`--config` overlay）；`w8 config dump/schema`。
- 只读导入 `~/.omp/agent/models.yml` 与 `config.yml`（`modelRoles.default`）作为兼容输入层（绝不覆写 Magpie 文件）。
- 多协议 SSE 流式客户端：按模型 `api` 路由 `openai-completions`、`openai-responses`（Magpie 主力模型必需）、`anthropic-messages`（预留 `google-generative-ai`），支持 `auth: "none"`、`x-session-affinity` header 与 `thinking.effort`。
- 会话 JSONL 落盘 + reduction 事件框架（先空实现），`session/load` 读回。
- Orca 方言层（M0 基础上）：严格对齐 `QBm` 正则的 `/model`、`/context`、`-32003`、compaction 回执、`session_info_update`、`usage_update`。
- `w8 doctor`（shell 探测：Git Bash vs cmd，排除 WSL）与 `w8 memory`。

验收：Orca 里能列出并切换 Magpie 模型（含 `openai-completions` 与 `openai-responses`）、看到 usage；`w8 config dump` 正确；空载内存仍在预算内。

## M2 — 工具、MCP（stdio + HTTP）、权限、上下文策略

- 工具 v0：`read`（含 `local://N.log` 沙箱解析）/ `write` / `edit` / `glob` / `grep` / `shell`（工具名 `shell`，按 shell 声明的语法执行；超时；输出截断/落盘；输出规范化对齐 Orca `UwC`）。
- 系统原语 v0（纯 C# NativeAOT + 直接 Win32 `LibraryImport`）：Job Object 进程树杀掉、文件锁/原子替换、WIC 图片解码缩放、`SearchValues` + `[GeneratedRegex]` grep；全部挂在 `IProcessRunner` / `ISearchEngine` / `IImageCodec` 接口下，跑完四场景基准后仅将不达标热点按需下沉 C++（MSVC/`clang-cl`）。
- MCP 客户端：**stdio + Streamable HTTP**（覆盖 Magpie HTTP hub；lazy 启动 + 空闲回收；合并 `config.jsonc` > `session/new.mcpServers` > `~/.omp/agent/mcp.json`）。
- permissions 规则引擎（高优先级置顶 + first-match-wins → ACP `session/request_permission`；`local://N.log` 默认免弹窗）。
- 上下文策略：第 1 层（工具输出截断/溢出）、第 2 层（图片 1568px/500KiB/25% 淘汰）、第 3 层与第 4 层（统一受 **cache-aware gate** 控制 + 跨 provider 合法消息不变量；自动与 `/shake` 手动）。
- 技能加载（`SKILL.md` 渐进披露，skills 目录/`--plugin-dir` 技能目录）。

验收：多轮编辑任务可用；Magpie HTTP MCP hub 与 stdio MCP 均可用；带图会话正常；工具输出 >50KB 自动溢出且 `local://N.log` 可回读；热态轮次不击穿 prompt cache；内存测量四场景达标（空载 ≤40 / 5 图 ≤120 / 峰值 ≤200 MB [校准后写死]）。

## M3 — code-mode 与体验完善

- Jint 嵌入：`mcp_search` + `code_execute`；纯 `JsValue`（`ObjectInstance` / `ClrFunction`）手工构造 `mcp.<server>.<tool>(args)` 异步绑定（绕开 CLR 反射保 NativeAOT）；`CancellationToken` 穿透 I/O；`MemoryLimit` / 超时 / 输出截断；每次 MCP 调用发子 `tool_call`。
- MCP 工具 schema 压缩（search 按需取）+ 默认 tool 列表瘦身。
- 错误与重试分类对齐 Orca 方言（`Provider request failed:`、`_omp/retry/end`）。
- `available_commands_update`（斜杠命令）、`plan` 事件（注意 `planEndsReply: true` 边界）、可选 `_session/steering`。

验收：工具多（≥30 个 MCP 工具）时上下文占用明显小于逐个暴露；code-mode 内存增量 ≤30 MB（Jint）。

## M4 — soft compaction 与会话恢复

- soft compaction：触发阈值 `window − max(16384, 15%)`、`keepRecentTokens=20000`、后台预摘要、`compaction_update` / `compaction_summary_chunk`、回执文本。
- `session/load` 恢复（含 reduction 回放）；可选：写 omp 兼容会话 JSONL 供 Orca 搜索/历史导入。
- 图片 `describeForTextModels`（可选）、`blockImages`。

验收：长会话触顶自动压缩，Orca 显示分隔条与摘要；恢复后上下文一致。

## 交互入口扩展（M4 后半，2026-12-30 新增需求）

- Orca「自定义 ACP agent」注册已成为默认接入路径（Orca 1.4.327 更新包已内置；通用 ACP 方言，不再借壳）；omp 壳保留为 fallback。
- 可选本地网络入口（不做 TUI/GUI）：
  - `w8 serve`：loopback HTTP/SSE 暴露 ACP JSON-RPC（`POST /rpc`、`GET /events`），可选 bearer token；可选 REST 外观（`/v1/sessions`、`/v1/sessions/{id}/prompt` 流式 SSE）。
  - `w8 mcp`（可选）：以 MCP server（stdio / Streamable HTTP）暴露会话控制工具，便于其他 agent 挂接。
- 验证：curl 起会话→prompt→SSE 收 update；无 TUI/GUI；文本交互面仍只有协议，不含渲染。

## v1 — 平台与宿主演进

- 平台：linux-x64、osx-arm64（C++ 核心按平台编：setsid/killpg、flock、ImageIO/libjpeg-turbo）。
- ACP Registry 上架（每平台 archive + sha256 + 入口路径）；Orca 自定义 ACP / omp fallback 双路径回归。
- Magpie 集成：gateway 鉴权/模型目录、Library 的 instructions/MCP/skills 落位；如需要再写 Magpie 插件。
- 可选：ConPTY/交互式终端、`websearch`、`/tree` 分支回放。

## 不做（长期）

见 [初始意图](./charter.md) 的非目标；不在路线图里复活 TUI、LSP、插件系统。

## 风险与待决

| 项 | 现状 | 处理 |
|---|---|---|
| 借壳契约是 Orca 内部实现，无稳定性承诺 | 已在 1.4.327 核对 `QBm` 精确正则与状态机；2026-12-30 起 Orca 已支持自定义 ACP（`customAcpAgents`，通用方言 `WIt`），默认改走自定义 ACP | 方言层隔离；钉 Orca 版本测试；升级后回归 |
| Orca 权限模式对 omp 的作用方式 | 源码确认 `omp` 无 `permissionModeConfig` | M0 实测记录，靠 `session/request_permission` 兜底 |
| `--plugin-dir` 依赖 | 源码确认主要为 `skillRoots`（风险低） | M0 日志最终坐实，不实现 TS 扩展 |
| Magpie gateway 协议多样性 | 已核实本机 `http://127.0.0.1:3425/v1`，含 4 种 `api` + `x-session-affinity` + HTTP MCP hub | M1 覆盖 Completions/Responses/Anthropic，M2 覆盖 HTTP MCP |
| Windows C++ 工具链混用风险 | PATH 中 `clang++` 为 MSYS2 `clang64`（MinGW），NativeAOT 走 MSVC | v0 先纯 C# + Win32 `LibraryImport`；若需下沉 C++ 强制使用 MSVC / `clang-cl` |
| 许可证未定 | 待定 | 用户决定 |
| .NET / SDK 版本 | 本机 SDK 10.0.405、VS 2022 Community | 以 .NET 10 NativeAOT 为基线 |
