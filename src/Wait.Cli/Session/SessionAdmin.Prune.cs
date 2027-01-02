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

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var trashRoot = Path.Combine(root, TrashDirectoryName);
        var trashDays = Math.Max(1, options.TrashRetentionDays);
        var retainedTrashRefs = new Dictionary<string, List<string>>(pathComparer);
        var trashScanIncomplete = false;

        // 5. trash retention: permanently remove old .trash entries; retained trash logs keep
        // referencing their attachment directory (resolved from meta.json originalPath).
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
                        continue;
                    }

                    string[] trashLogs;
                    try
                    {
                        trashLogs = Directory.GetFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        trashScanIncomplete = true;
                        warnings.Add($"trash scan failed in {dir}: {ex.Message}");
                        continue;
                    }

                    if (trashLogs.Length == 0)
                    {
                        continue;
                    }

                    var originalPath = ReadTrashOriginalPath(dir);
                    var originalDirectory = string.IsNullOrWhiteSpace(originalPath)
                        ? null
                        : SafeFullPath(Path.GetDirectoryName(originalPath));
                    if (originalDirectory is null)
                    {
                        trashScanIncomplete = true;
                        warnings.Add($"trash entry has no usable originalPath in {dir}; attachment cleanup skipped");
                        continue;
                    }

                    if (!retainedTrashRefs.TryGetValue(originalDirectory, out var files))
                    {
                        files = [];
                        retainedTrashRefs[originalDirectory] = files;
                    }

                    files.AddRange(trashLogs);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                trashScanIncomplete = true;
                warnings.Add($"trash scan failed: {ex.Message}");
            }
        }

        // 6. orphan blobs and logs (age > 1 day; not referenced by any remaining or retained-trash
        // session, nor by sessions scheduled for soft deletion in this run).
        if (trashScanIncomplete)
        {
            warnings.Add("skipped attachment cleanup: trash reference scan incomplete");
        }
        else
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    if (Path.GetFileName(dir).StartsWith('.'))
                    {
                        continue;
                    }

                    var fullDir = SafeFullPath(dir);
                    if (fullDir is null)
                    {
                        warnings.Add($"skipped attachment cleanup: invalid session directory {dir}");
                        continue;
                    }

                    var markedInDir = new List<string>();
                    foreach (var info in sessions)
                    {
                        if (!markedByPath.ContainsKey(info.FilePath))
                        {
                            continue;
                        }

                        var infoDir = SafeFullPath(Path.GetDirectoryName(info.FilePath));
                        if (infoDir is not null && pathComparer.Equals(infoDir, fullDir))
                        {
                            markedInDir.Add(info.FilePath);
                        }
                    }

                    retainedTrashRefs.TryGetValue(fullDir, out var trashFiles);
                    CollectOrphans(dir, markedInDir, trashFiles, now, actions, warnings);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"orphan scan failed: {ex.Message}");
            }
        }

        if (options.DryRun)
        {
            var plannedFreed = actions.Where(static a => a.Kind != "session").Sum(static a => a.SizeBytes);
            var plannedTrashed = actions.Where(static a => a.Kind == "session").Sum(static a => a.SizeBytes);
            return new SessionPruneResult(true, 0, null, plannedFreed, actions, warnings)
            {
                TrashedBytes = plannedTrashed,
            };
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
        long trashed = 0;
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
                            trashed += action.SizeBytes;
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
                        if (!File.Exists(action.Path))
                        {
                            break;
                        }

                        // Re-check at execution time: a session may have been moved to trash,
                        // resumed, or written a new reference since the plan was built.
                        if (IsReferencedAtExecution(
                                root,
                                action.Path,
                                action.Kind,
                                action.Target,
                                pathComparer,
                                warnings))
                        {
                            warnings.Add($"skipped deleting {action.Kind} {action.Target}: still referenced or scan incomplete");
                            break;
                        }

                        File.Delete(action.Path);
                        executed.Add(action);
                        freed += action.SizeBytes;

                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"failed to delete {action.Path}: {ex.Message}");
            }
        }

        return new SessionPruneResult(false, 0, null, freed, executed, warnings)
        {
            TrashedBytes = trashed,
        };
    }

    private static void CollectOrphans(
        string sessionDirectory,
        IReadOnlyList<string> markedFiles,
        IReadOnlyList<string>? trashFiles,
        DateTimeOffset now,
        List<SessionPruneAction> actions,
        List<string> warnings)
    {
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var scanFiles = new List<string>();
        var seen = new HashSet<string>(pathComparer);

        void AddScanFile(string path)
        {
            var full = SafeFullPath(path);
            if (full is not null && seen.Add(full))
            {
                scanFiles.Add(full);
            }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(sessionDirectory, "*.jsonl", SearchOption.TopDirectoryOnly))
            {
                AddScanFile(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"skipped attachment cleanup in {sessionDirectory}: session enumeration failed ({ex.Message})");
            return;
        }

        foreach (var file in markedFiles)
        {
            AddScanFile(file);
        }

        if (trashFiles is not null)
        {
            foreach (var file in trashFiles)
            {
                AddScanFile(file);
            }
        }

        var referencedBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedLogs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanIncomplete = false;
        foreach (var file in scanFiles)
        {
            try
            {
                SessionFileScan.ScanReferences(file, referencedBlobs, referencedLogs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scanIncomplete = true;
                warnings.Add($"failed to scan {file}: {ex.Message}");
            }
        }

        if (scanIncomplete)
        {
            warnings.Add($"skipped attachment cleanup in {sessionDirectory}: reference scan incomplete");
            return;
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
            try
            {
                foreach (var log in Directory.EnumerateFiles(logsDir, "*.log", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(log);
                    if (referencedLogs.Contains(name))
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

    private static bool IsReferencedAtExecution(
        string root,
        string actionPath,
        string kind,
        string target,
        StringComparer pathComparer,
        List<string> warnings)
    {
        var attachmentDirectory = SafeFullPath(Path.GetDirectoryName(Path.GetDirectoryName(actionPath) ?? string.Empty));
        if (attachmentDirectory is null)
        {
            return true;
        }

        var scanFiles = new List<string>();
        var seen = new HashSet<string>(pathComparer);
        try
        {
            foreach (var file in Directory.EnumerateFiles(attachmentDirectory, "*.jsonl", SearchOption.TopDirectoryOnly))
            {
                var full = SafeFullPath(file);
                if (full is not null && seen.Add(full))
                {
                    scanFiles.Add(full);
                }
            }

            var trashRoot = Path.Combine(root, TrashDirectoryName);
            if (Directory.Exists(trashRoot))
            {
                foreach (var trashDir in Directory.EnumerateDirectories(trashRoot))
                {
                    var logs = Directory.GetFiles(trashDir, "*.jsonl", SearchOption.TopDirectoryOnly);
                    if (logs.Length == 0)
                    {
                        continue;
                    }

                    var originalPath = ReadTrashOriginalPath(trashDir);
                    var originalDirectory = string.IsNullOrWhiteSpace(originalPath)
                        ? null
                        : SafeFullPath(Path.GetDirectoryName(originalPath));
                    if (originalDirectory is null)
                    {
                        warnings.Add($"cannot verify attachments: trash entry missing originalPath in {trashDir}");
                        return true;
                    }

                    if (!pathComparer.Equals(originalDirectory, attachmentDirectory))
                    {
                        continue;
                    }

                    foreach (var file in logs)
                    {
                        var full = SafeFullPath(file);
                        if (full is not null && seen.Add(full))
                        {
                            scanFiles.Add(full);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"cannot verify attachments in {attachmentDirectory}: {ex.Message}");
            return true;
        }

        var referencedBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedLogs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in scanFiles)
        {
            try
            {
                SessionFileScan.ScanReferences(file, referencedBlobs, referencedLogs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"cannot verify attachments: failed to scan {file}: {ex.Message}");
                return true;
            }
        }

        return kind == "blob" ? referencedBlobs.Contains(target) : referencedLogs.Contains(target);
    }

    private static string? ReadTrashOriginalPath(string trashDir)
    {
        var metaPath = Path.Combine(trashDir, MetaFileName);
        try
        {
            if (!File.Exists(metaPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("originalPath", out var prop)
                   && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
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
