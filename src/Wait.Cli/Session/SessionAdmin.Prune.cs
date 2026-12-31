using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Session;

public static partial class SessionAdmin
{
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
}
