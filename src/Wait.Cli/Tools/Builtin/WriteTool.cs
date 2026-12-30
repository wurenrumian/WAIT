using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class WriteTool : ITool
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
        if (!ToolArguments.IsObject(args))
        {
            return Task.FromResult(ToolArguments.Error("Arguments must be a JSON object."));
        }

        if (!ToolArguments.TryGetRequiredString(args, "path", out var rawPath, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return Task.FromResult(ToolArguments.Error("Argument 'path' must not be empty."));
        }

        if (!ToolArguments.TryGetRequiredString(args, "content", out var content, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (!ToolArguments.TryResolvePath(invocation.Cwd, rawPath, out var fullPath, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        try
        {
            _fileStore.WriteAllText(fullPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(ToolArguments.Error($"Failed to write '{rawPath}': {ex.Message}"));
        }

        var bytes = Encoding.UTF8.GetByteCount(content);
        return Task.FromResult(new ToolResult(
            $"Wrote {bytes} bytes to {rawPath}",
            IsError: false,
            Kind: "edit",
            Locations: new[] { new ToolLocation(fullPath) }));
    }
}
