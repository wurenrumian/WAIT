using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class EditTool : ITool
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

        if (!ToolArguments.TryGetRequiredStringAlias(args, "oldString", "old_string", out var oldString, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (!ToolArguments.TryGetRequiredStringAlias(args, "newString", "new_string", out var newString, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (!ToolArguments.TryGetOptionalBoolAlias(args, "replaceAll", "replace_all", out var replaceAllOpt, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        if (oldString.Length == 0)
        {
            return Task.FromResult(ToolArguments.Error("Argument 'oldString' must not be empty."));
        }

        if (!ToolArguments.TryResolvePath(invocation.Cwd, rawPath, out var fullPath, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        string? content;
        try
        {
            content = _fileStore.ReadAllTextOrNull(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(ToolArguments.Error($"Failed to read '{rawPath}': {ex.Message}"));
        }

        if (content is null)
        {
            return Task.FromResult(ToolArguments.Error($"File not found: {rawPath}"));
        }

        var indices = FindOccurrences(content, oldString);
        if (indices.Count == 0)
        {
            return Task.FromResult(ToolArguments.Error($"oldString not found in {rawPath}."));
        }

        var replaceAll = replaceAllOpt ?? false;
        if (!replaceAll && indices.Count != 1)
        {
            return Task.FromResult(ToolArguments.Error(
                $"oldString occurs {indices.Count} times in {rawPath}. Provide a more unique string or set replaceAll=true."));
        }

        var firstLine = LineNumberAt(content, indices[0]);
        var updated = replaceAll
            ? ReplaceAll(content, oldString, newString, indices)
            : content.Remove(indices[0], oldString.Length).Insert(indices[0], newString);

        try
        {
            _fileStore.WriteAllText(fullPath, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Task.FromResult(ToolArguments.Error($"Failed to write '{rawPath}': {ex.Message}"));
        }

        var output = BuildDiff(content, oldString, newString, indices);
        return Task.FromResult(new ToolResult(
            output,
            IsError: false,
            Kind: "edit",
            Locations: new[] { new ToolLocation(fullPath, firstLine) }));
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
