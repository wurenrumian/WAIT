# WAIT — 初始意图与定位

**WAIT** = **W**ithout **A**ny **I**nterface **T**oolkit，命令名 `w8`。

## 为什么做

omp（oh-my-pi）大体设计不错，但内存占用太大，且带了很多不需要的功能，而且强推 Git Bash：

- 本机实测：4 个 omp 进程工作集合计约 **879 MB**、私有内存约 **1.25 GB**；`omp.exe` 单文件 388 MB；Rust 原生模块 `pi_natives.win32-x64.node` 174 MB、导出 208 个符号。
- 208 个导出里大量是不做的方向：LSP、tree-sitter/AST 编辑、桌面自动化/Chromium/剪贴板/键盘、音频/TTS/WebRTC、PDF/sixel/mermaid/svg 渲染、向量索引、SQLite 家族等。
- Orca 的 chat UI 只对少数内置 harness 支持好，Orca 1.4.327 的原生 chat（ACP）只认 22 个硬编码 agent id，不能注册自定义 ACP。

于是做一个「借壳」的极简运行时：以 Orca 的 omp 适配器接入 chat UI，行为与上下文策略学 omp，配置语义学 OpenCode，扩展只留 MCP，用 C# NativeAOT（必要时局部 C++）替换 TS + Rust，把内存打下一个量级。

## 定位

- **纯运行时**：无 TUI、无 GUI；一个 stdio 上的 ACP 服务端（`w8 acp`）。
- **被 Orca chat UI 拉起**：借 `omp` 的 agent id 与方言层（`agentCmdOverrides.omp` 指向 w8）。
- **配置模型**：OpenCode 形状的 `config.jsonc`（JSONC + `$schema` + permissions + `mcp.servers`），分层合并。
- **扩展能力**：只有 MCP（stdio / HTTP 服务器）。没有插件系统，没有进程内 JS/TS 扩展 API。
- **上下文节省**：照搬 omp 的分层策略（截断/落盘、图片缩放与淘汰、每轮修剪、shake、soft compaction）。
- **语言**：C# 10 NativeAOT 主程序 + 直接 Win32 `LibraryImport`（Job Object / WIC）；热点留 C ABI 接口，实测过不了门禁再按需下沉 C++ 核心库。
- **平台**：Windows-first（win-x64），之后按 RID 补 linux-x64 / osx-arm64；不做交叉编译。
- **集成**：Orca（模型列表、会话、`/model`、`/context` 等）与 Magpie（OpenAI 兼容 gateway；Library 写入 instructions/MCP/skills）。

## 非目标（明确不做）

- TUI / GUI / 任何渲染（sixel、pdf、mermaid、语法高亮都不做）
- LSP、tree-sitter AST 编辑（v0）、read.summarize 的结构化摘要（依赖 tree-sitter，暂缓）
- 插件 / TS 扩展 / hooks / marketplace（能力只通过 MCP 扩展）
- 桌面自动化、浏览器、音频/TTS/WebRTC、向量索引、图像生成、剪贴板、键盘解析
- 强制 Git Bash；交互式 PTY；常驻 shell
- SQLite 会话库；session 用 JSONL
- 自建自定义 ACP agent 注册（等 Orca 上游发布；届时可直接注册，不再借壳）

## 成功标准（v0）

- 在 Orca chat UI 里作为 agent 正常完成多轮对话：流式文本/思考、工具卡片、权限请求、plan、usage、模型切换（`/model`）、上下文使用报告（`/context`）、压缩事件。
- 内存（单 w8 进程，不含 MCP/shell 子进程）[预算，待实测校准]：空载 ≤ 40 MB；常规文本回合 ≤ 70 MB；含 5 张图回合 ≤ 120 MB；长会话峰值 ≤ 200 MB。
- 上下文策略：工具输出截断/落盘、图片 1568px/500KiB 缩放 + 25% 淘汰、supersedeReads/dropUseless/pruneToolOutputs、shake（手动/自动）、soft compaction（v1）。
- 配置：一份 `config.jsonc` 可定义模型、agents、permissions、mcp.servers、shell、images、codeMode；`w8 config dump` 可见合并结果。

## 相关文档

- [架构](./architecture.md)
- [Orca 兼容](./orca-compat.md)
- [配置规格](./config-spec.md)
- [上下文策略](./context-policy.md)
- [路线图](./roadmap.md)
- 过程记忆：`./tmp/STATE.md`、`./tmp/docs/memory/design-decisions.md`
