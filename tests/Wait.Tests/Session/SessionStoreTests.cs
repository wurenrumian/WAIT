using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;
using Wait.Tests.Support;

namespace Wait.Tests.Session;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _root;

    public SessionStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "wait-session-tests-" + Guid.NewGuid().ToString("N")[..12]);
    }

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

    private string CreateCwd(string name)
    {
        var cwd = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(cwd);
        return cwd;
    }

    private static string? EntryText(SessionLogEntry entry) =>
        entry.Content?.Where(static p => p.Type == "text").Select(static p => p.Text ?? "").FirstOrDefault();

    [Fact]
    public void Create_Append_Reopen_RoundTripsEntriesAndRawMessages()
    {
        var cwd = CreateCwd("proj-a");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string filePath;
        IReadOnlyList<ChatMessage> rawBefore;

        using (var store = SessionStore.Create(
                   sessionsRoot,
                   cwd,
                   meta: new Dictionary<string, string> { ["model"] = "magpie/test-a" }))
        {
            sessionId = store.SessionId;
            filePath = store.FilePath;

            Assert.Matches(@"^\d{8}-\d{6}_[0-9a-f]{8}$", sessionId);
            Assert.Equal(Path.GetFullPath(cwd), store.Cwd);
            Assert.True(Directory.Exists(store.SessionDirectory));
            Assert.True(Directory.Exists(store.LogsDirectory));
            Assert.True(File.Exists(store.FilePath));
            Assert.Empty(store.LoadWarnings);
            Assert.Empty(store.Reductions);
            Assert.Empty(store.Entries);

            Assert.Equal("session", store.Header.Type);
            Assert.Equal(2, store.Header.Version);
            Assert.Equal(sessionId, store.Header.Id);
            Assert.Equal(Path.GetFullPath(cwd), store.Header.Cwd);
            Assert.Equal("magpie/test-a", store.Header.Model);
            Assert.Null(store.Header.Title);
            Assert.Null(store.Header.TitleSource);
            Assert.True(store.Header.Timestamp > 0);

            var firstLine = SessionTestFile.ReadLines(store.FilePath).First();
            using (var headerDoc = JsonDocument.Parse(firstLine))
            {
                var root = headerDoc.RootElement;
                Assert.Equal("session", root.GetProperty("type").GetString());
                Assert.Equal(2, root.GetProperty("version").GetInt32());
                Assert.Equal(sessionId, root.GetProperty("id").GetString());
                Assert.Equal(Path.GetFullPath(cwd), root.GetProperty("cwd").GetString());
                Assert.Equal("magpie/test-a", root.GetProperty("model").GetString());
                Assert.Equal(JsonValueKind.Null, root.GetProperty("title").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("titleSource").ValueKind);
                Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", root.GetProperty("timestamp").GetString());
            }

            var imageBytes = new byte[] { 1, 2, 3, 4 };
            var userImage = new SessionImage { MimeType = "image/png", DataBase64 = Convert.ToBase64String(imageBytes) };
            var toolImage = new SessionImage { MimeType = "image/jpeg", DataBase64 = Convert.ToBase64String(new byte[] { 9, 8 }) };

            var userId = store.AppendUserMessage("hello", [userImage]);
            var assistantId = store.AppendAssistantMessage(
                "hi",
                thinking: "thought",
                thinkingSignature: "sig",
                encryptedReasoning: "enc",
                toolCalls: [new SessionToolCall { CallId = "call_1", Name = "read", ArgumentsJson = "{\"path\":\"a\"}" }],
                usage: new SessionUsage { Input = 12, Output = 3, CacheRead = 1, CacheWrite = 0, TotalTokens = 16 },
                stopReason: "toolUse");
            var toolId = store.AppendToolResult("call_1", "read", "file body", isError: false, images: [toolImage]);
            var encryptedOnlyId = store.AppendAssistantMessage(null, encryptedReasoning: "enc2");
            store.AppendCompaction("summary", 100, 40);

            Assert.Equal(5, store.Entries.Count);
            Assert.StartsWith("evt-", userId);
            Assert.NotEqual(userId, assistantId);
            Assert.NotEqual(assistantId, toolId);

            Assert.Null(store.Entries[0].ParentId);
            Assert.Equal(userId, store.Entries[1].ParentId);
            Assert.Equal(assistantId, store.Entries[2].ParentId);
            Assert.Equal(toolId, store.Entries[3].ParentId);
            Assert.Equal(encryptedOnlyId, store.Entries[4].ParentId);
            Assert.All(store.Entries, e => Assert.True(e.Timestamp > 0));

            rawBefore = store.BuildRawMessages("sys");
            Assert.Equal(5, rawBefore.Count); // system + 4 messages; compaction without targets is not applied
            Assert.Equal("system", rawBefore[0].Id);
            Assert.Equal(ChatRole.System, rawBefore[0].Role);
            Assert.Equal("sys", Assert.IsType<TextPart>(Assert.Single(rawBefore[0].Parts)).Text);

            var user = rawBefore[1];
            Assert.Equal(userId, user.Id);
            Assert.Equal(ChatRole.User, user.Role);
            Assert.Equal(2, user.Parts.Count);
            Assert.Equal("hello", Assert.IsType<TextPart>(user.Parts[0]).Text);
            var decodedUserImage = Assert.IsType<ImagePart>(user.Parts[1]);
            Assert.Equal("image/png", decodedUserImage.MimeType);
            Assert.Equal(imageBytes, decodedUserImage.Data);

            var assistant = rawBefore[2];
            Assert.Equal(assistantId, assistant.Id);
            Assert.Equal(ChatRole.Assistant, assistant.Role);
            Assert.Equal(3, assistant.Parts.Count);
            var thinking = Assert.IsType<ThinkingPart>(assistant.Parts[0]);
            Assert.Equal("thought", thinking.Text);
            Assert.Equal("sig", thinking.Signature);
            Assert.Equal("enc", thinking.EncryptedData);
            Assert.Equal("hi", Assert.IsType<TextPart>(assistant.Parts[1]).Text);
            var toolUse = Assert.IsType<ToolUsePart>(assistant.Parts[2]);
            Assert.Equal("call_1", toolUse.CallId);
            Assert.Equal("read", toolUse.Name);
            Assert.Equal("{\"path\":\"a\"}", toolUse.ArgumentsJson);

            var tool = rawBefore[3];
            Assert.Equal(toolId, tool.Id);
            Assert.Equal(ChatRole.Tool, tool.Role);
            var toolResult = Assert.IsType<ToolResultPart>(Assert.Single(tool.Parts));
            Assert.Equal("call_1", toolResult.CallId);
            Assert.Equal("file body", toolResult.Content);
            Assert.False(toolResult.IsError);
            var decodedToolImage = Assert.Single(toolResult.Images!);
            Assert.Equal("image/jpeg", decodedToolImage.MimeType);
            Assert.Equal(new byte[] { 9, 8 }, decodedToolImage.Data);

            var encryptedOnly = rawBefore[4];
            Assert.Equal(encryptedOnlyId, encryptedOnly.Id);
            var enc = Assert.IsType<ThinkingPart>(Assert.Single(encryptedOnly.Parts));
            Assert.Equal("", enc.Text);
            Assert.Null(enc.Signature);
            Assert.Equal("enc2", enc.EncryptedData);
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        Assert.Empty(reopened!.LoadWarnings);
        Assert.Equal(sessionId, reopened.SessionId);
        Assert.Equal(filePath, reopened.FilePath);
        Assert.Equal(Path.GetFullPath(cwd), reopened.Cwd);
        Assert.Equal("magpie/test-a", reopened.Header.Model);
        Assert.Equal(5, reopened.Entries.Count);
        Assert.Empty(reopened.Reductions);

        var rawAfter = reopened.BuildRawMessages("sys");
        AssertRawEqual(rawBefore, rawAfter);

        var rawWithoutSystem = reopened.BuildRawMessages();
        Assert.Equal(rawBefore.Count - 1, rawWithoutSystem.Count);
        Assert.Equal(ChatRole.User, rawWithoutSystem[0].Role);
    }

    [Fact]
    public void Open_FindsById_AndOpenLatest_PicksNewestForCwd()
    {
        var cwd = CreateCwd("proj-b");
        var otherCwd = CreateCwd("proj-other");
        var sessionsRoot = Path.Combine(_root, "sessions");

        using (var first = SessionStore.Create(sessionsRoot, cwd, sessionId: "20240101-000000_aaaaaaaa"))
        {
            first.AppendUserMessage("older");
        }

        string newerId;
        using (var second = SessionStore.Create(sessionsRoot, cwd, sessionId: "20250101-000000_bbbbbbbb"))
        {
            newerId = second.SessionId;
            second.AppendUserMessage("newer");
        }

        using (var other = SessionStore.Create(sessionsRoot, otherCwd, sessionId: "20260101-000000_cccccccc"))
        {
            other.AppendUserMessage("other cwd");
        }

        using var latest = SessionStore.OpenLatest(sessionsRoot, cwd);
        Assert.NotNull(latest);
        Assert.Equal(newerId, latest!.SessionId);
        Assert.Contains(latest.Entries, e => EntryText(e) == "newer");

        using var byId = SessionStore.Open(sessionsRoot, "20240101-000000_aaaaaaaa");
        Assert.NotNull(byId);
        Assert.Contains(byId!.Entries, e => EntryText(e) == "older");

        using var byIdWithSuffix = SessionStore.Open(sessionsRoot, newerId + ".jsonl");
        Assert.NotNull(byIdWithSuffix);
        Assert.Equal(newerId, byIdWithSuffix!.SessionId);

        Assert.Null(SessionStore.Open(sessionsRoot, "does-not-exist"));
        Assert.Null(SessionStore.Open(Path.Combine(_root, "missing-root"), newerId));
        Assert.Null(SessionStore.OpenLatest(sessionsRoot, CreateCwd("proj-empty")));
        Assert.Null(SessionStore.OpenLatest(Path.Combine(_root, "missing-root"), cwd));
    }

    [Fact]
    public void Open_CrashTruncatedLine_IsSkippedAndLaterAppendSurvivesReopen()
    {
        var cwd = CreateCwd("proj-crash");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string path;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            path = store.FilePath;
            store.AppendUserMessage("first");
        }

        // Simulate a crash that left a half-written JSON line without trailing newline.
        const string truncated = "{\"type\":\"message\",\"id\":\"broken\",\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"tr";
        File.AppendAllText(path, truncated, Encoding.UTF8);
        var corruptSnapshot = File.ReadAllText(path);

        using (var reopened = SessionStore.Open(sessionsRoot, sessionId))
        {
            Assert.NotNull(reopened);
            Assert.NotEmpty(reopened!.LoadWarnings);
            Assert.Single(reopened.Entries); // first
            Assert.DoesNotContain(reopened.Entries, e => e.Id == "broken");
            Assert.Contains(reopened.Entries, e => EntryText(e) == "first");
            Assert.Contains(reopened.Entries, e => EntryText(e) == "first" && e.Id.StartsWith("evt-", StringComparison.Ordinal));

            reopened.AppendUserMessage("after crash");
        }

        var afterAppend = File.ReadAllText(path);
        Assert.StartsWith(corruptSnapshot, afterAppend, StringComparison.Ordinal); // append-only, prefix intact
        Assert.EndsWith("\n", afterAppend);

        using var third = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(third);
        Assert.NotEmpty(third!.LoadWarnings);
        Assert.Equal(2, third.Entries.Count); // first + after crash (bad line still skipped)
        Assert.Equal("first", EntryText(third.Entries[0]));
        Assert.Equal("after crash", EntryText(third.Entries[1]));
        Assert.DoesNotContain(third.Entries, e => e.Id == "broken");
    }

    [Fact]
    public void Open_FileWithoutTrailingNewline_AppendSeparatesLinesAndReopensCleanly()
    {
        var cwd = CreateCwd("proj-nonewline");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string path;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            path = store.FilePath;
            store.AppendUserMessage("one");
        }

        // Valid complete JSON line but with the final '\n' stripped (legacy writer / manual edit).
        var content = File.ReadAllText(path).TrimEnd('\n');
        File.WriteAllText(path, content, new UTF8Encoding(false));
        Assert.False(File.ReadAllText(path).EndsWith('\n'));

        using (var reopened = SessionStore.Open(sessionsRoot, sessionId))
        {
            Assert.NotNull(reopened);
            Assert.Empty(reopened!.LoadWarnings);
            Assert.Single(reopened.Entries);
            reopened.AppendUserMessage("two");
        }

        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, line =>
        {
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.TryGetProperty("type", out _));
        });

        using var third = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(third);
        Assert.Empty(third!.LoadWarnings);
        Assert.Equal(2, third.Entries.Count);
        Assert.Equal("two", EntryText(third.Entries[1]));
    }

    [Fact]
    public void AppendReduction_PersistsRawOriginal_AndReopensWithSameReductions()
    {
        var cwd = CreateCwd("proj-reduction");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string userId;
        string assistantId;
        string toolId;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            userId = store.AppendUserMessage("original user text");
            assistantId = store.AppendAssistantMessage(
                "original assistant text",
                thinking: "long thinking",
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" }]);
            toolId = store.AppendToolResult("c1", "read", "big output");

            var reduction = new ReductionEntry(
                "red-1",
                "prune",
                [userId, assistantId, toolId],
                ReplacementText: "brief",
                ReplacementRef: null,
                DropPartKinds: ["thinking"],
                TokensBefore: 100,
                TokensAfter: 20,
                CreatedAt: 1_700_000_000_000);
            var eventId = store.AppendReduction(reduction);

            Assert.StartsWith("evt-", eventId);
            Assert.NotEqual("red-1", eventId);
            var inMemory = Assert.Single(store.Reductions);
            Assert.Equal("red-1", inMemory.Id);
            Assert.Equal("prune", inMemory.Kind);
            Assert.Equal<IReadOnlyList<string>>([userId, assistantId, toolId], inMemory.TargetEventIds);
            Assert.Equal("brief", inMemory.ReplacementText);
            Assert.Null(inMemory.ReplacementRef);
            Assert.Equal<IReadOnlyList<string>>(["thinking"], inMemory.DropPartKinds!);
            Assert.Equal(100, inMemory.TokensBefore);
            Assert.Equal(20, inMemory.TokensAfter);
            Assert.Equal(1_700_000_000_000, inMemory.CreatedAt);

            // Raw replay is untouched by reductions.
            var raw = store.BuildRawMessages();
            var rawUser = raw.Single(m => m.Id == userId);
            Assert.Equal("original user text", Assert.IsType<TextPart>(Assert.Single(rawUser.Parts)).Text);
            var rawAssistant = raw.Single(m => m.Id == assistantId);
            Assert.Contains(rawAssistant.Parts, p => p is ThinkingPart);
            Assert.Contains(rawAssistant.Parts, p => p is TextPart { Text: "original assistant text" });
            Assert.Contains(rawAssistant.Parts, p => p is ToolUsePart { CallId: "c1" });
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        var persisted = Assert.Single(reopened!.Reductions);
        Assert.Equal("red-1", persisted.Id);
        Assert.Equal("prune", persisted.Kind);
        Assert.Equal<IReadOnlyList<string>>([userId, assistantId, toolId], persisted.TargetEventIds);
        Assert.Equal("brief", persisted.ReplacementText);
        Assert.Null(persisted.ReplacementRef);
        Assert.Equal<IReadOnlyList<string>>(["thinking"], persisted.DropPartKinds!);
        Assert.Equal(100, persisted.TokensBefore);
        Assert.Equal(20, persisted.TokensAfter);
        Assert.Equal(1_700_000_000_000, persisted.CreatedAt);

        // Original entries remain intact on disk.
        var fileText = SessionTestFile.ReadAllText(reopened.FilePath);
        Assert.Contains("original user text", fileText);
        Assert.Contains("original assistant text", fileText);
        Assert.Contains("big output", fileText);
        Assert.Contains("\"type\":\"reduction\"", fileText);
        Assert.Contains("\"kind\":\"prune\"", fileText);

        var rawAfter = reopened.BuildRawMessages();
        Assert.Contains(rawAfter, m => m.Id == userId && m.Parts.OfType<TextPart>().Single().Text == "original user text");
        Assert.Contains(rawAfter, m => m.Id == toolId && m.Parts.OfType<ToolResultPart>().Single().Content == "big output");

        // Applying the replayed reduction on top yields the trimmed view without mutating raw messages.
        var applied = ReductionReplayer.Apply(rawAfter, reopened.Reductions);
        var appliedAssistant = applied.Single(m => m.Id == assistantId);
        Assert.DoesNotContain(appliedAssistant.Parts, p => p is ThinkingPart);
        Assert.Equal("brief", appliedAssistant.Parts.OfType<TextPart>().Single().Text);
        Assert.Single(appliedAssistant.Parts.OfType<ToolUsePart>());
        var appliedTool = applied.Single(m => m.Id == toolId);
        Assert.Equal("brief", appliedTool.Parts.OfType<ToolResultPart>().Single().Content);
        ReductionReplayer.ValidateInvariants(applied);
    }

    [Fact]
    public void UnknownTypeLine_IsToleratedAndSkippedWithWarning()
    {
        var cwd = CreateCwd("proj-unknown");
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string path;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            path = store.FilePath;
            store.AppendUserMessage("known");
        }

        File.AppendAllText(
            path,
            "{\"type\":\"future_event\",\"id\":\"f1\",\"text\":\"ignore me\"}\n",
            new UTF8Encoding(false));

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        var warning = Assert.Single(reopened!.LoadWarnings);
        Assert.Contains("unknown", warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(reopened.Entries, e => e.Type == "future_event");
        Assert.Contains(reopened.Entries, e => EntryText(e) == "known");
        Assert.Single(reopened.Entries);
    }

    [Fact]
    public void Create_RejectsPathTraversalSessionIds_AndDuplicateCreate()
    {
        var cwd = CreateCwd("proj-invalid");
        var sessionsRoot = Path.Combine(_root, "sessions");

        Assert.Throws<ArgumentException>(() => SessionStore.Create(sessionsRoot, cwd, sessionId: "../escape"));
        Assert.Throws<ArgumentException>(() => SessionStore.Create(sessionsRoot, cwd, sessionId: "a/b"));
        Assert.Throws<ArgumentException>(() => SessionStore.Create(sessionsRoot, cwd, sessionId: "a\\b"));
        Assert.Throws<ArgumentException>(() => SessionStore.Create(sessionsRoot, cwd, sessionId: "   "));

        using var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "fixed-id");
        var ex = Assert.Throws<IOException>(() => SessionStore.Create(sessionsRoot, cwd, sessionId: "fixed-id"));
        Assert.Contains("already exists", ex.Message);
    }

    [Fact]
    public void ResolveRoot_PrefersOverride_ThenEnv_ThenUserProfileDefault()
    {
        var previous = Environment.GetEnvironmentVariable("WAIT_SESSION_DIR");
        try
        {
            var overrideDir = Path.Combine(_root, "override");
            Assert.Equal(Path.GetFullPath(overrideDir), SessionStore.ResolveRoot(overrideDir));

            var envDir = Path.Combine(_root, "env-sessions");
            Environment.SetEnvironmentVariable("WAIT_SESSION_DIR", envDir);
            Assert.Equal(Path.GetFullPath(envDir), SessionStore.ResolveRoot(null));
            Assert.Equal(Path.GetFullPath(envDir), SessionStore.ResolveRoot(""));
            Assert.Equal(Path.GetFullPath(overrideDir), SessionStore.ResolveRoot(overrideDir));

            Environment.SetEnvironmentVariable("WAIT_SESSION_DIR", null);
            var expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config",
                "wait",
                "sessions");
            Assert.Equal(expected, SessionStore.ResolveRoot(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WAIT_SESSION_DIR", previous);
        }
    }

    [Fact]
    public void ConcurrentAppends_AreThreadSafe_AndAllPersisted()
    {
        var cwd = CreateCwd("proj-concurrent");
        var sessionsRoot = Path.Combine(_root, "sessions");
        using var store = SessionStore.Create(sessionsRoot, cwd);

        Parallel.For(0, 40, i =>
        {
            if (i % 2 == 0)
            {
                store.AppendUserMessage("u" + i);
            }
            else
            {
                store.AppendAssistantMessage("a" + i);
            }
        });

        Assert.Equal(40, store.Entries.Count);
        Assert.Equal(40, store.Entries.Select(e => e.Id).Distinct().Count());

        using var reopened = SessionStore.Open(sessionsRoot, store.SessionId);
        Assert.NotNull(reopened);
        Assert.Equal(40, reopened!.Entries.Count);
        Assert.Equal(40, reopened.Entries.Select(e => e.Id).Distinct().Count());
        Assert.Empty(reopened.LoadWarnings);
    }

    [Fact]
    public void Dispose_ThenAppend_IsIgnoredSafely()
    {
        var cwd = CreateCwd("proj-dispose");
        var sessionsRoot = Path.Combine(_root, "sessions");
        var store = SessionStore.Create(sessionsRoot, cwd);
        var bytesBefore = SessionTestFile.ReadAllBytes(store.FilePath);
        store.Dispose();
        Assert.Equal(string.Empty, store.AppendUserMessage("nope"));
        Assert.Equal(string.Empty, store.AppendAssistantMessage("nope"));
        Assert.Equal(string.Empty, store.AppendToolResult("c", "t", "o"));
        Assert.Equal(string.Empty, store.AppendTitleChange("nope"));
        Assert.Equal(string.Empty, store.AppendModelChange("fake/test"));
        Assert.Equal(string.Empty, store.AppendModelUsage("title", "fake/test", null, 1));
        Assert.Equal(string.Empty, store.AppendReduction(new ReductionEntry("r", "shake", ["x"], null, null, null, 0, 0, 0)));
        Assert.Equal(string.Empty, store.AppendCompaction("s", 0, 0));
        Assert.Equal(string.Empty, store.AppendToolExecutionStart("c", "shell", 1));
        Assert.Equal(string.Empty, store.AppendSessionExit("normal", "normal"));
        Assert.Empty(store.Entries);
        Assert.Equal(bytesBefore, SessionTestFile.ReadAllBytes(store.FilePath));
    }

    private static void AssertRawEqual(IReadOnlyList<ChatMessage> expected, IReadOnlyList<ChatMessage> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Id, actual[i].Id);
            Assert.Equal(expected[i].Role, actual[i].Role);
            Assert.Equal(expected[i].Parts.Count, actual[i].Parts.Count);
            for (var p = 0; p < expected[i].Parts.Count; p++)
            {
                AssertPartEqual(expected[i].Parts[p], actual[i].Parts[p]);
            }
        }
    }

    private static void AssertPartEqual(ContentPart expected, ContentPart actual)
    {
        switch (expected)
        {
            case TextPart text:
                Assert.Equal(text, Assert.IsType<TextPart>(actual));
                break;
            case ThinkingPart thinking:
                Assert.Equal(thinking, Assert.IsType<ThinkingPart>(actual));
                break;
            case ImagePart image:
                var actualImage = Assert.IsType<ImagePart>(actual);
                Assert.Equal(image.MimeType, actualImage.MimeType);
                Assert.Equal(image.Data, actualImage.Data);
                Assert.Equal(image.Ref, actualImage.Ref);
                break;
            case ToolUsePart toolUse:
                Assert.Equal(toolUse, Assert.IsType<ToolUsePart>(actual));
                break;
            case ToolResultPart toolResult:
                var actualResult = Assert.IsType<ToolResultPart>(actual);
                Assert.Equal(toolResult.CallId, actualResult.CallId);
                Assert.Equal(toolResult.Content, actualResult.Content);
                Assert.Equal(toolResult.IsError, actualResult.IsError);
                if (toolResult.Images is null)
                {
                    Assert.Null(actualResult.Images);
                }
                else
                {
                    Assert.NotNull(actualResult.Images);
                    Assert.Equal(toolResult.Images.Count, actualResult.Images!.Count);
                    for (var i = 0; i < toolResult.Images.Count; i++)
                    {
                        Assert.Equal(toolResult.Images[i].MimeType, actualResult.Images[i].MimeType);
                        Assert.Equal(toolResult.Images[i].Data, actualResult.Images[i].Data);
                    }
                }

                break;
            default:
                Assert.Fail("Unexpected content part type: " + expected.GetType().Name);
                break;
        }
    }

    [Fact]
    public void Append200Entries_AndReopen_LinearAndConsistent()
    {
        var cwd = CreateCwd("perf-200");
        var sessionsRoot = Path.Combine(_root, "sessions");
        var payload = new string('p', 200);
        using (var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-linear-200"))
        {
            for (var i = 0; i < 100; i++)
            {
                store.AppendUserMessage($"user {i:D3} {payload}");
                store.AppendAssistantMessage($"assistant {i:D3} {payload}", stopReason: "stop");
            }

            Assert.Equal(200, store.Entries.Count);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var reopened = SessionStore.Open(sessionsRoot, "s-linear-200")!;
        stopwatch.Stop();

        Assert.Equal(200, reopened.Entries.Count);
        Assert.Equal("user 000 " + payload, EntryText(reopened.Entries[0]));
        Assert.Equal("assistant 099 " + payload, EntryText(reopened.Entries[199]));
        Assert.Empty(reopened.LoadWarnings);
        Assert.True(stopwatch.ElapsedMilliseconds < 2000, $"OpenPath 200 entries took {stopwatch.ElapsedMilliseconds} ms");

        using var reopenedAgain = SessionStore.Open(sessionsRoot, "s-linear-200")!;
        Assert.Equal(
            reopened.Entries.Select(static e => e.Id).ToArray(),
            reopenedAgain.Entries.Select(static e => e.Id).ToArray());
        Assert.Equal(
            reopened.Entries.Select(EntryText).ToArray(),
            reopenedAgain.Entries.Select(EntryText).ToArray());
    }

    [Fact]
    public void Seal_AppendsSingleExitAndRejectsLaterWrites()
    {
        var cwd = CreateCwd("sealed");
        var sessionsRoot = Path.Combine(_root, "sessions");
        using var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "s-sealed", model: "fake/model");
        store.AppendUserMessage("hello");

        Assert.True(store.Seal("normal", "normal", ["call_1"], out var error));
        Assert.Equal(string.Empty, error);

        // Every append entry point is rejected after sealing.
        Assert.Equal(string.Empty, store.AppendUserMessage("late message"));
        Assert.Equal(string.Empty, store.AppendTitleChange("late title"));
        Assert.Equal(string.Empty, store.AppendToolResult("call_1", "shell", "late result", false));
        Assert.False(store.Seal("normal", "normal", null, out var secondError));
        Assert.NotEqual(string.Empty, secondError);

        using var reopened = SessionStore.Open(sessionsRoot, "s-sealed");
        Assert.NotNull(reopened);
        Assert.Equal(2, reopened!.Entries.Count);
        var exit = Assert.Single(reopened.Entries, e => e.Type == SessionEventTypes.SessionExit);
        Assert.Equal("normal", exit.Reason);
        Assert.Equal("normal", exit.Kind);
        Assert.Equal(["call_1"], exit.PendingToolCalls!);
        Assert.Equal(exit.Id, reopened.Entries[^1].Id);
    }
}
