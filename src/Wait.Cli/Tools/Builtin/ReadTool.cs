using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Providers;

namespace Wait.Cli.Tools.Builtin;

public sealed class ReadTool : ITool
{
    private const int BinaryProbeBytes = 8192;

    private readonly WaitConfig _config;
    private readonly IImageCodec _imageCodec;

    public ReadTool(WaitConfig config, IImageCodec imageCodec)
    {
        _config = config;
        _imageCodec = imageCodec;
    }

    public string Name => "read";

    public string Description =>
        "Read a text file with line numbers or load an image. Supports offset/limit and local://N.log overflow logs.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"path":{"type":"string","description":"File path (absolute or relative to cwd), or local://N.log"},"offset":{"type":"integer","minimum":1,"description":"1-based first line to read"},"limit":{"type":"integer","minimum":1,"description":"Maximum lines to read"}},"required":["path"]}""";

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

        var defaultLimit = _config.ToolOutput?.ReadDefaultLimit ?? 300;
        if (defaultLimit <= 0)
        {
            defaultLimit = 300;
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

        if (rawPath.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            return ReadLocalLog(invocation, rawPath, offset, limit);
        }

        return await ReadFileAsync(invocation, rawPath, offset, limit, ct).ConfigureAwait(false);
    }

    private static ToolResult ReadLocalLog(
        ToolInvocation invocation,
        string rawPath,
        int offset,
        int limit)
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
        var (textResult, error) = FormatLines(reader, offset, limit);
        if (error is not null)
        {
            return ToolArguments.Error(error);
        }

        return new ToolResult(textResult, IsError: false, Kind: "read");
    }

    private async Task<ToolResult> ReadFileAsync(
        ToolInvocation invocation,
        string rawPath,
        int offset,
        int limit,
        CancellationToken ct)
    {
        if (!ToolArguments.TryResolvePath(invocation.Cwd, rawPath, out var fullPath, out var pathError))
        {
            return ToolArguments.Error(pathError);
        }

        if (Directory.Exists(fullPath))
        {
            return ToolArguments.Error($"Path is a directory, not a file: {rawPath}");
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

            stream.Position = 0;
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);
            var (formatted, error) = FormatLines(reader, offset, limit);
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

    private static (string Output, string? Error) FormatLines(TextReader reader, int offset, int limit)
    {
        var builder = new StringBuilder();
        var lineNumber = 0;
        var shown = 0;
        var firstShown = 0;
        var lastShown = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (lineNumber < offset || shown >= limit)
            {
                continue;
            }

            if (shown == 0)
            {
                firstShown = lineNumber;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(lineNumber.ToString("0", CultureInfo.InvariantCulture).PadLeft(4))
                .Append("| ")
                .Append(line);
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
                .Append(". Use offset/limit to read more.]");
        }

        return (builder.ToString(), null);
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
