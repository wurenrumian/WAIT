# 路线图

阶段以“能被 Orca 真正使用”为轴；每阶段结束要有可运行证据（日志/测量/命令输出），不堆桩。

## M0 — 冒烟 spike（最小 ACP stub）

目标：证明 w8 能以 `omp` 的壳被 Orca 拉起并完成一轮流式回复。

- 实现最小 `w8 acp`：NDJSON JSON-RPC 2.0 帧环；`initialize`、`session/new`、`session/prompt`、`session/cancel`；`session/update` 发 `agent_message_chunk`；`session/request_permission` 反向请求。
- Orca 设置 `agentCmdOverrides.omp` 指向 stub；把实际收到的 argv/env/stdin 消息落日志；核对 `--append-system-prompt`、`--plugin-dir`、`--session-dir`、`--model`、`PI_CODING_AGENT_DIR`。
- 确定模型列表路径（ACP session vs `models.yml` 投影）；`--version` 输出 19.x。
- 测量空载内存（`w8 memory` + 任务管理器）。

验收：Orca chat 里发一句话能收到流式文本；日志证明协议闭环；空载内存 ≤ 40 MB。

## M1 — 配置、模型、会话骨架

- `config.jsonc` 解析（JSONC、分层合并、未知键忽略、`$schema`、`--config` overlay）；`w8 config dump/schema`。
- providers/models 配置 + OpenAI-compatible SSE 流式客户端（默认接 Magpie gateway `/v1`）；Anthropic 原生适配。
- 会话 JSONL 落盘 + reduction 事件框架（先空实现），`session/load` 读回。
- Orca 方言层（M0 基础上）：`/model` 文本、`/context` 报告、`-32003`、compaction 回执解析、`session_info_update`、`usage_update`。
- `models.yml` 投影生成（按 M0 结论）；读 `~/.omp/agent/config.yml` 的 `modelRoles.default` 兼容位。
- `w8 doctor`：shell 探测（Git Bash vs cmd，排除 WSL）、依赖检查；`w8 memory`。

验收：Orca 里能选模型、切换模型、看到 usage；`w8 config dump` 正确；空载内存仍在预算内。

## M2 — 工具、权限、上下文策略

- 工具 v0：`read` / `write` / `edit` / `glob` / `grep` / `shell`（工具名 `shell`，按 shell 声明的语法执行；Job Object 杀进程树；超时；输出截断/落盘）。
- C++ 核心库首版（C ABI）：进程创建/杀树、文件锁/原子替换、grep 遍历 + PCRE2 JIT、图片解码缩放（WIC）。
- MCP 客户端（stdio JSON-RPC，lazy 启动 + 空闲回收；`mcp.servers`；超时）。
- permissions 规则引擎（allow/ask/deny → ACP `session/request_permission`）。
- 上下文策略：第 1 层（工具输出截断/溢出）、第 2 层（图片 1568px/500KiB/25% 淘汰）、第 3 层（supersedeReads/dropUseless/pruneToolOutputs）、第 4 层（shake 自动 + `/shake` 手动）。
- 技能加载（`SKILL.md` 渐进披露，skills 目录/`--plugin-dir` 技能目录）。

验收：多轮编辑任务可用；带图会话正常；工具输出 >50KB 自动溢出；shake 后 token 数下降且 `local://N.log` 可回读；内存测量四场景达标（空载 ≤40 / 5 图 ≤120 / 峰值 ≤200 MB [校准后写死]）。

## M3 — code-mode 与体验完善

- Jint 嵌入：`mcp_search` + `code_execute`；`mcp.<server>.<tool>(args)` 异步绑定；`MemoryLimit` / 超时 / 输出截断；每次 MCP 调用发子 `tool_call`。
- MCP 工具 schema 压缩（search 按需取）+ 默认 tool 列表瘦身。
- 错误与重试分类对齐 Orca 方言（`Provider request failed:`、`_omp/retry/end`）。
- `available_commands_update`（斜杠命令）、`plan` 事件。

验收：工具多（≥30 个 MCP 工具）时上下文占用明显小于逐个暴露；code-mode 内存增量 ≤30 MB（Jint）。

## M4 — soft compaction 与会话恢复

- soft compaction：触发阈值 `window − max(16384, 15%)`、`keepRecentTokens=20000`、后台预摘要、`compaction_update` / `compaction_summary_chunk`、回执文本。
- `session/load` 恢复（含 reduction 回放）；可选：写 omp 兼容会话 JSONL 供 Orca 搜索/历史导入。
- 图片 `describeForTextModels`（可选）、`blockImages`。

验收：长会话触顶自动压缩，Orca 显示分隔条与摘要；恢复后上下文一致。

## v1 — 平台与宿主演进

- 平台：linux-x64、osx-arm64（C++ 核心按平台编：setsid/killpg、flock、ImageIO/libjpeg-turbo）。
- Orca 自定义 ACP 发布后：新增“自定义 ACP”注册方式（标准 ACP stdio + 通用方言），保留 omp 壳为 fallback；提交 ACP Registry（每平台 archive + sha256 + 入口路径）。
- Magpie 集成：gateway 鉴权/模型目录、Library 的 instructions/MCP/skills 落位；如需要再写 Magpie 插件。
- 可选：ConPTY/交互式终端、`websearch`、`/tree` 分支回放。

## 不做（长期）

见 [初始意图](./charter.md) 的非目标；不在路线图里复活 TUI、LSP、插件系统。

## 风险与待决

| 项 | 现状 | 处理 |
|---|---|---|
| 借壳契约是 Orca 内部实现，无稳定性承诺 | 已在 1.4.327 核对 | 方言层隔离；钉 Orca 版本测试；升级后回归 |
| Orca 对 `--plugin-dir`（自身扩展）的依赖未知 | 待 M0 验证 | 缺的功能记清单，不实现 TS 扩展 |
| 模型列表走 ACP session 还是 `models.yml` | 待 M0 验证 | 两样都留接口 |
| Magpie gateway 地址/鉴权细节 | 待查 | 配置化 `baseURL/apiKeyEnv` |
| 许可证未定 | 待定 | 用户决定 |
| 是否引入 ccache/sccache 加速 C++ 开发 | 环境/目录已备（`E:\clang-cache\...`） | 需要时启用 |
| .NET / SDK 版本 | 本机 SDK 10.0.405、runtime 10.0.16、9.0.23 | 以 10 为基线 |
