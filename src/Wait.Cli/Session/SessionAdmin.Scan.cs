using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Session;

/// <summary>Header/message-count summary obtained without materializing session entries.</summary>
internal readonly record struct SessionFileSummary(
    string? Title,
    string Cwd,
    string? Model,
    long Timestamp,
    int MessageCount,
    ToolCallStats? ToolCalls = null);

/// <summary>
/// Single-pass streaming scanner for JSONL session files. Used by list/prune/search/check so those
/// paths never deserialize full entries or read whole files into memory.
/// </summary>
internal static class SessionFileScan
{
    private enum LineKind
    {
        Invalid,
        Other,
        Session,
        Meta,
        Message,
        ToolResult,
        TitleChange,
        ModelChange,
    }

    public static bool TryReadSummary(string filePath, out SessionFileSummary summary)
    {
        summary = default;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(fs, out summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads the header fields only (first valid line) for cheap cwd pre-filtering.</summary>
    public static bool TryReadHeader(string filePath, out string? cwd)
    {
        cwd = null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var sessionId = Path.GetFileNameWithoutExtension(filePath);
            var reader = new ByteLineReader(fs);
            try
            {
                while (reader.TryReadLine(out var line))
                {
                    if (line.IsEmpty)
                    {
                        continue;
                    }

                    var kind = ClassifyLine(line);
                    if (kind == LineKind.Invalid)
                    {
                        continue;
                    }

                    if (kind == LineKind.Session)
                    {
                        cwd = ParseSessionHeader(line).Cwd;
                        return true;
                    }

                    if (kind == LineKind.Meta)
                    {
                        cwd = ParseLegacyHeader(line).Cwd;
                        return true;
                    }

                    // First valid line is not a header: SessionStore synthesizes an empty-cwd header.
                    cwd = string.Empty;
                    return true;
                }
            }
            finally
            {
                reader.Dispose();
            }

            // Empty file: synthesized header.
            cwd = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Read(Stream stream, out SessionFileSummary summary)
    {
        string? title = null;
        string? model = null;
        var cwd = string.Empty;
        long timestamp = 0;
        var messageCount = 0;
        Dictionary<string, int>? toolCounts = null;
        var hasHeader = false;
        var reader = new ByteLineReader(stream);
        try
        {
            while (reader.TryReadLine(out var line))
            {
                if (line.IsEmpty)
                {
                    continue;
                }

                var kind = ClassifyLine(line);
                if (kind == LineKind.Invalid)
                {
                    continue;
                }

                if (!hasHeader)
                {
                    if (kind == LineKind.Session)
                    {
                        hasHeader = true;
                        var header = ParseSessionHeader(line);
                        title = header.Title;
                        cwd = header.Cwd;
                        model = header.Model;
                        timestamp = header.Timestamp;
                        continue;
                    }

                    if (kind == LineKind.Meta)
                    {
                        hasHeader = true;
                        var header = ParseLegacyHeader(line);
                        cwd = header.Cwd;
                        model = header.Model;
                        timestamp = header.Timestamp;
                        continue;
                    }

                    // Synthesized header; this line is also an entry.
                    hasHeader = true;
                }

                if (kind == LineKind.TitleChange)
                {
                    var updatedTitle = ReadTopLevelString(line, "title"u8);
                    if (updatedTitle is not null)
                    {
                        title = updatedTitle;
                    }
                }
                else if (kind == LineKind.ModelChange)
                {
                    var updatedModel = ReadTopLevelString(line, "model"u8);
                    if (!string.IsNullOrEmpty(updatedModel))
                    {
                        model = updatedModel;
                    }
                }
                else if (kind is LineKind.Message or LineKind.ToolResult)
                {
                    messageCount++;
                    if (kind == LineKind.Message)
                    {
                        CountToolCalls(line, ref toolCounts);
                    }
                }
            }
        }
        finally
        {
            reader.Dispose();
        }

        summary = new SessionFileSummary(
            title,
            cwd,
            model,
            timestamp,
            messageCount,
            toolCounts is null ? null : ToolCallStats.FromToolCounts(toolCounts));
        return true;
    }

    /// <summary>
    /// Accumulates assistant tool-call names from one message line without materializing the
    /// entry: v2 <c>content</c> parts with <c>type:"toolCall"</c> and legacy v1 <c>toolCalls</c>.
    /// </summary>
    private static void CountToolCalls(ReadOnlySpan<byte> utf8, ref Dictionary<string, int>? counts)
    {
        if (utf8.IndexOf("toolCall"u8) < 0)
        {
            return;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("content"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        ScanContentToolCalls(ref reader, ref counts);
                    }
                }
                else if (reader.ValueTextEquals("toolCalls"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        ScanLegacyToolCalls(ref reader, ref counts);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static void ScanContentToolCalls(ref Utf8JsonReader reader, ref Dictionary<string, int>? counts)
    {
        var arrayDepth = reader.CurrentDepth;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.StartObject || reader.CurrentDepth != arrayDepth + 1)
            {
                continue;
            }

            var partDepth = reader.CurrentDepth;
            var isToolCall = false;
            string? name = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == partDepth)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != partDepth + 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("type"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        isToolCall = reader.ValueIsEscaped
                            ? string.Equals(reader.GetString(), "toolCall", StringComparison.Ordinal)
                            : reader.ValueSpan.SequenceEqual("toolCall"u8);
                    }
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        name = reader.GetString();
                    }
                }
            }

            if (isToolCall)
            {
                IncrementToolCount(ref counts, name);
            }
        }
    }

    private static void ScanLegacyToolCalls(ref Utf8JsonReader reader, ref Dictionary<string, int>? counts)
    {
        var arrayDepth = reader.CurrentDepth;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.StartObject || reader.CurrentDepth != arrayDepth + 1)
            {
                continue;
            }

            var itemDepth = reader.CurrentDepth;
            string? name = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == itemDepth)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != itemDepth + 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("name"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        name = reader.GetString();
                    }
                }
            }

            IncrementToolCount(ref counts, name);
        }
    }

    private static void IncrementToolCount(ref Dictionary<string, int>? counts, string? name)
    {
        var key = string.IsNullOrEmpty(name) ? ToolCallStats.UnknownToolName : name;
        counts ??= new Dictionary<string, int>(StringComparer.Ordinal);
        counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
    }

    private readonly record struct HeaderFields(string? Title, string Cwd, string? Model, long Timestamp);

    private static HeaderFields ParseSessionHeader(ReadOnlySpan<byte> line)
    {
        try
        {
            var header = JsonSerializer.Deserialize(line, SessionJsonContext.Default.SessionHeader);
            if (header is not null)
            {
                return new HeaderFields(header.Title, header.Cwd ?? string.Empty, header.Model, header.Timestamp);
            }
        }
        catch (JsonException)
        {
        }

        return new HeaderFields(null, string.Empty, null, 0);
    }

    private static HeaderFields ParseLegacyHeader(ReadOnlySpan<byte> line)
    {
        LegacySessionLogEntry? metaEntry = null;
        try
        {
            metaEntry = JsonSerializer.Deserialize(line, SessionJsonContext.Default.LegacySessionLogEntry);
        }
        catch (JsonException)
        {
        }

        if (metaEntry?.Meta is null)
        {
            return new HeaderFields(null, string.Empty, null, 0);
        }

        var dict = metaEntry.Meta;
        var cwd = dict.TryGetValue("cwd", out var metaCwd) && metaCwd is not null ? metaCwd : string.Empty;
        var timestamp = metaEntry.Timestamp;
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
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        var model = dict.TryGetValue("model", out var metaModel) && !string.IsNullOrEmpty(metaModel) ? metaModel : null;
        return new HeaderFields(null, cwd, model, timestamp);
    }

    private static LineKind ClassifyLine(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return LineKind.Invalid;
            }

            var kind = LineKind.Other;
            var sawType = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                if (sawType || !reader.ValueTextEquals("type"u8))
                {
                    continue;
                }

                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    return LineKind.Invalid;
                }

                sawType = true;
                if (reader.ValueIsEscaped)
                {
                    var value = reader.GetString();
                    kind = value switch
                    {
                        SessionEventTypes.Session => LineKind.Session,
                        SessionEventTypes.Meta => LineKind.Meta,
                        SessionEventTypes.Message => LineKind.Message,
                        SessionEventTypes.ToolResult => LineKind.ToolResult,
                        SessionEventTypes.TitleChange => LineKind.TitleChange,
                        SessionEventTypes.ModelChange => LineKind.ModelChange,
                        _ => LineKind.Other,
                    };
                }
                else
                {
                    var value = reader.ValueSpan;
                    if (value.SequenceEqual("session"u8))
                    {
                        kind = LineKind.Session;
                    }
                    else if (value.SequenceEqual("meta"u8))
                    {
                        kind = LineKind.Meta;
                    }
                    else if (value.SequenceEqual("message"u8))
                    {
                        kind = LineKind.Message;
                    }
                    else if (value.SequenceEqual("tool_result"u8))
                    {
                        kind = LineKind.ToolResult;
                    }
                    else if (value.SequenceEqual("title_change"u8))
                    {
                        kind = LineKind.TitleChange;
                    }
                    else if (value.SequenceEqual("model_change"u8))
                    {
                        kind = LineKind.ModelChange;
                    }
                }
            }

            return sawType ? kind : LineKind.Invalid;
        }
        catch (JsonException)
        {
            return LineKind.Invalid;
        }
    }

    private static string? ReadTopLevelString(ReadOnlySpan<byte> utf8, ReadOnlySpan<byte> propertyName)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                if (!reader.ValueTextEquals(propertyName))
                {
                    continue;
                }

                if (!reader.Read())
                {
                    return null;
                }

                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>
    /// Streams one session file and collects referenced blob keys and local:// log names.
    /// Does not build a DOM or read the full file into memory.
    /// </summary>
    public static void ScanReferences(string filePath, HashSet<string> blobs, HashSet<string> logs)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var reader = new ByteLineReader(fs);
        try
        {
            while (reader.TryReadLine(out var line))
            {
                if (line.IsEmpty)
                {
                    continue;
                }

                ScanLocalUris(line, logs);
                ScanBlobRefs(line, blobs);
            }
        }
        finally
        {
            reader.Dispose();
        }
    }

    private static void ScanLocalUris(ReadOnlySpan<byte> line, HashSet<string> logs)
    {
        ReadOnlySpan<byte> prefix = "local://"u8;
        var index = 0;
        while (index <= line.Length - prefix.Length)
        {
            var found = IndexOfIgnoreCase(line, prefix, index);
            if (found < 0)
            {
                return;
            }

            var start = found + prefix.Length;
            var end = start;
            while (end < line.Length && IsUriNameByte(line[end]))
            {
                end++;
            }

            if (end > start)
            {
                logs.Add(Encoding.ASCII.GetString(line[start..end]));
            }

            index = Math.Max(end, found + 1);
        }
    }

    private static int IndexOfIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, int start)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (ToLowerAscii(haystack[i + j]) != needle[j])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte ToLowerAscii(byte value) =>
        value >= (byte)'A' && value <= (byte)'Z' ? (byte)(value + 32) : value;

    private static bool IsUriNameByte(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z'
            or >= (byte)'a' and <= (byte)'z'
            or >= (byte)'0' and <= (byte)'9'
            or (byte)'.' or (byte)'-' or (byte)'_';

    private static void ScanBlobRefs(ReadOnlySpan<byte> utf8, HashSet<string> blobs)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("content"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        ScanContentParts(ref reader, blobs);
                    }
                }
                else if (reader.ValueTextEquals("images"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        ScanLegacyImages(ref reader, blobs);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static void ScanContentParts(ref Utf8JsonReader reader, HashSet<string> blobs)
    {
        var arrayDepth = reader.CurrentDepth;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.StartObject || reader.CurrentDepth != arrayDepth + 1)
            {
                continue;
            }

            var partDepth = reader.CurrentDepth;
            var isImage = false;
            string? blob = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == partDepth)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != partDepth + 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("type"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        isImage = reader.ValueIsEscaped
                            ? string.Equals(reader.GetString(), "image", StringComparison.Ordinal)
                            : reader.ValueSpan.SequenceEqual("image"u8);
                    }
                }
                else if (reader.ValueTextEquals("blob"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        blob = reader.GetString();
                    }
                }
            }

            if (isImage && !string.IsNullOrEmpty(blob))
            {
                blobs.Add(blob);
            }
        }
    }

    private static void ScanLegacyImages(ref Utf8JsonReader reader, HashSet<string> blobs)
    {
        var arrayDepth = reader.CurrentDepth;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth)
            {
                return;
            }

            if (reader.TokenType != JsonTokenType.StartObject || reader.CurrentDepth != arrayDepth + 1)
            {
                continue;
            }

            var itemDepth = reader.CurrentDepth;
            string? dataBase64 = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == itemDepth)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != itemDepth + 1)
                {
                    continue;
                }

                if (reader.ValueTextEquals("dataBase64"u8))
                {
                    if (!reader.Read())
                    {
                        return;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        dataBase64 = reader.GetString();
                    }
                }
            }

            if (!string.IsNullOrEmpty(dataBase64))
            {
                try
                {
                    var bytes = Convert.FromBase64String(dataBase64);
                    blobs.Add(SessionBlobStore.ComputeSha256(bytes));
                }
                catch (FormatException)
                {
                }
            }
        }
    }

    private ref struct ByteLineReader
    {
        private readonly Stream _stream;
        private byte[] _buffer;
        private byte[]? _line;
        private int _lineLength;
        private int _start;
        private int _end;
        private bool _eof;
        private bool _firstLine;

        public ByteLineReader(Stream stream)
        {
            _stream = stream;
            _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            _line = null;
            _lineLength = 0;
            _start = 0;
            _end = 0;
            _eof = false;
            _firstLine = true;
        }

        public bool TryReadLine(out ReadOnlySpan<byte> line)
        {
            _lineLength = 0;
            while (true)
            {
                if (_start >= _end)
                {
                    if (_eof)
                    {
                        if (_lineLength > 0)
                        {
                            line = FinishLine();
                            return true;
                        }

                        line = default;
                        return false;
                    }

                    _end = _stream.Read(_buffer, 0, _buffer.Length);
                    _start = 0;
                    if (_end <= 0)
                    {
                        _end = 0;
                        _eof = true;
                        continue;
                    }
                }

                var span = _buffer.AsSpan(_start, _end - _start);
                var newline = span.IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    if (_lineLength > 0)
                    {
                        Append(span[..newline]);
                        line = FinishLine();
                    }
                    else
                    {
                        line = FinishSlice(span[..newline]);
                    }

                    _start += newline + 1;
                    return true;
                }

                Append(span);
                _start = _end;
            }
        }

        private ReadOnlySpan<byte> FinishLine()
        {
            var span = _line!.AsSpan(0, _lineLength);
            _lineLength = 0;
            return FinishSlice(span);
        }

        private ReadOnlySpan<byte> FinishSlice(ReadOnlySpan<byte> slice)
        {
            if (_firstLine)
            {
                _firstLine = false;
                if (slice.Length >= 3 && slice[0] == 0xEF && slice[1] == 0xBB && slice[2] == 0xBF)
                {
                    slice = slice[3..];
                }
            }

            if (slice.Length > 0 && slice[^1] == (byte)'\r')
            {
                slice = slice[..^1];
            }

            return slice;
        }

        private void Append(ReadOnlySpan<byte> chunk)
        {
            if (chunk.IsEmpty)
            {
                return;
            }

            var needed = _lineLength + chunk.Length;
            if (_line is null || _line.Length < needed)
            {
                var size = _line is null ? 256 : _line.Length * 2;
                while (size < needed)
                {
                    size *= 2;
                }

                var next = ArrayPool<byte>.Shared.Rent(size);
                if (_lineLength > 0)
                {
                    _line!.AsSpan(0, _lineLength).CopyTo(next);
                }

                if (_line is not null)
                {
                    ArrayPool<byte>.Shared.Return(_line);
                }

                _line = next;
            }

            chunk.CopyTo(_line.AsSpan(_lineLength));
            _lineLength += chunk.Length;
        }

        public void Dispose()
        {
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null!;
            }

            if (_line is not null)
            {
                ArrayPool<byte>.Shared.Return(_line);
                _line = null;
            }
        }
    }
}
