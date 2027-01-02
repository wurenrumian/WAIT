using System.Globalization;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionManagementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-admin-tests-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private string Cwd(string name)
    {
        var dir = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string CreateSession(string cwd, string id, string userText = "hello")
    {
        Directory.CreateDirectory(cwd);
        using var store = SessionStore.Create(SessionsRoot, cwd, sessionId: id, model: "fake/model");
        store.AppendUserMessage(userText);
        return store.FilePath;
    }

    private static void SetAge(string file, DateTimeOffset updatedAt) =>
        File.SetLastWriteTimeUtc(file, updatedAt.UtcDateTime);

    private static string Iso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public void Rename_AppendsManualTitleChange_ValidatesAndRespectsLock()
    {
        var cwd = Cwd("rename");
        var file = CreateSession(cwd, "s-rename");

        var renamed = SessionAdmin.Rename(SessionsRoot, "s-rename", "  My New Title  ");
        Assert.True(renamed.Success);
        Assert.Equal(0, renamed.ExitCode);

        using (var store = SessionStore.Open(SessionsRoot, "s-rename"))
        {
            Assert.NotNull(store);
            Assert.Equal("My New Title", store!.Header.Title);
            Assert.Equal("manual", store.Header.TitleSource);
            var change = store.Entries.Last(static e => e.Type == SessionEventTypes.TitleChange);
            Assert.Equal("My New Title", change.Title);
            Assert.Equal("manual", change.Source);
        }

        Assert.Equal(1, SessionAdmin.Rename(SessionsRoot, "s-rename", "   ").ExitCode);
        Assert.Equal(1, SessionAdmin.Rename(SessionsRoot, "s-rename", new string('x', SessionAdmin.MaxTitleLength + 1)).ExitCode);
        Assert.Equal(1, SessionAdmin.Rename(SessionsRoot, "missing", "title").ExitCode);
        Assert.True(File.Exists(file));

        Assert.True(SessionLock.TryAcquire("s-rename", SessionsRoot, out var lockHandle));
        try
        {
            var busy = SessionAdmin.Rename(SessionsRoot, "s-rename", "blocked");
            Assert.False(busy.Success);
            Assert.Equal(1, busy.ExitCode);
            Assert.Contains("busy", busy.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            lockHandle!.Release();
        }

        // Stale lock (dead pid) must not block rename.
        WriteRawLock(SessionsRoot, "s-rename", int.MaxValue, DateTimeOffset.UtcNow);
        var afterStale = SessionAdmin.Rename(SessionsRoot, "s-rename", "after stale");
        Assert.True(afterStale.Success);
    }

    [Fact]
    public void Remove_SoftDeletesToTrash_WritesMeta_AndPurgeDeletesPermanently()
    {
        var cwd = Cwd("remove");
        var file = CreateSession(cwd, "s-remove");
        var originalSize = new FileInfo(file).Length;
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        var soft = SessionAdmin.Remove(SessionsRoot, "s-remove", purge: false, yes: true, now: now);
        Assert.True(soft.Success);
        Assert.False(File.Exists(file));
        Assert.Null(SessionStore.Open(SessionsRoot, "s-remove"));

        var trashDir = Assert.Single(Directory.EnumerateDirectories(Path.Combine(SessionsRoot, ".trash")));
        Assert.EndsWith("s-remove-20261231-120000", Path.GetFileName(trashDir));
        Assert.True(File.Exists(Path.Combine(trashDir, "s-remove.jsonl")));
        var metaPath = Path.Combine(trashDir, "meta.json");
        Assert.True(File.Exists(metaPath));
        using (var doc = JsonDocument.Parse(File.ReadAllText(metaPath)))
        {
            var meta = doc.RootElement;
            Assert.Equal("s-remove", meta.GetProperty("id").GetString());
            Assert.Equal(file, meta.GetProperty("originalPath").GetString());
            Assert.Equal(originalSize, meta.GetProperty("sizeBytes").GetInt64());
            Assert.Equal(Iso(now), meta.GetProperty("deletedAt").GetString());
        }

        var purgeFile = CreateSession(cwd, "s-purge");
        var purged = SessionAdmin.Remove(SessionsRoot, "s-purge", purge: true, yes: true);
        Assert.True(purged.Success);
        Assert.False(File.Exists(purgeFile));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(Path.Combine(SessionsRoot, ".trash")),
            dir => Path.GetFileName(dir).StartsWith("s-purge-", StringComparison.Ordinal));

        Assert.Equal(1, SessionAdmin.Remove(SessionsRoot, "missing", yes: true).ExitCode);

        var guardFile = CreateSession(cwd, "s-guard");
        var refused = SessionAdmin.Remove(SessionsRoot, "s-guard", purge: false, yes: false);
        Assert.False(refused.Success);
        Assert.Equal(2, refused.ExitCode);
        Assert.True(File.Exists(guardFile));

        var aborted = SessionAdmin.Remove(SessionsRoot, "s-guard", purge: false, yes: false, confirm: static _ => false);
        Assert.Equal(1, aborted.ExitCode);
        Assert.True(File.Exists(guardFile));

        var confirmed = SessionAdmin.Remove(SessionsRoot, "s-guard", purge: false, yes: false, confirm: static _ => true);
        Assert.True(confirmed.Success);
        Assert.False(File.Exists(guardFile));
    }

    [Fact]
    public void Remove_RefusesLockedSession_AndCleansStaleLock()
    {
        var cwd = Cwd("remove-lock");
        var file = CreateSession(cwd, "s-locked-rm");

        Assert.True(SessionLock.TryAcquire("s-locked-rm", SessionsRoot, out var lockHandle));
        try
        {
            var busy = SessionAdmin.Remove(SessionsRoot, "s-locked-rm", purge: true, yes: true);
            Assert.False(busy.Success);
            Assert.Equal(1, busy.ExitCode);
            Assert.Contains("busy", busy.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(file));
        }
        finally
        {
            lockHandle!.Release();
        }

        WriteRawLock(SessionsRoot, "s-locked-rm", int.MaxValue, DateTimeOffset.UtcNow);
        var stale = SessionAdmin.Remove(SessionsRoot, "s-locked-rm", purge: true, yes: true);
        Assert.True(stale.Success);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s-locked-rm")));
    }

    [Fact]
    public void Prune_Retention_SoftDeletesOldSessions_AndSkipsLocked()
    {
        var cwd = Cwd("prune-retention");
        var now = DateTimeOffset.UtcNow;
        var oldFile = CreateSession(cwd, "s-old");
        var newFile = CreateSession(cwd, "s-new");
        var lockedFile = CreateSession(cwd, "s-locked");
        SetAge(oldFile, now - TimeSpan.FromDays(40));
        SetAge(newFile, now - TimeSpan.FromHours(1));
        SetAge(lockedFile, now - TimeSpan.FromDays(50));

        Assert.True(SessionLock.TryAcquire("s-locked", SessionsRoot, out var lockHandle));
        try
        {
            var result = SessionAdmin.Prune(new SessionPruneOptions(
                SessionsRoot,
                DryRun: false,
                Yes: true,
                RetentionDays: 30,
                TrashRetentionDays: 7,
                Now: now));

            Assert.Equal(0, result.ExitCode);
            Assert.Null(result.Error);
            var action = Assert.Single(result.Actions);
            Assert.Equal("session", action.Kind);
            Assert.Equal("s-old", action.Target);
            Assert.Equal("retention", action.Reason);
            Assert.True(result.TrashedBytes > 0);
            Assert.Equal(0, result.FreedBytes);

            Assert.False(File.Exists(oldFile));
            Assert.True(File.Exists(newFile));
            Assert.True(File.Exists(lockedFile));
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(SessionsRoot, ".trash")));
        }
        finally
        {
            lockHandle!.Release();
        }
    }

    [Fact]
    public void Prune_MaxPerDirectory_KeepsNewestPerCwd()
    {
        var cwdA = Cwd("prune-a");
        var cwdB = Cwd("prune-b");
        var now = DateTimeOffset.UtcNow;
        var f1 = CreateSession(cwdA, "a-oldest");
        var f2 = CreateSession(cwdA, "a-middle");
        var f3 = CreateSession(cwdA, "a-newest");
        var f4 = CreateSession(cwdB, "b-oldest");
        SetAge(f1, now - TimeSpan.FromHours(3));
        SetAge(f2, now - TimeSpan.FromHours(2));
        SetAge(f3, now - TimeSpan.FromMinutes(1));
        SetAge(f4, now - TimeSpan.FromHours(4));

        var result = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            MaxPerDirectory: 1,
            Now: now));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Actions.Count);
        Assert.All(result.Actions, static a => Assert.Equal("maxPerDirectory", a.Reason));
        Assert.Equal(["a-middle", "a-oldest"], result.Actions.Select(static a => a.Target).OrderBy(static x => x, StringComparer.Ordinal).ToArray());
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));
        Assert.True(File.Exists(f3));
        Assert.True(File.Exists(f4));
    }

    [Fact]
    public void Prune_MaxTotalMB_DeletesOldestUntilUnderLimit()
    {
        var cwdA = Cwd("prune-total-a");
        var cwdB = Cwd("prune-total-b");
        var now = DateTimeOffset.UtcNow;
        var oldFile = CreateSession(cwdA, "big-old", new string('x', 700_000));
        var newFile = CreateSession(cwdB, "big-new", new string('y', 700_000));
        SetAge(oldFile, now - TimeSpan.FromHours(2));
        SetAge(newFile, now - TimeSpan.FromMinutes(1));

        var result = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            MaxTotalMB: 1,
            Now: now));

        Assert.Equal(0, result.ExitCode);
        var action = Assert.Single(result.Actions);
        Assert.Equal("big-old", action.Target);
        Assert.Equal("maxTotal", action.Reason);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(newFile));
        Assert.True(new FileInfo(newFile).Length < 1024L * 1024L);
    }

    [Fact]
    public void Prune_DryRun_DoesNotModifyAnything_AndNonInteractiveWithoutYesFails()
    {
        var cwd = Cwd("prune-dry");
        var now = DateTimeOffset.UtcNow;
        var file = CreateSession(cwd, "s-dry-old");
        SetAge(file, now - TimeSpan.FromDays(45));

        var dry = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: true,
            RetentionDays: 30,
            Now: now));
        Assert.Equal(0, dry.ExitCode);
        Assert.True(dry.DryRun);
        var planned = Assert.Single(dry.Actions);
        Assert.Equal("s-dry-old", planned.Target);
        Assert.True(dry.TrashedBytes > 0);
        Assert.Equal(0, dry.FreedBytes);
        Assert.True(File.Exists(file));

        var refused = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: false,
            RetentionDays: 30,
            Now: now));
        Assert.Equal(2, refused.ExitCode);
        Assert.NotNull(refused.Error);
        Assert.True(File.Exists(file));

        var aborted = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: false,
            RetentionDays: 30,
            Confirm: static _ => false,
            Now: now));
        Assert.Equal(1, aborted.ExitCode);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Prune_CleansOldTrash_OrphanBlobsAndOrphanLogs()
    {
        var cwd = Cwd("prune-orphans");
        var now = DateTimeOffset.UtcNow;
        var file = CreateSession(cwd, "s-keep", "see local://1.log for details");
        var sessionDirectory = Path.GetDirectoryName(file)!;

        using var store = SessionStore.OpenPath(file);
        var oldBlobKey = store.Blobs.Write([1, 2, 3, 4])!;
        var freshBlobKey = store.Blobs.Write([5, 6, 7, 8])!;
        var oldBlob = Path.Combine(store.Blobs.BlobsDirectory, oldBlobKey);
        var freshBlob = Path.Combine(store.Blobs.BlobsDirectory, freshBlobKey);
        SetAge(oldBlob, now - TimeSpan.FromDays(2));
        SetAge(freshBlob, now);

        var referencedLog = Path.Combine(store.LogsDirectory, "1.log");
        var orphanLog = Path.Combine(store.LogsDirectory, "5.log");
        var freshLog = Path.Combine(store.LogsDirectory, "2.log");
        File.WriteAllText(referencedLog, "referenced");
        File.WriteAllText(orphanLog, "orphan");
        File.WriteAllText(freshLog, "fresh");
        SetAge(referencedLog, now - TimeSpan.FromDays(2));
        SetAge(orphanLog, now - TimeSpan.FromDays(2));
        SetAge(freshLog, now);

        var trashRoot = Path.Combine(SessionsRoot, ".trash");
        var oldTrash = Path.Combine(trashRoot, "old-20200101");
        var freshTrash = Path.Combine(trashRoot, "fresh-20261231");
        Directory.CreateDirectory(oldTrash);
        Directory.CreateDirectory(freshTrash);
        File.WriteAllText(
            Path.Combine(oldTrash, "meta.json"),
            """{"id":"old","originalPath":"x","deletedAt":"2020-01-01T00:00:00.000Z","sizeBytes":1}""");
        File.WriteAllText(
            Path.Combine(freshTrash, "meta.json"),
            $$"""{"id":"fresh","originalPath":"x","deletedAt":"{{Iso(now)}}","sizeBytes":1}""");

        var result = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            TrashRetentionDays: 1,
            Now: now));

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.FreedBytes > 0);
        Assert.Equal(0, result.TrashedBytes);
        Assert.Contains(result.Actions, a => a.Kind == "trash" && a.Target == "old-20200101" && a.Reason == "trashRetention");
        Assert.Contains(result.Actions, a => a.Kind == "blob" && a.Target == oldBlobKey && a.Reason == "orphanBlob");
        Assert.Contains(result.Actions, a => a.Kind == "log" && a.Target == "5.log" && a.Reason == "orphanLog");

        Assert.False(Directory.Exists(oldTrash));
        Assert.True(Directory.Exists(freshTrash));
        Assert.False(File.Exists(oldBlob));
        Assert.True(File.Exists(freshBlob));
        Assert.False(File.Exists(orphanLog));
        Assert.True(File.Exists(referencedLog));
        Assert.True(File.Exists(freshLog));
        Assert.True(File.Exists(file));
        Assert.True(Directory.Exists(sessionDirectory));
    }

    [Fact]
    public void Prune_RetainsAttachmentsReferencedByRetainedTrash_AndReleasesAfterRetention()
    {
        var cwd = Cwd("prune-trash-refs");
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var file = CreateSession(cwd, "s-trash-ref");
        string blobPath;
        string logPath;
        using (var store = SessionStore.OpenPath(file))
        {
            store.AppendUserMessage(
                "see local://1.log",
                images:
                [
                    new SessionImage
                    {
                        MimeType = "image/png",
                        DataBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
                    },
                ]);
            blobPath = Assert.Single(Directory.GetFiles(store.Blobs.BlobsDirectory));
            logPath = Path.Combine(store.LogsDirectory, "1.log");
            File.WriteAllText(logPath, "log body");
        }

        SetAge(blobPath, now - TimeSpan.FromDays(2));
        SetAge(logPath, now - TimeSpan.FromDays(2));
        var removed = SessionAdmin.Remove(SessionsRoot, "s-trash-ref", purge: false, yes: true, now: now);
        Assert.True(removed.Success);

        var retained = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            TrashRetentionDays: 7,
            Now: now.AddDays(2)));
        Assert.Equal(0, retained.ExitCode);
        Assert.DoesNotContain(retained.Actions, static a => a.Kind is "blob" or "log");
        Assert.True(File.Exists(blobPath));
        Assert.True(File.Exists(logPath));

        var expired = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            TrashRetentionDays: 7,
            Now: now.AddDays(8)));
        Assert.Equal(0, expired.ExitCode);
        Assert.Contains(expired.Actions, static a => a.Kind == "trash" && a.Reason == "trashRetention");
        Assert.False(File.Exists(blobPath));
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void Prune_KeepsAttachmentsReferencedBySessionSoftDeletedInSameRun()
    {
        var cwd = Cwd("prune-soft-refs");
        var now = DateTimeOffset.UtcNow;
        var oldFile = CreateSession(cwd, "s-old-img");
        string blobPath;
        using (var store = SessionStore.OpenPath(oldFile))
        {
            store.AppendUserMessage(
                "image",
                images:
                [
                    new SessionImage
                    {
                        MimeType = "image/png",
                        DataBase64 = Convert.ToBase64String(new byte[] { 5, 6, 7, 8 }),
                    },
                ]);
            blobPath = Assert.Single(Directory.GetFiles(store.Blobs.BlobsDirectory));
        }

        var keepFile = CreateSession(cwd, "s-new");
        SetAge(oldFile, now - TimeSpan.FromDays(40));
        SetAge(blobPath, now - TimeSpan.FromDays(2));

        var result = SessionAdmin.Prune(new SessionPruneOptions(
            SessionsRoot,
            DryRun: false,
            Yes: true,
            RetentionDays: 30,
            TrashRetentionDays: 7,
            Now: now));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(result.Actions, a => a.Kind == "session" && a.Target == "s-old-img");
        Assert.DoesNotContain(result.Actions, static a => a.Kind is "blob" or "log");
        Assert.True(File.Exists(blobPath));
        Assert.True(File.Exists(keepFile));
    }

    [Fact]
    public void Prune_SkipsAttachmentCleanup_WhenReferenceScanIncomplete()
    {
        var cwd = Cwd("prune-scan-incomplete");
        var now = DateTimeOffset.UtcNow;
        var file = CreateSession(cwd, "s-keep-img");
        string blobPath;
        using (var store = SessionStore.OpenPath(file))
        {
            store.AppendUserMessage(
                "image",
                images:
                [
                    new SessionImage
                    {
                        MimeType = "image/png",
                        DataBase64 = Convert.ToBase64String(new byte[] { 9, 10, 11, 12 }),
                    },
                ]);
            blobPath = Assert.Single(Directory.GetFiles(store.Blobs.BlobsDirectory));
        }

        SetAge(blobPath, now - TimeSpan.FromDays(2));
        var lockedFile = Path.Combine(Path.GetDirectoryName(file)!, "s-unreadable.jsonl");
        File.WriteAllText(lockedFile, "{}\n");
        using var hold = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = SessionAdmin.Prune(new SessionPruneOptions(SessionsRoot, DryRun: true, Now: now));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(result.Warnings, w => w.Contains("reference scan incomplete", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Actions, static a => a.Kind is "blob" or "log");
        Assert.True(File.Exists(blobPath));
    }

    [Fact]
    public void Check_ReportsCorruptSessions_AndFixMovesThemToCorrupt()
    {
        var cwd = Cwd("check");
        var healthyFile = CreateSession(cwd, "s-healthy");
        using (var healthyStore = SessionStore.Open(SessionsRoot, "s-healthy"))
        {
            healthyStore!.AppendAssistantMessage("complete turn");
        }

        var badJsonFile = CreateSession(cwd, "s-badjson");
        File.AppendAllText(badJsonFile, "not-json\n");

        var sessionDirectory = Path.GetDirectoryName(healthyFile)!;
        var badHeaderFile = Path.Combine(sessionDirectory, "s-badheader.jsonl");
        File.WriteAllText(badHeaderFile, """{"type":"session","version":1,"id":"wrong","cwd":"x"}""" + "\n");

        var badParentFile = Path.Combine(sessionDirectory, "s-badparent.jsonl");
        File.WriteAllText(
            badParentFile,
            """
            {"type":"session","version":2,"id":"s-badparent","timestamp":"2026-12-31T00:00:00.000Z","cwd":"x","title":null,"titleSource":null,"model":null}
            {"type":"message","id":"e1","parentId":"wrong","timestamp":"2026-12-31T00:00:01.000Z","role":"user","content":[{"type":"text","text":"hi"}]}
            """ + "\n");

        var emptyFile = Path.Combine(sessionDirectory, "s-empty.jsonl");
        File.WriteAllText(emptyFile, string.Empty);

        var before = SessionAdmin.Check(SessionsRoot);
        Assert.False(before.Ok);
        Assert.Equal(5, before.Sessions);
        Assert.Empty(before.Fixed);
        Assert.Contains(before.Issues, i => i.SessionId == "s-badjson" && i.Line == 3 && i.Message.Contains("invalid JSON", StringComparison.Ordinal));
        Assert.Contains(before.Issues, i => i.SessionId == "s-badheader" && i.Message.Contains("version must be 2", StringComparison.Ordinal));
        Assert.Contains(before.Issues, i => i.SessionId == "s-badheader" && i.Message.Contains("does not match file name", StringComparison.Ordinal));
        Assert.Contains(before.Issues, i => i.SessionId == "s-badparent" && i.Message.Contains("parentId", StringComparison.Ordinal));
        Assert.Contains(before.Issues, i => i.SessionId == "s-empty" && i.Message.Contains("empty", StringComparison.Ordinal));
        Assert.DoesNotContain(before.Issues, i => i.SessionId == "s-healthy");
        Assert.True(File.Exists(badJsonFile));

        var fixNow = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var fixedResult = SessionAdmin.Check(SessionsRoot, fix: true, now: fixNow);
        Assert.False(fixedResult.Ok);
        Assert.Equal(4, fixedResult.Fixed.Count);
        Assert.False(File.Exists(badJsonFile));
        Assert.False(File.Exists(badHeaderFile));
        Assert.False(File.Exists(badParentFile));
        Assert.False(File.Exists(emptyFile));
        Assert.True(File.Exists(healthyFile));
        Assert.True(Directory.Exists(Path.Combine(SessionsRoot, ".corrupt", "s-badjson-20261231-120000")));
        Assert.True(File.Exists(Path.Combine(SessionsRoot, ".corrupt", "s-badjson-20261231-120000", "s-badjson.jsonl")));
        Assert.True(File.Exists(Path.Combine(SessionsRoot, ".corrupt", "s-badjson-20261231-120000", "meta.json")));

        var afterFix = SessionAdmin.Check(SessionsRoot);
        Assert.True(afterFix.Ok);
        Assert.Equal(1, afterFix.Sessions);
        Assert.Empty(afterFix.Issues);
    }

    [Fact]
    public void Search_FindsTitleAndMessageText_IgnoresThinking_AndWarnsOnBadSessions()
    {
        var cwdA = Cwd("search-a");
        var cwdB = Cwd("search-b");
        var now = DateTimeOffset.UtcNow;

        using (var store = SessionStore.Create(SessionsRoot, cwdA, sessionId: "s-hit", model: "fake/model"))
        {
            store.AppendTitleChange("Needle Title", "manual");
            store.AppendUserMessage("contains NEEDLE inside");
            store.AppendAssistantMessage("normal reply", thinking: "needlethinkingonly");
            store.AppendToolResult("call-1", "read", "tool needle output");
        }

        var secondFile = CreateSession(cwdB, "s-other", "nothing here");
        File.AppendAllText(secondFile, "broken-json\n");
        File.SetLastWriteTimeUtc(secondFile, now.UtcDateTime.AddMinutes(5));

        var hits = SessionAdmin.Search(SessionsRoot, "needle");
        var hit = Assert.Single(hits.Hits);
        Assert.Equal("s-hit", hit.Id);
        Assert.Equal("Needle Title", hit.Title);
        Assert.Equal(Path.GetFullPath(cwdA), hit.Cwd);
        Assert.True(hit.MatchCount >= 3);
        Assert.Contains("needle", hit.Snippet, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(hits.Warnings, w => w.StartsWith("s-other:", StringComparison.Ordinal));

        Assert.Empty(SessionAdmin.Search(SessionsRoot, "needlethinkingonly").Hits);
        Assert.Empty(SessionAdmin.Search(SessionsRoot, string.Empty).Hits);
        Assert.Single(SessionAdmin.Search(SessionsRoot, "NEEDLE", cwdFilter: cwdA).Hits);
        Assert.Empty(SessionAdmin.Search(SessionsRoot, "NEEDLE", cwdFilter: cwdB).Hits);

        using (var store = SessionStore.Create(SessionsRoot, cwdB, sessionId: "s-hit-2", model: "fake/model"))
        {
            store.AppendUserMessage("another needle match");
        }

        var limited = SessionAdmin.Search(SessionsRoot, "needle", limit: 1);
        Assert.Single(limited.Hits);
        Assert.Equal("s-hit-2", limited.Hits[0].Id);
    }

    [Fact]
    public void ConfigLoader_Sessions_MapsDefaultsClampsAndSchema()
    {
        var home = Path.Combine(_root, "home");
        var cwd = Path.Combine(_root, "cfg-proj");
        var omp = Path.Combine(_root, "omp");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(omp);
        var env = new Dictionary<string, string>
        {
            ["HOME"] = home,
            ["USERPROFILE"] = home,
            ["PI_CODING_AGENT_DIR"] = omp,
        };

        ConfigLoadResult LoadWith(string json)
        {
            var overlay = Path.Combine(_root, "overlay-" + Guid.NewGuid().ToString("N") + ".jsonc");
            File.WriteAllText(overlay, json);
            return ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: cwd,
                OverlayPath: overlay,
                OmpAgentDir: omp,
                Env: env));
        }

        var defaults = LoadWith("{}");
        Assert.NotNull(defaults.Config.Sessions);
        Assert.Equal(0, defaults.Config.Sessions!.RetentionDays);
        Assert.Equal(0, defaults.Config.Sessions.MaxPerDirectory);
        Assert.Equal(0, defaults.Config.Sessions.MaxTotalMB);
        Assert.Equal(7, defaults.Config.Sessions.TrashRetentionDays);
        Assert.False(defaults.Config.Sessions.PruneOnStart);
        Assert.DoesNotContain(defaults.Warnings, w => w.Contains("unknown top-level key: sessions", StringComparison.Ordinal));

        var configured = LoadWith("""
            {
              "sessions": {
                "retentionDays": 30,
                "maxPerDirectory": 5,
                "maxTotalMB": 120,
                "trashRetentionDays": 0,
                "pruneOnStart": true,
                "legacyKey": 1
              }
            }
            """);
        Assert.Equal(30, configured.Config.Sessions!.RetentionDays);
        Assert.Equal(5, configured.Config.Sessions.MaxPerDirectory);
        Assert.Equal(120, configured.Config.Sessions.MaxTotalMB);
        Assert.Equal(1, configured.Config.Sessions.TrashRetentionDays);
        Assert.True(configured.Config.Sessions.PruneOnStart);

        var clamped = LoadWith("""
            {
              "sessions": {
                "retentionDays": -3,
                "maxPerDirectory": -1,
                "maxTotalMB": -9,
                "trashRetentionDays": -4
              }
            }
            """);
        Assert.Equal(0, clamped.Config.Sessions!.RetentionDays);
        Assert.Equal(0, clamped.Config.Sessions.MaxPerDirectory);
        Assert.Equal(0, clamped.Config.Sessions.MaxTotalMB);
        Assert.Equal(1, clamped.Config.Sessions.TrashRetentionDays);

        var invalid = LoadWith("""
            {
              "sessions": {
                "retentionDays": "abc",
                "pruneOnStart": "yes"
              }
            }
            """);
        Assert.Equal(0, invalid.Config.Sessions!.RetentionDays);
        Assert.False(invalid.Config.Sessions.PruneOnStart);
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid sessions.retentionDays", StringComparison.Ordinal));
        Assert.Contains(invalid.Warnings, w => w.Contains("invalid sessions.pruneOnStart", StringComparison.Ordinal));

        Assert.True(SessionAdmin.HasPruneLimits(configured.Config.Sessions));
        Assert.False(SessionAdmin.HasPruneLimits(defaults.Config.Sessions));

        using var schema = JsonDocument.Parse(ConfigLoader.GenerateSchema());
        var sessionsSchema = schema.RootElement.GetProperty("properties").GetProperty("sessions");
        Assert.True(sessionsSchema.GetProperty("properties").TryGetProperty("retentionDays", out _));
        Assert.True(sessionsSchema.GetProperty("properties").TryGetProperty("maxPerDirectory", out _));
        Assert.True(sessionsSchema.GetProperty("properties").TryGetProperty("maxTotalMB", out _));
        Assert.True(sessionsSchema.GetProperty("properties").TryGetProperty("trashRetentionDays", out _));
        Assert.True(sessionsSchema.GetProperty("properties").TryGetProperty("pruneOnStart", out _));
    }

    [Fact]
    public void Prune_OrphanScan_MemoryGrowthFarBelowTotalSessionBytes()
    {
        var now = DateTimeOffset.UtcNow;
        var cwd = Cwd("prune-alloc");
        var payload = new string('x', 2000);
        var totalBytes = 0L;
        for (var i = 0; i < 50; i++)
        {
            var file = CreateSession(cwd, $"s-alloc-{i:00}", $"see local://keep.log {payload}");
            using (var store = SessionStore.OpenPath(file))
            {
                for (var m = 0; m < 24; m++)
                {
                    store.AppendUserMessage($"message {m:00} {payload}");
                }
            }

            totalBytes += new FileInfo(file).Length;
        }

        var sessionDirectory = Path.GetDirectoryName(SessionAdmin.List(SessionsRoot)[0].FilePath)!;
        var logsDir = Path.Combine(sessionDirectory, "logs");
        Directory.CreateDirectory(logsDir);
        var keepLog = Path.Combine(logsDir, "keep.log");
        var orphanLog = Path.Combine(logsDir, "999.log");
        File.WriteAllText(keepLog, "kept");
        File.WriteAllText(orphanLog, "orphan");
        SetAge(keepLog, now - TimeSpan.FromDays(5));
        SetAge(orphanLog, now - TimeSpan.FromDays(5));

        // Warm up JIT/static initialization so the measured call reflects steady-state allocation.
        var warm = SessionAdmin.Prune(new SessionPruneOptions(SessionsRoot, DryRun: true, Now: now));
        Assert.Equal(0, warm.ExitCode);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = SessionAdmin.Prune(new SessionPruneOptions(SessionsRoot, DryRun: true, Now: now));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(result.Actions, static a => a.Kind == "log" && a.Target == "999.log");
        Assert.DoesNotContain(result.Actions, static a => a.Kind == "log" && a.Target == "keep.log");
        Assert.True(totalBytes > 2 * 1024 * 1024, $"total session bytes too small: {totalBytes}");
        Assert.True(
            allocated < totalBytes / 4,
            $"Prune allocated {allocated} bytes for {totalBytes} bytes of session files");
    }

    private static void WriteRawLock(string root, string sessionId, int pid, DateTimeOffset startedAt)
    {
        var path = SessionLock.GetLockPath(root, sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            $$"""{"pid":{{pid}},"startedAt":"{{Iso(startedAt)}}","host":"{{Environment.MachineName}}","sessionId":"{{sessionId}}"}""");
    }
}
