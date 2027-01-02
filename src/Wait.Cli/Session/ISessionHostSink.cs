using Wait.Cli.Protocol;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>Coalesced foreground progress snapshot for one running tool call (never persisted).</summary>
public sealed record ToolProgressSnapshot(
    string Stage,
    long ElapsedMs,
    int? Lines = null,
    long? Bytes = null,
    string? Preview = null);

/// <summary>Pending carries the input, running only the location, completion the processed result.</summary>
public readonly struct ToolUpdate
{
    private ToolUpdate(
        string id,
        ToolCallInfo? started,
        ToolResult? result,
        IReadOnlyList<ToolLocation>? locations,
        ToolProgressSnapshot? progress = null,
        string? title = null)
    {
        ToolCallId = id;
        Started = started;
        Result = result;
        Locations = locations;
        Progress = progress;
        Title = title;
    }

    public string ToolCallId { get; }
    public ToolCallInfo? Started { get; }
    public ToolResult? Result { get; }
    public IReadOnlyList<ToolLocation>? Locations { get; }
    public ToolProgressSnapshot? Progress { get; }
    /// <summary>Progress updates may override the card title with stage/elapsed/volume.</summary>
    public string? Title { get; }
    public string EventType => Started is null ? "tool_call_update" : "tool_call";
    public string Status => Result is not null ? (Result.IsError ? "failed" : "completed")
        : Started is null ? "in_progress" : "pending";

    public static ToolUpdate Pending(ToolCallInfo call) => new(call.CallId, call, null, call.Locations);
    public static ToolUpdate Running(ToolCallInfo call) => new(call.CallId, null, null, call.Locations);
    public static ToolUpdate RunningProgress(string id, ToolProgressSnapshot progress, string title) =>
        new(id, null, null, null, progress, title);
    public static ToolUpdate Finished(string id, ToolResult result, IReadOnlyList<ToolLocation>? fallback = null) =>
        new(id, null, result, result.Locations ?? fallback);
}

/// <summary>Marker implemented by hosts that consume coalesced foreground tool progress.</summary>
public interface IToolProgressHost
{
}

public readonly record struct ToolApprovalRequest(
    string SessionId, ToolCallInfo Call, IReadOnlyList<ToolDiff>? Diffs = null, bool SessionOnly = false);

public enum PermissionChoice
{
    Cancelled,
    AllowOnce,
    AllowAlways,
    RejectOnce,
    RejectAlways,
}

/// <summary>Host boundary for session notifications, tool progress and interactive approval.</summary>
public interface ISessionHostSink
{
    ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct);

    ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct);

    Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct);
}

/// <summary>Optional host surface that receives run lifecycle/progress events (HTTP/SSE hosts).</summary>
public interface ISessionRunEventSink
{
    /// <summary>eventType is one of run_started / run_progress / run_finished.</summary>
    void PublishRunEvent(string sessionId, string eventType, RunSnapshot snapshot);
}
