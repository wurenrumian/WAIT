using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Append-only JSONL session log store. Raw entries are persisted once and never rewritten;
/// context trimming is recorded as separate "reduction" entries and applied at replay time.
/// </summary>
public sealed class SessionStore : IDisposable
{
    private const string EnvSessionDir = "WAIT_SESSION_DIR";
    private const string JsonlExtension = ".jsonl";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly string _nonce;
    private readonly List<SessionLogEntry> _entries;
    private readonly List<ReductionEntry> _reductions;
    private readonly List<string> _loadWarnings;
    private long _sequence;
    private bool _needsLineBreak;
    private bool _disposed;

    private SessionStore(
        string sessionDirectory,
        string sessionId,
        string cwd,
        List<SessionLogEntry> entries,
        List<string> loadWarnings,
        bool needsLineBreak)
    {
        SessionDirectory = sessionDirectory;
        LogsDirectory = Path.Combine(sessionDirectory, "logs");
        SessionId = sessionId;
        FilePath = Path.Combine(sessionDirectory, sessionId + JsonlExtension);
        Cwd = cwd;
        _nonce = Guid.NewGuid().ToString("N")[..6];
        _entries = entries;
        _loadWarnings = loadWarnings;
        _reductions = [];
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Reduction)
            {
                _reductions.Add(entry.ToReductionEntry());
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

    /// <summary>SessionDirectory/&lt;SessionId&gt;.jsonl</summary>
    public string FilePath { get; }

    public string Cwd { get; }

    /// <summary>Loaded entries plus all entries appended in this process (malformed lines excluded).</summary>
    public IReadOnlyList<SessionLogEntry> Entries => _entries;

    /// <summary>Reduction entries derived from <see cref="Entries"/>, in log order.</summary>
    public IReadOnlyList<ReductionEntry> Reductions => _reductions;

    /// <summary>Problems found while loading the log (bad JSON lines etc.).</summary>
    public IReadOnlyList<string> LoadWarnings => _loadWarnings;

    /// <summary>Thread-safe copy of all entries (for exporters that must not race appends).</summary>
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
        IReadOnlyDictionary<string, string>? meta = null)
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

        // Create the log file immediately (append-only; an empty file is a valid session).
        using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            fs.Flush();
        }

        var store = new SessionStore(sessionDir, id, fullCwd, [], [], needsLineBreak: false);
        var createdAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var metaDict = new Dictionary<string, string>
        {
            ["sessionId"] = id,
            ["cwd"] = fullCwd,
            ["createdAt"] = createdAt,
        };
        if (meta is not null)
        {
            foreach (var (key, value) in meta)
            {
                if (!string.IsNullOrEmpty(key))
                {
                    metaDict[key] = value;
                }
            }
        }

        store.AppendMeta(metaDict);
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

        var fileName = stem + JsonlExtension;
        var direct = Path.Combine(root, fileName);
        if (File.Exists(direct))
        {
            return OpenFile(direct);
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(static d => d, StringComparer.Ordinal))
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return OpenFile(candidate);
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

        return latest is null ? null : OpenFile(Path.Combine(dir, latest));
    }

    public string AppendMeta(IReadOnlyDictionary<string, string> meta)
    {
        ArgumentNullException.ThrowIfNull(meta);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Meta,
            Meta = new Dictionary<string, string>(meta),
        };
        return AppendEntry(entry);
    }

    public string AppendUserMessage(string text, IReadOnlyList<SessionImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Message,
            Role = "user",
            Text = text,
            Images = images is { Count: > 0 } ? new List<SessionImage>(images) : null,
        };
        return AppendEntry(entry);
    }

    public string AppendAssistantMessage(
        string? text,
        string? thinking = null,
        string? thinkingSignature = null,
        string? encryptedReasoning = null,
        IReadOnlyList<SessionToolCall>? toolCalls = null)
    {
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Message,
            Role = "assistant",
            Text = text,
            Thinking = thinking,
            ThinkingSignature = thinkingSignature,
            EncryptedReasoning = encryptedReasoning,
            ToolCalls = toolCalls is { Count: > 0 } ? new List<SessionToolCall>(toolCalls) : null,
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
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.ToolResult,
            CallId = callId,
            ToolName = toolName,
            Output = output,
            IsError = isError,
            Images = images is { Count: > 0 } ? new List<SessionImage>(images) : null,
        };
        return AppendEntry(entry);
    }

    public string AppendReduction(ReductionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var log = new SessionLogEntry
            {
                Type = SessionEventTypes.Reduction,
                Id = NextId(),
                Timestamp = entry.CreatedAt != 0 ? entry.CreatedAt : NowMs(),
                ReductionId = string.IsNullOrEmpty(entry.Id) ? null : entry.Id,
                ReductionKind = string.IsNullOrEmpty(entry.Kind) ? "shake" : entry.Kind,
                TargetEventIds = entry.TargetEventIds is { Count: > 0 } ? new List<string>(entry.TargetEventIds) : null,
                ReplacementText = entry.ReplacementText,
                ReplacementRef = entry.ReplacementRef,
                DropPartKinds = entry.DropPartKinds is { Count: > 0 } ? new List<string>(entry.DropPartKinds) : null,
                TokensBefore = entry.TokensBefore,
                TokensAfter = entry.TokensAfter,
            };
            log.ReductionId ??= log.Id;

            WriteLineLocked(log);
            _entries.Add(log);
            _reductions.Add(log.ToReductionEntry());
            return log.Id;
        }
    }

    public string AppendCompaction(
        string summary,
        long tokensBefore,
        long tokensAfter,
        IReadOnlyList<string>? targetEventIds = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var entry = new SessionLogEntry
        {
            Type = SessionEventTypes.Compaction,
            Text = summary,
            TokensBefore = tokensBefore,
            TokensAfter = tokensAfter,
            TargetEventIds = targetEventIds is { Count: > 0 } ? new List<string>(targetEventIds) : null,
        };
        return AppendEntry(entry);
    }

    /// <summary>
    /// Builds the raw (unreduced) model message list from the log. Reductions are not applied here.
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
            foreach (var entry in _entries)
            {
                var message = ToChatMessage(entry);
                if (message is not null)
                {
                    messages.Add(message);
                }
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
        if (string.IsNullOrWhiteSpace(sessionId)
            || sessionId.Contains('/')
            || sessionId.Contains('\\')
            || sessionId.Contains("..", StringComparison.Ordinal)
            || sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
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

    private static SessionStore OpenFile(string filePath)
    {
        var sessionDirectory = Path.GetDirectoryName(filePath) ?? ".";
        var sessionId = Path.GetFileNameWithoutExtension(filePath);
        var entries = new List<SessionLogEntry>();
        var warnings = new List<string>();
        string? cwd = null;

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

                SessionLogEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize(line, SessionJsonContext.Default.SessionLogEntry);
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

                // Unknown event types are tolerated and skipped silently for forward compatibility.
                if (entry.Type is not (SessionEventTypes.Meta
                    or SessionEventTypes.Message
                    or SessionEventTypes.ToolResult
                    or SessionEventTypes.Reduction
                    or SessionEventTypes.Compaction))
                {
                    continue;
                }

                entries.Add(entry);
                if (cwd is null
                    && entry.Type == SessionEventTypes.Meta
                    && entry.Meta is not null
                    && entry.Meta.TryGetValue("cwd", out var metaCwd)
                    && !string.IsNullOrEmpty(metaCwd))
                {
                    cwd = metaCwd;
                }
            }
        }

        return new SessionStore(
            sessionDirectory,
            sessionId,
            cwd ?? "",
            entries,
            warnings,
            needsLineBreak: EndsWithoutLineBreak(filePath));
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

    private static ChatMessage? ToChatMessage(SessionLogEntry entry)
    {
        switch (entry.Type)
        {
            case SessionEventTypes.Message:
                if (string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = new List<ContentPart> { new TextPart(entry.Text ?? "") };
                    AddImages(parts, entry.Images);
                    return new ChatMessage(entry.Id, ChatRole.User, parts);
                }

                if (string.Equals(entry.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = new List<ContentPart>();
                    if (!string.IsNullOrEmpty(entry.Thinking) || !string.IsNullOrEmpty(entry.EncryptedReasoning))
                    {
                        parts.Add(new ThinkingPart(entry.Thinking ?? "", entry.ThinkingSignature, entry.EncryptedReasoning));
                    }

                    if (!string.IsNullOrEmpty(entry.Text))
                    {
                        parts.Add(new TextPart(entry.Text));
                    }

                    if (entry.ToolCalls is not null)
                    {
                        foreach (var call in entry.ToolCalls)
                        {
                            parts.Add(new ToolUsePart(
                                call.CallId ?? "",
                                call.Name ?? "",
                                call.ArgumentsJson ?? "{}"));
                        }
                    }

                    return new ChatMessage(entry.Id, ChatRole.Assistant, parts);
                }

                return null;

            case SessionEventTypes.ToolResult:
                var images = DecodeImages(entry.Images);
                var resultPart = new ToolResultPart(
                    entry.CallId ?? "",
                    entry.Output ?? "",
                    entry.IsError ?? false,
                    images);
                return new ChatMessage(entry.Id, ChatRole.Tool, [resultPart]);

            default:
                return null;
        }
    }

    private static void AddImages(List<ContentPart> parts, List<SessionImage>? images)
    {
        if (images is null)
        {
            return;
        }

        foreach (var image in images)
        {
            var part = TryDecodeImage(image);
            if (part is not null)
            {
                parts.Add(part);
            }
        }
    }

    private static List<ImagePart>? DecodeImages(List<SessionImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return null;
        }

        List<ImagePart>? result = null;
        foreach (var image in images)
        {
            var part = TryDecodeImage(image);
            if (part is not null)
            {
                result ??= [];
                result.Add(part);
            }
        }

        return result;
    }

    private static ImagePart? TryDecodeImage(SessionImage image)
    {
        if (string.IsNullOrEmpty(image.DataBase64))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(image.DataBase64);
            var mime = string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType;
            return new ImagePart(mime, bytes);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private string AppendEntry(SessionLogEntry entry)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entry.Id = NextId();
            entry.Timestamp = NowMs();
            WriteLineLocked(entry);
            _entries.Add(entry);
            return entry.Id;
        }
    }

    private void WriteLineLocked(SessionLogEntry entry)
    {
        var json = JsonSerializer.Serialize(entry, SessionJsonContext.Default.SessionLogEntry);
        var lineBytes = Utf8NoBom.GetBytes(json);

        using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        // Repair a missing trailing newline from a crash-truncated log before appending.
        if (_needsLineBreak)
        {
            fs.WriteByte((byte)'\n');
        }

        fs.Write(lineBytes, 0, lineBytes.Length);
        fs.WriteByte((byte)'\n');
        fs.Flush();
        _needsLineBreak = false;
    }

    private string NextId()
    {
        _sequence++;
        return string.Concat("evt-", _sequence.ToString(CultureInfo.InvariantCulture), "-", _nonce);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
