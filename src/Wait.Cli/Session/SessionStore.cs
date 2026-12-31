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
public sealed class SessionStore : IDisposable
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

    /// <summary>Loaded entries plus all entries appended in this process (malformed/unknown lines excluded).</summary>
    public IReadOnlyList<SessionLogEntry> Entries => _entries;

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

    /// <summary>override ?? WAIT_SESSION_DIR ?? &lt;UserProfile&gt;/.config/wait/sessions</summary>
    public static string ResolveRoot(string? sessionDirOverride)
    {
        if (!string.IsNullOrWhiteSpace(sessionDirOverride))
        {
            return Path.GetFullPath(sessionDirOverride);
        }

        var env = Environment.GetEnvironmentVariable(EnvSessionDir);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? ".";
        }

        return Path.Combine(home, ".config", "wait", "sessions");
    }

    public static SessionStore Create(
        string rootDir,
        string cwd,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? meta = null,
        string? model = null)
    {
        ArgumentNullException.ThrowIfNull(rootDir);
        ArgumentNullException.ThrowIfNull(cwd);

        var root = Path.GetFullPath(rootDir);
        var fullCwd = Path.GetFullPath(cwd);
        var id = sessionId is null ? GenerateSessionId() : sessionId.Trim();
        ValidateSessionId(id);

        var sessionDir = Path.Combine(root, EncodeCwd(fullCwd));
        Directory.CreateDirectory(sessionDir);
        Directory.CreateDirectory(Path.Combine(sessionDir, "logs"));

        var filePath = Path.Combine(sessionDir, id + JsonlExtension);
        if (File.Exists(filePath))
        {
            throw new IOException($"Session '{id}' already exists at '{filePath}'.");
        }

        string? headerModel = model;
        if (headerModel is null && meta is not null && meta.TryGetValue("model", out var metaModel) && !string.IsNullOrEmpty(metaModel))
        {
            headerModel = metaModel;
        }

        var header = new SessionHeader
        {
            Type = SessionEventTypes.Session,
            Version = 2,
            Id = id,
            Timestamp = NowMs(),
            Cwd = fullCwd,
            Title = null,
            TitleSource = null,
            Model = headerModel,
        };

        var store = new SessionStore(sessionDir, id, header, [], [], needsLineBreak: false, legacyBlobs: null);
        var headerBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(header, SessionJsonContext.Default.SessionHeader));
        var created = false;
        FileStream? stream = null;
        try
        {
            // Write the header into the same newly-created handle and flush to disk: a crash can
            // never leave a zero-byte session file behind.
            stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            created = true;
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream?.Dispose();
            if (created)
            {
                try
                {
                    File.Delete(filePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            throw;
        }
        finally
        {
            stream?.Dispose();
        }

        return store;
    }

    /// <summary>
    /// Finds &lt;sessionId&gt;.jsonl under the root directory (or one of its cwd subdirectories).
    /// Accepts a bare session id (with or without the .jsonl suffix). Returns null when not found.
    /// </summary>
    public static SessionStore? Open(string rootDir, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var root = Path.GetFullPath(rootDir);
        if (!Directory.Exists(root))
        {
            return null;
        }

        var stem = sessionId.Trim();
        if (stem.EndsWith(JsonlExtension, StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^JsonlExtension.Length];
        }

        if (stem.Length == 0 || stem.Contains('/') || stem.Contains('\\') || stem.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var filePath = FindSessionFile(rootDir, stem);
        return filePath is null ? null : OpenPath(filePath);
    }

    /// <summary>
    /// Locates &lt;sessionId&gt;.jsonl under the root directory (or one of its cwd subdirectories).
    /// Accepts a bare session id (with or without the .jsonl suffix). Returns null when not found.
    /// </summary>
    public static string? FindSessionFile(string rootDir, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        string root;
        try
        {
            root = Path.GetFullPath(rootDir);
        }
        catch (Exception)
        {
            return null;
        }

        if (!Directory.Exists(root))
        {
            return null;
        }

        var stem = sessionId.Trim();
        if (stem.EndsWith(JsonlExtension, StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^JsonlExtension.Length];
        }

        if (stem.Length == 0 || stem.Contains('/') || stem.Contains('\\') || stem.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var fileName = stem + JsonlExtension;
        var direct = Path.Combine(root, fileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(static d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.'))
                {
                    continue;
                }

                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    /// <summary>Directory containing the session file, or null when the session does not exist.</summary>
    public static string? GetSessionDirectory(string rootDir, string sessionId)
    {
        var file = FindSessionFile(rootDir, sessionId);
        return file is null ? null : Path.GetDirectoryName(file);
    }

    /// <summary>
    /// Enumerates all session .jsonl paths under the root (top-level and one cwd-directory level,
    /// skipping dot-directories such as .locks/.trash/.corrupt). Sorted ordinal for determinism.
    /// </summary>
    public static IReadOnlyList<string> EnumerateSessionFiles(string rootDir)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(rootDir))
        {
            return results;
        }

        string root;
        try
        {
            root = Path.GetFullPath(rootDir);
        }
        catch (Exception)
        {
            return results;
        }

        if (!Directory.Exists(root))
        {
            return results;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*" + JsonlExtension, SearchOption.TopDirectoryOnly))
            {
                results.Add(file);
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (Path.GetFileName(dir).StartsWith('.'))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dir, "*" + JsonlExtension, SearchOption.TopDirectoryOnly))
                {
                    results.Add(file);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    /// <summary>Enumerates all session ids under the root (sorted ordinal).</summary>
    public static IReadOnlyList<string> EnumerateSessionIds(string rootDir)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in EnumerateSessionFiles(rootDir))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (id.Length > 0 && seen.Add(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>True when the id is a safe single path segment (no separators, traversal, or invalid chars).</summary>
    public static bool IsValidSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || sessionId.Contains('/')
            || sessionId.Contains('\\')
            || sessionId.Contains("..", StringComparison.Ordinal)
            || sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        foreach (var c in sessionId)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Opens the newest session (largest file name) under the cwd's encoded directory.</summary>
    public static SessionStore? OpenLatest(string rootDir, string cwd)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        var dir = Path.Combine(Path.GetFullPath(rootDir), EncodeCwd(Path.GetFullPath(cwd)));
        if (!Directory.Exists(dir))
        {
            return null;
        }

        string? latest = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*" + JsonlExtension, SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (latest is null || string.CompareOrdinal(name, latest) > 0)
                {
                    latest = name;
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        return latest is null ? null : OpenPath(Path.Combine(dir, latest));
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

    /// <summary>
    /// Builds the raw model message list from the log, applying the latest compaction (summary +
    /// entries from firstKeptEntryId onward). Reduction entries are not applied here.
    /// </summary>
    public IReadOnlyList<ChatMessage> BuildRawMessages(string? systemPrompt = null)
    {
        var messages = new List<ChatMessage>();
        if (!string.IsNullOrEmpty(systemPrompt))
        {
            messages.Add(new ChatMessage("system", ChatRole.System, [new TextPart(systemPrompt)]));
        }

        lock (_gate)
        {
            SessionLogEntry? compaction = null;
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Type == SessionEventTypes.Compaction && !string.IsNullOrEmpty(_entries[i].Id))
                {
                    compaction = _entries[i];
                    break;
                }
            }

            var firstKeptIndex = -1;
            HashSet<string>? targetIds = null;
            if (compaction is not null)
            {
                if (!string.IsNullOrEmpty(compaction.FirstKeptEntryId))
                {
                    for (var i = 0; i < _entries.Count; i++)
                    {
                        if (string.Equals(_entries[i].Id, compaction.FirstKeptEntryId, StringComparison.Ordinal))
                        {
                            firstKeptIndex = i;
                            break;
                        }
                    }
                }

                if (firstKeptIndex < 0 && compaction.TargetEventIds is { Count: > 0 })
                {
                    targetIds = new HashSet<string>(compaction.TargetEventIds, StringComparer.Ordinal);
                }
            }

            var applyCompaction = compaction is not null && (firstKeptIndex >= 0 || targetIds is not null);
            if (applyCompaction)
            {
                var summaryText = compaction!.Summary ?? "";
                messages.Add(new ChatMessage(
                    compaction.Id,
                    ChatRole.User,
                    [new TextPart($"[Conversation summary of earlier turns]\n{summaryText}")]));
            }

            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var message = ToChatMessage(entry);
                if (message is null)
                {
                    continue;
                }

                if (applyCompaction)
                {
                    if (firstKeptIndex >= 0)
                    {
                        if (i < firstKeptIndex)
                        {
                            continue;
                        }
                    }
                    else if (targetIds is not null && targetIds.Contains(entry.Id))
                    {
                        continue;
                    }
                }

                messages.Add(message);
            }
        }

        return messages;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private static string GenerateSessionId()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return string.Concat(stamp, "_", suffix);
    }

    private static void ValidateSessionId(string sessionId)
    {
        if (!IsValidSessionId(sessionId))
        {
            throw new ArgumentException($"Invalid session id: '{sessionId}'.", nameof(sessionId));
        }
    }

    private static string EncodeCwd(string fullCwd)
    {
        var root = Path.GetPathRoot(fullCwd) ?? "";
        var normalized = fullCwd.Length > root.Length
            ? fullCwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : fullCwd;

        var sb = new StringBuilder(normalized.Length + 4);
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('-');
            }
        }

        return sb.Length == 0 ? "root" : sb.ToString();
    }

    public static SessionStore OpenPath(string filePath)
    {
        var sessionDirectory = Path.GetDirectoryName(filePath) ?? ".";
        var sessionId = Path.GetFileNameWithoutExtension(filePath);
        var entries = new List<SessionLogEntry>();
        var warnings = new List<string>();
        SessionHeader? header = null;
        Dictionary<string, byte[]>? legacyBlobs = null;

        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true))
        {
            var lineNo = 0;
            while (true)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                lineNo++;
                if (line.Length == 0)
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException ex)
                {
                    warnings.Add($"Line {lineNo}: invalid JSON ({ex.Message}); line skipped.");
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("type", out var typeProp)
                        || typeProp.ValueKind != JsonValueKind.String)
                    {
                        warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                        continue;
                    }

                    var type = typeProp.GetString() ?? "";
                    if (type.Length == 0)
                    {
                        warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                        continue;
                    }

                    if (header is null)
                    {
                        if (type == SessionEventTypes.Session)
                        {
                            try
                            {
                                header = root.Deserialize(SessionJsonContext.Default.SessionHeader);
                            }
                            catch (JsonException ex)
                            {
                                warnings.Add($"Line {lineNo}: invalid session header ({ex.Message}); line skipped.");
                            }

                            if (header is not null)
                            {
                                if (string.IsNullOrEmpty(header.Id))
                                {
                                    header.Id = sessionId;
                                }

                                continue;
                            }

                            header = SynthesizeHeader(sessionId);
                            continue;
                        }

                        if (type == SessionEventTypes.Meta)
                        {
                            LegacySessionLogEntry? metaEntry = null;
                            try
                            {
                                metaEntry = root.Deserialize(SessionJsonContext.Default.LegacySessionLogEntry);
                            }
                            catch (JsonException ex)
                            {
                                warnings.Add($"Line {lineNo}: invalid legacy meta ({ex.Message}); line skipped.");
                            }

                            if (metaEntry?.Meta is not null)
                            {
                                header = BuildLegacyHeader(metaEntry, sessionId);
                                continue;
                            }

                            header = SynthesizeHeader(sessionId);
                            continue;
                        }

                        // No header line (truncated/legacy fragment): synthesize one from the file stem.
                        header = SynthesizeHeader(sessionId);
                    }

                    SessionLogEntry? entry;
                    try
                    {
                        if (type is SessionEventTypes.Message
                            or SessionEventTypes.Reduction
                            or SessionEventTypes.Compaction
                            or SessionEventTypes.ModelChange
                            or SessionEventTypes.TitleChange
                            or SessionEventTypes.ModelUsage
                            or SessionEventTypes.ToolExecutionStart
                            or SessionEventTypes.SessionExit)
                        {
                            var isLegacyLine = type switch
                            {
                                SessionEventTypes.Message => !root.TryGetProperty("content", out _),
                                SessionEventTypes.Reduction => root.TryGetProperty("reductionKind", out _) && !root.TryGetProperty("kind", out _),
                                SessionEventTypes.Compaction => !root.TryGetProperty("summary", out _) && root.TryGetProperty("text", out _),
                                _ => false,
                            };

                            if (isLegacyLine)
                            {
                                var legacy = root.Deserialize(SessionJsonContext.Default.LegacySessionLogEntry);
                                entry = legacy is null ? null : ConvertLegacyEntry(legacy, ref legacyBlobs);
                            }
                            else
                            {
                                entry = root.Deserialize(SessionJsonContext.Default.SessionLogEntry);
                            }
                        }
                        else if (type is SessionEventTypes.ToolResult or SessionEventTypes.Meta)
                        {
                            var legacy = root.Deserialize(SessionJsonContext.Default.LegacySessionLogEntry);
                            entry = legacy is null ? null : ConvertLegacyEntry(legacy, ref legacyBlobs);
                        }
                        else
                        {
                            warnings.Add($"Line {lineNo}: unknown session entry type '{type}'; line skipped.");
                            continue;
                        }
                    }
                    catch (JsonException ex)
                    {
                        warnings.Add($"Line {lineNo}: invalid JSON ({ex.Message}); line skipped.");
                        continue;
                    }

                    if (entry is null || string.IsNullOrEmpty(entry.Type))
                    {
                        warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                        continue;
                    }

                    if (string.IsNullOrEmpty(entry.Id))
                    {
                        entry.Id = $"evt-{lineNo.ToString(CultureInfo.InvariantCulture)}-legacy";
                    }

                    entries.Add(entry);
                }
            }
        }

        header ??= SynthesizeHeader(sessionId);
        if (string.IsNullOrEmpty(header.Id))
        {
            header.Id = sessionId;
        }

        if (string.IsNullOrEmpty(header.Cwd))
        {
            header.Cwd = "";
        }

        // Legacy v1 compactions only carried targetEventIds; derive firstKeptEntryId for the new view.
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Compaction
                && string.IsNullOrEmpty(entry.FirstKeptEntryId)
                && entry.TargetEventIds is { Count: > 0 })
            {
                entry.FirstKeptEntryId = FindFirstKeptEntryId(entries, entry.TargetEventIds);
            }
        }

        return new SessionStore(
            sessionDirectory,
            sessionId,
            header,
            entries,
            warnings,
            needsLineBreak: EndsWithoutLineBreak(filePath),
            legacyBlobs);
    }

    private static SessionHeader SynthesizeHeader(string sessionId) => new()
    {
        Type = SessionEventTypes.Session,
        Version = 2,
        Id = sessionId,
        Timestamp = 0,
        Cwd = "",
        Title = null,
        TitleSource = null,
        Model = null,
    };

    private static SessionHeader BuildLegacyHeader(LegacySessionLogEntry meta, string sessionId)
    {
        var dict = meta.Meta!;
        var id = dict.TryGetValue("sessionId", out var metaId) && !string.IsNullOrEmpty(metaId) ? metaId : sessionId;
        var cwd = dict.TryGetValue("cwd", out var metaCwd) && metaCwd is not null ? metaCwd : "";
        var timestamp = meta.Timestamp;
        if (dict.TryGetValue("createdAt", out var createdAt)
            && !string.IsNullOrEmpty(createdAt)
            && DateTimeOffset.TryParse(
                createdAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            timestamp = parsed.ToUnixTimeMilliseconds();
        }

        if (timestamp <= 0)
        {
            timestamp = NowMs();
        }

        var model = dict.TryGetValue("model", out var metaModel) && !string.IsNullOrEmpty(metaModel) ? metaModel : null;
        return new SessionHeader
        {
            Type = SessionEventTypes.Session,
            Version = 1,
            Id = id,
            Timestamp = timestamp,
            Cwd = cwd,
            Title = null,
            TitleSource = null,
            Model = model,
        };
    }

    private static SessionLogEntry? ConvertLegacyEntry(
        LegacySessionLogEntry legacy,
        ref Dictionary<string, byte[]>? legacyBlobs)
    {
        var timestamp = legacy.Timestamp > 0 ? legacy.Timestamp : NowMs();
        switch (legacy.Type)
        {
            case SessionEventTypes.Message:
            {
                var content = new List<SessionPart>();
                if (string.Equals(legacy.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(legacy.Thinking) || !string.IsNullOrEmpty(legacy.EncryptedReasoning))
                    {
                        content.Add(new SessionPart
                        {
                            Type = "thinking",
                            Thinking = legacy.Thinking ?? "",
                            Signature = legacy.ThinkingSignature,
                            Encrypted = legacy.EncryptedReasoning,
                        });
                    }

                    if (!string.IsNullOrEmpty(legacy.Text))
                    {
                        content.Add(new SessionPart { Type = "text", Text = legacy.Text });
                    }

                    if (legacy.ToolCalls is not null)
                    {
                        foreach (var call in legacy.ToolCalls)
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
                }
                else
                {
                    content.Add(new SessionPart { Type = "text", Text = legacy.Text ?? "" });
                }

                AddLegacyImageParts(content, legacy.Images, ref legacyBlobs);
                return new SessionLogEntry
                {
                    Type = SessionEventTypes.Message,
                    Id = legacy.Id,
                    Timestamp = timestamp,
                    Role = legacy.Role,
                    Content = content,
                };
            }

            case SessionEventTypes.ToolResult:
            {
                var content = new List<SessionPart>
                {
                    new() { Type = "text", Text = legacy.Output ?? "" },
                };
                AddLegacyImageParts(content, legacy.Images, ref legacyBlobs);
                return new SessionLogEntry
                {
                    Type = SessionEventTypes.Message,
                    Id = legacy.Id,
                    Timestamp = timestamp,
                    Role = "toolResult",
                    ToolCallId = legacy.CallId ?? "",
                    ToolName = legacy.ToolName ?? "",
                    IsError = legacy.IsError ?? false,
                    Content = content,
                };
            }

            case SessionEventTypes.Reduction:
                return new SessionLogEntry
                {
                    Type = SessionEventTypes.Reduction,
                    Id = legacy.Id,
                    Timestamp = timestamp,
                    ReductionId = string.IsNullOrEmpty(legacy.ReductionId) ? legacy.Id : legacy.ReductionId,
                    Kind = string.IsNullOrEmpty(legacy.ReductionKind) ? "shake" : legacy.ReductionKind,
                    TargetEventIds = legacy.TargetEventIds,
                    ReplacementText = legacy.ReplacementText,
                    ReplacementRef = legacy.ReplacementRef,
                    DropPartKinds = legacy.DropPartKinds,
                    TokensBefore = legacy.TokensBefore,
                    TokensAfter = legacy.TokensAfter,
                };

            case SessionEventTypes.Compaction:
                return new SessionLogEntry
                {
                    Type = SessionEventTypes.Compaction,
                    Id = legacy.Id,
                    Timestamp = timestamp,
                    Summary = legacy.Text ?? "",
                    TargetEventIds = legacy.TargetEventIds,
                    TokensBefore = legacy.TokensBefore,
                    TokensAfter = legacy.TokensAfter,
                    Method = "manual",
                };

            default:
                return null;
        }
    }

    private static void AddLegacyImageParts(
        List<SessionPart> content,
        List<SessionImage>? images,
        ref Dictionary<string, byte[]>? legacyBlobs)
    {
        if (images is null || images.Count == 0)
        {
            return;
        }

        foreach (var image in images)
        {
            if (string.IsNullOrEmpty(image.DataBase64))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(image.DataBase64);
            }
            catch (FormatException)
            {
                continue;
            }

            var key = SessionBlobStore.ComputeSha256(bytes);
            (legacyBlobs ??= new Dictionary<string, byte[]>(StringComparer.Ordinal))[key] = bytes;
            content.Add(new SessionPart
            {
                Type = "image",
                MimeType = string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType,
                Blob = key,
                Bytes = bytes.Length,
            });
        }
    }

    private static bool EndsWithoutLineBreak(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length == 0)
        {
            return false;
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(-1, SeekOrigin.End);
        return fs.ReadByte() != '\n';
    }

    private ChatMessage? ToChatMessage(SessionLogEntry entry)
    {
        if (entry.Type != SessionEventTypes.Message)
        {
            return null;
        }

        if (string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            var parts = ConvertParts(entry.Content);
            if (parts.Count == 0)
            {
                parts.Add(new TextPart(""));
            }

            return new ChatMessage(entry.Id, ChatRole.User, parts);
        }

        if (string.Equals(entry.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return new ChatMessage(entry.Id, ChatRole.Assistant, ConvertParts(entry.Content));
        }

        if (string.Equals(entry.Role, "toolResult", StringComparison.OrdinalIgnoreCase))
        {
            string? singleText = null;
            List<string>? texts = null;
            List<ImagePart>? images = null;
            if (entry.Content is not null)
            {
                foreach (var part in entry.Content)
                {
                    if (part.Type == "text")
                    {
                        var text = part.Text ?? "";
                        if (singleText is null && texts is null)
                        {
                            singleText = text;
                        }
                        else
                        {
                            texts ??= singleText is null ? [] : [singleText];
                            singleText = null;
                            texts.Add(text);
                        }
                    }
                    else if (part.Type == "image")
                    {
                        var image = ResolveImage(part);
                        if (image is not null)
                        {
                            images ??= [];
                            images.Add(image);
                        }
                    }
                }
            }

            var content = texts is not null ? string.Join("\n", texts) : singleText ?? string.Empty;
            var resultPart = new ToolResultPart(
                entry.ToolCallId ?? "",
                content,
                entry.IsError ?? false,
                images);
            return new ChatMessage(entry.Id, ChatRole.Tool, [resultPart]);
        }

        return null;
    }

    private List<ContentPart> ConvertParts(List<SessionPart>? content)
    {
        var parts = new List<ContentPart>();
        if (content is null)
        {
            return parts;
        }

        foreach (var part in content)
        {
            switch (part.Type)
            {
                case "text":
                    parts.Add(new TextPart(part.Text ?? ""));
                    break;
                case "thinking":
                    parts.Add(new ThinkingPart(part.Thinking ?? "", part.Signature, part.Encrypted));
                    break;
                case "toolCall":
                    parts.Add(new ToolUsePart(
                        part.Id ?? "",
                        part.Name ?? "",
                        ArgumentsJson(part.Arguments)));
                    break;
                case "image":
                    var image = ResolveImage(part);
                    if (image is not null)
                    {
                        parts.Add(image);
                    }

                    break;
            }
        }

        return parts;
    }

    private ImagePart? ResolveImage(SessionPart part)
    {
        if (string.IsNullOrEmpty(part.Blob))
        {
            return null;
        }

        byte[]? data = null;
        if (_legacyBlobs is not null && _legacyBlobs.TryGetValue(part.Blob, out var legacy))
        {
            data = legacy;
        }

        data ??= Blobs.Read(part.Blob);
        if (data is null)
        {
            return null;
        }

        var mime = string.IsNullOrEmpty(part.MimeType) ? "image/png" : part.MimeType;
        return new ImagePart(mime, data);
    }

    private static string ArgumentsJson(JsonElement? arguments)
    {
        if (arguments is not { } element)
        {
            return "{}";
        }

        return element.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "{}",
            JsonValueKind.String => string.IsNullOrEmpty(element.GetString()) ? "{}" : element.GetString()!,
            _ => element.GetRawText(),
        };
    }

    private static JsonElement ParseArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return EmptyArguments;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
        }

        return EmptyArguments;
    }

    private void AppendImageParts(List<SessionPart> parts, IReadOnlyList<SessionImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return;
        }

        foreach (var image in images)
        {
            if (string.IsNullOrEmpty(image.DataBase64))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(image.DataBase64);
            }
            catch (FormatException)
            {
                continue;
            }

            var key = Blobs.Write(bytes);
            if (key is null)
            {
                continue;
            }

            parts.Add(new SessionPart
            {
                Type = "image",
                MimeType = string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType,
                Blob = key,
                Bytes = bytes.Length,
            });
        }
    }

    private string? FindFirstKeptEntryId(IReadOnlyList<string> targetEventIds)
    {
        var targets = new HashSet<string>(targetEventIds, StringComparer.Ordinal);
        foreach (var candidate in _entries)
        {
            if (candidate.Type == SessionEventTypes.Message && !targets.Contains(candidate.Id))
            {
                return candidate.Id;
            }
        }

        return null;
    }

    private static string? FindFirstKeptEntryId(IReadOnlyList<SessionLogEntry> entries, IReadOnlyList<string> targetEventIds)
    {
        var targets = new HashSet<string>(targetEventIds, StringComparer.Ordinal);
        foreach (var candidate in entries)
        {
            if (candidate.Type == SessionEventTypes.Message && !targets.Contains(candidate.Id))
            {
                return candidate.Id;
            }
        }

        return null;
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
