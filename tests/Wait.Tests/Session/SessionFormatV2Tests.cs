using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionFormatV2Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wait-v2-tests-" + Guid.NewGuid().ToString("N")[..12]);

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

    private static string PromptJson(int id, string sessionId, string text) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/prompt",
            @params = new
            {
                sessionId,
                prompt = new[] { new { type = "text", text } },
            },
        });

    private static List<JsonElement> ReadLines(string path)
    {
        var result = new List<JsonElement>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            result.Add(doc.RootElement.Clone());
        }

        return result;
    }

    private static string? SessionFile(RealAcpHarness h, string sessionId) =>
        Directory.GetFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).SingleOrDefault();

    [Fact]
    public void NewSession_WritesV2Header_EnvelopeAndAssistantFields()
    {
        var cwd = Path.Combine(_root, "work", "proj");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        string userText;
        string assistantText;

        using (var store = SessionStore.Create(sessionsRoot, cwd, sessionId: "20261231-001234_ab12cd34", model: "provider/model"))
        {
            var userId = store.AppendUserMessage("hello v2");
            var assistantId = store.AppendAssistantMessage(
                "hi",
                thinking: "why",
                thinkingSignature: "sig",
                toolCalls: [new SessionToolCall { CallId = "call_1", Name = "read", ArgumentsJson = "{\"path\":\"a.txt\"}" }],
                usage: new SessionUsage { Input = 11, Output = 4, CacheRead = 2, CacheWrite = 1, TotalTokens = 18 },
                stopReason: "toolUse",
                api: "openai-completions",
                provider: "provider",
                model: "provider/model");
            var toolId = store.AppendToolResult("call_1", "read", "file body", isError: false);
            userText = userId;
            assistantText = assistantId;
            Assert.NotEqual(userId, assistantId);
            Assert.NotEqual(assistantId, toolId);

            var docs = ReadLines(store.FilePath);
            Assert.Equal(4, docs.Count); // header + user + assistant + toolResult

            var header = docs[0];
            Assert.Equal("session", header.GetProperty("type").GetString());
            Assert.Equal(2, header.GetProperty("version").GetInt32());
            Assert.Equal("20261231-001234_ab12cd34", header.GetProperty("id").GetString());
            Assert.Equal(Path.GetFullPath(cwd), header.GetProperty("cwd").GetString());
            Assert.Equal("provider/model", header.GetProperty("model").GetString());
            Assert.Equal(JsonValueKind.Null, header.GetProperty("title").ValueKind);
            Assert.Equal(JsonValueKind.Null, header.GetProperty("titleSource").ValueKind);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", header.GetProperty("timestamp").GetString());

            var user = docs[1];
            Assert.Equal("message", user.GetProperty("type").GetString());
            Assert.Equal("user", user.GetProperty("role").GetString());
            Assert.Equal(JsonValueKind.Null, user.GetProperty("parentId").ValueKind);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", user.GetProperty("timestamp").GetString());
            Assert.Equal("hello v2", user.GetProperty("content")[0].GetProperty("text").GetString());

            var assistant = docs[2];
            Assert.Equal("message", assistant.GetProperty("type").GetString());
            Assert.Equal("assistant", assistant.GetProperty("role").GetString());
            Assert.Equal(user.GetProperty("id").GetString(), assistant.GetProperty("parentId").GetString());
            Assert.Equal("openai-completions", assistant.GetProperty("api").GetString());
            Assert.Equal("provider", assistant.GetProperty("provider").GetString());
            Assert.Equal("provider/model", assistant.GetProperty("model").GetString());
            Assert.Equal("toolUse", assistant.GetProperty("stopReason").GetString());
            var usage = assistant.GetProperty("usage");
            Assert.Equal(11, usage.GetProperty("input").GetInt64());
            Assert.Equal(4, usage.GetProperty("output").GetInt64());
            Assert.Equal(2, usage.GetProperty("cacheRead").GetInt64());
            Assert.Equal(1, usage.GetProperty("cacheWrite").GetInt64());
            Assert.Equal(18, usage.GetProperty("totalTokens").GetInt64());

            var parts = assistant.GetProperty("content").EnumerateArray().ToList();
            Assert.Equal(3, parts.Count);
            Assert.Equal("thinking", parts[0].GetProperty("type").GetString());
            Assert.Equal("why", parts[0].GetProperty("thinking").GetString());
            Assert.Equal("sig", parts[0].GetProperty("signature").GetString());
            Assert.Equal("text", parts[1].GetProperty("type").GetString());
            Assert.Equal("hi", parts[1].GetProperty("text").GetString());
            Assert.Equal("toolCall", parts[2].GetProperty("type").GetString());
            Assert.Equal("call_1", parts[2].GetProperty("id").GetString());
            Assert.Equal("read", parts[2].GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Object, parts[2].GetProperty("arguments").ValueKind);
            Assert.Equal("a.txt", parts[2].GetProperty("arguments").GetProperty("path").GetString());

            var tool = docs[3];
            Assert.Equal("message", tool.GetProperty("type").GetString());
            Assert.Equal("toolResult", tool.GetProperty("role").GetString());
            Assert.Equal(assistant.GetProperty("id").GetString(), tool.GetProperty("parentId").GetString());
            Assert.Equal("call_1", tool.GetProperty("toolCallId").GetString());
            Assert.Equal("read", tool.GetProperty("toolName").GetString());
            Assert.False(tool.GetProperty("isError").GetBoolean());
            Assert.Equal("file body", tool.GetProperty("content")[0].GetProperty("text").GetString());
        }

        using var reopened = SessionStore.Open(sessionsRoot, "20261231-001234_ab12cd34");
        Assert.NotNull(reopened);
        Assert.Empty(reopened!.LoadWarnings);
        Assert.Equal("provider/model", reopened.Header.Model);
        Assert.Equal(2, reopened.Header.Version);
        var raw = reopened.BuildRawMessages();
        Assert.Equal(3, raw.Count);
        Assert.Equal(ChatRole.User, raw[0].Role);
        Assert.Equal(ChatRole.Assistant, raw[1].Role);
        Assert.Equal(ChatRole.Tool, raw[2].Role);
        Assert.Equal(userText, raw[0].Id);
        Assert.Equal(assistantText, raw[1].Id);
    }

    [Fact]
    public void Images_AreWrittenToContentAddressedBlobs_AndRestoredOnReopen()
    {
        var cwd = Path.Combine(_root, "work", "proj-img");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        var imageBytes = new byte[] { 10, 20, 30, 40, 50 };
        var expectedSha = SessionBlobStore.ComputeSha256(imageBytes);
        var image = new SessionImage { MimeType = "image/png", DataBase64 = Convert.ToBase64String(imageBytes) };
        var toolImage = new SessionImage { MimeType = "image/jpeg", DataBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }) };
        var toolSha = SessionBlobStore.ComputeSha256(new byte[] { 1, 2, 3 });

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            store.AppendUserMessage("look", [image]);
            store.AppendUserMessage("again", [image]); // duplicate content deduplicated
            store.AppendAssistantMessage(null, toolCalls: [new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{}" }]);
            store.AppendToolResult("c1", "read", "img", isError: false, images: [toolImage]);

            var docs = ReadLines(store.FilePath);
            var imagePart = docs[1].GetProperty("content")[1];
            Assert.Equal("image", imagePart.GetProperty("type").GetString());
            Assert.Equal("image/png", imagePart.GetProperty("mimeType").GetString());
            Assert.Equal(expectedSha, imagePart.GetProperty("blob").GetString());
            Assert.Equal(imageBytes.Length, imagePart.GetProperty("bytes").GetInt64());
            Assert.False(imagePart.TryGetProperty("dataBase64", out _));

            var blobPath = Path.Combine(store.SessionDirectory, "blobs", expectedSha);
            Assert.True(File.Exists(blobPath));
            Assert.Equal(imageBytes, File.ReadAllBytes(blobPath));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(store.SessionDirectory, "blobs")).Length);
            Assert.True(File.Exists(Path.Combine(store.SessionDirectory, "blobs", toolSha)));
        }

        using var reopened = SessionStore.Open(sessionsRoot, "x");
        Assert.Null(reopened); // wrong id, no session
        using var actual = SessionStore.OpenLatest(sessionsRoot, cwd);
        Assert.NotNull(actual);
        var messages = actual!.BuildRawMessages();
        Assert.Equal(4, messages.Count);
        var restored = Assert.IsType<ImagePart>(messages[0].Parts[1]);
        Assert.Equal("image/png", restored.MimeType);
        Assert.Equal(imageBytes, restored.Data);
        var toolResult = Assert.IsType<ToolResultPart>(Assert.Single(messages[3].Parts));
        Assert.Equal("img", toolResult.Content);
        Assert.Equal("image/jpeg", Assert.Single(toolResult.Images!).MimeType);
        Assert.Equal(new byte[] { 1, 2, 3 }, toolResult.Images![0].Data);
    }

    [Fact]
    public void BlobStore_ReadMissingOrInvalidKey_ReturnsNull()
    {
        var dir = Path.Combine(_root, "blob-store");
        Directory.CreateDirectory(dir);
        var blobs = new SessionBlobStore(dir);
        Assert.Null(blobs.Read("missing"));
        Assert.Null(blobs.Read("../escape"));
        Assert.Null(blobs.PathFor(new string('z', 64)));
        var bytes = Encoding.UTF8.GetBytes("blob-data");
        var key = blobs.Write(bytes);
        Assert.NotNull(key);
        Assert.True(blobs.Exists(key!));
        Assert.Equal(bytes, blobs.Read(key!));
        Assert.Equal(key, blobs.Write(bytes));
    }

    [Fact]
    public void TitleAndModelChanges_UpdateHeader_AndReplayOnOpen()
    {
        var cwd = Path.Combine(_root, "work", "proj-title");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;

        using (var store = SessionStore.Create(sessionsRoot, cwd, model: "fake/test"))
        {
            sessionId = store.SessionId;
            store.AppendTitleChange("First prompt title", "auto");
            store.AppendModelChange("fake/other", "high");
            store.AppendModelUsage("title", "fake/test", new SessionUsage { Input = 5, Output = 1, TotalTokens = 6 }, 42);

            Assert.Equal("First prompt title", store.Header.Title);
            Assert.Equal("auto", store.Header.TitleSource);
            Assert.Equal("fake/other", store.Header.Model);

            var docs = ReadLines(store.FilePath);
            var title = Assert.Single(docs, d => d.GetProperty("type").GetString() == "title_change");
            Assert.Equal("First prompt title", title.GetProperty("title").GetString());
            Assert.Equal("auto", title.GetProperty("source").GetString());
            var modelChange = Assert.Single(docs, d => d.GetProperty("type").GetString() == "model_change");
            Assert.Equal("fake/other", modelChange.GetProperty("model").GetString());
            Assert.Equal("high", modelChange.GetProperty("effort").GetString());
            var audit = Assert.Single(docs, d => d.GetProperty("type").GetString() == "model_usage");
            Assert.Equal("title", audit.GetProperty("purpose").GetString());
            Assert.Equal(42, audit.GetProperty("durationMs").GetInt64());
            Assert.Equal(6, audit.GetProperty("usage").GetProperty("totalTokens").GetInt64());
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        Assert.Equal("First prompt title", reopened!.Header.Title);
        Assert.Equal("auto", reopened.Header.TitleSource);
        Assert.Equal("fake/other", reopened.Header.Model);
        Assert.Empty(reopened.BuildRawMessages()); // model_change/title_change/model_usage are not chat messages
    }

    [Fact]
    public void Compaction_RecordsFirstKeptEntryId_AndReopenedViewHasSummaryPlusKeptTail()
    {
        var cwd = Path.Combine(_root, "work", "proj-compact");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string u2;
        string a2;
        string compactionId;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            var u1 = store.AppendUserMessage("old one");
            var a1 = store.AppendAssistantMessage("old answer");
            u2 = store.AppendUserMessage("kept question");
            a2 = store.AppendAssistantMessage("kept answer");
            compactionId = store.AppendCompaction(
                "SUMMARY-OF-OLD",
                tokensBefore: 120,
                tokensAfter: 40,
                targetEventIds: [u1, a1],
                firstKeptEntryId: u2,
                method: "manual");

            var docs = ReadLines(store.FilePath);
            var comp = Assert.Single(docs, d => d.GetProperty("type").GetString() == "compaction");
            Assert.Equal("SUMMARY-OF-OLD", comp.GetProperty("summary").GetString());
            Assert.Equal(u2, comp.GetProperty("firstKeptEntryId").GetString());
            Assert.Equal("manual", comp.GetProperty("method").GetString());
            Assert.Equal(120, comp.GetProperty("tokensBefore").GetInt64());
            Assert.Equal(40, comp.GetProperty("tokensAfter").GetInt64());
            Assert.Equal(2, comp.GetProperty("targetEventIds").GetArrayLength());
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        var raw = reopened!.BuildRawMessages();
        Assert.Equal(3, raw.Count);
        Assert.Equal(compactionId, raw[0].Id);
        Assert.Equal(Wait.Cli.Providers.ChatRole.User, raw[0].Role);
        Assert.Contains("SUMMARY-OF-OLD", Assert.Single(raw[0].Parts).ToString());
        Assert.Equal(u2, raw[1].Id);
        Assert.Equal(a2, raw[2].Id);

        // A compaction where everything is summarized leaves only the summary message.
        using var all = SessionStore.Create(sessionsRoot, Path.Combine(_root, "work", "proj-all"));
        var onlyU = all.AppendUserMessage("all old");
        var onlyA = all.AppendAssistantMessage("all answer");
        var allId = all.AppendCompaction("ALL-SUMMARY", 50, 10, [onlyU, onlyA], firstKeptEntryId: null, method: "auto");
        var allRaw = all.BuildRawMessages();
        Assert.Single(allRaw);
        Assert.Equal(allId, allRaw[0].Id);
        Assert.Contains("ALL-SUMMARY", Assert.Single(allRaw[0].Parts).ToString());
        var allLine = SessionTestFile.ReadLines(all.FilePath).Last();
        using (var allDoc = JsonDocument.Parse(allLine))
        {
            Assert.Equal(JsonValueKind.Null, allDoc.RootElement.GetProperty("firstKeptEntryId").ValueKind);
        }
    }

    [Fact]
    public void LegacyV1Session_Open_ConvertsFlatEntries_AndSkipsBadLines()
    {
        var cwd = Path.Combine(_root, "work", "proj-v1");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        var imageBytes = new byte[] { 7, 8, 9 };
        const string sessionId = "legacy-v1";

        using (var created = SessionStore.Create(sessionsRoot, cwd, sessionId: sessionId))
        {
            created.Dispose();
            var lines = new List<string>
            {
                JsonSerializer.Serialize(new
                {
                    type = "meta",
                    id = "evt-1-old",
                    timestamp = 1700000000000L,
                    meta = new Dictionary<string, string>
                    {
                        ["sessionId"] = sessionId,
                        ["cwd"] = cwd,
                        ["createdAt"] = "2026-01-02T03:04:05.000Z",
                        ["model"] = "legacy/model",
                    },
                }),
                JsonSerializer.Serialize(new
                {
                    type = "message",
                    id = "u1",
                    timestamp = 1700000000001L,
                    role = "user",
                    text = "legacy hello",
                    images = new[] { new { mimeType = "image/png", dataBase64 = Convert.ToBase64String(imageBytes) } },
                }),
                JsonSerializer.Serialize(new
                {
                    type = "message",
                    id = "a1",
                    timestamp = 1700000000002L,
                    role = "assistant",
                    text = "legacy answer",
                    thinking = "legacy thought",
                    thinkingSignature = "sig",
                    encryptedReasoning = "enc",
                    toolCalls = new[] { new { callId = "c1", name = "read", argumentsJson = "{\"path\":\"x\"}" } },
                }),
                JsonSerializer.Serialize(new
                {
                    type = "tool_result",
                    id = "t1",
                    timestamp = 1700000000003L,
                    callId = "c1",
                    toolName = "read",
                    output = "tool output",
                    isError = false,
                }),
                JsonSerializer.Serialize(new
                {
                    type = "reduction",
                    id = "r1",
                    timestamp = 1700000000004L,
                    reductionId = "red-legacy",
                    reductionKind = "prune",
                    targetEventIds = new[] { "a1" },
                    replacementText = "brief",
                    dropPartKinds = new[] { "thinking" },
                    tokensBefore = 10,
                    tokensAfter = 5,
                }),
                "{\"type\":\"future_event\",\"id\":\"f1\"}",
                "{\"type\":\"message\",\"id\":\"broken\",\"role\":\"user\",\"content\":[{\"type\":\"text\"",
            };
            File.WriteAllLines(created.FilePath, lines, new UTF8Encoding(false));
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        Assert.Equal(2, reopened!.LoadWarnings.Count);
        Assert.Equal(1, reopened.Header.Version);
        Assert.Equal(sessionId, reopened.Header.Id);
        Assert.Equal(cwd, reopened.Header.Cwd);
        Assert.Equal("legacy/model", reopened.Header.Model);
        Assert.Equal(
            DateTimeOffset.Parse("2026-01-02T03:04:05.000Z", CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
            reopened.Header.Timestamp);
        Assert.Equal(4, reopened.Entries.Count);
        var reduction = Assert.Single(reopened.Reductions);
        Assert.Equal("red-legacy", reduction.Id);
        Assert.Equal("prune", reduction.Kind);
        Assert.Equal("brief", reduction.ReplacementText);

        var raw = reopened.BuildRawMessages();
        Assert.Equal(3, raw.Count);
        Assert.Equal("u1", raw[0].Id);
        var userParts = raw[0].Parts;
        Assert.Equal("legacy hello", Assert.IsType<Wait.Cli.Providers.TextPart>(userParts[0]).Text);
        var restoredImage = Assert.IsType<Wait.Cli.Providers.ImagePart>(userParts[1]);
        Assert.Equal(imageBytes, restoredImage.Data);

        Assert.Equal("a1", raw[1].Id);
        var assistant = raw[1];
        var thinking = Assert.IsType<Wait.Cli.Providers.ThinkingPart>(assistant.Parts[0]);
        Assert.Equal("legacy thought", thinking.Text);
        Assert.Equal("sig", thinking.Signature);
        Assert.Equal("enc", thinking.EncryptedData);
        Assert.Equal("legacy answer", Assert.IsType<Wait.Cli.Providers.TextPart>(assistant.Parts[1]).Text);
        var toolUse = Assert.IsType<Wait.Cli.Providers.ToolUsePart>(assistant.Parts[2]);
        Assert.Equal("c1", toolUse.CallId);
        Assert.Equal("{\"path\":\"x\"}", toolUse.ArgumentsJson);

        Assert.Equal("t1", raw[2].Id);
        var toolResult = Assert.IsType<Wait.Cli.Providers.ToolResultPart>(Assert.Single(raw[2].Parts));
        Assert.Equal("c1", toolResult.CallId);
        Assert.Equal("tool output", toolResult.Content);

        // Appending to a loaded v1 session writes v2 entries chained from the last legacy entry.
        reopened.AppendUserMessage("new v2 message");
        var lastLine = SessionTestFile.ReadLines(reopened.FilePath).Last();
        using (var doc = JsonDocument.Parse(lastLine))
        {
            Assert.Equal("message", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal("r1", doc.RootElement.GetProperty("parentId").GetString());
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", doc.RootElement.GetProperty("timestamp").GetString());
        }
    }

    [Fact]
    public void LegacyV1Compaction_TargetEventIds_StillApplies()
    {
        var cwd = Path.Combine(_root, "work", "proj-v1-compact");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        const string sessionId = "legacy-v1-compact";

        using (var created = SessionStore.Create(sessionsRoot, cwd, sessionId: sessionId))
        {
            created.Dispose();
            var lines = new[]
            {
                JsonSerializer.Serialize(new
                {
                    type = "meta",
                    id = "evt-1-old",
                    timestamp = 1700000000000L,
                    meta = new Dictionary<string, string>
                    {
                        ["sessionId"] = sessionId,
                        ["cwd"] = cwd,
                        ["createdAt"] = "2026-01-02T03:04:05.000Z",
                    },
                }),
                JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = 1700000000001L, role = "user", text = "old" }),
                JsonSerializer.Serialize(new { type = "message", id = "a1", timestamp = 1700000000002L, role = "assistant", text = "old answer" }),
                JsonSerializer.Serialize(new
                {
                    type = "compaction",
                    id = "c1",
                    timestamp = 1700000000003L,
                    text = "LEGACY-SUMMARY",
                    tokensBefore = 30,
                    tokensAfter = 10,
                    targetEventIds = new[] { "u1" },
                }),
            };
            File.WriteAllLines(created.FilePath, lines, new UTF8Encoding(false));
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        Assert.Empty(reopened!.LoadWarnings);
        var comp = Assert.Single(reopened.Entries, e => e.Type == SessionEventTypes.Compaction);
        Assert.Equal("LEGACY-SUMMARY", comp.Summary);
        Assert.Equal("a1", comp.FirstKeptEntryId);
        var raw = reopened.BuildRawMessages();
        Assert.Equal(2, raw.Count);
        Assert.Equal("c1", raw[0].Id);
        Assert.Contains("LEGACY-SUMMARY", Assert.Single(raw[0].Parts).ToString());
        Assert.Equal("a1", raw[1].Id);
    }

    [Fact]
    public async Task Runtime_FirstPrompt_WritesTitleChange_AssistantUsageStopReason_AndHeader()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Hello from fake model", promptTokens: 12, completionTokens: 7));
        await h.SendAsync(PromptJson(3, sid, "hi there"));
        var res = await h.ReadPromptResultAsync(3);
        Assert.Equal("Hello from fake model", res.Text);

        var file = SessionFile(h, sid);
        Assert.NotNull(file);
        var docs = ReadLines(file!);
        var header = docs[0];
        Assert.Equal("session", header.GetProperty("type").GetString());
        Assert.Equal(2, header.GetProperty("version").GetInt32());
        Assert.Equal("fake/test", header.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, header.GetProperty("title").ValueKind);

        var titleChange = Assert.Single(docs, d => d.GetProperty("type").GetString() == "title_change");
        Assert.Equal("hi there", titleChange.GetProperty("title").GetString());
        Assert.Equal("auto", titleChange.GetProperty("source").GetString());

        var assistant = Assert.Single(docs, d =>
            d.GetProperty("type").GetString() == "message" &&
            d.TryGetProperty("role", out var role) &&
            role.GetString() == "assistant");
        Assert.Equal("stop", assistant.GetProperty("stopReason").GetString());
        Assert.Equal("fake", assistant.GetProperty("provider").GetString());
        Assert.Equal("openai-completions", assistant.GetProperty("api").GetString());
        Assert.Equal("fake/test", assistant.GetProperty("model").GetString());
        var usage = assistant.GetProperty("usage");
        Assert.Equal(12, usage.GetProperty("input").GetInt64());
        Assert.Equal(7, usage.GetProperty("output").GetInt64());
        Assert.Equal(0, usage.GetProperty("cacheRead").GetInt64());
        Assert.Equal(0, usage.GetProperty("cacheWrite").GetInt64());
        Assert.Equal(19, usage.GetProperty("totalTokens").GetInt64());
        var assistantParts = assistant.GetProperty("content").EnumerateArray().ToList();
        Assert.Contains(assistantParts, p =>
            p.GetProperty("type").GetString() == "text" &&
            p.GetProperty("text").GetString() == "Hello from fake model");

        using var reopened = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(reopened);
        Assert.Equal("hi there", reopened!.Header.Title);
        Assert.Equal("auto", reopened.Header.TitleSource);
        Assert.Equal("fake/test", reopened.Header.Model);
        var raw = reopened.BuildRawMessages();
        Assert.Equal(2, raw.Count);
        Assert.Equal(Wait.Cli.Providers.ChatRole.User, raw[0].Role);
        Assert.Equal(Wait.Cli.Providers.ChatRole.Assistant, raw[1].Role);
    }

    [Fact]
    public async Task Runtime_SetModel_WritesModelChange_AndReopenHeaderReflectsIt()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"models\": {",
            "\"models\": {\n        \"fake/other\": { \"provider\": \"fake\", \"api\": \"openai-completions\", \"name\": \"Fake Other\", \"contextWindow\": 200000, \"maxOutput\": 4096 },",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "session/set_model",
            @params = new { sessionId = sid, modelId = "fake/other" },
        }));
        using var resp = await h.ReadUntilIdAsync(3);
        Assert.Equal("fake/other", resp.RootElement.GetProperty("result").GetProperty("modelId").GetString());

        var file = SessionFile(h, sid);
        Assert.NotNull(file);
        var docs = ReadLines(file!);
        Assert.Equal("fake/test", docs[0].GetProperty("model").GetString());
        var modelChange = Assert.Single(docs, d => d.GetProperty("type").GetString() == "model_change");
        Assert.Equal("fake/other", modelChange.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, modelChange.GetProperty("effort").ValueKind);

        using var reopened = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(reopened);
        Assert.Equal("fake/other", reopened!.Header.Model);
    }

    [Fact]
    public void Compaction_WithNotes_PersistsAndRendersVerbatimNotesAfterSummary()
    {
        var cwd = Path.Combine(_root, "work", "proj-compact-notes");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(_root, "sessions");
        string sessionId;
        string u2;

        using (var store = SessionStore.Create(sessionsRoot, cwd))
        {
            sessionId = store.SessionId;
            var u1 = store.AppendUserMessage("old one");
            var a1 = store.AppendAssistantMessage("old answer");
            u2 = store.AppendUserMessage("kept question");
            store.AppendAssistantMessage("kept answer");
            store.AppendCompaction(
                "SUMMARY-WITH-NOTES",
                tokensBefore: 120,
                tokensAfter: 50,
                targetEventIds: [u1, a1],
                firstKeptEntryId: u2,
                method: "agent",
                notes: "NEXT: finish the parser change");

            var docs = ReadLines(store.FilePath);
            var comp = Assert.Single(docs, d => d.GetProperty("type").GetString() == "compaction");
            Assert.Equal("agent", comp.GetProperty("method").GetString());
            Assert.Equal("NEXT: finish the parser change", comp.GetProperty("notes").GetString());

            var raw = store.BuildRawMessages();
            var summaryText = Assert.Single(raw[0].Parts).ToString();
            Assert.Contains("SUMMARY-WITH-NOTES", summaryText);
            Assert.Contains("## Notes for next steps\nNEXT: finish the parser change", summaryText);
        }

        using var reopened = SessionStore.Open(sessionsRoot, sessionId);
        Assert.NotNull(reopened);
        var reopenedText = Assert.Single(reopened!.BuildRawMessages()[0].Parts).ToString();
        Assert.Contains("## Notes for next steps\nNEXT: finish the parser change", reopenedText);
        var reopenedCompaction = reopened.Entries.Single(e => e.Type == SessionEventTypes.Compaction);
        Assert.Equal("NEXT: finish the parser change", reopenedCompaction.Notes);
    }

    [Fact]
    public async Task Runtime_ManualCompact_WritesFirstKeptEntryIdAndMethod()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"compaction\": { \"keepRecentTokens\": 1 }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("first answer"));
        await h.SendAsync(PromptJson(3, sid, "first question"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("first answer", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SUMMARY-V2"));
        await h.SendAsync(PromptJson(4, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(4);
        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);

        var file = SessionFile(h, sid);
        Assert.NotNull(file);
        var docs = ReadLines(file!);
        var comp = Assert.Single(docs, d => d.GetProperty("type").GetString() == "compaction");
        Assert.Equal("SUMMARY-V2", comp.GetProperty("summary").GetString());
        Assert.Equal("manual", comp.GetProperty("method").GetString());
        var firstKept = comp.GetProperty("firstKeptEntryId").GetString();
        Assert.False(string.IsNullOrEmpty(firstKept));
        Assert.Contains(docs, d =>
            d.GetProperty("type").GetString() == "message" &&
            d.GetProperty("id").GetString() == firstKept);

        using var reopened = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(reopened);
        var raw = reopened!.BuildRawMessages();
        Assert.Contains("SUMMARY-V2", Assert.Single(raw[0].Parts).ToString());
        Assert.True(raw.Count >= 2);
        Assert.Equal(firstKept, raw[1].Id);
    }
}
