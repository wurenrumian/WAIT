using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Model metadata stamped onto exported assistant messages.</summary>
public sealed record OmpModelInfo(string Provider, string Api, string ModelId);

/// <summary>
/// Exports a w8 session log as an omp/Orca-compatible JSONL transcript under
/// <c>~/.omp/agent/sessions/&lt;encoded-cwd&gt;/&lt;timestamp&gt;_&lt;sessionId&gt;.jsonl</c>.
/// Only this session's own file is ever written (atomically, via <see cref="IAtomicFileStore"/>);
/// pre-existing foreign omp session files are never overwritten or deleted.
/// </summary>
public sealed class OmpSessionExporter
{
    private const string RuntimeVersion = "w8";
    private const int TitlePadLength = 110;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IAtomicFileStore _fileStore;
    private readonly TraceLogger? _trace;

    /// <summary>Resolved omp agent dir (e.g. <c>~/.omp/agent</c>).</summary>
    public string Root { get; }

    /// <summary>&lt;Root&gt;/sessions</summary>
    public string SessionsDirectory => Path.Combine(Root, "sessions");

    public OmpSessionExporter(IAtomicFileStore fileStore, string root, TraceLogger? trace = null)
    {
        ArgumentNullException.ThrowIfNull(fileStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _fileStore = fileStore;
        Root = Path.GetFullPath(root);
        _trace = trace;
    }

    /// <summary>Creates an exporter only when <c>sessionExport.omp</c> is enabled.</summary>
    public static OmpSessionExporter? Create(WaitConfig config, IAtomicFileStore fileStore, TraceLogger? trace = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.SessionExport is not { Omp: true } export)
        {
            return null;
        }

        var root = ResolveRoot(export.Root, Environment.GetEnvironmentVariable);
        return new OmpSessionExporter(fileStore, root, trace);
    }

    /// <summary>config root &gt; OMP_AGENT_DIR &gt; PI_CODING_AGENT_DIR &gt; ~/.omp/agent.</summary>
    public static string ResolveRoot(string? configuredRoot = null, Func<string, string?>? getEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            return Path.GetFullPath(configuredRoot.Trim());
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var env = getEnv("OMP_AGENT_DIR");
        if (string.IsNullOrWhiteSpace(env))
        {
            env = getEnv("PI_CODING_AGENT_DIR");
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = getEnv("HOME") ?? getEnv("USERPROFILE") ?? ".";
        }

        return Path.Combine(home, ".omp", "agent");
    }

    /// <summary>
    /// Encodes a cwd exactly like omp's session directory naming:
    /// paths under the temp dir → <c>-tmp-...</c>, under home → <c>-...</c>,
    /// outside both → <c>--drive--path--</c> (separators and ':' replaced with '-').
    /// </summary>
    public static string EncodeCwd(string cwd)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cwd);
        var resolved = ResolveRealPath(StripLongPathPrefix(Path.GetFullPath(cwd)));
        var tmp = ResolveRealPath(StripLongPathPrefix(Path.GetTempPath()));

        var relTmp = RelativeWithin(tmp, resolved);
        if (relTmp is not null)
        {
            return EncodeRelative("-tmp", relTmp);
        }

        var homeRaw = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(homeRaw))
        {
            var home = ResolveRealPath(StripLongPathPrefix(homeRaw));
            var relHome = RelativeWithin(home, resolved);
            if (relHome is not null)
            {
                return EncodeRelative("-", relHome);
            }
        }

        var stripped = resolved.Length > 0 && (resolved[0] == '/' || resolved[0] == '\\')
            ? resolved[1..]
            : resolved;
        var encoded = stripped.Replace('/', '-').Replace('\\', '-').Replace(':', '-');
        return string.Concat("--", encoded, "--");
    }

    /// <summary>
    /// Writes (or atomically rewrites) this session's export file. Never throws: returns false
    /// and traces the failure so turn handling is unaffected.
    /// </summary>
    public bool Export(SessionStore store, OmpModelInfo? model)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            var entries = store.SnapshotEntries();
            var meta = entries.FirstOrDefault(e => e.Type == SessionEventTypes.Meta && e.Meta is not null)?.Meta;
            var createdAt = ResolveCreatedAt(meta);
            var timestampIso = FormatIso(createdAt);
            var fileStamp = timestampIso.Replace(':', '-').Replace('.', '-');
            var directory = Path.Combine(SessionsDirectory, EncodeCwd(store.Cwd));
            var stem = $"{fileStamp}_{store.SessionId}";
            var path = ChooseTargetPath(directory, stem, store.SessionId);
            var content = BuildDocument(entries, store, model, timestampIso);
            _fileStore.WriteAllText(path, content);
            return true;
        }
        catch (Exception ex)
        {
            _trace?.Log("context", $"omp session export failed: {ex.Message}");
            return false;
        }
    }

    private string ChooseTargetPath(string directory, string stem, string sessionId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var fileName = attempt == 0 ? $"{stem}.jsonl" : $"{stem}-{attempt}.jsonl";
            var path = Path.Combine(directory, fileName);
            var existing = _fileStore.ReadAllTextOrNull(path);
            if (existing is null || IsOwnExport(existing, sessionId))
            {
                return path;
            }
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}.jsonl");
    }

    private static bool IsOwnExport(string content, string sessionId)
    {
        var lineNo = 0;
        foreach (var line in content.Split('\n'))
        {
            if (++lineNo > 4)
            {
                break;
            }

            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("type", out var type) &&
                    type.GetString() == "session" &&
                    root.TryGetProperty("id", out var id))
                {
                    return id.GetString() == sessionId;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    private static string BuildDocument(
        SessionLogEntry[] entries,
        SessionStore store,
        OmpModelInfo? model,
        string timestampIso)
    {
        var sb = new StringBuilder(4096);

        sb.Append(SerializeLine(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "title");
            w.WriteNumber("v", 1);
            w.WriteString("title", FindTitle(entries));
            w.WriteString("updatedAt", timestampIso);
            w.WriteString("pad", new string(' ', TitlePadLength));
            w.WriteEndObject();
        })).Append('\n');

        sb.Append(SerializeLine(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "session");
            w.WriteNumber("version", 3);
            w.WriteString("id", store.SessionId);
            w.WriteString("timestamp", timestampIso);
            w.WriteString("cwd", store.Cwd);
            w.WriteEndObject();
        })).Append('\n');

        var sequence = 0;
        string NextId() => (++sequence).ToString("x8", CultureInfo.InvariantCulture);
        string? parentId = null;

        if (model is not null)
        {
            var changeId = NextId();
            sb.Append(SerializeLine(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "model_change");
                w.WriteString("id", changeId);
                w.WriteNull("parentId");
                w.WriteString("timestamp", timestampIso);
                WriteRuntime(w);
                w.WriteString("model", model.ModelId);
                w.WriteBoolean("resolvedModelIsFallback", false);
                w.WriteEndObject();
            })).Append('\n');
            parentId = changeId;
        }

        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                if (string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    var id = NextId();
                    var ts = EntryTimestampMs(entry);
                    sb.Append(SerializeLine(w => WriteUserMessage(w, entry, id, parentId, ts))).Append('\n');
                    parentId = id;
                }
                else if (string.Equals(entry.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var id = NextId();
                    var ts = EntryTimestampMs(entry);
                    sb.Append(SerializeLine(w => WriteAssistantMessage(w, entry, model, id, parentId, ts))).Append('\n');
                    parentId = id;
                }
            }
            else if (entry.Type == SessionEventTypes.ToolResult)
            {
                var id = NextId();
                var ts = EntryTimestampMs(entry);
                sb.Append(SerializeLine(w => WriteToolResult(w, entry, id, parentId, ts))).Append('\n');
                parentId = id;
            }
            else if (entry.Type == SessionEventTypes.Compaction)
            {
                var id = NextId();
                var ts = EntryTimestampMs(entry);
                sb.Append(SerializeLine(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "compaction");
                    w.WriteString("id", id);
                    WriteParent(w, parentId);
                    w.WriteString("timestamp", FormatIso(DateTimeOffset.FromUnixTimeMilliseconds(ts)));
                    WriteRuntime(w);
                    w.WriteString("summary", entry.Text ?? string.Empty);
                    w.WriteEndObject();
                })).Append('\n');
                parentId = id;
            }
        }

        return sb.ToString();
    }

    private static void WriteUserMessage(
        Utf8JsonWriter w,
        SessionLogEntry entry,
        string id,
        string? parentId,
        long timestampMs)
    {
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("id", id);
        WriteParent(w, parentId);
        w.WriteString("timestamp", FormatIso(DateTimeOffset.FromUnixTimeMilliseconds(timestampMs)));
        WriteRuntime(w);
        w.WritePropertyName("message");
        w.WriteStartObject();
        w.WriteString("role", "user");
        w.WritePropertyName("content");
        w.WriteStartArray();
        w.WriteStartObject();
        w.WriteString("type", "text");
        w.WriteString("text", entry.Text ?? string.Empty);
        w.WriteEndObject();
        WriteImages(w, entry.Images);
        w.WriteEndArray();
        w.WriteNumber("timestamp", timestampMs);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteAssistantMessage(
        Utf8JsonWriter w,
        SessionLogEntry entry,
        OmpModelInfo? model,
        string id,
        string? parentId,
        long timestampMs)
    {
        var hasToolCalls = entry.ToolCalls is { Count: > 0 };
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("id", id);
        WriteParent(w, parentId);
        w.WriteString("timestamp", FormatIso(DateTimeOffset.FromUnixTimeMilliseconds(timestampMs)));
        WriteRuntime(w);
        w.WritePropertyName("message");
        w.WriteStartObject();
        w.WriteString("role", "assistant");
        w.WritePropertyName("content");
        w.WriteStartArray();
        if (!string.IsNullOrEmpty(entry.Thinking))
        {
            w.WriteStartObject();
            w.WriteString("type", "thinking");
            w.WriteString("thinking", entry.Thinking);
            if (entry.ThinkingSignature is { Length: > 0 } signature)
            {
                w.WriteString("thinkingSignature", signature);
            }

            w.WriteEndObject();
        }

        if (!string.IsNullOrEmpty(entry.Text))
        {
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", entry.Text);
            w.WriteEndObject();
        }

        if (hasToolCalls)
        {
            var index = 0;
            foreach (var call in entry.ToolCalls!)
            {
                w.WriteStartObject();
                w.WriteString("type", "toolCall");
                w.WriteString("id", call.CallId ?? string.Empty);
                w.WriteString("name", call.Name ?? string.Empty);
                w.WritePropertyName("arguments");
                WriteArgumentsObject(w, call.ArgumentsJson);
                w.WriteString("partialArgs", call.ArgumentsJson ?? "{}");
                w.WriteNumber("streamIndex", index++);
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        if (model is not null)
        {
            w.WriteString("api", model.Api);
            w.WriteString("provider", model.Provider);
            w.WriteString("model", StripProviderPrefix(model.ModelId, model.Provider));
        }

        w.WritePropertyName("usage");
        w.WriteStartObject();
        w.WriteNumber("input", 0);
        w.WriteNumber("output", 0);
        w.WriteNumber("cacheRead", 0);
        w.WriteNumber("cacheWrite", 0);
        w.WriteNumber("totalTokens", 0);
        w.WriteEndObject();
        w.WriteString("stopReason", hasToolCalls ? "toolUse" : "stop");
        w.WriteNumber("timestamp", timestampMs);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteToolResult(
        Utf8JsonWriter w,
        SessionLogEntry entry,
        string id,
        string? parentId,
        long timestampMs)
    {
        w.WriteStartObject();
        w.WriteString("type", "message");
        w.WriteString("id", id);
        WriteParent(w, parentId);
        w.WriteString("timestamp", FormatIso(DateTimeOffset.FromUnixTimeMilliseconds(timestampMs)));
        WriteRuntime(w);
        w.WritePropertyName("message");
        w.WriteStartObject();
        w.WriteString("role", "toolResult");
        w.WriteString("toolCallId", entry.CallId ?? string.Empty);
        w.WriteString("toolName", entry.ToolName ?? string.Empty);
        w.WritePropertyName("content");
        w.WriteStartArray();
        w.WriteStartObject();
        w.WriteString("type", "text");
        w.WriteString("text", entry.Output ?? string.Empty);
        w.WriteEndObject();
        WriteImages(w, entry.Images);
        w.WriteEndArray();
        w.WriteBoolean("isError", entry.IsError ?? false);
        w.WriteNumber("timestamp", timestampMs);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteArgumentsObject(Utf8JsonWriter w, string? argumentsJson)
    {
        var text = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                doc.RootElement.WriteTo(w);
                return;
            }
        }
        catch (JsonException)
        {
        }

        w.WriteStartObject();
        w.WriteString("_raw", text);
        w.WriteEndObject();
    }

    private static void WriteImages(Utf8JsonWriter w, List<SessionImage>? images)
    {
        if (images is null)
        {
            return;
        }

        foreach (var image in images)
        {
            if (string.IsNullOrEmpty(image.DataBase64))
            {
                continue;
            }

            w.WriteStartObject();
            w.WriteString("type", "image");
            w.WriteString("mimeType", string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType);
            w.WriteString("data", image.DataBase64);
            w.WriteEndObject();
        }
    }

    private static void WriteRuntime(Utf8JsonWriter w)
    {
        w.WritePropertyName("runtime");
        w.WriteStartObject();
        w.WriteString("version", RuntimeVersion);
        w.WriteEndObject();
    }

    private static void WriteParent(Utf8JsonWriter w, string? parentId)
    {
        if (parentId is null)
        {
            w.WriteNull("parentId");
        }
        else
        {
            w.WriteString("parentId", parentId);
        }
    }

    private static string SerializeLine(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private static string FindTitle(SessionLogEntry[] entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Type != SessionEventTypes.Message ||
                !string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(entry.Text))
            {
                continue;
            }

            var firstLine = entry.Text.AsSpan().Trim();
            var newline = firstLine.IndexOfAny('\r', '\n');
            if (newline >= 0)
            {
                firstLine = firstLine[..newline].TrimEnd();
            }

            return firstLine.Length <= 80 ? firstLine.ToString() : firstLine[..80].ToString();
        }

        return string.Empty;
    }

    private static DateTimeOffset ResolveCreatedAt(Dictionary<string, string>? meta)
    {
        if (meta is not null &&
            meta.TryGetValue("createdAt", out var raw) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return DateTimeOffset.UtcNow;
    }

    private static long EntryTimestampMs(SessionLogEntry entry) =>
        entry.Timestamp > 0 ? entry.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string FormatIso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string StripProviderPrefix(string modelId, string provider) =>
        !string.IsNullOrEmpty(provider) &&
        modelId.StartsWith(provider + "/", StringComparison.OrdinalIgnoreCase)
            ? modelId[(provider.Length + 1)..]
            : modelId;

    private static string? RelativeWithin(string baseDirectory, string target)
    {
        if (string.IsNullOrEmpty(baseDirectory) || string.IsNullOrEmpty(target))
        {
            return null;
        }

        string relative;
        try
        {
            relative = Path.GetRelativePath(baseDirectory, target);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (relative == ".")
        {
            return string.Empty;
        }

        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }

        return relative;
    }

    private static string EncodeRelative(string prefix, string relative)
    {
        var encoded = relative.Replace('/', '-').Replace('\\', '-').Replace(':', '-');
        if (encoded.Length == 0)
        {
            return prefix;
        }

        return prefix.EndsWith('-') ? prefix + encoded : prefix + "-" + encoded;
    }

    private static string StripLongPathPrefix(string path)
    {
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        var rest = path[4..];
        if (rest.Length >= 2 && char.IsLetter(rest[0]) && rest[1] == ':')
        {
            return rest;
        }

        if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + rest[4..];
        }

        return path;
    }

    private static string ResolveRealPath(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var target = Directory.ResolveLinkTarget(path, returnFinalTarget: true);
                if (target is not null)
                {
                    return StripLongPathPrefix(Path.GetFullPath(target.FullName));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best effort: fall back to the resolved path.
        }

        return path;
    }
}
