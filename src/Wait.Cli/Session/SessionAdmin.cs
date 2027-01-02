using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;

namespace Wait.Cli.Session;

public sealed record SessionInfo(
    string Id,
    string? Title,
    string Cwd,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Model,
    int MessageCount,
    long SizeBytes,
    bool Locked,
    string FilePath,
    string Directory,
    ToolCallStats ToolCalls);

public sealed record SessionOperationResult(bool Success, int ExitCode, string Message);

public sealed record SessionShowData(
    SessionHeader Header,
    int MessageCount,
    long SizeBytes,
    bool Locked,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SessionLogEntry> Entries,
    ToolCallStats ToolCalls);

public sealed record SessionExportData(
    SessionHeader Header,
    IReadOnlyList<SessionLogEntry> Messages,
    IReadOnlyList<SessionLogEntry> Compactions,
    IReadOnlyList<SessionLogEntry> Reductions,
    IReadOnlyList<string> Warnings);

public sealed record SessionPruneOptions(
    string RootDir,
    bool DryRun = false,
    bool Yes = false,
    int RetentionDays = 0,
    int MaxPerDirectory = 0,
    long MaxTotalMB = 0,
    int TrashRetentionDays = 7,
    Func<int, bool>? Confirm = null,
    DateTimeOffset? Now = null);

public sealed record SessionPruneAction(string Kind, string Target, string Reason, long SizeBytes, string Path);

public sealed record SessionPruneResult(
    bool DryRun,
    int ExitCode,
    string? Error,
    long FreedBytes,
    IReadOnlyList<SessionPruneAction> Actions,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Logical bytes moved into .trash (not physically freed yet).</summary>
    public long TrashedBytes { get; init; }
}

public sealed record SessionCheckIssue(string SessionId, string File, int? Line, string Message);

public sealed record SessionCheckResult(
    bool Ok,
    int Sessions,
    IReadOnlyList<SessionCheckIssue> Issues,
    IReadOnlyList<string> Fixed)
{
    /// <summary>Descriptions of append-only repairs applied by <c>check --fix</c> (repaired turns, stale locks).</summary>
    public IReadOnlyList<string> Repaired { get; init; } = [];
}

public sealed record SessionSearchHit(
    string Id,
    string? Title,
    string Cwd,
    DateTimeOffset UpdatedAt,
    string Snippet,
    int MatchCount);

public sealed record SessionSearchResult(IReadOnlyList<SessionSearchHit> Hits, IReadOnlyList<string> Warnings);

/// <summary>
/// Session management business logic (no ACP dependency): read-only listing/show/export,
/// rename/remove, retention prune (soft delete to .trash), integrity check (--fix to .corrupt)
/// and full-text search. CLI parsing/formatting lives in <see cref="Wait.Cli.Cli.SessionCommand"/>.
/// </summary>
public static partial class SessionAdmin
{
    public const int MaxTitleLength = 200;

    private const string TrashDirectoryName = ".trash";
    private const string CorruptDirectoryName = ".corrupt";
    private const string MetaFileName = "meta.json";
    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private static readonly TimeSpan OrphanAge = TimeSpan.FromDays(1);

    private static readonly HashSet<string> ValidV2EntryTypes = new(StringComparer.Ordinal)
    {
        SessionEventTypes.Message,
        SessionEventTypes.Reduction,
        SessionEventTypes.Compaction,
        SessionEventTypes.ModelChange,
        SessionEventTypes.TitleChange,
        SessionEventTypes.ModelUsage,
        SessionEventTypes.ToolExecutionStart,
        SessionEventTypes.SessionExit,
    };

    private static readonly HashSet<string> ValidRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "user",
        "assistant",
        "toolResult",
    };

    public static bool HasPruneLimits(SessionsConfig config) =>
        config.RetentionDays > 0 || config.MaxPerDirectory > 0 || config.MaxTotalMB > 0;

    // ---------------------------------------------------------------- read-only listing

    public static IReadOnlyList<SessionInfo> List(string rootDir, string? cwdFilter = null, int? limit = null)
    {
        var root = SafeFullPath(rootDir);
        if (root is null)
        {
            return [];
        }

        var normalizedCwd = string.IsNullOrWhiteSpace(cwdFilter) ? null : NormalizePath(cwdFilter);
        var items = new List<SessionInfo>();
        foreach (var file in SessionStore.EnumerateSessionFiles(root))
        {
            var info = DescribeFile(root, file);
            if (info is null)
            {
                continue;
            }

            if (normalizedCwd is not null && !PathEquals(info.Cwd, normalizedCwd))
            {
                continue;
            }

            items.Add(info);
        }

        items.Sort(static (a, b) =>
        {
            var byUpdated = b.UpdatedAt.CompareTo(a.UpdatedAt);
            return byUpdated != 0 ? byUpdated : string.CompareOrdinal(a.Id, b.Id);
        });

        if (limit is > 0 && items.Count > limit.Value)
        {
            items.RemoveRange(limit.Value, items.Count - limit.Value);
        }

        return items;
    }

    public static SessionInfo? Describe(string rootDir, string sessionId)
    {
        var root = SafeFullPath(rootDir);
        if (root is null)
        {
            return null;
        }

        var file = SessionStore.FindSessionFile(root, sessionId);
        return file is null ? null : DescribeFile(root, file);
    }

    public static SessionShowData CreateShowData(string rootDir, SessionStore store, int? limit = null)
    {
        var root = SafeFullPath(rootDir);
        var id = store.SessionId;
        long size = 0;
        try
        {
            size = new FileInfo(store.FilePath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var locked = root is not null && SessionLock.IsLocked(root, id);
        var messageCount = 0;
        foreach (var entry in store.Entries)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                messageCount++;
            }
        }

        var entries = FilterEntries(store.Entries, limit);
        return new SessionShowData(
            store.Header,
            messageCount,
            size,
            locked,
            [.. store.LoadWarnings],
            [.. entries],
            CountToolCalls(store.Entries));
    }

    /// <summary>
    /// Counts model-issued tool calls (assistant <c>toolCall</c> content parts) across the given
    /// entries, aggregated by tool name and by ACP kind.
    /// </summary>
    public static ToolCallStats CountToolCalls(IReadOnlyList<SessionLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Dictionary<string, int>? counts = null;
        foreach (var entry in entries)
        {
            if (entry.Type != SessionEventTypes.Message
                || entry.Content is null
                || !string.Equals(entry.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var part in entry.Content)
            {
                if (!string.Equals(part.Type, "toolCall", StringComparison.Ordinal))
                {
                    continue;
                }

                var name = string.IsNullOrEmpty(part.Name) ? ToolCallStats.UnknownToolName : part.Name;
                counts ??= new Dictionary<string, int>(StringComparer.Ordinal);
                counts[name] = counts.TryGetValue(name, out var count) ? count + 1 : 1;
            }
        }

        return counts is null ? ToolCallStats.Empty : ToolCallStats.FromToolCounts(counts);
    }

    public static SessionExportData CreateExportData(SessionStore store)
    {
        var messages = new List<SessionLogEntry>();
        var compactions = new List<SessionLogEntry>();
        var reductions = new List<SessionLogEntry>();
        foreach (var entry in store.Entries)
        {
            switch (entry.Type)
            {
                case SessionEventTypes.Message:
                    messages.Add(entry);
                    break;
                case SessionEventTypes.Compaction:
                    compactions.Add(entry);
                    break;
                case SessionEventTypes.Reduction:
                    reductions.Add(entry);
                    break;
            }
        }

        return new SessionExportData(store.Header, messages, compactions, reductions, [.. store.LoadWarnings]);
    }

    /// <summary>Keeps all non-message entries plus only the last N message entries (all when limit is null).</summary>
    public static IReadOnlyList<SessionLogEntry> FilterEntries(IReadOnlyList<SessionLogEntry> entries, int? limit)
    {
        if (limit is null || limit.Value <= 0)
        {
            return entries;
        }

        var totalMessages = 0;
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                totalMessages++;
            }
        }

        if (totalMessages <= limit.Value)
        {
            return entries;
        }

        var skip = totalMessages - limit.Value;
        var result = new List<SessionLogEntry>(entries.Count);
        var seenMessages = 0;
        foreach (var entry in entries)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                seenMessages++;
                if (seenMessages <= skip)
                {
                    continue;
                }
            }

            result.Add(entry);
        }

        return result;
    }

    // ---------------------------------------------------------------- human rendering

    public static string RenderShow(SessionStore store, int? limit = null, DateTimeOffset? updatedAt = null, bool? locked = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var header = store.Header;
        var sb = new StringBuilder(1024);
        sb.Append("Session: ").Append(header.Id).Append('\n');
        sb.Append("Title: ").Append(string.IsNullOrEmpty(header.Title) ? "(untitled)" : header.Title).Append('\n');
        sb.Append("Cwd: ").Append(header.Cwd).Append('\n');
        sb.Append("Created: ").Append(SessionSelector.FormatTimestamp(header.Timestamp)).Append('\n');
        if (updatedAt is { } updated && updated.ToUnixTimeMilliseconds() > 0)
        {
            sb.Append("Updated: ").Append(updated.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append("Model: ").Append(header.Model ?? string.Empty).Append('\n');
        sb.Append("Version: ").Append(header.Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (header.TitleSource is not null)
        {
            sb.Append("TitleSource: ").Append(header.TitleSource).Append('\n');
        }

        if (locked is { } isLocked)
        {
            sb.Append("Locked: ").Append(isLocked ? "true" : "false").Append('\n');
        }

        var totalMessages = 0;
        foreach (var entry in store.Entries)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                totalMessages++;
            }
        }

        var shownMessages = 0;
        var selected = FilterEntries(store.Entries, limit);
        foreach (var entry in selected)
        {
            if (entry.Type == SessionEventTypes.Message)
            {
                shownMessages++;
            }
        }

        sb.Append("Messages: ").Append(totalMessages.ToString(CultureInfo.InvariantCulture));
        if (limit is > 0 && shownMessages < totalMessages)
        {
            sb.Append(" (showing last ").Append(shownMessages.ToString(CultureInfo.InvariantCulture)).Append(')');
        }

        sb.Append('\n');
        sb.Append("Entries: ").Append(store.Entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        var toolCalls = CountToolCalls(store.Entries);
        sb.Append("ToolCalls: ").Append(toolCalls.Total.ToString(CultureInfo.InvariantCulture));
        if (toolCalls.Total > 0)
        {
            sb.Append(" (").Append(FormatToolCallCounts(toolCalls.ByTool)).Append(')');
        }

        sb.Append('\n');
        if (toolCalls.ByKind.Count > 0)
        {
            sb.Append("ToolKinds: ").Append(FormatToolCallCounts(toolCalls.ByKind)).Append('\n');
        }
        if (store.LoadWarnings.Count > 0)
        {
            sb.Append("Warnings: ").Append(store.LoadWarnings.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var warning in store.LoadWarnings)
            {
                sb.Append("  ! ").Append(warning).Append('\n');
            }
        }

        SessionSelector.RenderEntries(sb, selected);
        return sb.ToString();
    }

    private static string FormatToolCallCounts(IReadOnlyList<ToolCallCount> counts)
    {
        var sb = new StringBuilder(counts.Count * 12);
        for (var i = 0; i < counts.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(counts[i].Name).Append(' ').Append(counts[i].Count.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public static string RenderMarkdown(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var header = store.Header;
        var sb = new StringBuilder(1024);
        sb.Append("# ").Append(string.IsNullOrEmpty(header.Title) ? header.Id : header.Title).Append('\n').Append('\n');
        sb.Append("- **Session**: `").Append(header.Id).Append("`\n");
        sb.Append("- **Cwd**: `").Append(header.Cwd).Append("`\n");
        sb.Append("- **Created**: ").Append(SessionSelector.FormatTimestamp(header.Timestamp)).Append('\n');
        sb.Append("- **Model**: ").Append(header.Model ?? string.Empty).Append('\n');
        if (store.LoadWarnings.Count > 0)
        {
            sb.Append("- **Warnings**: ").Append(store.LoadWarnings.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append('\n');
        var messageNumber = 0;
        foreach (var entry in store.Entries)
        {
            switch (entry.Type)
            {
                case SessionEventTypes.Message:
                    messageNumber++;
                    AppendMarkdownMessage(sb, entry, messageNumber);
                    break;
                case SessionEventTypes.Compaction:
                    sb.Append("## Compaction (`").Append(entry.Method ?? "manual").Append("`)\n\n");
                    AppendMarkdownText(sb, entry.Summary);
                    sb.Append('\n');
                    if (!string.IsNullOrWhiteSpace(entry.Notes))
                    {
                        sb.Append("### Notes for next steps\n\n");
                        AppendMarkdownText(sb, entry.Notes);
                        sb.Append('\n');
                    }

                    break;
                case SessionEventTypes.Reduction:
                    sb.Append("## Reduction `").Append(entry.Kind ?? "shake").Append("`\n\n");
                    if (!string.IsNullOrEmpty(entry.ReplacementText))
                    {
                        AppendMarkdownText(sb, entry.ReplacementText);
                        sb.Append('\n');
                    }
                    else
                    {
                        sb.Append("(targets: ").Append(string.Join(", ", entry.TargetEventIds ?? [])).Append(")\n\n");
                    }

                    break;
                case SessionEventTypes.TitleChange:
                    sb.Append("> title changed to: ").Append(entry.Title ?? string.Empty)
                        .Append(" [").Append(entry.Source ?? "auto").Append("]\n\n");
                    break;
                case SessionEventTypes.ModelChange:
                    sb.Append("> model changed to: ").Append(entry.Model ?? string.Empty);
                    if (!string.IsNullOrEmpty(entry.Effort))
                    {
                        sb.Append(" (").Append(entry.Effort).Append(')');
                    }

                    sb.Append("\n\n");
                    break;
                case SessionEventTypes.ModelUsage:
                    sb.Append("> model usage: ").Append(entry.Purpose ?? string.Empty).Append(' ')
                        .Append(entry.Model ?? string.Empty).Append(" (").Append(entry.DurationMs ?? 0).Append(" ms)\n\n");
                    break;
            }
        }

        return sb.ToString();
    }

    private static void AppendMarkdownMessage(StringBuilder sb, SessionLogEntry entry, int messageNumber)
    {
        var role = string.IsNullOrEmpty(entry.Role) ? "unknown" : entry.Role;
        var label = role switch
        {
            "user" => "User",
            "assistant" => "Assistant",
            "toolResult" => "Tool result",
            _ => role,
        };

        sb.Append("## ").Append(label).Append(" (message ").Append(messageNumber.ToString(CultureInfo.InvariantCulture)).Append(")\n\n");
        if (string.Equals(role, "toolResult", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("- tool: `").Append(entry.ToolName ?? string.Empty).Append("` call: `")
                .Append(entry.ToolCallId ?? string.Empty).Append("` error: ")
                .Append(entry.IsError == true ? "true" : "false").Append('\n');
        }
        else if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(entry.Model))
            {
                sb.Append("- model: `").Append(entry.Model).Append("`\n");
            }

            if (!string.IsNullOrEmpty(entry.StopReason))
            {
                sb.Append("- stopReason: `").Append(entry.StopReason).Append("`\n");
            }

            if (entry.Usage is { } usage)
            {
                sb.Append("- usage: input=").Append(usage.Input).Append(" output=").Append(usage.Output)
                    .Append(" cacheRead=").Append(usage.CacheRead).Append(" total=").Append(usage.TotalTokens).Append('\n');
            }
        }

        sb.Append('\n');
        if (entry.Content is null)
        {
            return;
        }

        foreach (var part in entry.Content)
        {
            switch (part.Type)
            {
                case "text":
                    AppendMarkdownText(sb, part.Text);
                    sb.Append('\n');
                    break;
                case "thinking":
                    if (!string.IsNullOrEmpty(part.Thinking))
                    {
                        sb.Append("_thinking:_\n\n").Append(part.Thinking).Append("\n\n");
                    }
                    else if (!string.IsNullOrEmpty(part.Encrypted))
                    {
                        sb.Append("_thinking (encrypted)_\n\n");
                    }

                    break;
                case "toolCall":
                    sb.Append("- toolCall `").Append(part.Name ?? string.Empty).Append("` (`")
                        .Append(part.Id ?? string.Empty).Append("`): `").Append(ArgumentsJson(part.Arguments)).Append("`\n");
                    break;
                case "image":
                    sb.Append("- [image ").Append(part.MimeType ?? "image/png").Append(' ')
                        .Append(part.Bytes ?? 0).Append(" bytes blob=").Append(part.Blob ?? string.Empty).Append("]\n");
                    break;
                default:
                    sb.Append("- [").Append(part.Type).Append("]\n");
                    break;
            }
        }
    }

    private static void AppendMarkdownText(StringBuilder sb, string? text)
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

    // ---------------------------------------------------------------- rename / remove

    public static SessionOperationResult Rename(string rootDir, string sessionId, string? title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new SessionOperationResult(false, 1, "Title must not be empty.");
        }

        if (trimmed.Length > MaxTitleLength)
        {
            return new SessionOperationResult(false, 1, $"Title exceeds {MaxTitleLength} characters.");
        }

        var root = SafeFullPath(rootDir);
        if (root is null)
        {
            return new SessionOperationResult(false, 1, $"Session not found: {sessionId}");
        }

        var file = SessionStore.FindSessionFile(root, sessionId);
        if (file is null)
        {
            return new SessionOperationResult(false, 1, $"Session not found: {sessionId}");
        }

        var canonicalId = Path.GetFileNameWithoutExtension(file);
        if (!SessionLock.TryAcquire(canonicalId, root, out var sessionLock) || sessionLock is null)
        {
            var lockStatus = SessionLock.Inspect(root, canonicalId);
            return new SessionOperationResult(
                false,
                1,
                $"Session is busy (locked by pid {lockStatus.Holder?.Pid.ToString(CultureInfo.InvariantCulture) ?? "?"}): {canonicalId}");
        }

        try
        {
            try
            {
                using var store = SessionStore.OpenPath(file);
                store.AppendTitleChange(trimmed, "manual");
                return new SessionOperationResult(true, 0, $"Renamed session {canonicalId} to '{trimmed}'.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SessionOperationResult(false, 1, $"Failed to rename session {canonicalId}: {ex.Message}");
            }
        }
        finally
        {
            sessionLock.Release();
        }
    }

    public static SessionOperationResult Remove(
        string rootDir,
        string sessionId,
        bool purge = false,
        bool yes = false,
        Func<string, bool>? confirm = null,
        DateTimeOffset? now = null)
    {
        var root = SafeFullPath(rootDir);
        if (root is null)
        {
            return new SessionOperationResult(false, 1, $"Session not found: {sessionId}");
        }

        var file = SessionStore.FindSessionFile(root, sessionId);
        if (file is null)
        {
            return new SessionOperationResult(false, 1, $"Session not found: {sessionId}");
        }

        var canonicalId = Path.GetFileNameWithoutExtension(file);
        if (!SessionLock.TryAcquire(canonicalId, root, out var sessionLock) || sessionLock is null)
        {
            var lockStatus = SessionLock.Inspect(root, canonicalId);
            return new SessionOperationResult(
                false,
                1,
                $"Session is busy (locked by pid {lockStatus.Holder?.Pid.ToString(CultureInfo.InvariantCulture) ?? "?"}): {canonicalId}");
        }

        try
        {
            if (!yes)
            {
                var prompt = purge
                    ? $"Permanently delete session {canonicalId}?"
                    : $"Move session {canonicalId} to trash?";
                if (confirm is null)
                {
                    return new SessionOperationResult(false, 2, $"Refusing to remove session {canonicalId} without --yes ({prompt})");
                }

                if (!confirm(prompt))
                {
                    return new SessionOperationResult(false, 1, "Aborted.");
                }
            }

            try
            {
                long size;
                try
                {
                    size = new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    size = 0;
                }

                if (purge)
                {
                    File.Delete(file);
                    return new SessionOperationResult(
                        true,
                        0,
                        $"Permanently deleted session {canonicalId} ({size.ToString(CultureInfo.InvariantCulture)} bytes).");
                }

                var (trashFile, _) = MoveToTrash(root, file, canonicalId, size, now ?? DateTimeOffset.UtcNow);
                return new SessionOperationResult(
                    true,
                    0,
                    $"Moved session {canonicalId} to trash: {trashFile}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SessionOperationResult(false, 1, $"Failed to remove session {canonicalId}: {ex.Message}");
            }
        }
        finally
        {
            sessionLock.Release();
        }
    }

    // ---------------------------------------------------------------- helpers

    private static SessionInfo? DescribeFile(string root, string file)
    {
        string id;
        long size;
        DateTimeOffset updated;
        try
        {
            id = Path.GetFileNameWithoutExtension(file);
            size = new FileInfo(file).Length;
            updated = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!SessionFileScan.TryReadSummary(file, out var summary))
        {
            return null;
        }

        var created = summary.Timestamp > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(summary.Timestamp)
            : updated;
        var directory = Path.GetDirectoryName(file) ?? root;
        return new SessionInfo(
            id,
            summary.Title,
            summary.Cwd,
            created,
            updated,
            summary.Model,
            summary.MessageCount,
            size,
            SessionLock.IsLocked(root, id),
            file,
            directory,
            summary.ToolCalls ?? ToolCallStats.Empty);
    }

    private static (string TrashFile, string TrashDir) MoveToTrash(
        string root,
        string file,
        string id,
        long size,
        DateTimeOffset now)
    {
        var trashRoot = Path.Combine(root, TrashDirectoryName);
        Directory.CreateDirectory(trashRoot);
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var targetDir = Path.Combine(trashRoot, $"{id}-{stamp}");
        if (Directory.Exists(targetDir))
        {
            targetDir = Path.Combine(trashRoot, $"{id}-{stamp}-{Guid.NewGuid().ToString("N")[..8]}");
        }

        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, Path.GetFileName(file));
        File.Move(file, targetFile);
        var deletedAt = now.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture);
        WriteMetaJson(
            Path.Combine(targetDir, MetaFileName),
            writer =>
            {
                writer.WriteString("id", id);
                writer.WriteString("originalPath", file);
                writer.WriteString("deletedAt", deletedAt);
                writer.WriteNumber("sizeBytes", size);
            });
        return (targetFile, targetDir);
    }

    private static void MoveToCorrupt(string root, string id, string file, DateTimeOffset now)
    {
        var corruptRoot = Path.Combine(root, CorruptDirectoryName);
        Directory.CreateDirectory(corruptRoot);
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var targetDir = Path.Combine(corruptRoot, $"{id}-{stamp}");
        if (Directory.Exists(targetDir))
        {
            targetDir = Path.Combine(corruptRoot, $"{id}-{stamp}-{Guid.NewGuid().ToString("N")[..8]}");
        }

        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, Path.GetFileName(file));
        long size = 0;
        try
        {
            size = new FileInfo(file).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        File.Move(file, targetFile);
        SessionLock.Remove(root, id);
        WriteMetaJson(
            Path.Combine(targetDir, MetaFileName),
            writer =>
            {
                writer.WriteString("id", id);
                writer.WriteString("originalPath", file);
                writer.WriteString("movedAt", now.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture));
                writer.WriteNumber("sizeBytes", size);
            });
    }

    private static void WriteMetaJson(string path, Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(160);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        File.WriteAllBytes(path, buffer.WrittenSpan.ToArray());
    }

    private static string? SafeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return path;
        }
    }

    private static bool PathEquals(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            NormalizePath(left),
            NormalizePath(right),
            comparison);
    }
}
