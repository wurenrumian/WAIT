using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Session;

public enum SessionSelectorStatus
{
    Ok,
    InvalidPath,
    InvalidId,
    MissingCurrent,
    NotFound,
}

public sealed record SessionSelectorResult(
    SessionSelectorStatus Status,
    string SessionId,
    string? Error);

/// <summary>
/// Read-only wait://session/&lt;id|current&gt; selector shared by read/grep tools and the CLI.
/// Ids must be a single safe path segment; lookup only searches under the resolved session root.
/// </summary>
public static class SessionSelector
{
    public const string Prefix = "wait://session/";

    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>
    /// Resolves wait://session/current (uses currentSessionId) or wait://session/&lt;id&gt;.
    /// Returns false for invalid URIs/ids and missing sessions.
    /// </summary>
    public static bool TryResolve(
        string? path,
        string? sessionRoot,
        string? currentSessionId,
        out string resolvedSessionId)
    {
        var result = Resolve(path, sessionRoot, currentSessionId);
        resolvedSessionId = result.Status == SessionSelectorStatus.Ok ? result.SessionId : string.Empty;
        return result.Status == SessionSelectorStatus.Ok;
    }

    public static SessionSelectorResult Resolve(string? path, string? sessionRoot, string? currentSessionId)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return new SessionSelectorResult(SessionSelectorStatus.InvalidPath, string.Empty, $"Not a wait://session URI: {path}");
        }

        var raw = path[Prefix.Length..];
        if (raw.Length == 0 || raw.Contains('/') || raw.Contains('\\') || raw.Contains("..", StringComparison.Ordinal)
            || raw.Contains('?') || raw.Contains('#') || !SessionStore.IsValidSessionId(raw))
        {
            return new SessionSelectorResult(SessionSelectorStatus.InvalidId, string.Empty, $"Invalid session id in URI: {path}");
        }

        string target;
        if (raw.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(currentSessionId) || !SessionStore.IsValidSessionId(currentSessionId))
            {
                return new SessionSelectorResult(SessionSelectorStatus.MissingCurrent, string.Empty, "No current session is available for wait://session/current.");
            }

            target = currentSessionId.Trim();
        }
        else
        {
            target = raw;
        }

        if (string.IsNullOrWhiteSpace(sessionRoot))
        {
            return new SessionSelectorResult(SessionSelectorStatus.NotFound, string.Empty, $"Session not found: {target}");
        }

        var file = SessionStore.FindSessionFile(sessionRoot, target);
        if (file is null)
        {
            return new SessionSelectorResult(SessionSelectorStatus.NotFound, string.Empty, $"Session not found: {target}");
        }

        var canonical = Path.GetFileNameWithoutExtension(file);
        return new SessionSelectorResult(SessionSelectorStatus.Ok, canonical, null);
    }

    /// <summary>
    /// Renders a deterministic, human-readable transcript of a session (no image base64).
    /// Used by read/grep for wait://session/* and by diagnostics.
    /// </summary>
    public static string RenderSessionText(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var sb = new StringBuilder(1024);
        var header = store.Header;
        sb.Append("# session ").Append(header.Id).Append('\n');
        sb.Append("cwd: ").Append(header.Cwd).Append('\n');
        sb.Append("title: ").Append(header.Title ?? string.Empty).Append('\n');
        if (!string.IsNullOrEmpty(header.TitleSource))
        {
            sb.Append("titleSource: ").Append(header.TitleSource).Append('\n');
        }

        sb.Append("model: ").Append(header.Model ?? string.Empty).Append('\n');
        sb.Append("created: ").Append(FormatTimestamp(header.Timestamp)).Append('\n');
        sb.Append("version: ").Append(header.Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var warning in store.LoadWarnings)
        {
            sb.Append("warning: ").Append(warning).Append('\n');
        }

        RenderEntries(sb, store.Entries);
        return sb.ToString();
    }

    /// <summary>Appends deterministic transcript lines for the given entries (stable message numbering).</summary>
    internal static void RenderEntries(StringBuilder sb, IEnumerable<SessionLogEntry> entries)
    {
        var messageNumber = 0;
        foreach (var entry in entries)
        {
            switch (entry.Type)
            {
                case SessionEventTypes.Message:
                    messageNumber++;
                    AppendMessage(sb, entry, messageNumber);
                    break;
                case SessionEventTypes.Compaction:
                    AppendCompaction(sb, entry);
                    break;
                case SessionEventTypes.Reduction:
                    AppendReduction(sb, entry);
                    break;
                case SessionEventTypes.TitleChange:
                    sb.Append("## title_change [").Append(entry.Source ?? "auto").Append("] ")
                        .Append(entry.Title ?? string.Empty).Append('\n');
                    break;
                case SessionEventTypes.ModelChange:
                    sb.Append("## model_change ").Append(entry.Model ?? string.Empty);
                    if (!string.IsNullOrEmpty(entry.Effort))
                    {
                        sb.Append(" effort=").Append(entry.Effort);
                    }

                    sb.Append('\n');
                    break;
                case SessionEventTypes.ModelUsage:
                    sb.Append("## model_usage ").Append(entry.Purpose ?? string.Empty).Append(' ')
                        .Append(entry.Model ?? string.Empty).Append(" durationMs=")
                        .Append((entry.DurationMs ?? 0).ToString(CultureInfo.InvariantCulture)).Append('\n');
                    AppendUsage(sb, entry.Usage);
                    break;
                default:
                    sb.Append("## ").Append(entry.Type).Append(' ').Append(entry.Id).Append('\n');
                    break;
            }
        }
    }

    public static string FormatTimestamp(long timestampMs)
    {
        if (timestampMs <= 0)
        {
            return string.Empty;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(timestampMs)
            .ToUniversalTime()
            .ToString(IsoFormat, CultureInfo.InvariantCulture);
    }

    private static void AppendMessage(StringBuilder sb, SessionLogEntry entry, int messageNumber)
    {
        var role = string.IsNullOrEmpty(entry.Role) ? "unknown" : entry.Role;
        sb.Append('\n').Append("## message ").Append(messageNumber.ToString(CultureInfo.InvariantCulture))
            .Append(" [").Append(role).Append(']');
        if (string.Equals(role, "toolResult", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(entry.ToolName))
            {
                sb.Append(" tool=").Append(entry.ToolName);
            }

            if (!string.IsNullOrEmpty(entry.ToolCallId))
            {
                sb.Append(" call=").Append(entry.ToolCallId);
            }

            sb.Append(" error=").Append(entry.IsError == true ? "true" : "false");
        }
        else if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(entry.StopReason))
        {
            sb.Append(" stop=").Append(entry.StopReason);
        }

        sb.Append('\n');
        AppendUsage(sb, entry.Usage);

        if (entry.Content is null)
        {
            return;
        }

        foreach (var part in entry.Content)
        {
            switch (part.Type)
            {
                case "text":
                    AppendText(sb, part.Text);
                    break;
                case "thinking":
                    if (!string.IsNullOrEmpty(part.Thinking))
                    {
                        sb.Append("[thinking]\n");
                        AppendText(sb, part.Thinking);
                    }
                    else if (!string.IsNullOrEmpty(part.Encrypted))
                    {
                        sb.Append("[thinking encrypted]\n");
                    }

                    break;
                case "toolCall":
                    sb.Append("[toolCall ").Append(part.Id ?? string.Empty).Append("] ")
                        .Append(part.Name ?? string.Empty).Append(' ')
                        .Append(ArgumentsJson(part.Arguments)).Append('\n');
                    break;
                case "image":
                    sb.Append("[image ").Append(part.MimeType ?? "image/png").Append(' ')
                        .Append((part.Bytes ?? 0).ToString(CultureInfo.InvariantCulture)).Append(" bytes blob=")
                        .Append(part.Blob ?? string.Empty).Append("]\n");
                    break;
                default:
                    sb.Append('[').Append(part.Type).Append("]\n");
                    break;
            }
        }
    }

    private static void AppendCompaction(StringBuilder sb, SessionLogEntry entry)
    {
        sb.Append("\n## compaction ").Append(entry.Id).Append(" [").Append(entry.Method ?? "manual").Append("]\n");
        if (entry.TokensBefore is not null || entry.TokensAfter is not null)
        {
            sb.Append("tokensBefore=").Append((entry.TokensBefore ?? 0).ToString(CultureInfo.InvariantCulture))
                .Append(" tokensAfter=").Append((entry.TokensAfter ?? 0).ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        AppendText(sb, entry.Summary);
        if (!string.IsNullOrWhiteSpace(entry.Notes))
        {
            sb.Append("\n### notes for next steps\n");
            AppendText(sb, entry.Notes);
        }
    }

    private static void AppendReduction(StringBuilder sb, SessionLogEntry entry)
    {
        sb.Append("\n## reduction ").Append(entry.ReductionId ?? entry.Id).Append(" [").Append(entry.Kind ?? "shake").Append("]\n");
        if (entry.TargetEventIds is { Count: > 0 })
        {
            sb.Append("targets: ").Append(string.Join(", ", entry.TargetEventIds)).Append('\n');
        }

        if (entry.TokensBefore is not null || entry.TokensAfter is not null)
        {
            sb.Append("tokensBefore=").Append((entry.TokensBefore ?? 0).ToString(CultureInfo.InvariantCulture))
                .Append(" tokensAfter=").Append((entry.TokensAfter ?? 0).ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        if (!string.IsNullOrEmpty(entry.ReplacementText))
        {
            AppendText(sb, entry.ReplacementText);
        }
    }

    private static void AppendUsage(StringBuilder sb, SessionUsage? usage)
    {
        if (usage is null)
        {
            return;
        }

        if (usage.Input == 0 && usage.Output == 0 && usage.CacheRead == 0 && usage.CacheWrite == 0 && usage.TotalTokens == 0)
        {
            return;
        }

        sb.Append("usage: input=").Append(usage.Input.ToString(CultureInfo.InvariantCulture))
            .Append(" output=").Append(usage.Output.ToString(CultureInfo.InvariantCulture))
            .Append(" cacheRead=").Append(usage.CacheRead.ToString(CultureInfo.InvariantCulture))
            .Append(" cacheWrite=").Append(usage.CacheWrite.ToString(CultureInfo.InvariantCulture))
            .Append(" total=").Append(usage.TotalTokens.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
    }

    private static void AppendText(StringBuilder sb, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        sb.Append(text);
        if (text[^1] != '\n')
        {
            sb.Append('\n');
        }
    }

    private static string ArgumentsJson(JsonElement? arguments)
    {
        if (arguments is not { } element)
        {
            return "{}";
        }

        return element.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "{}",
            JsonValueKind.String => string.IsNullOrEmpty(element.GetString()) ? "{}" : element.GetString()!,
            _ => element.GetRawText(),
        };
    }
}
