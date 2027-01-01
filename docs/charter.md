# WAIT — 初始意图与定位

**WAIT**（命令名 `w8`）：pure agent runtime。名字取自 `wait`——被宿主拉起后在 stdio 上等待请求与事件，自身不带 TUI、GUI 和插件系统。

## 为什么做

omp（oh-my-pi）大体设计不错，但内存占用太大，且带了很多不需要的功能，而且强推 Git Bash：

- 本机实测：4 个 omp 进程工作集合计约 **879 MB**、私有内存约 **1.25 GB**；`omp.exe` 单文件 388 MB；Rust 原生模块 `pi_natives.win32-x64.node` 174 MB、导出 208 个符号。
- 208 个导出里大量是不做的方向：LSP、tree-sitter/AST 编辑、桌面自动化/Chromium/剪贴板/键盘、音频/TTS/WebRTC、PDF/sixel/mermaid/svg 渲染、向量索引、SQLite 家族等。
- Orca 的 chat UI 只对少数内置 harness 支持好；早期 1.4.327 只认 22 个硬编码 agent id，不能注册自定义 ACP。2026-12-30 更新后的 Orca 已支持自定义 ACP agent（`customAcpAgents` 设置 / ACP Registry 安装），可以直接注册标准 ACP server。

于是做一个极简运行时：以标准 ACP stdio 接入 Orca chat UI（Orca 自定义 ACP agent 接入；不再维护 omp 借壳），行为与上下文策略学 omp，配置语义学 OpenCode，扩展只留 MCP，用 C# NativeAOT（必要时局部 C++）替换 TS + Rust，把内存打下一个量级。

## 定位

- **纯运行时**：无 TUI、无 GUI；主入口是 stdio 上的 ACP 服务端（`w8 acp`），后续可另提供本机 HTTP/SSE 入口（`w8 serve`，见路线图），仍不提供 TUI/GUI。
- **被 Orca chat UI 拉起**：只走「自定义 ACP agent」注册（`command=<w8.exe 绝对路径>, args=["acp"]`，通用 ACP 方言）；不再维护 `omp` 借壳路径。
- **配置模型**：OpenCode 形状的 `config.jsonc`（JSONC + `$schema` + permissions + `mcp.servers`），分层合并。
- **扩展能力**：只有 MCP（stdio / HTTP 服务器）。没有插件系统，没有进程内 JS/TS 扩展 API。
- **上下文节省**：照搬 omp 的分层策略（截断/落盘、图片缩放与淘汰、每轮修剪、shake、soft compaction）。
- **语言**：C#（.NET 10）NativeAOT 主程序 + 直接 Win32 `LibraryImport`（Job Object / WIC）；热点留 C ABI 接口，实测过不了门禁再按需下沉 C++ 核心库。
- **平台**：Windows-first（win-x64），之后按 RID 补 linux-x64 / osx-arm64；不做交叉编译。
- **集成**：Orca（模型列表、会话、`/model`、`/context` 等）与 Magpie（OpenAI 兼容 gateway；社区 agent 插件 `integrations/magpie-agent-wait` 写 `provider.magpie` + `model`，不写 Magpie 核心）。

## 非目标（明确不做）

- TUI / GUI / 任何渲染（sixel、pdf、mermaid、语法高亮都不做）
- LSP、tree-sitter AST 编辑（v0）、read.summarize 的结构化摘要（依赖 tree-sitter，暂缓）
- 插件 / TS 扩展 / hooks / marketplace（能力只通过 MCP 扩展）
- 桌面自动化、浏览器、音频/TTS/WebRTC、向量索引、图像生成、剪贴板、键盘解析
- 强制 Git Bash；交互式 PTY；常驻 shell
- SQLite 会话库；session 用 JSONL
- ~~自建自定义 ACP agent 注册~~（已可用：Orca 已支持 `customAcpAgents` 注册，直接接入，不再需要借壳）
- 网页界面 / 渲染型入口（网络入口若做，只做本机 HTTP/SSE，不做浏览器 UI）
- omp 借壳兼容（omp 专用 argv/方言特判/omp 会话 JSONL 导出）；仅保留 `~/.omp/agent` 作为 Magpie 配置的只读输入
- hashline / hash 编辑（omp 的 read/edit 行哈希锚点格式）：不做，`edit` 只做精确字符串替换（OpenCode v2 `oldString/newString/replaceAll`）
- 把 WAIT 包装成 MCP server（明确不做：agent 宿主已有 MCP 能力，w8 已作为 MCP 客户端消费外部 MCP 工具，不再反向套一层）
- 当前不实现 `w8 serve`（记为后续，见路线图 / T-0020）

## 成功标准（v0）

- 在 Orca chat UI 里作为 agent 正常完成多轮对话：流式文本/思考、工具卡片、权限请求、usage、模式切换（`full`/`ask`）、模型切换（`/model`）、上下文使用报告（`/context`）、压缩事件（`compaction_update` / `compaction_summary_chunk`）。
- 内存（单 w8 进程，不含 MCP/shell 子进程）已按实测校准（`R-10`、[EXP-0001](../tmp/experiments/EXP-0001-memory-bench/README.md)）：空载 ≤ 40 MB、常规文本 ≤ 200 MB、含 5 图 ≤ 120 MB、code-mode 相对空载增量 ≤ 30 MB；当前实测 idle 17.57 / text 28.38 / images 61.93 / codemode 增量 23.86 MB。
- 上下文策略：工具输出截断/落盘、图片 1568px/500KiB 缩放 + 25% 淘汰、supersedeReads/dropUseless/pruneToolOutputs、shake（手动/自动）、soft compaction（自动阈值 + 预摘要 + idle + 用户 `/compact` + agent 主动 `compact` 工具）。
- 配置：一份 `config.jsonc` 可定义模型、agents、permissions、mcp.servers、shell、images、codeMode；`w8 config dump` 可见合并结果。
- MCP 工具按需暴露：超阈值的 server 只经 `mcp_search` + `code_execute` 暴露（固定上下文开销对齐 omp / OpenCode Code Mode）。

## 相关文档

- [架构](./architecture.md)
- [Orca 兼容](./orca-compat.md)
- [配置规格](./config-spec.md)
- [上下文策略](./context-policy.md)
- [特性实现对照表](./feature-matrix.md)
- [Session CLI](./session-cli.md)
- [路线图](./roadmap.md)
- 过程记忆：`./tmp/STATE.md`、`./tmp/docs/memory/design-decisions.md`
