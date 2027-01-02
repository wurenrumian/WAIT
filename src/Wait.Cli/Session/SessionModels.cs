using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

public static class SessionEventTypes
{
    public const string Session = "session";
    public const string Message = "message";
    public const string Reduction = "reduction";
    public const string Compaction = "compaction";
    public const string ModelChange = "model_change";
    public const string TitleChange = "title_change";
    public const string ModelUsage = "model_usage";
    public const string ToolExecutionStart = "tool_execution_start";
    public const string SessionExit = "session_exit";
    public const string RunBatch = "run_batch";
    public const string RunTerminal = "run_terminal";

    // Legacy v1 event types (read-only compatibility).
    public const string Meta = "meta";
    public const string ToolResult = "tool_result";

    /// <summary>Single source of truth for recognized v2 JSONL entry types (excluding header).</summary>
    public static bool IsV2EntryType(string? type) => type is
        Message or Reduction or Compaction or ModelChange or TitleChange or ModelUsage or
        ToolExecutionStart or SessionExit or RunBatch or RunTerminal;
}

/// <summary>
/// Resolved latest-compaction boundary shared by <see cref="SessionStore"/> and <see cref="SessionRepair"/>
/// so message views, in-memory trimming, and repair analysis never diverge.
/// </summary>
internal readonly record struct SessionCompactionBoundary(
    SessionLogEntry? Compaction,
    int FirstKeptIndex,
    HashSet<string>? TargetIds)
{
    public bool HasActiveCompaction => Compaction is not null && (FirstKeptIndex >= 0 || TargetIds is not null);

    public static SessionCompactionBoundary Resolve(IReadOnlyList<SessionLogEntry> entries, bool requireCompactionId = true)
    {
        SessionLogEntry? compaction = null;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Type == SessionEventTypes.Compaction &&
                (!requireCompactionId || !string.IsNullOrEmpty(entries[i].Id)))
            {
                compaction = entries[i];
                break;
            }
        }

        if (compaction is null)
        {
            return new SessionCompactionBoundary(null, -1, null);
        }

        var firstKeptIndex = -1;
        if (!string.IsNullOrEmpty(compaction.FirstKeptEntryId))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].Id, compaction.FirstKeptEntryId, StringComparison.Ordinal))
                {
                    firstKeptIndex = i;
                    break;
                }
            }
        }

        HashSet<string>? targetIds = null;
        if (firstKeptIndex < 0 && compaction.TargetEventIds is { Count: > 0 })
        {
            targetIds = new HashSet<string>(compaction.TargetEventIds, StringComparer.Ordinal);
        }

        return new SessionCompactionBoundary(compaction, firstKeptIndex, targetIds);
    }
}

public sealed class SessionImage
{
    public string MimeType { get; set; } = "image/png";
    public string DataBase64 { get; set; } = "";
}

public sealed class SessionToolCall
{
    public string CallId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
}

/// <summary>Sanitized tool-start arguments persisted on tool_execution_start entries.</summary>
public sealed class SessionToolStartArgs
{
    public string? Command { get; set; }
    public string? Path { get; set; }
}

/// <summary>Token usage recorded on assistant messages and side-call audit entries.</summary>
public sealed class SessionUsage
{
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long TotalTokens { get; set; }

    public static SessionUsage From(UsageEvent usage)
    {
        var cacheRead = usage.CacheReadTokens ?? 0;
        var cacheWrite = usage.CacheWriteTokens ?? 0;
        return new SessionUsage
        {
            Input = usage.InputTokens,
            Output = usage.OutputTokens,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            TotalTokens = usage.InputTokens + usage.OutputTokens,
        };
    }
}

/// <summary>One bucket in a tool-call statistics breakdown, ordered by count desc then name.</summary>
public sealed record ToolCallCount(string Name, int Count);

/// <summary>Model-issued tool calls counted by tool name and by ACP kind.</summary>
public sealed record ToolCallStats(
    int Total,
    IReadOnlyList<ToolCallCount> ByTool,
    IReadOnlyList<ToolCallCount> ByKind)
{
    public const string UnknownToolName = "unknown";

    public static ToolCallStats Empty { get; } = new(0, [], []);

    public static ToolCallStats FromToolCounts(IReadOnlyDictionary<string, int> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (counts.Count == 0)
        {
            return Empty;
        }

        var byTool = new List<ToolCallCount>(counts.Count);
        var kindCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var (name, count) in counts)
        {
            if (count <= 0)
            {
                continue;
            }

            byTool.Add(new ToolCallCount(name, count));
            total += count;
            var kind = ToolKinds.FromToolName(name);
            kindCounts[kind] = kindCounts.TryGetValue(kind, out var existing) ? existing + count : count;
        }

        if (total == 0)
        {
            return Empty;
        }

        Sort(byTool);
        var byKind = new List<ToolCallCount>(kindCounts.Count);
        foreach (var (kind, count) in kindCounts)
        {
            byKind.Add(new ToolCallCount(kind, count));
        }

        Sort(byKind);
        return new ToolCallStats(total, byTool, byKind);
    }

    private static void Sort(List<ToolCallCount> items) =>
        items.Sort(static (a, b) =>
        {
            var byCount = b.Count.CompareTo(a.Count);
            return byCount != 0 ? byCount : string.CompareOrdinal(a.Name, b.Name);
        });
}

internal static class SessionNotificationParams
{
    /// <summary>Reads the session id of a <c>session/cancel</c> notification, or null when absent/invalid.</summary>
    public static string? TryReadCancelSessionId(JsonElement? parameters)
    {
        if (parameters is null)
        {
            return null;
        }

        return parameters.Value.Deserialize(AcpJsonContext.Default.SessionCancelParams)?.SessionId;
    }
}

/// <summary>One content part inside a v2 message entry (text / thinking / toolCall / image).</summary>
public sealed class SessionPart
{
    public string Type { get; set; } = "";

    // text / thinking
    public string? Text { get; set; }
    public string? Thinking { get; set; }
    public string? Signature { get; set; }
    public string? Encrypted { get; set; }

    // toolCall
    public string? Id { get; set; }
    public string? Name { get; set; }
    public JsonElement? Arguments { get; set; }

    // image
    public string? MimeType { get; set; }
    public string? Blob { get; set; }
    public long? Bytes { get; set; }
}

/// <summary>First line of a v2 session log.</summary>
public sealed class SessionHeader
{
    public string Type { get; set; } = SessionEventTypes.Session;
    public int Version { get; set; } = 2;
    public string Id { get; set; } = "";

    [JsonConverter(typeof(SessionTimestampConverter))]
    public long Timestamp { get; set; }

    public string Cwd { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Title { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? TitleSource { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Model { get; set; }

    [JsonIgnore]
    public DateTimeOffset CreatedAt => DateTimeOffset.FromUnixTimeMilliseconds(Timestamp);
}

/// <summary>
/// One JSONL record in the append-only v2 session log. Raw content is never rewritten; all
/// trimming is expressed as separate "reduction" entries and compaction as "compaction" entries.
/// </summary>
public sealed class SessionLogEntry
{
    // Envelope
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ParentId { get; set; }

    [JsonConverter(typeof(SessionTimestampConverter))]
    public long Timestamp { get; set; }

    // message (role: "user" | "assistant" | "toolResult")
    public string? Role { get; set; }
    public List<SessionPart>? Content { get; set; }
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }
    public bool? IsError { get; set; }
    public string? Api { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public SessionUsage? Usage { get; set; }
    public string? StopReason { get; set; }

    // model_change
    public string? Effort { get; set; }

    // title_change
    public string? Title { get; set; }
    public string? Source { get; set; }

    // compaction
    public string? Summary { get; set; }
    public string? Notes { get; set; }
    public string? FirstKeptEntryId { get; set; }
    public string? Method { get; set; }
    public List<string>? TargetEventIds { get; set; }
    public long? TokensBefore { get; set; }
    public long? TokensAfter { get; set; }

    // reduction
    public string? ReductionId { get; set; }
    public string? Kind { get; set; }
    public string? ReplacementText { get; set; }
    public string? ReplacementRef { get; set; }
    public List<string>? DropPartKinds { get; set; }

    // model_usage
    public string? Purpose { get; set; }
    public long? DurationMs { get; set; }

    // tool_execution_start
    [JsonConverter(typeof(SessionTimestampConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long StartedAt { get; set; }
    public SessionToolStartArgs? Args { get; set; }

    // session_exit
    public string? Reason { get; set; }
    [JsonConverter(typeof(SessionTimestampConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long RecordedAt { get; set; }
    public List<string>? PendingToolCalls { get; set; }

    // run_batch / run_terminal (bounded subagent lifecycle facts; progress is never persisted)
    public string? RunId { get; set; }
    public string? BatchId { get; set; }
    public string? TurnId { get; set; }
    public string? Name { get; set; }
    public string? Agent { get; set; }
    public string? Status { get; set; }
    public string? Error { get; set; }
    public List<SessionRunRef>? Runs { get; set; }

    public ReductionEntry ToReductionEntry() => new(
        ReductionId ?? Id,
        Kind ?? "shake",
        TargetEventIds ?? [],
        ReplacementText,
        ReplacementRef,
        DropPartKinds,
        TokensBefore ?? 0,
        TokensAfter ?? 0,
        Timestamp);
}

/// <summary>One accepted run recorded in a run_batch entry.</summary>
public sealed class SessionRunRef
{
    public string RunId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Agent { get; set; } = "";
}

/// <summary>Legacy v1 log line (flat message/tool_result fields, numeric timestamp). Read-only.</summary>
public sealed class LegacySessionLogEntry
{
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public long Timestamp { get; set; }

    public string? Role { get; set; }
    public string? Text { get; set; }
    public string? Thinking { get; set; }
    public string? ThinkingSignature { get; set; }
    public string? EncryptedReasoning { get; set; }
    public List<SessionImage>? Images { get; set; }
    public List<SessionToolCall>? ToolCalls { get; set; }

    public string? CallId { get; set; }
    public string? ToolName { get; set; }
    public string? Output { get; set; }
    public bool? IsError { get; set; }

    public string? ReductionId { get; set; }
    public string? ReductionKind { get; set; }
    public List<string>? TargetEventIds { get; set; }
    public string? ReplacementText { get; set; }
    public string? ReplacementRef { get; set; }
    public List<string>? DropPartKinds { get; set; }
    public long? TokensBefore { get; set; }
    public long? TokensAfter { get; set; }

    public Dictionary<string, string>? Meta { get; set; }
}

/// <summary>Serializes session timestamps as ISO-8601 UTC strings; reads ISO strings or legacy epoch ms.</summary>
public sealed class SessionTimestampConverter : JsonConverter<long>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt64();
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString();
            if (!string.IsNullOrEmpty(raw) &&
                DateTimeOffset.TryParse(
                    raw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                return parsed.ToUnixTimeMilliseconds();
            }
        }

        throw new JsonException("Invalid session timestamp.");
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(value).ToUniversalTime();
        writer.WriteStringValue(timestamp.ToString(Format, CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Reduction entry applied at replay time. Kind: "shake" | "prune" | "supersede" | "drop" | "images" | "thinking" | "elide".
/// ReplacementText replaces the target message's textual content; DropPartKinds removes parts of the
/// target message by kind (e.g. "thinking", "image").
/// </summary>
public sealed record ReductionEntry(
    string Id,
    string Kind,
    IReadOnlyList<string> TargetEventIds,
    string? ReplacementText,
    string? ReplacementRef,
    IReadOnlyList<string>? DropPartKinds,
    long TokensBefore,
    long TokensAfter,
    long CreatedAt);
