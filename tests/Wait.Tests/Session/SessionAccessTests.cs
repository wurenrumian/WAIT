using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionAccessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-access-tests-" + Guid.NewGuid().ToString("N")[..12]);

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

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private string CreateSession(string cwd, string id, string? model = "fake/model")
    {
        Directory.CreateDirectory(cwd);
        using var store = SessionStore.Create(SessionsRoot, cwd, sessionId: id, model: model);
        store.AppendUserMessage("hello");
        return store.FilePath;
    }

    [Fact]
    public void SessionStore_EnumerationAndLookupHelpers()
    {
        var cwdA = Cwd("a");
        var cwdB = Cwd("b");
        var fileA = CreateSession(cwdA, "s-a");
        var fileB = CreateSession(cwdB, "s-b");
        Directory.CreateDirectory(Path.Combine(SessionsRoot, ".locks"));
        File.WriteAllText(Path.Combine(SessionsRoot, ".locks", "ignored.jsonl"), "{}");

        var ids = SessionStore.EnumerateSessionIds(SessionsRoot);
        Assert.Equal(2, ids.Count);
        Assert.Contains("s-a", ids);
        Assert.Contains("s-b", ids);

        var files = SessionStore.EnumerateSessionFiles(SessionsRoot);
        Assert.Equal(2, files.Count);
        Assert.Contains(fileA, files);
        Assert.Contains(fileB, files);

        Assert.Equal(fileA, SessionStore.FindSessionFile(SessionsRoot, "s-a"));
        Assert.Equal(fileA, SessionStore.FindSessionFile(SessionsRoot, "s-a.jsonl"));
        Assert.Null(SessionStore.FindSessionFile(SessionsRoot, "missing"));
        Assert.Equal(Path.GetDirectoryName(fileA), SessionStore.GetSessionDirectory(SessionsRoot, "s-a"));

        using (var opened = SessionStore.OpenPath(fileA))
        {
            Assert.Equal("s-a", opened.SessionId);
        }

        Assert.True(SessionStore.IsValidSessionId("20261231-001234_ab12cd34"));
        Assert.True(SessionStore.IsValidSessionId("fixed-id"));
        Assert.False(SessionStore.IsValidSessionId(""));
        Assert.False(SessionStore.IsValidSessionId("   "));
        Assert.False(SessionStore.IsValidSessionId("../escape"));
        Assert.False(SessionStore.IsValidSessionId("a/b"));
        Assert.False(SessionStore.IsValidSessionId("a\\b"));
    }

    [Fact]
    public void Selector_Resolve_CurrentSpecificInvalidAndMissing()
    {
        var cwd = Cwd("proj");
        CreateSession(cwd, "s-one");

        Assert.True(SessionSelector.TryResolve("wait://session/current", SessionsRoot, "s-one", out var resolved));
        Assert.Equal("s-one", resolved);

        Assert.True(SessionSelector.TryResolve("wait://session/s-one", SessionsRoot, null, out resolved));
        Assert.Equal("s-one", resolved);

        var missingCurrent = SessionSelector.Resolve("wait://session/current", SessionsRoot, null);
        Assert.Equal(SessionSelectorStatus.MissingCurrent, missingCurrent.Status);

        var missing = SessionSelector.Resolve("wait://session/does-not-exist", SessionsRoot, null);
        Assert.Equal(SessionSelectorStatus.NotFound, missing.Status);
        Assert.Contains("Session not found", missing.Error);

        Assert.Equal(
            SessionSelectorStatus.InvalidId,
            SessionSelector.Resolve("wait://session/../escape", SessionsRoot, "s-one").Status);
        Assert.Equal(
            SessionSelectorStatus.InvalidId,
            SessionSelector.Resolve("wait://session/a/b", SessionsRoot, "s-one").Status);
        Assert.Equal(
            SessionSelectorStatus.InvalidId,
            SessionSelector.Resolve("wait://session/", SessionsRoot, "s-one").Status);
        Assert.Equal(
            SessionSelectorStatus.InvalidPath,
            SessionSelector.Resolve("local://1.log", SessionsRoot, "s-one").Status);
        Assert.False(SessionSelector.TryResolve("wait://session/current", SessionsRoot, "../bad", out _));
        Assert.False(SessionSelector.TryResolve("wait://session/s-one", Path.Combine(_root, "no-root"), null, out _));
    }

    [Fact]
    public void Selector_RenderSessionText_IncludesHeaderEntriesAndNoBase64()
    {
        var cwd = Cwd("render");
        var imageBytes = new byte[] { 1, 2, 3, 4 };
        var base64 = Convert.ToBase64String(imageBytes);
        string sessionId;
        string rendered;
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-render", model: "fake/model"))
        {
            sessionId = store.SessionId;
            store.AppendUserMessage("hello world", images: [new SessionImage { MimeType = "image/png", DataBase64 = base64 }]);
            store.AppendAssistantMessage(
                "answer text",
                thinking: "thought process",
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{\"path\":\"a.txt\"}" }],
                usage: new SessionUsage { Input = 10, Output = 5, CacheRead = 2, TotalTokens = 15 },
                stopReason: "toolUse");
            store.AppendToolResult("c1", "read", "file body");
            store.AppendCompaction("summary text", 100, 50, method: "manual");
            store.AppendTitleChange("My Title", "manual");
            store.AppendModelChange("fake/model2");

            rendered = SessionSelector.RenderSessionText(store);
            Assert.Equal("s-render", sessionId);
        }

        Assert.StartsWith("# session s-render\n", rendered);
        Assert.Contains("cwd: " + Path.GetFullPath(cwd), rendered);
        Assert.Contains("title: My Title", rendered);
        Assert.Contains("model: fake/model2", rendered);
        Assert.Contains("version: 2", rendered);
        Assert.Contains("## message 1 [user]", rendered);
        Assert.Contains("hello world", rendered);
        Assert.Contains("## message 2 [assistant]", rendered);
        Assert.Contains("stop=toolUse", rendered);
        Assert.Contains("usage: input=10 output=5 cacheRead=2 cacheWrite=0 total=15", rendered);
        Assert.Contains("[thinking]\nthought process", rendered);
        Assert.Contains("[toolCall c1] read {\"path\":\"a.txt\"}", rendered);
        Assert.Contains("## message 3 [toolResult] tool=read call=c1 error=false", rendered);
        Assert.Contains("file body", rendered);
        Assert.Contains("## compaction", rendered);
        Assert.Contains("summary text", rendered);
        Assert.Contains("[image image/png 4 bytes blob=", rendered);
        Assert.Contains("## title_change [manual] My Title", rendered);
        Assert.Contains("## model_change fake/model2", rendered);
        Assert.DoesNotContain(base64, rendered);
    }

    [Fact]
    public void Selector_RenderSessionText_EmptySessionStillValid()
    {
        var cwd = Cwd("empty");
        using var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-empty");
        var rendered = SessionSelector.RenderSessionText(store);
        Assert.StartsWith("# session s-empty\n", rendered);
        Assert.DoesNotContain("## message", rendered);
    }

    [Fact]
    public void Admin_List_OrdersByUpdatedDescFiltersAndLimits()
    {
        var cwdA = Cwd("list-a");
        var cwdB = Cwd("list-b");
        var fileOld = CreateSession(cwdA, "s-old");
        var fileMid = CreateSession(cwdB, "s-mid");
        var fileNew = CreateSession(cwdA, "s-new");
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(fileOld, now.AddHours(-2));
        File.SetLastWriteTimeUtc(fileMid, now.AddMinutes(-10));
        File.SetLastWriteTimeUtc(fileNew, now);

        var all = SessionAdmin.List(SessionsRoot);
        Assert.Equal(["s-new", "s-mid", "s-old"], all.Select(static s => s.Id).ToArray());

        var newest = all[0];
        Assert.Equal(Path.GetFullPath(cwdA), newest.Cwd);
        Assert.Equal("fake/model", newest.Model);
        Assert.True(newest.MessageCount >= 1);
        Assert.True(newest.SizeBytes > 0);
        Assert.False(newest.Locked);
        Assert.Equal(fileNew, newest.FilePath);

        var filtered = SessionAdmin.List(SessionsRoot, cwdFilter: cwdA);
        Assert.Equal(["s-new", "s-old"], filtered.Select(static s => s.Id).ToArray());

        var limited = SessionAdmin.List(SessionsRoot, limit: 2);
        Assert.Equal(["s-new", "s-mid"], limited.Select(static s => s.Id).ToArray());

        Assert.NotNull(SessionAdmin.Describe(SessionsRoot, "s-mid"));
        Assert.Null(SessionAdmin.Describe(SessionsRoot, "missing"));
        Assert.Empty(SessionAdmin.List(Path.Combine(_root, "no-such-root")));
    }

    [Fact]
    public void Admin_List_ReportsLockedState()
    {
        var cwd = Cwd("locked");
        CreateSession(cwd, "s-locked");
        Assert.False(SessionAdmin.List(SessionsRoot).Single().Locked);

        Assert.True(SessionLock.TryAcquire("s-locked", SessionsRoot, out var lockHandle));
        try
        {
            var info = Assert.Single(SessionAdmin.List(SessionsRoot));
            Assert.True(info.Locked);
            var show = SessionAdmin.CreateShowData(SessionsRoot, SessionStore.Open(SessionsRoot, "s-locked")!);
            Assert.True(show.Locked);
        }
        finally
        {
            lockHandle!.Release();
        }

        Assert.False(SessionAdmin.List(SessionsRoot).Single().Locked);
    }

    [Fact]
    public void Admin_ShowAndExport_ProduceReadableOutputs()
    {
        var cwd = Cwd("show");
        string sessionId;
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-show", model: "fake/model"))
        {
            sessionId = store.SessionId;
            store.AppendUserMessage("first user line");
            store.AppendAssistantMessage("assistant reply", thinking: "hidden thought", stopReason: "stop");
            store.AppendUserMessage("second user line");
            store.AppendAssistantMessage("final answer", stopReason: "stop");
        }

        using var opened = SessionStore.Open(SessionsRoot, sessionId);
        Assert.NotNull(opened);
        var show = SessionAdmin.RenderShow(opened!);
        Assert.Contains("Session: s-show", show);
        Assert.Contains("Title: (untitled)", show);
        Assert.Contains("## message 1 [user]", show);
        Assert.Contains("first user line", show);
        Assert.Contains("hidden thought", show);
        Assert.Contains("## message 4 [assistant]", show);

        var limited = SessionAdmin.RenderShow(opened!, limit: 1);
        Assert.Contains("showing last 1", limited);
        Assert.Contains("final answer", limited);
        Assert.DoesNotContain("first user line", limited);

        var showData = SessionAdmin.CreateShowData(SessionsRoot, opened!, limit: 1);
        Assert.Equal(4, showData.MessageCount);
        Assert.True(showData.SizeBytes > 0);
        Assert.Contains(showData.Entries, static e => e.Type == SessionEventTypes.Message && e.StopReason == "stop");
        Assert.DoesNotContain(showData.Entries, static e =>
            e.Type == SessionEventTypes.Message && e.Content is not null
            && e.Content.Any(static p => p.Type == "text" && p.Text == "first user line"));

        var export = SessionAdmin.CreateExportData(opened!);
        Assert.Equal(4, export.Messages.Count);
        Assert.Equal("s-show", export.Header.Id);

        var markdown = SessionAdmin.RenderMarkdown(opened!);
        Assert.Contains("# s-show", markdown);
        Assert.Contains("## User (message 1)", markdown);
        Assert.Contains("first user line", markdown);
        Assert.Contains("## Assistant (message 4)", markdown);
        Assert.Contains("final answer", markdown);
        Assert.Contains("_thinking:_", markdown);

        var filtered = SessionAdmin.FilterEntries(opened!.Entries, 2);
        Assert.Equal(2, filtered.Count(static e => e.Type == SessionEventTypes.Message));
        Assert.Contains(filtered, static e => e.Type == SessionEventTypes.Message && e.Content is not null
            && e.Content.Any(static p => p.Type == "text" && p.Text == "second user line"));
    }
}
