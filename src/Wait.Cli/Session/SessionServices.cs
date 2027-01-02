using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Shared process-wide services wired by Program for real ACP sessions.
/// </summary>
public sealed class SessionServices
{
    public required IAcpDialect Dialect { get; init; }
    public required WaitConfig Config { get; init; }
    public required ModelCatalog Catalog { get; init; }
    public required OmpCompatSnapshot Compat { get; init; }
    public required TraceLogger Trace { get; init; }
    public required ModelRouter Router { get; init; }
    public required ToolRegistry BuiltinTools { get; init; }
    public required IProcessRunner ProcessRunner { get; init; }
    public required IImageCodec ImageCodec { get; init; }
    public required IAtomicFileStore FileStore { get; init; }
    public required PermissionEngine Permissions { get; init; }
    public required ShellPlan Shell { get; init; }
    public required IReadOnlyList<SkillInfo> Skills { get; init; }
    public required IReadOnlyList<CommandInfo> Commands { get; init; }
    public string? SessionRootOverride { get; init; }

    /// <summary>Overrides the user-side always-allow approvals file (defaults to ~/.config/wait/always-allow.json; tests inject temp).</summary>
    public string? ApprovalsPath { get; init; }

    /// <summary>--untrusted-project: ignore project-supplied config, skills, commands, instructions and prompts.</summary>
    public bool UntrustedProject { get; init; }

    /// <summary>When true, do not read or write the persisted always-allow approvals store (e.g. ephemeral headless runs).</summary>
    public bool DisablePersistedApprovals { get; init; }

    /// <summary>Optional MCP manager options (tests inject HTTP handlers/clocks; production uses defaults).</summary>
    public McpManagerOptions? McpOptions { get; init; }

    /// <summary>Clock used for cache TTLs, idle flush/compaction and usage anchoring (tests inject a fake).</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Optional extra tools registered per session before MCP tools (tests / host extensions).</summary>
    public IReadOnlyList<ITool>? ExtraTools { get; init; }

    /// <summary>Effective read-only subagent authorization snapshot; null unless explicitly enabled.</summary>
    internal SubagentPolicy? SubagentPolicy { get; init; }

    /// <summary>Per-workspace-factory subagent slot scheduler (defaults to shared when omitted in tests).</summary>
    internal SubagentScheduler? SubagentScheduler { get; init; }
}
