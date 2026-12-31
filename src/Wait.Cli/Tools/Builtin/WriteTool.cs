using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class WriteTool : ITool, IToolDiffPreview
{
    private readonly IAtomicFileStore _fileStore;

    public WriteTool(IAtomicFileStore fileStore)
    {
        _fileStore = fileStore;
    }

    public string Name => "write";

    public string Description => "Create or overwrite a file with the given content, creating parent directories as needed.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"path":{"type":"string","description":"File path (absolute or relative to cwd)"},"content":{"type":"string","description":"Full file content"}},"required":["path","content"]}""";

    public string PermissionAction => "edit";

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "path");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!TryParse(args, invocation.Cwd, out var rawPath, out var fullPath, out var content, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        var oldContent = TryReadOldContent(fullPath, out var canDiff);
        try
        {
            _fileStore.WriteAllText(fullPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(ToolArguments.Error($"Failed to write '{rawPath}': {ex.Message}"));
        }

        var bytes = Encoding.UTF8.GetByteCount(content);
        var diffs = canDiff && !string.Equals(oldContent, content, StringComparison.Ordinal)
            ? new[] { new ToolDiff(fullPath, oldContent, content) }
            : null;
        return Task.FromResult(new ToolResult(
            $"Wrote {bytes} bytes to {rawPath}",
            IsError: false,
            Kind: "edit",
            Locations: new[] { new ToolLocation(fullPath) },
            Diffs: diffs));
    }

    public IReadOnlyList<ToolDiff>? PreviewDiffs(JsonElement arguments, string cwd)
    {
        if (!TryParse(arguments, cwd, out _, out var fullPath, out var content, out _))
        {
            return null;
        }

        var oldContent = TryReadOldContent(fullPath, out var canDiff);
        return canDiff && !string.Equals(oldContent, content, StringComparison.Ordinal)
            ? [new ToolDiff(fullPath, oldContent, content)]
            : null;
    }

    private static bool TryParse(
        JsonElement args,
        string cwd,
        out string rawPath,
        out string fullPath,
        out string content,
        out string error)
    {
        rawPath = string.Empty;
        fullPath = string.Empty;
        content = string.Empty;
        if (!ToolArguments.IsObject(args))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        if (!ToolArguments.TryGetRequiredString(args, "path", out rawPath, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Argument 'path' must not be empty.";
            return false;
        }

        if (!ToolArguments.TryGetRequiredString(args, "content", out content, out error))
        {
            return false;
        }

        return ToolArguments.TryResolvePath(cwd, rawPath, out fullPath, out error);
    }

    private string? TryReadOldContent(string fullPath, out bool canDiff)
    {
        try
        {
            canDiff = true;
            return _fileStore.ReadAllTextOrNull(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            canDiff = false;
            return null;
        }
    }
}
