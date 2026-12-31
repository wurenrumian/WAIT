using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class EditTool : ITool, IToolDiffPreview
{
    private const int MaxDiffLineChars = 200;
    private const int MaxDiffHunks = 20;

    private readonly IAtomicFileStore _fileStore;

    public EditTool(IAtomicFileStore fileStore)
    {
        _fileStore = fileStore;
    }

    public string Name => "edit";

    public string Description =>
        "Replace an exact string in a file. oldString must occur exactly once unless replaceAll is true.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"path":{"type":"string","description":"File path (absolute or relative to cwd)"},"oldString":{"type":"string","description":"Exact text to replace"},"newString":{"type":"string","description":"Replacement text"},"replaceAll":{"type":"boolean","default":false,"description":"Replace every occurrence"}},"required":["path","oldString","newString"]}""";

    public string PermissionAction => "edit";

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "path");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!TryPrepare(args, invocation.Cwd, out var plan, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        try
        {
            _fileStore.WriteAllText(plan.FullPath, plan.Updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(ToolArguments.Error($"Failed to write '{plan.RawPath}': {ex.Message}"));
        }

        var output = BuildDiff(plan.Content, plan.OldString, plan.NewString, plan.Indices);
        return Task.FromResult(new ToolResult(
            output,
            IsError: false,
            Kind: "edit",
            Locations: new[] { new ToolLocation(plan.FullPath, plan.FirstLine) },
            Diffs: new[] { new ToolDiff(plan.FullPath, plan.Content, plan.Updated) }));
    }

    public IReadOnlyList<ToolDiff>? PreviewDiffs(JsonElement arguments, string cwd)
    {
        return TryPrepare(arguments, cwd, out var plan, out _)
            ? [new ToolDiff(plan.FullPath, plan.Content, plan.Updated)]
            : null;
    }

    private readonly record struct EditPlan(
        string RawPath,
        string FullPath,
        string Content,
        string OldString,
        string NewString,
        string Updated,
        int FirstLine,
        List<int> Indices);

    private bool TryPrepare(JsonElement args, string cwd, out EditPlan plan, out string error)
    {
        plan = default;
        if (!ToolArguments.IsObject(args))
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        if (!ToolArguments.TryGetRequiredString(args, "path", out var rawPath, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Argument 'path' must not be empty.";
            return false;
        }

        if (!ToolArguments.TryGetRequiredStringAlias(args, "oldString", "old_string", out var oldString, out error))
        {
            return false;
        }

        if (!ToolArguments.TryGetRequiredStringAlias(args, "newString", "new_string", out var newString, out error))
        {
            return false;
        }

        if (!ToolArguments.TryGetOptionalBoolAlias(args, "replaceAll", "replace_all", out var replaceAllOpt, out error))
        {
            return false;
        }

        if (oldString.Length == 0)
        {
            error = "Argument 'oldString' must not be empty.";
            return false;
        }

        if (!ToolArguments.TryResolvePath(cwd, rawPath, out var fullPath, out error))
        {
            return false;
        }

        string? content;
        try
        {
            content = _fileStore.ReadAllTextOrNull(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Failed to read '{rawPath}': {ex.Message}";
            return false;
        }

        if (content is null)
        {
            error = $"File not found: {rawPath}";
            return false;
        }

        var indices = FindOccurrences(content, oldString);
        if (indices.Count == 0)
        {
            error = $"oldString not found in {rawPath}.";
            return false;
        }

        var replaceAll = replaceAllOpt ?? false;
        if (!replaceAll && indices.Count != 1)
        {
            error = $"oldString occurs {indices.Count} times in {rawPath}. Provide a more unique string or set replaceAll=true.";
            return false;
        }

        var firstLine = LineNumberAt(content, indices[0]);
        var updated = replaceAll
            ? ReplaceAll(content, oldString, newString, indices)
            : content.Remove(indices[0], oldString.Length).Insert(indices[0], newString);

        plan = new EditPlan(rawPath, fullPath, content, oldString, newString, updated, firstLine, indices);
        error = string.Empty;
        return true;
    }

    private static List<int> FindOccurrences(string content, string needle)
    {
        var indices = new List<int>();
        var position = 0;
        while (position <= content.Length - needle.Length)
        {
            var index = content.IndexOf(needle, position, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            indices.Add(index);
            position = index + needle.Length;
        }

        return indices;
    }

    private static string ReplaceAll(string content, string oldString, string newString, List<int> indices)
    {
        var capacity = (long)content.Length + ((long)newString.Length - oldString.Length) * indices.Count;
        var builder = new StringBuilder((int)Math.Min(int.MaxValue, Math.Max(0L, capacity)));
        var cursor = 0;
        foreach (var index in indices)
        {
            builder.Append(content, cursor, index - cursor);
            builder.Append(newString);
            cursor = index + oldString.Length;
        }

        builder.Append(content, cursor, content.Length - cursor);
        return builder.ToString();
    }

    private static int LineNumberAt(string content, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string BuildDiff(string content, string oldString, string newString, List<int> indices)
    {
        var builder = new StringBuilder();
        var count = Math.Min(indices.Count, MaxDiffHunks);
        for (var h = 0; h < count; h++)
        {
            var index = indices[h];
            var lineNumber = LineNumberAt(content, index);
            var lineStart = content.LastIndexOf('\n', Math.Max(0, index - 1));
            lineStart = index == 0 ? 0 : lineStart + 1;
            if (lineStart > index)
            {
                lineStart = index;
            }

            var endExclusive = Math.Min(content.Length, index + oldString.Length);
            int lineEnd;
            if (endExclusive > 0 && content[endExclusive - 1] == '\n')
            {
                // The replacement ends with a newline: do not pull the following line into the hunk.
                lineEnd = endExclusive - 1;
            }
            else
            {
                lineEnd = endExclusive >= content.Length ? content.Length : content.IndexOf('\n', endExclusive);
                if (lineEnd < 0)
                {
                    lineEnd = content.Length;
                }
            }

            var oldSegment = content[lineStart..lineEnd];
            var relativeIndex = index - lineStart;
            var newSegment = oldSegment.Remove(relativeIndex, Math.Min(oldString.Length, oldSegment.Length - relativeIndex))
                .Insert(relativeIndex, newString);

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append("@@ line ").Append(lineNumber.ToString(CultureInfo.InvariantCulture)).Append(" @@");
            AppendSegmentLines(builder, '-', oldSegment);
            AppendSegmentLines(builder, '+', newSegment);
        }

        if (indices.Count > MaxDiffHunks)
        {
            builder.Append('\n')
                .Append("... (")
                .Append((indices.Count - MaxDiffHunks).ToString(CultureInfo.InvariantCulture))
                .Append(" more changes omitted)");
        }

        return builder.ToString();
    }

    private static void AppendSegmentLines(StringBuilder builder, char prefix, string segment)
    {
        var lines = segment.Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.Length > MaxDiffLineChars)
            {
                line = line[..MaxDiffLineChars] + "...";
            }

            builder.Append('\n').Append(prefix).Append(' ').Append(line);
        }
    }
}
