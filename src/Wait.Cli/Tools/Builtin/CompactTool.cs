using System.Text.Json;

namespace Wait.Cli.Tools.Builtin;

/// <summary>
/// Agent-initiated compaction request. The tool never compacts inline: it validates arguments,
/// registers a request with the session, and acknowledges. The runtime runs the compaction at the
/// next step boundary (after the current tool results are persisted), so tool pairing stays valid.
/// </summary>
public sealed class CompactTool : ITool
{
    public const int MaxNotesChars = 4000;
    public const int MaxKeepItems = 20;

    public string Name => "compact";

    public string Description =>
        "Summarize earlier conversation to free context while keeping recent messages intact. " +
        "Call proactively ONLY when context usage passes ~60% and more work remains, or after finishing a subtask before starting an unrelated large one. " +
        "Do NOT call when usage is low (< ~50%), while you are mid-way through small incremental edits or reasoning, or repeatedly within the same task — " +
        "below ~50% usage the request is skipped and you should just continue. " +
        "Optional guidance: focus (what the summary should cover), keep (facts/constraints/paths that must be preserved verbatim), " +
        "forNext (what you plan to do next, used to weight the summary), notes (handoff notes for your future self, preserved verbatim after compaction). " +
        "Compaction runs before your next model step; at most one request per turn.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"focus":{"type":"string","description":"What the summary should especially cover"},"keep":{"type":"array","items":{"type":"string"},"description":"Facts, constraints or file paths that must be preserved verbatim in the summary"},"forNext":{"type":"string","description":"What you plan to do next; the summary is weighted toward this"},"notes":{"type":"string","description":"Handoff notes for your future self, preserved verbatim after compaction (max 4000 chars)"}}}""";

    public string PermissionAction => ToolActions.Compact;

    public string PermissionResource(JsonElement arguments, string cwd) => string.Empty;

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (args.ValueKind != JsonValueKind.Undefined && !ToolArguments.IsObject(args))
        {
            return Task.FromResult(ToolArguments.Error("Argument 'arguments' must be an object."));
        }

        if (!ToolArguments.TryGetOptionalString(args, "focus", out var focus, out var error)
            || !ToolArguments.TryGetOptionalString(args, "forNext", out var forNext, out error)
            || !ToolArguments.TryGetOptionalString(args, "notes", out var notes, out error))
        {
            return Task.FromResult(ToolArguments.Error(error));
        }

        List<string>? keep = null;
        if (args.ValueKind == JsonValueKind.Object && ToolArguments.HasNonNullProperty(args, "keep"))
        {
            var keepProp = args.GetProperty("keep");
            if (keepProp.ValueKind != JsonValueKind.Array)
            {
                return Task.FromResult(ToolArguments.Error("Argument 'keep' must be an array of strings."));
            }

            keep = [];
            foreach (var item in keepProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return Task.FromResult(ToolArguments.Error("Argument 'keep' must be an array of strings."));
                }

                var text = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    keep.Add(text);
                }
            }

            if (keep.Count > MaxKeepItems)
            {
                return Task.FromResult(ToolArguments.Error($"Argument 'keep' has {keep.Count} items; maximum is {MaxKeepItems}."));
            }

            if (keep.Count == 0)
            {
                keep = null;
            }
        }

        var truncationNotice = string.Empty;
        if (notes is not null && notes.Length > MaxNotesChars)
        {
            notes = TruncateSafe(notes, MaxNotesChars) + "\n[notes truncated]";
            truncationNotice = $" Notes were truncated to {MaxNotesChars} characters.";
        }

        if (invocation.RequestCompact is null)
        {
            return Task.FromResult(ToolArguments.Error("Compaction is not available in this session."));
        }

        var request = new CompactRequestArgs(
            Focus: Normalize(focus),
            Keep: keep,
            ForNext: Normalize(forNext),
            Notes: Normalize(notes));
        var result = invocation.RequestCompact(request);
        var message = result.Ok
            ? result.Message + (string.IsNullOrEmpty(truncationNotice) ? string.Empty : truncationNotice)
            : result.Message;
        return Task.FromResult(new ToolResult(message, IsError: !result.Ok));
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string TruncateSafe(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var end = maxChars;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return text[..end];
    }
}
