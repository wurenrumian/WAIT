using Wait.Cli.Config;

namespace Wait.Cli.Tools.CodeMode;

/// <summary>One MCP tool exposed to code-mode scripts as <c>mcp.&lt;server&gt;.&lt;name&gt;(args)</c>.</summary>
public sealed record CodeToolBinding(
    string Server,
    string Name,
    string SignatureSchemaJson,
    Func<string, CancellationToken, Task<ToolResult>> Invoke);

/// <summary>Execution limits derived from <see cref="CodeModeConfig"/>.</summary>
public sealed record CodeExecutionLimits(
    int TimeoutMs,
    int MemoryLimitMb,
    int MaxOutputTokens = 4000,
    long MaxStatements = 1_000_000)
{
    public static CodeExecutionLimits FromConfig(CodeModeConfig config) => new(
        config.TimeoutMs > 0 ? config.TimeoutMs : 30000,
        config.MemoryLimitMb > 0 ? config.MemoryLimitMb : 64,
        config.MaxOutputTokens > 0 ? config.MaxOutputTokens : 4000);
}

public sealed record CodeExecutionResult(
    string Output,
    string? Error,
    bool TimedOut,
    long StatementsExecuted);

public interface ICodeEngine
{
    Task<CodeExecutionResult> ExecuteAsync(
        string script,
        IReadOnlyDictionary<string, IReadOnlyList<CodeToolBinding>> bindings,
        CodeExecutionLimits limits,
        CancellationToken ct);
}
