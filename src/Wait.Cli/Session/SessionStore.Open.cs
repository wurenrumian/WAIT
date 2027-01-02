using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

public sealed partial class SessionStore : IDisposable
{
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

        var headerBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(header, SessionJsonContext.Default.SessionHeader));
        var created = false;
        FileStream? stream = null;
        try
        {
            // Write the header into the same newly-created handle and flush to disk: a crash can
            // never leave a zero-byte session file behind. The handle stays open for appends.
            stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);
            created = true;
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: true);
            var store = new SessionStore(sessionDir, id, header, [], [], needsLineBreak: false, legacyBlobs: null, writeStream: stream);
            stream = null; // ownership transferred to the store
            return store;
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

        var stem = CanonicalizeSessionId(sessionId);
        if (stem is null)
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

        var stem = CanonicalizeSessionId(sessionId);
        if (stem is null)
        {
            return null;
        }

        var fileName = stem + JsonlExtension;
        var direct = Path.Combine(root, fileName);
        if (IsPathUnderRoot(direct, root) && File.Exists(direct))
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
                if (IsPathUnderRoot(candidate, root) && File.Exists(candidate))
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

    /// <summary>
    /// Permanently deletes the session log for <paramref name="sessionId"/> (the shared cwd
    /// directory, logs and blobs are left alone). Returns true when a session file was removed.
    /// </summary>
    public static bool DeleteSessionFile(string rootDir, string sessionId)
    {
        var file = FindSessionFile(rootDir, sessionId);
        if (file is null)
        {
            return false;
        }

        File.Delete(file);
        return true;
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

    /// <summary>
    /// Strips an optional trailing <c>.jsonl</c> suffix and validates the resulting bare session id.
    /// Returns null when the input is not a safe session id.
    /// </summary>
    public static string? CanonicalizeSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var stem = sessionId.Trim();
        if (stem.EndsWith(JsonlExtension, StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^JsonlExtension.Length];
        }

        return IsValidSessionId(stem) ? stem : null;
    }

    /// <summary>True when the id is a safe single path segment (no separators, drive qualifiers, traversal, or invalid chars).</summary>
    public static bool IsValidSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)
            || sessionId is "." or ".."
            || sessionId.Contains('/')
            || sessionId.Contains('\\')
            || sessionId.Contains(':')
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

    private static bool IsPathUnderRoot(string candidatePath, string rootDir)
    {
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
            var fullCandidate = Path.GetFullPath(candidatePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (fullRoot.Length == 0)
            {
                return false;
            }

            var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(prefix, comparison);
        }
        catch (Exception)
        {
            return false;
        }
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

    internal static string EncodeCwd(string fullCwd)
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
        var needsLineBreak = false;

        void HandleLine(ReadOnlySpan<byte> rawLine, int lineNo)
        {
            if (lineNo == 1 && rawLine.Length >= 3 && rawLine[0] == 0xEF && rawLine[1] == 0xBB && rawLine[2] == 0xBF)
            {
                rawLine = rawLine[3..];
            }

            if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
            {
                rawLine = rawLine[..^1];
            }

            if (rawLine.Length == 0)
            {
                return;
            }

            // Peek the top-level "type" field with a stack-only reader, then deserialize the same
            // UTF-8 bytes once via the source-generated type info.
            string type;
            bool hasContent = false;
            bool hasReductionKind = false;
            bool hasKind = false;
            bool hasSummary = false;
            bool hasText = false;
            try
            {
                var reader = new Utf8JsonReader(rawLine);
                if (!reader.Read())
                {
                    warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                    return;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                    return;
                }

                string? parsedType = null;
                var closed = false;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        closed = true;
                        break;
                    }

                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        warnings.Add($"Line {lineNo}: invalid JSON (unexpected token); line skipped.");
                        return;
                    }

                    var isType = reader.ValueTextEquals("type"u8);
                    var isContent = reader.ValueTextEquals("content"u8);
                    var isReductionKind = reader.ValueTextEquals("reductionKind"u8);
                    var isKind = reader.ValueTextEquals("kind"u8);
                    var isSummary = reader.ValueTextEquals("summary"u8);
                    var isText = reader.ValueTextEquals("text"u8);

                    if (!reader.Read())
                    {
                        warnings.Add($"Line {lineNo}: invalid JSON (truncated entry); line skipped.");
                        return;
                    }

                    if (isType)
                    {
                        parsedType = reader.TokenType == JsonTokenType.String ? reader.GetString() : "";
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                    else
                    {
                        if (isContent)
                        {
                            hasContent = true;
                        }
                        else if (isReductionKind)
                        {
                            hasReductionKind = true;
                        }
                        else if (isKind)
                        {
                            hasKind = true;
                        }
                        else if (isSummary)
                        {
                            hasSummary = true;
                        }
                        else if (isText)
                        {
                            hasText = true;
                        }

                        reader.Skip();
                    }
                }

                if (!closed)
                {
                    warnings.Add($"Line {lineNo}: invalid JSON (unterminated object); line skipped.");
                    return;
                }

                if (reader.Read())
                {
                    warnings.Add($"Line {lineNo}: invalid JSON (trailing content); line skipped.");
                    return;
                }

                type = parsedType ?? "";
            }
            catch (JsonException ex)
            {
                warnings.Add($"Line {lineNo}: invalid JSON ({ex.Message}); line skipped.");
                return;
            }

            if (type.Length == 0)
            {
                warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                return;
            }

            if (header is null)
            {
                if (type == SessionEventTypes.Session)
                {
                    try
                    {
                        header = JsonSerializer.Deserialize(rawLine, SessionJsonContext.Default.SessionHeader);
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

                        return;
                    }

                    header = SynthesizeHeader(sessionId);
                    return;
                }

                if (type == SessionEventTypes.Meta)
                {
                    LegacySessionLogEntry? metaEntry = null;
                    try
                    {
                        metaEntry = JsonSerializer.Deserialize(rawLine, SessionJsonContext.Default.LegacySessionLogEntry);
                    }
                    catch (JsonException ex)
                    {
                        warnings.Add($"Line {lineNo}: invalid legacy meta ({ex.Message}); line skipped.");
                    }

                    if (metaEntry?.Meta is not null)
                    {
                        header = BuildLegacyHeader(metaEntry, sessionId);
                        return;
                    }

                    header = SynthesizeHeader(sessionId);
                    return;
                }

                // No header line (truncated/legacy fragment): synthesize one from the file stem.
                header = SynthesizeHeader(sessionId);
            }

            SessionLogEntry? entry;
            try
            {
                if (SessionEventTypes.IsV2EntryType(type))
                {
                    var isLegacyLine = type switch
                    {
                        SessionEventTypes.Message => !hasContent,
                        SessionEventTypes.Reduction => hasReductionKind && !hasKind,
                        SessionEventTypes.Compaction => !hasSummary && hasText,
                        _ => false,
                    };

                    if (isLegacyLine)
                    {
                        var legacy = JsonSerializer.Deserialize(rawLine, SessionJsonContext.Default.LegacySessionLogEntry);
                        entry = legacy is null ? null : ConvertLegacyEntry(legacy, ref legacyBlobs);
                    }
                    else
                    {
                        entry = JsonSerializer.Deserialize(rawLine, SessionJsonContext.Default.SessionLogEntry);
                    }
                }
                else if (type is SessionEventTypes.ToolResult or SessionEventTypes.Meta)
                {
                    var legacy = JsonSerializer.Deserialize(rawLine, SessionJsonContext.Default.LegacySessionLogEntry);
                    entry = legacy is null ? null : ConvertLegacyEntry(legacy, ref legacyBlobs);
                }
                else
                {
                    warnings.Add($"Line {lineNo}: unknown session entry type '{type}'; line skipped.");
                    return;
                }
            }
            catch (JsonException ex)
            {
                warnings.Add($"Line {lineNo}: invalid JSON ({ex.Message}); line skipped.");
                return;
            }

            if (entry is null || string.IsNullOrEmpty(entry.Type))
            {
                warnings.Add($"Line {lineNo}: empty session entry; line skipped.");
                return;
            }

            if (string.IsNullOrEmpty(entry.Id))
            {
                entry.Id = $"evt-{lineNo.ToString(CultureInfo.InvariantCulture)}-legacy";
            }

            entries.Add(entry);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var lineBytes = new ArrayBufferWriter<byte>(1024);
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var lineNo = 0;
            var anyByte = false;
            byte lastByte = 0;
            while (true)
            {
                var read = fs.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    if (lineBytes.WrittenCount > 0)
                    {
                        lineNo++;
                        HandleLine(lineBytes.WrittenSpan, lineNo);
                    }

                    break;
                }

                anyByte = true;
                lastByte = buffer[read - 1];
                var offset = 0;
                while (offset < read)
                {
                    var remaining = buffer.AsSpan(offset, read - offset);
                    var newlineIndex = remaining.IndexOf((byte)'\n');
                    var segmentLength = newlineIndex < 0 ? remaining.Length : newlineIndex;
                    if (newlineIndex >= 0 && lineBytes.WrittenCount == 0)
                    {
                        lineNo++;
                        HandleLine(buffer.AsSpan(offset, segmentLength), lineNo);
                        offset += segmentLength + 1;
                        continue;
                    }

                    lineBytes.Write(buffer.AsSpan(offset, segmentLength));
                    if (newlineIndex < 0)
                    {
                        break;
                    }

                    offset += segmentLength + 1;
                    lineNo++;
                    HandleLine(lineBytes.WrittenSpan, lineNo);
                    lineBytes.Clear();
                }
            }

            // Decide whether the next append must first repair a missing trailing newline while the
            // file is still open, instead of reopening the file a second time.
            needsLineBreak = anyByte && lastByte != (byte)'\n';
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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
            needsLineBreak,
            legacyBlobs,
            writeStream: null);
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
}
