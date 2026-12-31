using Wait.Cli.Config;

namespace Wait.Cli.Platform;

public sealed record ProcessRunResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool Cancelled);

public interface IChildProcess : IAsyncDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    Task WaitForExitAsync(CancellationToken ct);
    void Kill();
}

/// <summary>
/// Process primitives. Windows implementation hosts every child in a Job Object with
/// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so cancellation/timeout kills the whole tree.
/// </summary>
public interface IProcessRunner
{
    /// <summary>One-shot shell command execution (shell tool).</summary>
    Task<ProcessRunResult> RunShellAsync(
        ShellPlan shell,
        string command,
        string? workingDirectory,
        CancellationToken ct,
        int? timeoutMs = null,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null);

    /// <summary>Start a long-lived child process (e.g. stdio MCP server) under job-object supervision.</summary>
    IChildProcess StartProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null);
}

public interface IAtomicFileStore
{
    void WriteAllText(string path, string content);
    void WriteAllBytes(string path, ReadOnlySpan<byte> content);
    string? ReadAllTextOrNull(string path);
}

public sealed record ResizedImage(string MimeType, byte[] Data, int Width, int Height);

public interface IImageCodec
{
    /// <summary>Decode one image, scale to fit maxDimension and re-encode to stay under maxBytes.</summary>
    ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes);

    /// <summary>Read pixel dimensions without full decode (may decode internally on fallback).</summary>
    (int Width, int Height) GetDimensions(byte[] source, string sourceMime);
}

public sealed record GrepMatch(string Path, int LineNumber, string Line);

public interface ISearchEngine
{
    IReadOnlyList<string> Glob(
        string root,
        string pattern,
        int maxResults = 300,
        bool includeHidden = false,
        CancellationToken ct = default);

    IReadOnlyList<GrepMatch> Grep(
        string root,
        string pattern,
        string? globFilter,
        bool isRegex,
        bool caseSensitive,
        int contextLines,
        int maxResults = 300,
        CancellationToken ct = default);
}
