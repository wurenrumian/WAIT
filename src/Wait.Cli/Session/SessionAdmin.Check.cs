using System.Text;
using System.Text.Json;

namespace Wait.Cli.Session;

public static partial class SessionAdmin
{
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
                if (fix)
                {
                    if (!SessionLock.TryAcquire(id, root, out var fixLock) || fixLock is null)
                    {
                        issues.AddRange(fileIssues);
                        issues.Add(new SessionCheckIssue(
                            id,
                            file,
                            null,
                            "cannot fix corrupt session: session is locked by a live process"));
                        continue;
                    }

                    try
                    {
                        // Re-validate under the lock so a concurrent write/repair cannot be
                        // quarantined based on a stale pre-lock scan.
                        var lockedIssues = ValidateSessionFile(id, file);
                        if (lockedIssues.Count == 0)
                        {
                            CheckUnfinishedTurnLocked(id, file, issues, repaired);
                            continue;
                        }

                        issues.AddRange(lockedIssues);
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
                else
                {
                    issues.AddRange(fileIssues);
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
        if (!fix)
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
                var interruptedRuns = SessionRepair.FindInterruptedRunIds(store.SnapshotEntries());
                foreach (var issue in plan.Issues)
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, null, issue.Message));
                }

                if (interruptedRuns.Count > 0)
                {
                    issues.Add(new SessionCheckIssue(
                        sessionId,
                        file,
                        null,
                        $"interrupted subagent run(s) without terminal record: {string.Join(", ", interruptedRuns)}"));
                }
            }

            return;
        }

        // Pre-check read-only so healthy locked sessions do not fail check --fix with lock errors;
        // if anything appears to need repair, drop the pre-lock snapshot, acquire the session lock,
        // and reopen/re-analyze exclusively from the post-lock file before appending anything.
        bool mightNeedRepair;
        try
        {
            using var preview = SessionStore.OpenPath(file);
            var previewPlan = SessionRepair.Analyze(preview);
            var previewInterrupted = SessionRepair.FindInterruptedRunIds(preview.SnapshotEntries());
            mightNeedRepair = previewPlan.NeedsRepair || previewInterrupted.Count > 0;
            if (!mightNeedRepair)
            {
                foreach (var issue in previewPlan.Issues)
                {
                    issues.Add(new SessionCheckIssue(sessionId, file, null, issue.Message));
                }

                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new SessionCheckIssue(sessionId, file, null, $"unreadable session file: {ex.Message}"));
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
            CheckUnfinishedTurnLocked(sessionId, file, issues, repaired);
        }
        finally
        {
            repairLock.Release();
        }
    }

    private static void CheckUnfinishedTurnLocked(
        string sessionId,
        string file,
        List<SessionCheckIssue> issues,
        List<string> repaired)
    {
        if (!File.Exists(file))
        {
            return;
        }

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
            var interruptedRuns = SessionRepair.FindInterruptedRunIds(store.SnapshotEntries());
            foreach (var issue in plan.Issues)
            {
                issues.Add(new SessionCheckIssue(sessionId, file, null, issue.Message));
            }

            if (interruptedRuns.Count > 0)
            {
                issues.Add(new SessionCheckIssue(
                    sessionId,
                    file,
                    null,
                    $"interrupted subagent run(s) without terminal record: {string.Join(", ", interruptedRuns)}"));
            }

            if (plan.NeedsRepair)
            {
                var result = SessionRepair.RepairIfNeeded(store);
                if (result.Repaired)
                {
                    foreach (var action in result.Actions)
                    {
                        repaired.Add($"{sessionId}: {action}");
                        issues.Add(new SessionCheckIssue(sessionId, file, null, $"repaired: {action}"));
                    }
                }
            }

            if (interruptedRuns.Count > 0)
            {
                var closed = SessionRepair.CloseInterruptedRuns(store);
                if (closed.Count > 0)
                {
                    var summary = $"closed {closed.Count} interrupted run(s): {string.Join(", ", closed)}";
                    repaired.Add($"{sessionId}: {summary}");
                    issues.Add(new SessionCheckIssue(sessionId, file, null, $"repaired: {summary}"));
                }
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
                var removed = validId ? SessionLock.RemoveStale(root, id) : TryDeleteFile(lockPath);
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

                SessionLock.RemoveStale(root, id);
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
        var headerSeen = false;
        var entryCount = 0;
        string? lastEntryId = null;
        var nonEmptyLines = 0;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var lineNo = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNo++;
                if (line.Length == 0)
                {
                    continue;
                }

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
                        // Legacy v1 sessions start with type:"meta" and are supported read-only.
                        if (type == SessionEventTypes.Meta)
                        {
                            return issues;
                        }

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

                    if (!SessionEventTypes.IsV2EntryType(type))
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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [new SessionCheckIssue(sessionId, file, null, $"unreadable session file: {ex.Message}")];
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
}
