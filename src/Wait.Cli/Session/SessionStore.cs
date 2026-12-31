using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Append-only JSONL session log store (v2 format: header line + envelope entries, content-addressed
/// image blobs). Raw entries are persisted once and never rewritten; context trimming is recorded as
/// separate "reduction" entries and applied at replay time. Legacy v1 logs are readable.
/// </summary>
public sealed partial class SessionStore : IDisposable
{
    private const string EnvSessionDir = "WAIT_SESSION_DIR";
    private const string JsonlExtension = ".jsonl";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonElement EmptyArguments = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly object _gate = new();
    private readonly string _nonce;
    private readonly List<SessionLogEntry> _entries;
    private readonly List<ReductionEntry> _reductions;
    private readonly List<string> _loadWarnings;
    private readonly Dictionary<string, byte[]>? _legacyBlobs;
    private string? _lastEntryId;
    private long _sequence;
    private bool _needsLineBreak;
    private bool _disposed;
    private long _version;
    private ChatMessage[]? _rawMessagesCache;
    private long _rawMessagesCacheVersion = -1;

    private SessionStore(
        string sessionDirectory,
        string sessionId,
        SessionHeader header,
        List<SessionLogEntry> entries,
        List<string> loadWarnings,
        bool needsLineBreak,
        Dictionary<string, byte[]>? legacyBlobs)
    {
        SessionDirectory = sessionDirectory;
        LogsDirectory = Path.Combine(sessionDirectory, "logs");
        Blobs = new SessionBlobStore(sessionDirectory);
        SessionId = sessionId;
        FilePath = Path.Combine(sessionDirectory, sessionId + JsonlExtension);
        Header = header;
        Cwd = header.Cwd;
        _nonce = Guid.NewGuid().ToString("N")[..6];
        _entries = entries;
        _loadWarnings = loadWarnings;
        _legacyBlobs = legacyBlobs;
        _lastEntryId = entries.Count > 0 ? entries[^1].Id : null;
        _reductions = [];
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Reduction)
            {
                _reductions.Add(entry.ToReductionEntry());
            }
            else if (entry.Type == SessionEventTypes.TitleChange && entry.Title is not null)
            {
                header.Title = entry.Title;
                header.TitleSource = entry.Source;
            }
            else if (entry.Type == SessionEventTypes.ModelChange && !string.IsNullOrEmpty(entry.Model))
            {
                header.Model = entry.Model;
            }
        }

        _needsLineBreak = needsLineBreak;
    }

    /// <summary>File stem: &lt;yyyyMMdd-HHmmss&gt;_&lt;8 hex&gt; (or the explicit id passed to Create).</summary>
    public string SessionId { get; }

    /// <summary>&lt;root&gt;/&lt;encoded-cwd&gt;</summary>
    public string SessionDirectory { get; }

    /// <summary>SessionDirectory/logs (local://N.log spill directory).</summary>
    public string LogsDirectory { get; }

    /// <summary>SessionDirectory/blobs (content-addressed image storage).</summary>
    public SessionBlobStore Blobs { get; }

    /// <summary>SessionDirectory/&lt;SessionId&gt;.jsonl</summary>
    public string FilePath { get; }

    public string Cwd { get; }

    /// <summary>Session header (first line for v2; synthesized from legacy meta for v1). Title/model track latest changes.</summary>
    public SessionHeader Header { get; }

    /// <summary>
    /// Loaded entries plus entries appended in this process (malformed/unknown lines excluded).
    /// Entries summarized by a compaction may be trimmed from memory; the JSONL file keeps the full log.
    /// </summary>
    public IReadOnlyList<SessionLogEntry> Entries => _entries;

    /// <summary>Increments on every in-memory entry mutation (append or compaction trim).</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>Reduction entries derived from <see cref="Entries"/>, in log order.</summary>
    public IReadOnlyList<ReductionEntry> Reductions => _reductions;

    /// <summary>Problems found while loading the log (bad JSON, unknown types, etc.).</summary>
    public IReadOnlyList<string> LoadWarnings => _loadWarnings;

    /// <summary>Thread-safe copy of all entries.</summary>
    public SessionLogEntry[] SnapshotEntries()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    public string AppendUserMessage(string text, IReadOnlyList<SessionImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var content = new List<SessionPart>(1 + (images?.Count ?? 0))
        {
            new SessionPart { Type = "text", Text = text },
        };
        AppendImageParts(content, images);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Message,
            Role = "user",
            Content = content,
        };
        return AppendEntry(entry);
    }

    public string AppendAssistantMessage(
        string? text,
        string? thinking = null,
        string? thinkingSignature = null,
        string? encryptedReasoning = null,
        IReadOnlyList<SessionToolCall>? toolCalls = null,
        SessionUsage? usage = null,
        string? stopReason = null,
        string? api = null,
        string? provider = null,
        string? model = null)
    {
        var content = new List<SessionPart>(3);
        if (!string.IsNullOrEmpty(thinking) || !string.IsNullOrEmpty(encryptedReasoning))
        {
            content.Add(new SessionPart
            {
                Type = "thinking",
                Thinking = thinking ?? "",
                Signature = thinkingSignature,
                Encrypted = encryptedReasoning,
            });
        }

        if (!string.IsNullOrEmpty(text))
        {
            content.Add(new SessionPart { Type = "text", Text = text });
        }

        if (toolCalls is { Count: > 0 })
        {
            foreach (var call in toolCalls)
            {
                content.Add(new SessionPart
                {
                    Type = "toolCall",
                    Id = call.CallId,
                    Name = call.Name,
                    Arguments = ParseArguments(call.ArgumentsJson),
                });
            }
        }

        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Message,
            Role = "assistant",
            Content = content,
            Api = api,
            Provider = provider,
            Model = model,
            Usage = usage ?? new SessionUsage(),
            StopReason = string.IsNullOrEmpty(stopReason) ? "stop" : stopReason,
        };
        return AppendEntry(entry);
    }

    public string AppendToolResult(
        string callId,
        string toolName,
        string output,
        bool isError = false,
        IReadOnlyList<SessionImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(callId);
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(output);
        var content = new List<SessionPart>(1 + (images?.Count ?? 0))
        {
            new SessionPart { Type = "text", Text = output },
        };
        AppendImageParts(content, images);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Message,
            Role = "toolResult",
            ToolCallId = callId,
            ToolName = toolName,
            IsError = isError,
            Content = content,
        };
        return AppendEntry(entry);
    }

    public string AppendReduction(ReductionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            var log = new SessionLogEntry
            {
                Type = SessionEventTypes.Reduction,
                ReductionId = string.IsNullOrEmpty(entry.Id) ? null : entry.Id,
                Kind = string.IsNullOrEmpty(entry.Kind) ? "shake" : entry.Kind,
                TargetEventIds = entry.TargetEventIds is { Count: > 0 } ? new List<string>(entry.TargetEventIds) : null,
                ReplacementText = entry.ReplacementText,
                ReplacementRef = entry.ReplacementRef,
                DropPartKinds = entry.DropPartKinds is { Count: > 0 } ? new List<string>(entry.DropPartKinds) : null,
                TokensBefore = entry.TokensBefore,
                TokensAfter = entry.TokensAfter,
            };
            AppendEntryLocked(
                log,
                timestamp: entry.CreatedAt != 0 ? entry.CreatedAt : null,
                prepare: static e => e.ReductionId ??= e.Id);
            _reductions.Add(log.ToReductionEntry());
            return log.Id;
        }
    }

    public string AppendCompaction(
        string summary,
        long tokensBefore,
        long tokensAfter,
        IReadOnlyList<string>? targetEventIds = null,
        string? firstKeptEntryId = null,
        string method = "manual")
    {
        ArgumentNullException.ThrowIfNull(summary);
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            var entry = new SessionLogEntry
            {
                Type = SessionEventTypes.Compaction,
                Summary = summary,
                TokensBefore = tokensBefore,
                TokensAfter = tokensAfter,
                TargetEventIds = targetEventIds is { Count: > 0 } ? new List<string>(targetEventIds) : null,
                FirstKeptEntryId = string.IsNullOrEmpty(firstKeptEntryId) ? null : firstKeptEntryId,
                Method = string.IsNullOrEmpty(method) ? "manual" : method,
            };
            if (entry.FirstKeptEntryId is null && entry.TargetEventIds is { Count: > 0 })
            {
                entry.FirstKeptEntryId = FindFirstKeptEntryId(entry.TargetEventIds);
            }

            AppendEntryLocked(entry);
            TrimToLatestCompaction();
            return entry.Id;
        }
    }

    public string AppendTitleChange(string title, string source = "auto")
    {
        ArgumentNullException.ThrowIfNull(title);
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "auto" : source.Trim();
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.TitleChange,
            Title = title,
            Source = normalizedSource,
        };
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            AppendEntryLocked(entry);
            Header.Title = title;
            Header.TitleSource = normalizedSource;
            return entry.Id;
        }
    }

    public string AppendModelChange(string model, string? effort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.ModelChange,
            Model = model,
            Effort = effort,
        };
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            AppendEntryLocked(entry);
            Header.Model = model;
            return entry.Id;
        }
    }

    public string AppendModelUsage(string purpose, string model, SessionUsage? usage, long durationMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.ModelUsage,
            Purpose = purpose,
            Model = model,
            Usage = usage ?? new SessionUsage(),
            DurationMs = Math.Max(0, durationMs),
        };
        return AppendEntry(entry);
    }

    /// <summary>
    /// Records the start of a tool execution before the tool actually runs. Only a sanitized
    /// summary of arguments (command / path) is persisted. Completion is represented by the
    /// following toolResult message (or a synthetic result written by session repair).
    /// </summary>
    public string AppendToolExecutionStart(
        string toolCallId,
        string toolName,
        long startedAt,
        string? command = null,
        string? path = null)
    {
        ArgumentNullException.ThrowIfNull(toolCallId);
        ArgumentNullException.ThrowIfNull(toolName);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.ToolExecutionStart,
            ToolCallId = toolCallId,
            ToolName = toolName,
            StartedAt = startedAt > 0 ? startedAt : NowMs(),
            Args = string.IsNullOrEmpty(command) && string.IsNullOrEmpty(path)
                ? null
                : new SessionToolStartArgs
                {
                    Command = string.IsNullOrEmpty(command) ? null : command,
                    Path = string.IsNullOrEmpty(path) ? null : path,
                },
        };
        return AppendEntry(entry);
    }

    /// <summary>
    /// Records a session exit marker (normal / signal / fatal / process_exit). Flushed to disk so
    /// post-mortem recovery can see the last known exit reason and pending tool calls.
    /// </summary>
    public string AppendSessionExit(
        string reason,
        string kind,
        IReadOnlyList<string>? pendingToolCalls = null,
        long? recordedAt = null)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "normal" : reason.Trim();
        var normalizedKind = string.IsNullOrWhiteSpace(kind) ? "normal" : kind.Trim();
        var now = recordedAt is > 0 ? recordedAt.Value : NowMs();
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.SessionExit,
            Reason = normalizedReason,
            Kind = normalizedKind,
            RecordedAt = now,
            PendingToolCalls = pendingToolCalls is { Count: > 0 } ? [.. pendingToolCalls] : null,
        };
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            AppendEntryLocked(entry, flushToDisk: true);
            return entry.Id;
        }
    }

    /// <summary>Idempotent durability flush; no-op after dispose or when the log is missing.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Write, FileShare.Read);
                fs.Flush(flushToDisk: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private string AppendEntry(SessionLogEntry entry)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return string.Empty;
            }

            AppendEntryLocked(entry);
            return entry.Id;
        }
    }

    private void AppendEntryLocked(
        SessionLogEntry entry,
        long? timestamp = null,
        Action<SessionLogEntry>? prepare = null,
        bool flushToDisk = false)
    {
        entry.Id = NextId();
        entry.Timestamp = timestamp is > 0 ? timestamp.Value : NowMs();
        entry.ParentId = _lastEntryId;
        prepare?.Invoke(entry);
        WriteEntryLineLocked(entry, flushToDisk);
        _entries.Add(entry);
        _lastEntryId = entry.Id;
        _version++;
    }

    private void WriteEntryLineLocked(SessionLogEntry entry, bool flushToDisk = false)
    {
        var lineBytes = entry.Type switch
        {
            SessionEventTypes.ModelChange => SerializeModelChangeEntry(entry),
            SessionEventTypes.Compaction => SerializeCompactionEntry(entry),
            SessionEventTypes.ToolExecutionStart => SerializeToolExecutionStartEntry(entry),
            SessionEventTypes.SessionExit => SerializeSessionExitEntry(entry),
            _ => Utf8NoBom.GetBytes(JsonSerializer.Serialize(entry, SessionJsonContext.Default.SessionLogEntry)),
        };
        WriteLineBytesLocked(lineBytes, flushToDisk);
    }

    private void WriteLineBytesLocked(byte[] lineBytes, bool flushToDisk = false)
    {
        try
        {
            using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            // Repair a missing trailing newline from a crash-truncated log before appending.
            if (_needsLineBreak)
            {
                fs.WriteByte((byte)'\n');
            }

            fs.Write(lineBytes, 0, lineBytes.Length);
            fs.WriteByte((byte)'\n');
            fs.Flush(flushToDisk);
            _needsLineBreak = false;
        }
        catch (IOException)
        {
            // A partial write may have left a bad line tail: separate the next append with a
            // leading newline instead of gluing it onto the truncated line.
            _needsLineBreak = true;
            throw;
        }
    }

    private static byte[] SerializeModelChangeEntry(SessionLogEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", SessionEventTypes.ModelChange);
            writer.WriteString("id", entry.Id);
            WriteParentId(writer, entry.ParentId);
            writer.WriteString("timestamp", FormatIso(entry.Timestamp));
            writer.WriteString("model", entry.Model);
            if (entry.Effort is null)
            {
                writer.WriteNull("effort");
            }
            else
            {
                writer.WriteString("effort", entry.Effort);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] SerializeCompactionEntry(SessionLogEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", SessionEventTypes.Compaction);
            writer.WriteString("id", entry.Id);
            WriteParentId(writer, entry.ParentId);
            writer.WriteString("timestamp", FormatIso(entry.Timestamp));
            writer.WriteString("summary", entry.Summary ?? "");
            if (entry.FirstKeptEntryId is null)
            {
                writer.WriteNull("firstKeptEntryId");
            }
            else
            {
                writer.WriteString("firstKeptEntryId", entry.FirstKeptEntryId);
            }

            if (entry.TargetEventIds is { Count: > 0 })
            {
                writer.WriteStartArray("targetEventIds");
                foreach (var id in entry.TargetEventIds)
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
            }

            if (entry.TokensBefore is { } tokensBefore)
            {
                writer.WriteNumber("tokensBefore", tokensBefore);
            }

            if (entry.TokensAfter is { } tokensAfter)
            {
                writer.WriteNumber("tokensAfter", tokensAfter);
            }

            writer.WriteString("method", entry.Method ?? "manual");
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] SerializeToolExecutionStartEntry(SessionLogEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", SessionEventTypes.ToolExecutionStart);
            writer.WriteString("id", entry.Id);
            WriteParentId(writer, entry.ParentId);
            writer.WriteString("timestamp", FormatIso(entry.Timestamp));
            writer.WriteString("toolCallId", entry.ToolCallId ?? "");
            writer.WriteString("toolName", entry.ToolName ?? "");
            writer.WriteString("startedAt", FormatIso(entry.StartedAt > 0 ? entry.StartedAt : entry.Timestamp));
            if (entry.Args is { } args && (!string.IsNullOrEmpty(args.Command) || !string.IsNullOrEmpty(args.Path)))
            {
                writer.WriteStartObject("args");
                if (!string.IsNullOrEmpty(args.Command))
                {
                    writer.WriteString("command", args.Command);
                }

                if (!string.IsNullOrEmpty(args.Path))
                {
                    writer.WriteString("path", args.Path);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] SerializeSessionExitEntry(SessionLogEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", SessionEventTypes.SessionExit);
            writer.WriteString("id", entry.Id);
            WriteParentId(writer, entry.ParentId);
            writer.WriteString("timestamp", FormatIso(entry.Timestamp));
            writer.WriteString("reason", string.IsNullOrWhiteSpace(entry.Reason) ? "normal" : entry.Reason);
            writer.WriteString("kind", string.IsNullOrWhiteSpace(entry.Kind) ? "normal" : entry.Kind);
            writer.WriteString("recordedAt", FormatIso(entry.RecordedAt > 0 ? entry.RecordedAt : entry.Timestamp));
            if (entry.PendingToolCalls is { Count: > 0 })
            {
                writer.WriteStartArray("pendingToolCalls");
                foreach (var callId in entry.PendingToolCalls)
                {
                    writer.WriteStringValue(callId);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteParentId(Utf8JsonWriter writer, string? parentId)
    {
        if (parentId is null)
        {
            writer.WriteNull("parentId");
        }
        else
        {
            writer.WriteString("parentId", parentId);
        }
    }

    private static string FormatIso(long timestampMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestampMs)
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private string NextId()
    {
        _sequence++;
        return string.Concat("evt-", _sequence.ToString(CultureInfo.InvariantCulture), "-", _nonce);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
