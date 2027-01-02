using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionStorePerfGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-session-guard-" + Guid.NewGuid().ToString("N")[..12]);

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

    private string Cwd(string name)
    {
        var dir = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void SessionStore_Append200_AndOpenPathReload_StayAllocationLinear()
    {
        var cwd = Cwd("linear");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string filePath;

        using (var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-linear"))
        {
            store.AppendUserMessage("warmup"); // opens the persistent write handle / pooled buffer
            filePath = store.FilePath;

            var stopwatch = Stopwatch.StartNew();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++)
            {
                store.AppendUserMessage("message " + i + " with enough payload text to exercise the JSONL writer");
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            stopwatch.Stop();
            Assert.Equal(201, store.Entries.Count);
            Assert.True(allocated < 450_000, $"200 appends allocated {allocated} bytes (persistent handle regression?).");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"200 appends took {stopwatch.Elapsed}.");
        }

        // Warm up static/source-gen paths before measuring reload.
        using (var _ = SessionStore.OpenPath(filePath))
        {
        }

        var reloadWatch = Stopwatch.StartNew();
        var reloadBefore = GC.GetAllocatedBytesForCurrentThread();
        using (var reopened = SessionStore.OpenPath(filePath))
        {
            var reloadAllocated = GC.GetAllocatedBytesForCurrentThread() - reloadBefore;
            reloadWatch.Stop();
            Assert.Equal(201, reopened.Entries.Count);
            Assert.Equal(201, reopened.BuildRawMessages().Count);
            Assert.True(reloadAllocated < 650_000, $"OpenPath of 201 entries allocated {reloadAllocated} bytes.");
            Assert.True(reloadWatch.Elapsed < TimeSpan.FromSeconds(10), $"OpenPath of 201 entries took {reloadWatch.Elapsed}.");
        }
    }

    [Fact]
    public void CompactedReload_PreservesHeaderModelEffortAndBoundary_AcrossAdminAndRuntimePaths()
    {
        var cwd = Cwd("compacted-reload");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string filePath;
        string keptFirstId;

        using (var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-compacted-reload", model: "fake/one"))
        {
            store.AppendTitleChange("Compacted session", "manual");
            store.AppendUserMessage("old question");
            store.AppendAssistantMessage("old answer");
            keptFirstId = store.AppendUserMessage("kept question");
            store.AppendAssistantMessage("kept answer");
            store.AppendModelChange("fake/two", "high");
            store.AppendCompaction("SUMMARY", 100, 20, firstKeptEntryId: keptFirstId, method: "manual");
            store.AppendUserMessage("after compaction");
            store.AppendAssistantMessage("after answer");
            filePath = store.FilePath;
        }

        // Admin/full path: all entries before and after the compaction boundary remain readable.
        using (var full = SessionStore.OpenPath(filePath))
        {
            Assert.Equal("Compacted session", full.Header.Title);
            Assert.Equal("fake/two", full.Header.Model);
            Assert.Equal("high", full.CurrentEffort);
            Assert.Contains(full.Entries, e => e.Id == keptFirstId);
            Assert.Contains(full.Entries, e => e.Type == "compaction" && e.FirstKeptEntryId == keptFirstId);
            var fullRaw = full.BuildRawMessages();
            Assert.Equal(
                ["[Conversation summary of earlier turns]\nSUMMARY", "kept question", "kept answer", "after compaction", "after answer"],
                fullRaw
                    .Select(m => string.Concat(m.Parts.OfType<Wait.Cli.Providers.TextPart>().Select(p => p.Text)))
                    .Where(t => t.Length > 0)
                    .ToArray());
        }

        // Runtime path: load + TrimToLatestCompaction keeps the same header state and retained turn.
        using var runtime = SessionStore.Open(sessionsRoot, "s-compacted-reload");
        Assert.NotNull(runtime);
        runtime!.TrimToLatestCompaction();
        Assert.Equal("Compacted session", runtime.Header.Title);
        Assert.Equal("fake/two", runtime.Header.Model);
        Assert.Equal("high", runtime.CurrentEffort);
        Assert.True(runtime.HasRecordedModelChange);
        var runtimeRaw = runtime.BuildRawMessages();
        Assert.Equal(
            ["[Conversation summary of earlier turns]\nSUMMARY", "kept question", "kept answer", "after compaction", "after answer"],
            runtimeRaw
                .Select(m => string.Concat(m.Parts.OfType<Wait.Cli.Providers.TextPart>().Select(p => p.Text)))
                .Where(t => t.Length > 0)
                .ToArray());
    }

    [Fact]
    public void BuildRawMessages_CachesImageMessages_AndPassesBlobRefToCacheSuffixGuard()
    {
        var cwd = Cwd("image-cache");
        var sessionsRoot = Path.Combine(_root, "sessions");
        var bytes = new byte[] { 1, 2, 3, 4, 5 };

        using var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-image-cache");
        store.AppendUserMessage("with image", new List<ImagePart> { new("image/png", bytes) });

        var storedPart = store.Entries[0].Content![1];
        Assert.Equal("image", storedPart.Type);
        Assert.NotNull(storedPart.Blob);
        var blobPath = Path.Combine(store.Blobs.BlobsDirectory, storedPart.Blob!);
        Assert.True(File.Exists(blobPath));

        var first = store.BuildRawMessages();
        var image = Assert.IsType<ImagePart>(first[0].Parts[1]);
        Assert.Equal(bytes, image.Data);
        Assert.Equal(storedPart.Blob, image.Ref);

        // Delete the blob: a rebuild that re-read the disk would drop the image, while the cached
        // ChatMessage keeps it (appends no longer re-read every image blob).
        File.Delete(blobPath);
        store.AppendUserMessage("next");
        var second = store.BuildRawMessages();
        Assert.Equal(2, second.Count);
        var cachedImage = Assert.IsType<ImagePart>(second[0].Parts[1]);
        Assert.Equal(bytes, cachedImage.Data);
        Assert.Equal(storedPart.Blob, cachedImage.Ref);

        // CacheSuffixGuard hashes the content-addressed Ref instead of hashing megabyte payloads.
        var refKey = new string('a', 64);
        var sameRefA = new ChatMessage("m", ChatRole.User, [new ImagePart("image/png", [1, 2, 3], Ref: refKey)]);
        var sameRefB = new ChatMessage("m", ChatRole.User, [new ImagePart("image/png", [9, 9, 9], Ref: refKey)]);
        Assert.Equal(
            CacheSuffixGuard.Fingerprint([sameRefA])[0],
            CacheSuffixGuard.Fingerprint([sameRefB])[0]);

        var noRefA = new ChatMessage("m", ChatRole.User, [new ImagePart("image/png", [1, 2, 3])]);
        var noRefB = new ChatMessage("m", ChatRole.User, [new ImagePart("image/png", [9, 9, 9])]);
        Assert.NotEqual(
            CacheSuffixGuard.Fingerprint([noRefA])[0],
            CacheSuffixGuard.Fingerprint([noRefB])[0]);
    }

    [Fact]
    public void TrimToLatestCompaction_PrunesStaleReductions_ButKeepsLiveOnes()
    {
        var cwd = Cwd("trim-reductions");
        var sessionsRoot = Path.Combine(_root, "sessions");
        using var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-trim-reductions");

        var u1 = store.AppendUserMessage("old user");
        store.AppendAssistantMessage("old answer");
        var u2 = store.AppendUserMessage("kept user");
        store.AppendAssistantMessage("kept answer");

        store.AppendReduction(new ReductionEntry("red-old", "prune", [u1], "old replacement", null, null, 10, 1, 0));
        store.AppendReduction(new ReductionEntry("red-kept", "prune", [u2], "kept replacement", null, null, 10, 1, 0));
        store.AppendCompaction("SUMMARY", 100, 20, firstKeptEntryId: u2, method: "manual");

        Assert.Contains(store.Entries, e => e.Id == u2);
        Assert.DoesNotContain(store.Reductions, r => r.Id == "red-old");
        Assert.Contains(store.Reductions, r => r.Id == "red-kept");

        var raw = store.BuildRawMessages();
        Assert.Equal(3, raw.Count); // summary + u2 + assistant
        var view = ReductionReplayer.Apply(raw, store.Reductions);
        Assert.Equal("kept replacement", Assert.IsType<TextPart>(Assert.Single(view[1].Parts)).Text);
    }

    [Fact]
    public void TrimToLatestCompaction_PrunesUnreferencedLegacyBlobs()
    {
        var cwd = Cwd("trim-legacy");
        var sessionsRoot = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(cwd);
        const string sessionId = "s-legacy-blobs";
        var oldBytes = new byte[] { 1, 1, 1 };
        var keptBytes = new byte[] { 2, 2, 2 };
        var lines = new[]
        {
            JsonSerializer.Serialize(new
            {
                type = "meta",
                id = "evt-1-old",
                timestamp = 1700000000000L,
                meta = new Dictionary<string, string> { ["sessionId"] = sessionId, ["cwd"] = cwd },
            }),
            JsonSerializer.Serialize(new
            {
                type = "message",
                id = "u1",
                timestamp = 1700000000001L,
                role = "user",
                text = "old",
                images = new[] { new { mimeType = "image/png", dataBase64 = Convert.ToBase64String(oldBytes) } },
            }),
            JsonSerializer.Serialize(new
            {
                type = "message",
                id = "u2",
                timestamp = 1700000000002L,
                role = "user",
                text = "kept",
                images = new[] { new { mimeType = "image/png", dataBase64 = Convert.ToBase64String(keptBytes) } },
            }),
            JsonSerializer.Serialize(new
            {
                type = "compaction",
                id = "c1",
                timestamp = 1700000000003L,
                text = "SUMMARY",
                tokensBefore = 100,
                tokensAfter = 20,
                targetEventIds = new[] { "u1" },
            }),
        };

        using (var created = SessionStore.Create(sessionsRoot, cwd, sessionId: sessionId))
        {
            created.Dispose();
            File.WriteAllLines(created.FilePath, lines, new UTF8Encoding(false));
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        var keptPart = reopened!.Entries.Single(e => e.Id == "u2").Content!.Single(p => p.Type == "image");
        Assert.NotNull(keptPart.Blob);

        reopened.TrimToLatestCompaction();

        var field = typeof(SessionStore).GetField("_legacyBlobs", BindingFlags.Instance | BindingFlags.NonPublic);
        var legacyBlobs = Assert.IsAssignableFrom<Dictionary<string, byte[]>>(field!.GetValue(reopened));
        var only = Assert.Single(legacyBlobs);
        Assert.Equal(keptPart.Blob, only.Key);
        Assert.Equal(keptBytes, only.Value);

        var raw = reopened.BuildRawMessages();
        Assert.Equal(2, raw.Count);
        var image = Assert.IsType<ImagePart>(raw[1].Parts[1]);
        Assert.Equal(keptBytes, image.Data);
        Assert.Equal(keptPart.Blob, image.Ref);
    }
}
