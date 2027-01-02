using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>Shared input for the initial tool event and any subsequent approval prompt.</summary>
public sealed record ToolCallInfo(
    string CallId,
    string Title,
    string Kind,
    JsonElement Arguments,
    IReadOnlyList<ToolLocation>? Locations = null)
{
    internal static ToolCallInfo Describe(SessionToolCall call, ITool? tool, JsonElement args, string cwd)
    {
        var title = tool?.Name switch
        {
            "shell" => $"shell: {TruncateText(GetString(args, "command") ?? call.Name, 60)}",
            "webfetch" => $"webfetch: {TruncateText(GetString(args, "url") ?? call.Name, 80)}",
            "websearch" => $"websearch: {TruncateText(GetString(args, "query") ?? call.Name, 80)}",
            "compact" => "compact: summarize earlier turns",
            "task" => DescribeTaskTitle(args, call.Name),
            _ => $"{call.Name}: {TruncateText(GetString(args, "path") ?? call.Name, 60)}",
        };
        return new ToolCallInfo(call.CallId, title, ToolKinds.FromPermissionAction(tool?.PermissionAction),
            args, ResolveInputLocations(args, cwd, tool?.Name));
    }

    private static string DescribeTaskTitle(JsonElement args, string fallback)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("tasks", out var tasks) &&
            tasks.ValueKind == JsonValueKind.Array)
        {
            var labels = new List<string>();
            foreach (var item in tasks.EnumerateArray())
            {
                var agent = GetString(item, "agent");
                if (!string.IsNullOrWhiteSpace(agent))
                {
                    labels.Add(agent);
                }

                if (labels.Count >= 4)
                {
                    break;
                }
            }

            if (labels.Count > 0)
            {
                return $"task: {TruncateText(string.Join(", ", labels), 60)}";
            }
        }

        return $"task: {fallback}";
    }

    private static List<ToolLocation>? ResolveInputLocations(JsonElement args, string cwd, string? toolName)
    {
        var path = GetString(args, "path");
        if (!string.IsNullOrWhiteSpace(path) &&
            !path.StartsWith("wait://", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return [new ToolLocation(Path.IsPathRooted(path) ? path : Path.GetFullPath(path, cwd))];
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        return toolName is "shell" or "glob" or "grep" ? [new ToolLocation(cwd)] : null;
    }

    internal static string? GetString(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    internal static string TruncateText(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return SessionFormat.SafePrefix(text, max) + "…";
    }
}
