using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Transport;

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
    private FileStream? _writeStream;
    private PooledByteBufferWriter? _writeBuffer;
    private Utf8JsonWriter? _writeWriter;

    private SessionStore(
        string sessionDirectory,
        string sessionId,
        SessionHeader header,
        List<SessionLogEntry> entries,
        List<string> loadWarnings,
        bool needsLineBreak,
        Dictionary<string, byte[]>? legacyBlobs,
        FileStream? writeStream)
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
                CurrentEffort = entry.Effort;
                HasRecordedModelChange = true;
            }
        }

        _needsLineBreak = needsLineBreak;
        _writeStream = writeStream;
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

    /// <summary>Effort from the latest model_change entry (null when the newest change cleared it).</summary>
    public string? CurrentEffort { get; private set; }

    /// <summary>True once any model_change entry was loaded or appended (CurrentEffort is then authoritative).</summary>
    public bool HasRecordedModelChange { get; private set; }

    private SessionLogEntry[]? _entriesSnapshot;
    private ReductionEntry[]? _reductionsSnapshot;

    /// <summary>
    /// Loaded entries plus entries appended in this process (malformed/unknown lines excluded).
    /// Entries summarized by a compaction may be trimmed from memory; the JSONL file keeps the full log.
    /// Returns a thread-safe cached snapshot so concurrent background appends never invalidate callers.
    /// </summary>
    public IReadOnlyList<SessionLogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entriesSnapshot ??= [.. _entries];
            }
        }
    }

    /// <summary>Increments on every in-memory entry mutation (append or compaction trim).</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>Reduction entries derived from <see cref="Entries"/>, in log order (thread-safe snapshot).</summary>
    public IReadOnlyList<ReductionEntry> Reductions
    {
        get
        {
            lock (_gate)
            {
                return _reductionsSnapshot ??= [.. _reductions];
            }
        }
    }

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

    /// <summary>Entry count without copying the entry list.</summary>
    public int EntryCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Tool-result call ids among entries at or after <paramref name="startIndex"/>.</summary>
    public IReadOnlyList<string> ToolResultCallIdsSince(int startIndex)
    {
        lock (_gate)
        {
            if (startIndex < 0)
            {
                startIndex = 0;
            }

            if (startIndex >= _entries.Count)
            {
                return [];
            }

            var written = new List<string>();
            for (var i = startIndex; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Type == SessionEventTypes.Message
                    && string.Equals(entry.Role, "toolResult", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(entry.ToolCallId))
                {
                    written.Add(entry.ToolCallId);
                }
            }

            return written;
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
        return AppendUserEntry(text, content);
    }

    /// <summary>
    /// Appends a user message from raw image parts, writing their bytes straight to the blob store
    /// without a base64 round-trip.
    /// </summary>
    public string AppendUserMessage(string text, IReadOnlyList<ImagePart>? images)
    {
        ArgumentNullException.ThrowIfNull(text);
        var content = new List<SessionPart>(1 + (images?.Count ?? 0))
        {
            new SessionPart { Type = "text", Text = text },
        };
        AppendImageParts(content, images);
        return AppendUserEntry(text, content);
    }

    private string AppendUserEntry(string text, List<SessionPart> content)
    {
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
        return AppendToolResultEntry(callId, toolName, output, isError, content);
    }

    /// <summary>
    /// Appends a tool result from raw image parts, writing their bytes straight to the blob store
    /// without a base64 round-trip.
    /// </summary>
    public string AppendToolResult(
        string callId,
        string toolName,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images)
    {
        ArgumentNullException.ThrowIfNull(callId);
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(output);
        var content = new List<SessionPart>(1 + (images?.Count ?? 0))
        {
            new SessionPart { Type = "text", Text = output },
        };
        AppendImageParts(content, images);
        return AppendToolResultEntry(callId, toolName, output, isError, content);
    }

    private string AppendToolResultEntry(
        string callId,
        string toolName,
        string output,
        bool isError,
        List<SessionPart> content)
    {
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
            _reductionsSnapshot = null;
            return log.Id;
        }
    }

    public string AppendCompaction(
        string summary,
        long tokensBefore,
        long tokensAfter,
        IReadOnlyList<string>? targetEventIds = null,
        string? firstKeptEntryId = null,
        string method = "manual",
        string? notes = null)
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
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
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
            CurrentEffort = effort;
            HasRecordedModelChange = true;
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

    /// <summary>Records the accepted batch (identity only) before any run starts; progress is never logged.</summary>
    public string AppendRunBatch(RunAcceptedRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.RunBatch,
            BatchId = record.BatchId,
            TurnId = record.TurnId,
            Runs = record.Runs
                .Select(static run => new SessionRunRef { RunId = run.RunId, Name = run.Name, Agent = run.Agent })
                .ToList(),
        };
        return AppendEntry(entry);
    }

    /// <summary>Records one run terminal state with a bounded summary and usage.</summary>
    public string AppendRunTerminal(RunSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string? summary = null;
        if (snapshot.State == RunState.Completed && !string.IsNullOrEmpty(snapshot.Summary))
        {
            summary = snapshot.Summary.Length > 2048
                ? SessionFormat.SafePrefix(snapshot.Summary, 2048) + "…"
                : snapshot.Summary;
        }

        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.RunTerminal,
            RunId = snapshot.RunId,
            BatchId = snapshot.BatchId,
            TurnId = snapshot.TurnId,
            Name = snapshot.Name,
            Agent = snapshot.Agent,
            Status = snapshot.Status,
            Reason = snapshot.Reason,
            Error = snapshot.Error,
            Summary = summary,
            Usage = new SessionUsage
            {
                Input = snapshot.InputTokens,
                Output = snapshot.OutputTokens,
                TotalTokens = snapshot.InputTokens + snapshot.OutputTokens,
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

    /// <summary>
    /// Final write of the session log: appends one flushed session_exit entry, then closes the
    /// write handle and rejects every later append. Returns false with <paramref name="error"/>
    /// when the exit entry could not be persisted; the store is still sealed either way.
    /// </summary>
    public bool Seal(string reason, string kind, IReadOnlyList<string>? pendingToolCalls, out string error)
    {
        error = string.Empty;
        lock (_gate)
        {
            if (_disposed)
            {
                error = "Session store is already closed.";
                return false;
            }

            var entry = new SessionLogEntry
            {
                Type = SessionEventTypes.SessionExit,
                Reason = string.IsNullOrWhiteSpace(reason) ? "normal" : reason.Trim(),
                Kind = string.IsNullOrWhiteSpace(kind) ? "normal" : kind.Trim(),
                RecordedAt = NowMs(),
                PendingToolCalls = pendingToolCalls is { Count: > 0 } ? [.. pendingToolCalls] : null,
            };
            var persisted = false;
            try
            {
                AppendEntryLocked(entry, flushToDisk: true);
                persisted = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                error = ex.Message;
            }
            finally
            {
                _disposed = true;
                _writeWriter?.Dispose();
                _writeWriter = null;
                _writeBuffer?.Dispose();
                _writeBuffer = null;
                CloseWriteStreamLocked();
            }

            return persisted;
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
                if (_writeStream is { } stream)
                {
                    stream.Flush(flushToDisk: true);
                }
                else
                {
                    using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    fs.Flush(flushToDisk: true);
                }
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
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _writeWriter?.Dispose();
            _writeWriter = null;
            _writeBuffer?.Dispose();
            _writeBuffer = null;
            CloseWriteStreamLocked();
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
        _entriesSnapshot = null;
        _lastEntryId = entry.Id;
        _version++;
    }

    private void WriteEntryLineLocked(SessionLogEntry entry, bool flushToDisk = false)
    {
        var buffer = _writeBuffer ??= new PooledByteBufferWriter(1024);
        var writer = _writeWriter ??= new Utf8JsonWriter(buffer);
        buffer.Clear();
        writer.Reset(buffer);
        switch (entry.Type)
        {
            case SessionEventTypes.ModelChange:
                WriteModelChangeEntry(writer, entry);
                break;
            case SessionEventTypes.Compaction:
                WriteCompactionEntry(writer, entry);
                break;
            case SessionEventTypes.ToolExecutionStart:
                WriteToolExecutionStartEntry(writer, entry);
                break;
            case SessionEventTypes.SessionExit:
                WriteSessionExitEntry(writer, entry);
                break;
            default:
                JsonSerializer.Serialize(writer, entry, SessionJsonContext.Default.SessionLogEntry);
                break;
        }

        writer.Flush();
        WriteLineBytesLocked(buffer.WrittenSpan, flushToDisk);
    }

    private FileStream EnsureWriteStreamLocked()
        => _writeStream ??= new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);

    private void CloseWriteStreamLocked()
    {
        var stream = _writeStream;
        _writeStream = null;
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
        catch (IOException)
        {
        }
    }

    private void WriteLineBytesLocked(ReadOnlySpan<byte> lineBytes, bool flushToDisk = false)
    {
        try
        {
            var stream = EnsureWriteStreamLocked();
            // Repair a missing trailing newline from a crash-truncated log before appending.
            if (_needsLineBreak)
            {
                stream.WriteByte((byte)'\n');
            }

            stream.Write(lineBytes);
            stream.WriteByte((byte)'\n');
            if (flushToDisk)
            {
                stream.Flush(flushToDisk: true);
            }

            _needsLineBreak = false;
        }
        catch (IOException)
        {
            // A partial write may have left a bad line tail: separate the next append with a
            // leading newline instead of gluing it onto the truncated line.
            _needsLineBreak = true;
            CloseWriteStreamLocked();
            throw;
        }
    }

    private static void WriteModelChangeEntry(Utf8JsonWriter writer, SessionLogEntry entry)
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

    private static void WriteCompactionEntry(Utf8JsonWriter writer, SessionLogEntry entry)
    {
        writer.WriteStartObject();
        writer.WriteString("type", SessionEventTypes.Compaction);
        writer.WriteString("id", entry.Id);
        WriteParentId(writer, entry.ParentId);
        writer.WriteString("timestamp", FormatIso(entry.Timestamp));
        writer.WriteString("summary", entry.Summary ?? "");
        if (!string.IsNullOrEmpty(entry.Notes))
        {
            writer.WriteString("notes", entry.Notes);
        }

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

    private static void WriteToolExecutionStartEntry(Utf8JsonWriter writer, SessionLogEntry entry)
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

    private static void WriteSessionExitEntry(Utf8JsonWriter writer, SessionLogEntry entry)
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
