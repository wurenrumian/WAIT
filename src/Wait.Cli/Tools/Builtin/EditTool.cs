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
    private CachedEdit? _cachedEdit;

    public EditTool(IAtomicFileStore fileStore)
    {
        _fileStore = fileStore;
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    private sealed record CachedEdit(EditPlan Plan, FileStamp Stamp);

    public string Name => "edit";

    public string Description =>
        "Replace an exact string in a file. oldString must occur exactly once unless replaceAll is true.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"path":{"type":"string","description":"File path (absolute or relative to cwd)"},"oldString":{"type":"string","description":"Exact text to replace"},"newString":{"type":"string","description":"Replacement text"},"replaceAll":{"type":"boolean","default":false,"description":"Replace every occurrence"}},"required":["path","oldString","newString"]}""";

    public string PermissionAction => ToolActions.Edit;

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "path");

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        EditPlan plan;
        if (!TryReuseCachedPlan(args, invocation.Cwd, out plan) &&
            !TryPrepare(args, invocation.Cwd, out plan, out var error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        _cachedEdit = null;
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
        if (!TryPrepare(arguments, cwd, out var plan, out _))
        {
            _cachedEdit = null;
            return null;
        }

        _cachedEdit = new CachedEdit(plan, plan.Stamp);
        return [new ToolDiff(plan.FullPath, plan.Content, plan.Updated)];
    }

    private bool TryReuseCachedPlan(JsonElement args, string cwd, out EditPlan plan)
    {
        plan = default;
        var cached = _cachedEdit;
        if (cached is null || !ToolArguments.IsObject(args))
        {
            return false;
        }

        var existing = cached.Plan;
        if (!string.Equals(ToolArguments.TryReadString(args, "path"), existing.RawPath, StringComparison.Ordinal))
        {
            return false;
        }

        if (!ToolArguments.TryGetRequiredStringAlias(args, "oldString", "old_string", out var oldString, out _) ||
            !ToolArguments.TryGetRequiredStringAlias(args, "newString", "new_string", out var newString, out _) ||
            !ToolArguments.TryGetOptionalBoolAlias(args, "replaceAll", "replace_all", out var replaceAllOpt, out _))
        {
            return false;
        }

        if (!string.Equals(oldString, existing.OldString, StringComparison.Ordinal) ||
            !string.Equals(newString, existing.NewString, StringComparison.Ordinal) ||
            (replaceAllOpt ?? false) != existing.ReplaceAll)
        {
            return false;
        }

        if (!ToolArguments.TryResolvePath(cwd, existing.RawPath, out var fullPath, out _) ||
            !string.Equals(fullPath, existing.FullPath, StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryGetStamp(fullPath, out var stamp) || stamp != cached.Stamp)
        {
            return false;
        }

        plan = existing;
        return true;
    }

    private static bool TryGetStamp(string fullPath, out FileStamp stamp)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                stamp = default;
                return false;
            }

            stamp = new FileStamp(info.Length, info.LastWriteTimeUtc);
            return true;
        }
        catch
        {
            stamp = default;
            return false;
        }
    }

    private readonly record struct EditPlan(
        string RawPath,
        string FullPath,
        string Content,
        string OldString,
        string NewString,
        string Updated,
        int FirstLine,
        List<int> Indices,
        bool ReplaceAll,
        FileStamp Stamp);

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

        if (!TryGetStamp(fullPath, out var stamp))
        {
            error = $"File not found: {rawPath}";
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
            : ReplaceOnce(content, oldString, newString, indices[0]);

        plan = new EditPlan(rawPath, fullPath, content, oldString, newString, updated, firstLine, indices, replaceAll, stamp);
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

    private static string ReplaceOnce(string content, string oldString, string newString, int index)
    {
        var prefixLength = index;
        var suffixStart = index + oldString.Length;
        var suffixLength = content.Length - suffixStart;
        return string.Create(
            prefixLength + newString.Length + suffixLength,
            (content, oldString, newString, index),
            static (span, state) =>
            {
                state.content.AsSpan(0, state.index).CopyTo(span);
                state.newString.AsSpan().CopyTo(span[state.index..]);
                state.content.AsSpan(state.index + state.oldString.Length).CopyTo(span[(state.index + state.newString.Length)..]);
            });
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
        var lineCursor = 0;
        var lineNumber = 1;
        for (var h = 0; h < count; h++)
        {
            var index = indices[h];
            for (var i = lineCursor; i < index; i++)
            {
                if (content[i] == '\n')
                {
                    lineNumber++;
                }
            }

            lineCursor = index;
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
            var newSegment = ReplaceSegment(
                oldSegment,
                relativeIndex,
                Math.Min(oldString.Length, oldSegment.Length - relativeIndex),
                newString);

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

    private static string ReplaceSegment(string segment, int index, int removeLength, string replacement)
    {
        var tailLength = segment.Length - index - removeLength;
        return string.Create(
            index + replacement.Length + tailLength,
            (segment, index, removeLength, replacement),
            static (span, state) =>
            {
                state.segment.AsSpan(0, state.index).CopyTo(span);
                state.replacement.AsSpan().CopyTo(span[state.index..]);
                state.segment.AsSpan(state.index + state.removeLength).CopyTo(span[(state.index + state.replacement.Length)..]);
            });
    }

    private static void AppendSegmentLines(StringBuilder builder, char prefix, string segment)
    {
        var span = segment.AsSpan();
        var start = 0;
        while (true)
        {
            var relativeNewline = span[start..].IndexOf('\n');
            var line = relativeNewline < 0 ? span[start..] : span[start..(start + relativeNewline)];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            var truncated = line.Length > MaxDiffLineChars;
            if (truncated)
            {
                line = line[..MaxDiffLineChars];
            }

            builder.Append('\n').Append(prefix).Append(' ').Append(line);
            if (truncated)
            {
                builder.Append("...");
            }

            if (relativeNewline < 0)
            {
                break;
            }

            start += relativeNewline + 1;
        }
    }
}
