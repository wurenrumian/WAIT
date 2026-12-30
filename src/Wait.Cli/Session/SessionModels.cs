using Wait.Cli.Providers;

namespace Wait.Cli.Session;

public static class SessionEventTypes
{
    public const string Meta = "meta";
    public const string Message = "message";
    public const string ToolResult = "tool_result";
    public const string Reduction = "reduction";
    public const string Compaction = "compaction";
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

/// <summary>
/// One JSONL record in the append-only session log. Raw content is never rewritten; all
/// trimming is expressed as separate "reduction" entries.
/// </summary>
public sealed class SessionLogEntry
{
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public long Timestamp { get; set; }

    // message
    public string? Role { get; set; } // "user" | "assistant"
    public string? Text { get; set; }
    public string? Thinking { get; set; }
    public string? ThinkingSignature { get; set; }
    public string? EncryptedReasoning { get; set; }
    public List<SessionImage>? Images { get; set; }
    public List<SessionToolCall>? ToolCalls { get; set; }

    // tool_result
    public string? CallId { get; set; }
    public string? ToolName { get; set; }
    public string? Output { get; set; }
    public bool? IsError { get; set; }

    // reduction
    public string? ReductionId { get; set; }
    public string? ReductionKind { get; set; }
    public List<string>? TargetEventIds { get; set; }
    public string? ReplacementText { get; set; }
    public string? ReplacementRef { get; set; }
    public List<string>? DropPartKinds { get; set; }
    public long? TokensBefore { get; set; }
    public long? TokensAfter { get; set; }

    // compaction / meta
    public Dictionary<string, string>? Meta { get; set; }

    public ReductionEntry ToReductionEntry() => new(
        ReductionId ?? Id,
        ReductionKind ?? "shake",
        TargetEventIds ?? [],
        ReplacementText,
        ReplacementRef,
        DropPartKinds,
        TokensBefore ?? 0,
        TokensAfter ?? 0,
        Timestamp);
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
