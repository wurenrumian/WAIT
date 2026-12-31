using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;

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
    string Directory);

public sealed record SessionOperationResult(bool Success, int ExitCode, string Message);

public sealed record SessionShowData(
    SessionHeader Header,
    int MessageCount,
    long SizeBytes,
    bool Locked,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SessionLogEntry> Entries);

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
    IReadOnlyList<string> Warnings);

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
public static class SessionAdmin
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
            [.. entries]);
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

    // ---------------------------------------------------------------- prune

    public static SessionPruneResult Prune(SessionPruneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var warnings = new List<string>();
        var actions = new List<SessionPruneAction>();
        var root = SafeFullPath(options.RootDir);
        if (root is null)
        {
            return new SessionPruneResult(options.DryRun, 1, $"Invalid session root: {options.RootDir}", 0, actions, warnings);
        }

        if (!Directory.Exists(root))
        {
            return new SessionPruneResult(options.DryRun, 0, null, 0, actions, warnings);
        }

        var now = options.Now ?? DateTimeOffset.UtcNow;

        if (!options.DryRun)
        {
            RemoveStaleLocks(root);
        }

        // 1. Scan sessions (skip unreadable files; locked sessions are protected).
        var sessions = new List<SessionInfo>();
        var lockedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in SessionStore.EnumerateSessionFiles(root))
        {
            var info = DescribeFile(root, file);
            if (info is null)
            {
                warnings.Add($"skipped unreadable session file: {file}");
                continue;
            }

            sessions.Add(info);
            if (info.Locked)
            {
                lockedIds.Add(info.Id);
            }
        }

        var marked = new Dictionary<string, string>(StringComparer.Ordinal);
        var markedByPath = new Dictionary<string, string>(StringComparer.Ordinal);

        // 2. retentionDays: sessions older than cutoff.
        if (options.RetentionDays > 0)
        {
            var cutoff = now - TimeSpan.FromDays(options.RetentionDays);
            foreach (var info in sessions)
            {
                if (!info.Locked && info.UpdatedAt < cutoff && marked.TryAdd(info.Id, "retention"))
                {
                    markedByPath[info.FilePath] = info.Id;
                }
            }
        }

        // 3. maxPerDirectory: newest N per cwd directory (locked sessions still occupy a slot).
        if (options.MaxPerDirectory > 0)
        {
            var groups = new Dictionary<string, List<SessionInfo>>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var info in sessions)
            {
                var key = string.IsNullOrEmpty(info.Cwd) ? info.Directory : info.Cwd;
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }

                list.Add(info);
            }

            foreach (var group in groups.Values)
            {
                group.Sort(static (a, b) =>
                {
                    var byUpdated = b.UpdatedAt.CompareTo(a.UpdatedAt);
                    return byUpdated != 0 ? byUpdated : string.CompareOrdinal(a.Id, b.Id);
                });
                for (var i = options.MaxPerDirectory; i < group.Count; i++)
                {
                    var info = group[i];
                    if (!info.Locked && marked.TryAdd(info.Id, "maxPerDirectory"))
                    {
                        markedByPath[info.FilePath] = info.Id;
                    }
                }
            }
        }

        // 4. maxTotalMB: delete oldest (non-locked) until total size fits.
        if (options.MaxTotalMB > 0)
        {
            var limitBytes = options.MaxTotalMB * 1024L * 1024L;
            long total = 0;
            foreach (var info in sessions)
            {
                if (!marked.ContainsKey(info.Id))
                {
                    total += info.SizeBytes;
                }
            }

            var byOldest = new List<SessionInfo>(sessions);
            byOldest.Sort(static (a, b) =>
            {
                var byUpdated = a.UpdatedAt.CompareTo(b.UpdatedAt);
                return byUpdated != 0 ? byUpdated : string.CompareOrdinal(a.Id, b.Id);
            });
            foreach (var info in byOldest)
            {
                if (total <= limitBytes)
                {
                    break;
                }

                if (info.Locked || marked.ContainsKey(info.Id))
                {
                    continue;
                }

                if (marked.TryAdd(info.Id, "maxTotal"))
                {
                    markedByPath[info.FilePath] = info.Id;
                    total -= info.SizeBytes;
                }
            }
        }

        foreach (var info in sessions)
        {
            if (marked.TryGetValue(info.Id, out var reason))
            {
                actions.Add(new SessionPruneAction("session", info.Id, reason, info.SizeBytes, info.FilePath));
            }
        }

        // 5. trash retention: permanently remove old .trash entries.
        var trashRoot = Path.Combine(root, TrashDirectoryName);
        var trashDays = Math.Max(1, options.TrashRetentionDays);
        if (Directory.Exists(trashRoot))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(trashRoot))
                {
                    var deletedAt = ReadTrashDeletedAt(dir);
                    if (now - deletedAt > TimeSpan.FromDays(trashDays))
                    {
                        actions.Add(new SessionPruneAction("trash", Path.GetFileName(dir), "trashRetention", GetDirectorySize(dir), dir));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"trash scan failed: {ex.Message}");
            }
        }

        // 6. orphan blobs and logs (age > 1 day; not referenced by any remaining session).
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (Path.GetFileName(dir).StartsWith('.'))
                {
                    continue;
                }

                CollectOrphans(dir, markedByPath, now, actions, warnings);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"orphan scan failed: {ex.Message}");
        }

        if (options.DryRun)
        {
            return new SessionPruneResult(true, 0, null, actions.Sum(a => a.SizeBytes), actions, warnings);
        }

        if (actions.Count == 0)
        {
            return new SessionPruneResult(false, 0, null, 0, actions, warnings);
        }

        if (!options.Yes)
        {
            if (options.Confirm is null)
            {
                return new SessionPruneResult(
                    false,
                    2,
                    $"Refusing to prune {actions.Count} item(s) without --yes",
                    0,
                    actions,
                    warnings);
            }

            if (!options.Confirm(actions.Count))
            {
                return new SessionPruneResult(false, 1, "Aborted.", 0, actions, warnings);
            }
        }

        long freed = 0;
        var executed = new List<SessionPruneAction>(actions.Count);
        foreach (var action in actions)
        {
            try
            {
                switch (action.Kind)
                {
                    case "session":
                    {
                        if (!File.Exists(action.Path))
                        {
                            break;
                        }

                        if (!SessionLock.TryAcquire(action.Target, root, out var sessionLock) || sessionLock is null)
                        {
                            warnings.Add($"skipped busy session during prune: {action.Target}");
                            break;
                        }

                        try
                        {
                            if (!File.Exists(action.Path))
                            {
                                break;
                            }

                            MoveToTrash(root, action.Path, action.Target, action.SizeBytes, now);
                            executed.Add(action);
                            freed += action.SizeBytes;
                        }
                        finally
                        {
                            sessionLock.Release();
                        }

                        break;
                    }
                    case "trash":
                    {
                        if (Directory.Exists(action.Path))
                        {
                            Directory.Delete(action.Path, recursive: true);
                            executed.Add(action);
                            freed += action.SizeBytes;
                        }

                        break;
                    }
                    case "blob":
                    case "log":
                    {
                        if (File.Exists(action.Path))
                        {
                            File.Delete(action.Path);
                            executed.Add(action);
                            freed += action.SizeBytes;
                        }

                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"failed to delete {action.Path}: {ex.Message}");
            }
        }

        return new SessionPruneResult(false, 0, null, freed, executed, warnings);
    }

    private static void CollectOrphans(
        string sessionDirectory,
        Dictionary<string, string> markedByPath,
        DateTimeOffset now,
        List<SessionPruneAction> actions,
        List<string> warnings)
    {
        var remainingFiles = new List<string>();
        foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            if (!markedByPath.ContainsKey(file))
            {
                remainingFiles.Add(file);
            }
        }

        var referencedBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingText = new StringBuilder();
        foreach (var file in remainingFiles)
        {
            try
            {
                using var store = SessionStore.OpenPath(file);
                foreach (var entry in store.Entries)
                {
                    if (entry.Content is null)
                    {
                        continue;
                    }

                    foreach (var part in entry.Content)
                    {
                        if (part.Type == "image" && !string.IsNullOrEmpty(part.Blob))
                        {
                            referencedBlobs.Add(part.Blob);
                        }
                    }
                }

                remainingText.Append(File.ReadAllText(file, Encoding.UTF8));
                remainingText.Append('\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"failed to scan {file}: {ex.Message}");
            }
        }

        var blobsDir = Path.Combine(sessionDirectory, "blobs");
        if (Directory.Exists(blobsDir))
        {
            try
            {
                foreach (var blob in Directory.EnumerateFiles(blobsDir))
                {
                    var name = Path.GetFileName(blob);
                    if (referencedBlobs.Contains(name))
                    {
                        continue;
                    }

                    DateTime lastWrite;
                    long size;
                    try
                    {
                        lastWrite = File.GetLastWriteTimeUtc(blob);
                        size = new FileInfo(blob).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (now - new DateTimeOffset(lastWrite, TimeSpan.Zero) > OrphanAge)
                    {
                        actions.Add(new SessionPruneAction("blob", name, "orphanBlob", size, blob));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"blob scan failed in {blobsDir}: {ex.Message}");
            }
        }

        var logsDir = Path.Combine(sessionDirectory, "logs");
        if (Directory.Exists(logsDir))
        {
            var text = remainingText.ToString();
            try
            {
                foreach (var log in Directory.EnumerateFiles(logsDir, "*.log", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(log);
                    if (text.Contains("local://" + name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    DateTime lastWrite;
                    long size;
                    try
                    {
                        lastWrite = File.GetLastWriteTimeUtc(log);
                        size = new FileInfo(log).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (now - new DateTimeOffset(lastWrite, TimeSpan.Zero) > OrphanAge)
                    {
                        actions.Add(new SessionPruneAction("log", name, "orphanLog", size, log));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"log scan failed in {logsDir}: {ex.Message}");
            }
        }
    }

    // ---------------------------------------------------------------- check

    public static SessionCheckResult Check(string rootDir, bool fix = false, DateTimeOffset? now = null)
    {
        var root = SafeFullPath(rootDir);
        var issues = new List<SessionCheckIssue>();
        var fixedFiles = new List<string>();
        var repaired = new List<string>();
        if (root is null || !Directory.Exists(root))
        {
            return new SessionCheckResult(true, 0, issues, fixedFiles);
        }

        CleanStaleLocks(root, fix, issues, repaired);

        var files = SessionStore.EnumerateSessionFiles(root);
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var fileIssues = ValidateSessionFile(id, file);
            if (fileIssues.Count > 0)
            {
                issues.AddRange(fileIssues);
                if (fix)
                {
                    if (!SessionLock.TryAcquire(id, root, out var fixLock) || fixLock is null)
                    {
                        issues.Add(new SessionCheckIssue(
                            id,
                            file,
                            null,
                            "cannot fix corrupt session: session is locked by a live process"));
                        continue;
                    }

                    try
                    {
                        MoveToCorrupt(root, id, file, now ?? DateTimeOffset.UtcNow);
                        fixedFiles.Add(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                    finally
                    {
                        fixLock.Release();
                    }
                }

                continue;
            }

            CheckUnfinishedTurn(root, id, file, fix, issues, repaired);
        }

        return new SessionCheckResult(issues.Count == 0, files.Count, issues, fixedFiles)
        {
            Repaired = repaired,
        };
    }

    private static void CheckUnfinishedTurn(
        string root,
        string sessionId,
        string file,
        bool fix,
        List<SessionCheckIssue> issues,
        List<string> repaired)
    {
        SessionStore store;
        try
        {
            store = SessionStore.OpenPath(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new SessionCheckIssue(sessionId, file, null, $"unreadable session file: {ex.Message}"));
            return;
        }

        using (store)
        {
            var plan = SessionRepair.Analyze(store);
            if (!plan.NeedsRepair)
            {
                foreach (var issue in plan.Issues)
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, null, issue.Message));
                }

                return;
            }

            foreach (var issue in plan.Issues)
            {
                issues.Add(new SessionCheckIssue(sessionId, file, null, issue.Message));
            }

            if (!fix)
            {
                return;
            }

            if (!SessionLock.TryAcquire(sessionId, root, out var repairLock) || repairLock is null)
            {
                issues.Add(new SessionCheckIssue(
                    sessionId,
                    file,
                    null,
                    "cannot repair unfinished turn: session is locked by a live process"));
                return;
            }

            try
            {
                var result = SessionRepair.RepairIfNeeded(store);
                if (!result.Repaired)
                {
                    return;
                }

                foreach (var action in result.Actions)
                {
                    repaired.Add($"{sessionId}: {action}");
                    issues.Add(new SessionCheckIssue(sessionId, file, null, $"repaired: {action}"));
                }
            }
            finally
            {
                repairLock.Release();
            }
        }
    }

    private static void CleanStaleLocks(
        string root,
        bool fix,
        List<SessionCheckIssue> issues,
        List<string> repaired)
    {
        var locksDir = Path.Combine(root, ".locks");
        if (!Directory.Exists(locksDir))
        {
            return;
        }

        List<string> lockFiles;
        try
        {
            lockFiles = Directory.EnumerateFiles(locksDir, "*.lock", SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var lockPath in lockFiles)
        {
            var id = Path.GetFileNameWithoutExtension(lockPath);
            var validId = SessionStore.IsValidSessionId(id);
            var status = validId
                ? SessionLock.Inspect(root, id)
                : new SessionLockStatus(true, false, true, null, lockPath);
            if (!status.Exists || !status.Stale)
            {
                continue;
            }

            if (fix)
            {
                var removed = validId ? SessionLock.Remove(root, id) : TryDeleteFile(lockPath);
                if (removed)
                {
                    repaired.Add($"removed stale lock: {id}");
                    issues.Add(new SessionCheckIssue(id, lockPath, null, $"repaired: removed stale lock for {id}"));
                    continue;
                }
            }

            issues.Add(new SessionCheckIssue(id, lockPath, null, $"stale lock file: {lockPath}"));
        }
    }

    private static void RemoveStaleLocks(string root)
    {
        var locksDir = Path.Combine(root, ".locks");
        if (!Directory.Exists(locksDir))
        {
            return;
        }

        try
        {
            foreach (var lockPath in Directory.EnumerateFiles(locksDir, "*.lock", SearchOption.TopDirectoryOnly))
            {
                var id = Path.GetFileNameWithoutExtension(lockPath);
                if (!SessionStore.IsValidSessionId(id))
                {
                    TryDeleteFile(lockPath);
                    continue;
                }

                var status = SessionLock.Inspect(root, id);
                if (status.Exists && status.Stale)
                {
                    SessionLock.Remove(root, id);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static List<SessionCheckIssue> ValidateSessionFile(string sessionId, string file)
    {
        var issues = new List<SessionCheckIssue>();
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new SessionCheckIssue(sessionId, file, null, $"unreadable session file: {ex.Message}"));
            return issues;
        }

        var headerSeen = false;
        var entryCount = 0;
        string? lastEntryId = null;
        var nonEmptyLines = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                continue;
            }

            var lineNo = index + 1;
            nonEmptyLines++;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException ex)
            {
                issues.Add(new SessionCheckIssue(sessionId, file, lineNo, $"invalid JSON: {ex.Message}"));
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "line is not a JSON object"));
                    continue;
                }

                if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "missing string 'type'"));
                    continue;
                }

                var type = typeProp.GetString() ?? string.Empty;
                if (!headerSeen)
                {
                    if (type != SessionEventTypes.Session)
                    {
                        issues.Add(new SessionCheckIssue(
                            sessionId,
                            file,
                            lineNo,
                            $"missing session header (first line type '{type}')"));
                        headerSeen = true;
                        continue;
                    }

                    headerSeen = true;
                    if (!root.TryGetProperty("version", out var versionProp)
                        || versionProp.ValueKind != JsonValueKind.Number
                        || !versionProp.TryGetInt32(out var version)
                        || version != 2)
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "header version must be 2"));
                    }

                    if (!root.TryGetProperty("id", out var idProp)
                        || idProp.ValueKind != JsonValueKind.String
                        || string.IsNullOrEmpty(idProp.GetString()))
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "header id is empty"));
                    }
                    else if (!string.Equals(idProp.GetString(), sessionId, StringComparison.Ordinal))
                    {
                        issues.Add(new SessionCheckIssue(
                            sessionId,
                            file,
                            lineNo,
                            $"header id '{idProp.GetString()}' does not match file name '{sessionId}'"));
                    }

                    if (!root.TryGetProperty("cwd", out var cwdProp) || cwdProp.ValueKind != JsonValueKind.String)
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "header cwd is missing"));
                    }

                    continue;
                }

                if (!ValidV2EntryTypes.Contains(type))
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, lineNo, $"unknown entry type '{type}'"));
                }

                string? entryId = null;
                if (!root.TryGetProperty("id", out var entryIdProp)
                    || entryIdProp.ValueKind != JsonValueKind.String
                    || string.IsNullOrEmpty(entryIdProp.GetString()))
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "entry id is missing"));
                }
                else
                {
                    entryId = entryIdProp.GetString();
                }

                string? parentId = null;
                if (root.TryGetProperty("parentId", out var parentProp) && parentProp.ValueKind == JsonValueKind.String)
                {
                    parentId = parentProp.GetString();
                }

                var expectedParent = entryCount == 0 ? null : lastEntryId;
                if (!string.Equals(parentId, expectedParent, StringComparison.Ordinal))
                {
                    issues.Add(new SessionCheckIssue(
                        sessionId,
                        file,
                        lineNo,
                        $"parentId '{parentId ?? "null"}' does not match previous entry '{expectedParent ?? "null"}'"));
                }

                if (type == SessionEventTypes.Message)
                {
                    if (!root.TryGetProperty("role", out var roleProp) || roleProp.ValueKind != JsonValueKind.String)
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "message role is missing"));
                    }
                    else
                    {
                        var role = roleProp.GetString() ?? string.Empty;
                        if (!ValidRoles.Contains(role))
                        {
                            issues.Add(new SessionCheckIssue(sessionId, file, lineNo, $"invalid message role '{role}'"));
                        }
                    }

                    if (!root.TryGetProperty("content", out var contentProp) || contentProp.ValueKind != JsonValueKind.Array)
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "message content must be an array"));
                    }
                    else
                    {
                        foreach (var part in contentProp.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object
                                || !part.TryGetProperty("type", out var partType)
                                || partType.ValueKind != JsonValueKind.String
                                || string.IsNullOrEmpty(partType.GetString()))
                            {
                                issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "message part is missing 'type'"));
                            }
                        }
                    }
                }
                else if (type == SessionEventTypes.Compaction)
                {
                    if (!root.TryGetProperty("summary", out var summaryProp) || summaryProp.ValueKind != JsonValueKind.String)
                    {
                        issues.Add(new SessionCheckIssue(sessionId, file, lineNo, "compaction summary is missing"));
                    }
                }

                entryCount++;
                lastEntryId = entryId;
            }
        }

        if (nonEmptyLines == 0)
        {
            issues.Add(new SessionCheckIssue(sessionId, file, 1, "session file is empty"));
        }
        else if (!headerSeen)
        {
            issues.Add(new SessionCheckIssue(sessionId, file, 1, "missing session header"));
        }

        return issues;
    }

    // ---------------------------------------------------------------- search

    public static SessionSearchResult Search(string rootDir, string query, int? limit = null, string? cwdFilter = null)
    {
        var hits = new List<SessionSearchHit>();
        var warnings = new List<string>();
        var root = SafeFullPath(rootDir);
        if (root is null || string.IsNullOrEmpty(query) || !Directory.Exists(root))
        {
            return new SessionSearchResult(hits, warnings);
        }

        var max = limit is > 0 ? limit.Value : 20;
        var normalizedCwd = string.IsNullOrWhiteSpace(cwdFilter) ? null : NormalizePath(cwdFilter);
        foreach (var file in SessionStore.EnumerateSessionFiles(root))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            SessionStore store;
            try
            {
                store = SessionStore.OpenPath(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{id}: unreadable session file ({ex.Message})");
                continue;
            }

            using (store)
            {
                if (store.LoadWarnings.Count > 0)
                {
                    foreach (var warning in store.LoadWarnings)
                    {
                        warnings.Add($"{id}: {warning}");
                    }
                }

                if (normalizedCwd is not null && !PathEquals(store.Header.Cwd, normalizedCwd))
                {
                    continue;
                }

                var matches = 0;
                string? snippet = null;
                if (!string.IsNullOrEmpty(store.Header.Title))
                {
                    var idx = store.Header.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        matches++;
                        snippet = MakeSnippet("title: " + store.Header.Title, Math.Min(idx + 7, ("title: " + store.Header.Title).Length));
                    }
                }

                foreach (var entry in store.Entries)
                {
                    if (entry.Type != SessionEventTypes.Message || entry.Content is null)
                    {
                        continue;
                    }

                    foreach (var part in entry.Content)
                    {
                        if (part.Type != "text" || string.IsNullOrEmpty(part.Text))
                        {
                            continue;
                        }

                        var idx = part.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0)
                        {
                            continue;
                        }

                        matches++;
                        snippet ??= MakeSnippet(part.Text, idx);
                    }
                }

                if (matches == 0)
                {
                    continue;
                }

                DateTimeOffset updated;
                try
                {
                    updated = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    updated = DateTimeOffset.FromUnixTimeMilliseconds(store.Header.Timestamp);
                }

                hits.Add(new SessionSearchHit(
                    store.SessionId,
                    store.Header.Title,
                    store.Header.Cwd,
                    updated,
                    snippet ?? string.Empty,
                    matches));
            }
        }

        hits.Sort(static (a, b) =>
        {
            var byUpdated = b.UpdatedAt.CompareTo(a.UpdatedAt);
            return byUpdated != 0 ? byUpdated : string.CompareOrdinal(a.Id, b.Id);
        });
        if (hits.Count > max)
        {
            hits.RemoveRange(max, hits.Count - max);
        }

        return new SessionSearchResult(hits, warnings);
    }

    private static string MakeSnippet(string text, int index)
    {
        const int window = 60;
        const int maxLength = 160;
        var start = Math.Max(0, index - window);
        var length = Math.Min(text.Length - start, Math.Min(maxLength, window * 2 + 24));
        var slice = SessionFormat.SafeSlice(text, start, length);
        var builder = new StringBuilder(slice.Length + 4);
        if (start > 0)
        {
            builder.Append('…');
        }

        var lastWasSpace = false;
        foreach (var ch in slice)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                builder.Append(ch);
                lastWasSpace = false;
            }
        }

        if (start + length < text.Length)
        {
            builder.Append('…');
        }

        return builder.ToString();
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

        SessionStore store;
        try
        {
            store = SessionStore.OpenPath(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        using (store)
        {
            var messageCount = 0;
            foreach (var entry in store.Entries)
            {
                if (entry.Type == SessionEventTypes.Message)
                {
                    messageCount++;
                }
            }

            var created = store.Header.Timestamp > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(store.Header.Timestamp)
                : updated;
            var directory = Path.GetDirectoryName(file) ?? root;
            return new SessionInfo(
                store.SessionId,
                store.Header.Title,
                store.Header.Cwd,
                created,
                updated,
                store.Header.Model,
                messageCount,
                size,
                SessionLock.IsLocked(root, id),
                file,
                directory);
        }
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

    private static DateTimeOffset ReadTrashDeletedAt(string trashDir)
    {
        var metaPath = Path.Combine(trashDir, MetaFileName);
        try
        {
            if (File.Exists(metaPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("deletedAt", out var prop)
                    && prop.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(
                        prop.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var deletedAt))
                {
                    return deletedAt;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        try
        {
            return new DateTimeOffset(Directory.GetLastWriteTimeUtc(trashDir), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static long GetDirectorySize(string dir)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return total;
    }

    private static string? SafeFullPath(string path)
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
