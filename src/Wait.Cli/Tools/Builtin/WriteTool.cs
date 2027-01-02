using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class WriteTool : IPlannedTool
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

    public string PermissionAction => ToolActions.Edit;

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "path");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        if (invocation.Plan is IToolPlan planned)
        {
            return planned.ExecuteAsync(invocation, ct);
        }

        if (invocation.RequirePreparedPlan)
        {
            return Task.FromResult(ToolArguments.Error("Tool 'write' cannot execute without an approved plan."));
        }

        if (!TryPrepare(invocation.Arguments, invocation.Cwd, out var plan, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        return plan.ExecuteAsync(invocation, ct);
    }

    public IToolPlan? PreparePlan(JsonElement arguments, string cwd) =>
        TryPrepare(arguments, cwd, out var plan, out _) ? plan : null;

    public bool TryPreparePlan(JsonElement arguments, string cwd, out IToolPlan? plan, out string errorMessage)
    {
        if (TryPrepare(arguments, cwd, out var filePlan, out errorMessage))
        {
            plan = filePlan;
            return true;
        }

        plan = null;
        return false;
    }

    private bool TryPrepare(JsonElement args, string cwd, out FileMutationPlan plan, out string error)
    {
        plan = null!;
        if (!TryParse(args, cwd, out var rawPath, out var fullPath, out var content, out error))
        {
            return false;
        }

        FileSnapshot baseline;
        try
        {
            baseline = FileSnapshot.Read(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = $"Failed to read '{rawPath}': {ex.Message}";
            return false;
        }

        string? oldContent = null;
        var canDiff = true;
        var encoding = TextFileEncoding.Utf8;
        if (baseline.Exists)
        {
            if (TextFileCodec.TryDecode(baseline.Bytes, out var decoded, out var detected, out _))
            {
                oldContent = decoded;
                encoding = detected;
            }
            else
            {
                canDiff = false;
                encoding = TextFileCodec.DetectEncoding(baseline.Bytes);
            }
        }

        var contentBytes = TextFileCodec.Encode(content, encoding);
        var diffs = canDiff && !string.Equals(oldContent, content, StringComparison.Ordinal)
            ? new[] { new ToolDiff(fullPath, oldContent, content) }
            : null;
        var success = new ToolResult(
            $"Wrote {contentBytes.Length} bytes to {rawPath}",
            IsError: false,
            Kind: "edit",
            Locations: new[] { new ToolLocation(fullPath) },
            Diffs: diffs);
        plan = new FileMutationPlan(_fileStore, rawPath, fullPath, baseline, contentBytes, success, diffs);
        error = string.Empty;
        return true;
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
}
