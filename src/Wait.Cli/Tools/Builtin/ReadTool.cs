using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Tools.Builtin;

public sealed class ReadTool : ITool
{
    private const int BinaryProbeBytes = 8192;
    private const long MaxImageBytes = 32L * 1024 * 1024;
    private const string LineTruncatedSuffix = "… [line truncated]";
    private const int DefaultReadLimit = 2000;
    private const int DefaultMaxPageBytes = 51200;
    private const int DefaultMaxLineChars = 2000;

    private readonly WaitConfig _config;
    private readonly IImageCodec _imageCodec;
    private readonly string? _sessionRoot;
    private IReadOnlyList<SkillInfo>? _skills;

    public ReadTool(WaitConfig config, IImageCodec imageCodec) : this(config, imageCodec, sessionRoot: null)
    {
    }

    public ReadTool(WaitConfig config, IImageCodec imageCodec, string? sessionRoot)
    {
        _config = config;
        _imageCodec = imageCodec;
        _sessionRoot = string.IsNullOrWhiteSpace(sessionRoot) ? null : sessionRoot;
    }

    public string Name => "read";

    public string Description =>
        "Read a text file with line numbers, list a directory, or load an image. Supports offset/limit, paged output, and local://N.log overflow logs.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"path":{"type":"string","description":"File path (absolute or relative to cwd), directory path, or local://N.log"},"offset":{"type":"integer","minimum":1,"description":"1-based first line to read"},"limit":{"type":"integer","minimum":1,"default":2000,"description":"Maximum lines to read (default 2000)"}},"required":["path"]}""";

    public string PermissionAction => "read";

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "path");

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return ToolArguments.Error("Arguments must be a JSON object.");
        }

        if (!ToolArguments.TryGetRequiredString(args, "path", out var rawPath, out var error))
        {
            return ToolArguments.Error(error);
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return ToolArguments.Error("Argument 'path' must not be empty.");
        }

        if (!ToolArguments.TryGetOptionalInt(args, "offset", out var offsetOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        if (!ToolArguments.TryGetOptionalInt(args, "limit", out var limitOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        var toolOutput = _config.ToolOutput;
        var defaultLimit = toolOutput?.ReadDefaultLimit ?? DefaultReadLimit;
        if (defaultLimit <= 0)
        {
            defaultLimit = DefaultReadLimit;
        }

        var maxPageBytes = toolOutput?.ReadMaxPageBytes ?? DefaultMaxPageBytes;
        if (maxPageBytes <= 0)
        {
            maxPageBytes = DefaultMaxPageBytes;
        }

        var maxLineChars = toolOutput?.ReadMaxLineChars ?? DefaultMaxLineChars;
        if (maxLineChars <= 0)
        {
            maxLineChars = DefaultMaxLineChars;
        }

        var offset = offsetOpt ?? 1;
        var limit = limitOpt ?? defaultLimit;
        if (offset < 1)
        {
            return ToolArguments.Error("Argument 'offset' must be >= 1.");
        }

        if (limit < 1)
        {
            return ToolArguments.Error("Argument 'limit' must be >= 1.");
        }

        if (rawPath.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            return ReadSkill(rawPath, offset, limit, maxPageBytes, maxLineChars);
        }

        if (rawPath.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            return ReadLocalLog(invocation, rawPath, offset, limit, maxPageBytes, maxLineChars);
        }

        if (rawPath.StartsWith("wait://", StringComparison.OrdinalIgnoreCase))
        {
            return ReadWaitSession(invocation, rawPath, offset, limit, maxPageBytes, maxLineChars);
        }

        return await ReadFileAsync(
            invocation,
            rawPath,
            offset,
            limit,
            maxPageBytes,
            maxLineChars,
            ct).ConfigureAwait(false);
    }

    private ToolResult ReadSkill(
        string rawPath,
        int offset,
        int limit,
        int maxPageBytes,
        int maxLineChars)
    {
        if (!PermissionEngine.TryParseSafeSkillUri(rawPath, out var name))
        {
            return ToolArguments.Error($"Invalid skill URI: {rawPath}");
        }

        var skills = _skills ??= SkillLoader.DiscoverFromConfig(_config);
        SkillInfo? match = null;
        foreach (var skill in skills)
        {
            if (skill.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                match = skill;
                break;
            }
        }

        if (match is null)
        {
            return ToolArguments.Error($"Skill not found: {name}");
        }

        var body = SkillLoader.ReadSkillBody(match);
        if (body is null)
        {
            return ToolArguments.Error($"Failed to read skill: {name}");
        }

        using var reader = new StringReader(body);
        var (textResult, error) = FormatLines(reader, offset, limit, maxPageBytes, maxLineChars);
        if (error is not null)
        {
            return ToolArguments.Error(error);
        }

        // Marker lets the output gate / reduction planner recognize protected skill content.
        return new ToolResult(
            $"<!-- skill:{match.Name} -->\n{textResult}",
            IsError: false,
            Kind: "read",
            Locations: [new ToolLocation(match.SkillFilePath)]);
    }

    private static ToolResult ReadLocalLog(
        ToolInvocation invocation,
        string rawPath,
        int offset,
        int limit,
        int maxPageBytes,
        int maxLineChars)
    {
        if (!PermissionEngine.TryParseSafeLocalLog(rawPath, out _))
        {
            return ToolArguments.Error($"Invalid local log URI: {rawPath}");
        }

        var store = new OverflowStore(invocation.LogsDirectory);
        if (!store.TryRead(rawPath, out var content))
        {
            return ToolArguments.Error($"Local log not found: {rawPath}");
        }

        using var reader = new StringReader(content);
        var (textResult, error) = FormatLines(reader, offset, limit, maxPageBytes, maxLineChars);
        if (error is not null)
        {
            return ToolArguments.Error(error);
        }

        return new ToolResult(textResult, IsError: false, Kind: "read");
    }

    private ToolResult ReadWaitSession(
        ToolInvocation invocation,
        string rawPath,
        int offset,
        int limit,
        int maxPageBytes,
        int maxLineChars)
    {
        var sessionRoot = ResolveSessionRoot(invocation);
        var resolved = SessionSelector.Resolve(rawPath, sessionRoot, invocation.SessionId);
        if (resolved.Status != SessionSelectorStatus.Ok)
        {
            return ToolArguments.Error(resolved.Error ?? $"Invalid wait://session URI: {rawPath}");
        }

        var store = SessionStore.Open(sessionRoot, resolved.SessionId);
        if (store is null)
        {
            return ToolArguments.Error($"Session not found: {resolved.SessionId}");
        }

        string rendered;
        using (store)
        {
            rendered = SessionSelector.RenderSessionText(store);
        }

        using var reader = new StringReader(rendered);
        var (textResult, error) = FormatLines(reader, offset, limit, maxPageBytes, maxLineChars);
        if (error is not null)
        {
            return ToolArguments.Error(error);
        }

        return new ToolResult(
            textResult,
            IsError: false,
            Kind: "read",
            Locations: [new ToolLocation(rawPath)]);
    }

    private string ResolveSessionRoot(ToolInvocation invocation)
    {
        if (!string.IsNullOrWhiteSpace(_sessionRoot))
        {
            return _sessionRoot!;
        }

        if (!string.IsNullOrWhiteSpace(invocation.LogsDirectory))
        {
            try
            {
                var logs = Path.GetFullPath(invocation.LogsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var sessionDirectory = Path.GetDirectoryName(logs);
                if (!string.IsNullOrEmpty(sessionDirectory))
                {
                    var root = Path.GetDirectoryName(sessionDirectory);
                    if (!string.IsNullOrEmpty(root))
                    {
                        return root;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the configured/default session root.
            }
        }

        return SessionStore.ResolveRoot(null);
    }

    private async Task<ToolResult> ReadFileAsync(
        ToolInvocation invocation,
        string rawPath,
        int offset,
        int limit,
        int maxPageBytes,
        int maxLineChars,
        CancellationToken ct)
    {
        if (!ToolArguments.TryResolvePath(invocation.Cwd, rawPath, out var fullPath, out var pathError))
        {
            return ToolArguments.Error(pathError);
        }

        if (Directory.Exists(fullPath))
        {
            return ReadDirectory(fullPath, rawPath);
        }

        if (!File.Exists(fullPath))
        {
            return ToolArguments.Error($"File not found: {rawPath}");
        }

        var locations = new[] { new ToolLocation(fullPath) };

        if (TryGetImageMime(fullPath, out var imageMime))
        {
            byte[] bytes;
            try
            {
                var length = new FileInfo(fullPath).Length;
                if (length > MaxImageBytes)
                {
                    return ToolArguments.Error($"Image file is too large to load ({length} bytes; limit {MaxImageBytes} bytes): {rawPath}");
                }

                bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ToolArguments.Error($"Failed to read image '{rawPath}': {ex.Message}");
            }

            (int Width, int Height)? dimensions = null;
            try
            {
                dimensions = _imageCodec.GetDimensions(bytes, imageMime);
            }
            catch
            {
                dimensions = null;
            }

            var description = dimensions is { } dim
                ? $"Image: {rawPath} ({dim.Width}x{dim.Height}, {bytes.Length} bytes)"
                : $"Image: {rawPath} ({imageMime}, {bytes.Length} bytes)";

            return new ToolResult(
                description,
                IsError: false,
                Images: new[] { new ImagePart(imageMime, bytes) },
                Kind: "read",
                Locations: locations);
        }

        byte[] probe = new byte[BinaryProbeBytes];
        int probeLength;
        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);
            probeLength = await stream.ReadAsync(probe.AsMemory(0, BinaryProbeBytes), ct).ConfigureAwait(false);
            if (probeLength == 0)
            {
                return new ToolResult("(empty file)", IsError: false, Kind: "read", Locations: locations);
            }

            if (!HasUnicodeBom(probe, probeLength))
            {
                for (var i = 0; i < probeLength; i++)
                {
                    if (probe[i] == 0)
                    {
                        return new ToolResult(
                            $"Binary file (NUL byte detected): {rawPath} is not read as text.",
                            IsError: true,
                            Kind: "read",
                            Locations: locations);
                    }
                }
            }

            stream.Position = 0;
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);
            var (formatted, error) = FormatLines(reader, offset, limit, maxPageBytes, maxLineChars);
            if (error is not null)
            {
                return new ToolResult(error, IsError: true, Kind: "read", Locations: locations);
            }

            return new ToolResult(formatted, IsError: false, Kind: "read", Locations: locations);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ToolArguments.Error($"Failed to read file '{rawPath}': {ex.Message}");
        }
    }

    private static ToolResult ReadDirectory(string fullPath, string rawPath)
    {
        try
        {
            var entries = Directory.GetFileSystemEntries(fullPath);
            var locations = new[] { new ToolLocation(fullPath) };
            if (entries.Length == 0)
            {
                return new ToolResult("(empty directory)", IsError: false, Kind: "read", Locations: locations);
            }

            Array.Sort(entries, StringComparer.Ordinal);
            var builder = new StringBuilder();
            for (var i = 0; i < entries.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(Path.GetFileName(entries[i]));
                if (Directory.Exists(entries[i]))
                {
                    builder.Append('/');
                }
            }

            return new ToolResult(builder.ToString(), IsError: false, Kind: "read", Locations: locations);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ToolArguments.Error($"Failed to read directory '{rawPath}': {ex.Message}");
        }
    }

    private static bool HasUnicodeBom(byte[] probe, int length)
    {
        if (length >= 2 && ((probe[0] == 0xFF && probe[1] == 0xFE) || (probe[0] == 0xFE && probe[1] == 0xFF)))
        {
            return true;
        }

        // UTF-32 big-endian BOM: 00 00 FE FF
        return length >= 4 && probe[0] == 0x00 && probe[1] == 0x00 && probe[2] == 0xFE && probe[3] == 0xFF;
    }

    private static (string Output, string? Error) FormatLines(
        TextReader reader,
        int offset,
        int limit,
        int maxPageBytes,
        int maxLineChars)
    {
        var builder = new StringBuilder();
        var lineNumber = 0;
        var shown = 0;
        var firstShown = 0;
        var lastShown = 0;
        var pageBytes = 0;
        var pageFull = false;
        foreach (var (line, truncatedLine) in ReadLinesBounded(reader, maxLineChars))
        {
            lineNumber++;
            if (lineNumber < offset || shown >= limit || pageFull)
            {
                continue;
            }

            var display = truncatedLine
                ? string.Concat(line.AsSpan(0, Math.Min(line.Length, maxLineChars)), LineTruncatedSuffix)
                : line;
            var prefix = lineNumber.ToString("0", CultureInfo.InvariantCulture).PadLeft(4) + "| ";
            var separatorBytes = shown > 0 ? 1 : 0;
            var renderedBytes = prefix.Length + Encoding.UTF8.GetByteCount(display);
            if (shown > 0 && pageBytes + separatorBytes + renderedBytes > maxPageBytes)
            {
                pageFull = true;
                continue;
            }

            if (shown == 0)
            {
                firstShown = lineNumber;
            }

            if (shown > 0)
            {
                builder.Append('\n');
            }

            builder.Append(prefix).Append(display);
            pageBytes += separatorBytes + renderedBytes;
            shown++;
            lastShown = lineNumber;
        }

        if (lineNumber == 0)
        {
            return ("(empty file)", null);
        }

        if (shown == 0)
        {
            return (string.Empty, $"Offset {offset} is beyond end of file ({lineNumber} lines).");
        }

        if (lastShown < lineNumber)
        {
            builder.Append('\n')
                .Append("[Showing lines ")
                .Append(firstShown.ToString(CultureInfo.InvariantCulture))
                .Append('-')
                .Append(lastShown.ToString(CultureInfo.InvariantCulture))
                .Append(" of ")
                .Append(lineNumber.ToString(CultureInfo.InvariantCulture))
                .Append(". Next offset: ")
                .Append((lastShown + 1).ToString(CultureInfo.InvariantCulture))
                .Append(". Use offset/limit to read more.]");
        }

        return (builder.ToString(), null);
    }

    private static IEnumerable<(string Text, bool Truncated)> ReadLinesBounded(TextReader reader, int maxLineChars)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        var truncated = false;
        var sawLine = false;
        var pendingCr = false;
        while (true)
        {
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (pendingCr)
                {
                    pendingCr = false;
                    yield return (line.ToString(), truncated);
                    line.Clear();
                    truncated = false;
                    sawLine = false;
                    if (c == '\n')
                    {
                        continue;
                    }
                }

                if (c == '\r')
                {
                    pendingCr = true;
                    sawLine = true;
                    continue;
                }

                if (c == '\n')
                {
                    yield return (line.ToString(), truncated);
                    line.Clear();
                    truncated = false;
                    sawLine = false;
                    continue;
                }

                sawLine = true;
                if (line.Length < maxLineChars)
                {
                    line.Append(c);
                }
                else
                {
                    truncated = true;
                }
            }
        }

        if (pendingCr)
        {
            yield return (line.ToString(), truncated);
        }
        else if (sawLine || line.Length > 0 || truncated)
        {
            yield return (line.ToString(), truncated);
        }
    }

    private static bool TryGetImageMime(string path, out string mime)
    {
        mime = string.Empty;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png":
                mime = "image/png";
                return true;
            case ".jpg":
            case ".jpeg":
                mime = "image/jpeg";
                return true;
            case ".webp":
                mime = "image/webp";
                return true;
            case ".gif":
                mime = "image/gif";
                return true;
            case ".bmp":
                mime = "image/bmp";
                return true;
            default:
                return false;
        }
    }
}
