using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Tests.Platform;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ContextGuardsTests
{
    private const string TwoModelConfig = """
    {
      "model": "fake/a",
      "default_agent": "build",
      "agents": { "build": { "model": "fake/a" } },
      "providers": { "fake": { "api": "openai-completions", "baseUrl": "{{BASE_URL}}", "auth": "none" } },
      "models": {
        "fake/a": { "provider": "fake", "api": "openai-completions", "name": "Fake A", "contextWindow": 200000, "maxOutput": 4096 },
        "fake/b": { "provider": "fake", "api": "openai-completions", "name": "Fake B", "contextWindow": 200000, "maxOutput": 4096 }
      },
      "permissions": [
        { "action": "read", "resource": "**", "effect": "allow" },
        { "action": "edit", "resource": "**", "effect": "allow" },
        { "action": "shell", "resource": "**", "effect": "ask" }
      ],
      "mcp": { "servers": {} }
    }
    """;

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

    private static string CancelJson(string sessionId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId },
        });

    private static string LargeText(string marker, int totalChars, char fill)
    {
        var bodyLength = Math.Max(0, totalChars - marker.Length);
        return string.Concat(marker, new string(fill, bodyLength));
    }

    private static string SessionLogPath(RealAcpHarness h, string sessionId) =>
        Directory.EnumerateFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).Single();

    private static List<(string Type, JsonElement Root)> ReadLogEntries(string path)
    {
        var result = new List<(string, JsonElement)>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement.Clone();
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            result.Add((type, root));
        }

        return result;
    }

    private static string LargeConfig(int contextWindow, string compactionJson)
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"contextWindow\": 200000",
            $"\"contextWindow\": {contextWindow}",
            StringComparison.Ordinal);
        return config.Replace(
            "\"mcp\": { \"servers\": {} }",
            $"\"mcp\": {{ \"servers\": {{}} }}, \"compaction\": {compactionJson}",
            StringComparison.Ordinal);
    }

    private static string WriteBigFile(RealAcpHarness h, string name, int bytes)
    {
        var path = Path.Combine(h.WorkDirectory, name);
        var line = new string('r', 200);
        var builder = new System.Text.StringBuilder(bytes + 256);
        while (builder.Length < bytes)
        {
            builder.Append(line).Append('\n');
        }

        File.WriteAllText(path, builder.ToString(0, bytes));
        return name;
    }

    [Fact]
    public async Task ColdResume_WhenCacheHot_DoesNotLeakOverflowLogFiles()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"compaction\": { \"preSummary\": false }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        var bigName = WriteBigFile(h, "big.txt", 60_000);
        File.WriteAllText(Path.Combine(h.WorkDirectory, "empty.txt"), string.Empty);

        // Turn 1: large tool result (candidate for prune).
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_big", "read", JsonSerializer.Serialize(new { path = bigName })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done-big"));
        await h.SendAsync(PromptJson(3, sid, "read big"));
        Assert.Equal("done-big", (await h.ReadPromptResultAsync(3)).Text);

        // Turn 2: dead-weight tool result for the later /shake elide.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_empty", "read", JsonSerializer.Serialize(new { path = "empty.txt" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done-empty"));
        await h.SendAsync(PromptJson(4, sid, "read empty"));
        Assert.Equal("done-empty", (await h.ReadPromptResultAsync(4)).Text);

        // Turn 3: large filler moves the big tool result outside the 20k/40k protection windows.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done-filler"));
        await h.SendAsync(PromptJson(5, sid, LargeText("RECENT-MARKER ", 160_000, 'f')));
        Assert.Equal("done-filler", (await h.ReadPromptResultAsync(5)).Text);

        // /shake elide records a fresh reduction without pruning
        // the big tool result.
        await h.SendAsync(PromptJson(6, sid, "/shake elide"));
        var shake = await h.ReadPromptResultAsync(6);
        Assert.StartsWith("Shaken:", shake.Text);

        var sessionDir = Path.GetDirectoryName(SessionLogPath(h, sid))!;
        var logsDir = Path.Combine(sessionDir, "logs");
        var logsBefore = Directory.GetFiles(logsDir, "*.log").Length;

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done-final"));
        await h.SendAsync(PromptJson(7, sid, "final question"));
        Assert.Equal("done-final", (await h.ReadPromptResultAsync(7)).Text);

        // A subsequent warm turn must leave the remaining large result alone
        // without materializing an orphan local://N.log overflow file.
        Assert.Equal(logsBefore, Directory.GetFiles(logsDir, "*.log").Length);
    }

    [Fact]
    public async Task BuildViewMessagesWithImages_BlockImagesAndEviction_CoverToolResultImages()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"images\": { \"noAutoResize\": true, \"blockImages\": false }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        await File.WriteAllBytesAsync(Path.Combine(h.WorkDirectory, "img.png"), PngTestImage.CreateRgb(4, 4));

        for (var i = 0; i < 9; i++)
        {
            h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
                $"call_img_{i}", "read", JsonSerializer.Serialize(new { path = "img.png" })));
            h.ModelServer.EnqueueSse(FakeModelServer.TextResponse($"ok-{i}"));
            await h.SendAsync(PromptJson(100 + i, sid, $"read image {i}"));
            Assert.Equal($"ok-{i}", (await h.ReadPromptResultAsync(100 + i)).Text);
        }

        var log = SessionLogPath(h, sid);
        Assert.Contains(ReadLogEntries(log), e => e.Type == "reduction" && e.Root.GetProperty("kind").GetString() == "images");
    }

    [Fact]
    public async Task BuildViewMessagesWithImages_BlockImages_ReplacesToolResultImages()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"images\": { \"noAutoResize\": true, \"blockImages\": true }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);

        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: "s-blocked", model: "fake/test"))
        {
            store.AppendUserMessage("look");
            store.AppendAssistantMessage(
                null,
                toolCalls: [new SessionToolCall { CallId = "c_img", Name = "read", ArgumentsJson = "{\"path\":\"a.png\"}" }],
                stopReason: "toolUse");
            store.AppendToolResult(
                "c_img",
                "read",
                "Image: a.png (4x4)",
                isError: false,
                images:
                [
                    new SessionImage
                    {
                        MimeType = "image/png",
                        DataBase64 = Convert.ToBase64String(PngTestImage.CreateRgb(4, 4)),
                    },
                ]);
            store.AppendAssistantMessage("done");
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 50,
            method = "session/load",
            @params = new { sessionId = "s-blocked", cwd = h.WorkDirectory },
        }));
        using (var load = await h.ReadUntilIdAsync(50))
        {
            Assert.False(load.RootElement.TryGetProperty("error", out _));
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("blocked-ok"));
        await h.SendAsync(PromptJson(51, "s-blocked", "again"));
        Assert.Equal("blocked-ok", (await h.ReadPromptResultAsync(51)).Text);

        var body = h.ModelServer.Requests[^1].Body;
        Assert.DoesNotContain("data:image", body, StringComparison.Ordinal);
        Assert.Contains("[image blocked]", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitVisionFalse_ProjectsImagesOutOfRequestView_ButKeepsStoredBlobs()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"maxOutput\": 4096",
            "\"maxOutput\": 4096,\n          \"vision\": false",
            StringComparison.Ordinal).Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"images\": { \"noAutoResize\": true }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        var pngPath = Path.Combine(h.WorkDirectory, "img.png");
        await File.WriteAllBytesAsync(pngPath, PngTestImage.CreateRgb(4, 4));

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_read", "read", JsonSerializer.Serialize(new { path = "img.png" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));
        await h.SendAsync(PromptJson(3, sid, "read image"));
        Assert.Equal("done", (await h.ReadPromptResultAsync(3)).Text);

        Assert.Equal(2, h.ModelServer.Requests.Count);
        var body = h.ModelServer.Requests[1].Body;
        Assert.DoesNotContain("data:image", body, StringComparison.Ordinal);
        Assert.Contains("[image omitted: model does not support images]", body, StringComparison.Ordinal);

        var sessionFile = SessionLogPath(h, sid);
        Assert.Contains(SessionTestFile.ReadLines(sessionFile), line => line.Contains("\"blob\"", StringComparison.Ordinal));
        var blobsDir = Path.Combine(Path.GetDirectoryName(sessionFile)!, "blobs");
        Assert.NotEmpty(Directory.GetFiles(blobsDir));
    }

    [Fact]
    public async Task PartialImageEviction_KeepsRecentAttachments_PersistsAndSurvivesReload()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"images\": { \"noAutoResize\": true }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        const string id = "s-image-partial";
        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: id, model: "fake/test"))
        {
            store.AppendUserMessage(
                "nine images",
                Enumerable.Range(0, 9)
                    .Select(i => new SessionImage
                    {
                        MimeType = "image/png",
                        DataBase64 = Convert.ToBase64String(PngTestImage.CreateRgb(4 + i, 4)),
                    })
                    .ToList());
        }

        static int CountOccurrences(string text, string needle)
        {
            var count = 0;
            var position = 0;
            while ((position = text.IndexOf(needle, position, StringComparison.Ordinal)) >= 0)
            {
                count++;
                position += needle.Length;
            }

            return count;
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "session/load",
            @params = new { sessionId = id, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using (var load = await h.ReadUntilIdAsync(3))
        {
            Assert.False(load.RootElement.TryGetProperty("error", out _));
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok-1"));
        await h.SendAsync(PromptJson(4, id, "go"));
        Assert.Equal("ok-1", (await h.ReadPromptResultAsync(4)).Text);
        Assert.Equal(6, CountOccurrences(h.ModelServer.Requests[0].Body, "data:image/png;base64,"));
        Assert.Contains("3 image(s) omitted to fit the request limit", h.ModelServer.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("remaining images kept in original order", h.ModelServer.Requests[0].Body, StringComparison.Ordinal);

        var log = SessionLogPath(h, id);
        var reductions = ReadLogEntries(log).Where(e => e.Type == "reduction").ToList();
        var entry = Assert.Single(reductions);
        Assert.Equal("images", entry.Root.GetProperty("kind").GetString());
        Assert.Single(entry.Root.GetProperty("targetEventIds").EnumerateArray(), target => !string.IsNullOrEmpty(target.GetString()));
        Assert.Equal(
            ["image:0", "image:1", "image:2"],
            entry.Root.GetProperty("dropPartKinds").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // Reload the same session: the persisted partial reduction replays and no second eviction happens.
        await h.SendAsync($$$"""{"jsonrpc":"2.0","id":5,"method":"session/close","params":{"sessionId":{{{JsonSerializer.Serialize(id)}}}}}""");
        using (var close = await h.ReadUntilIdAsync(5))
        {
            Assert.False(close.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 6,
            method = "session/load",
            @params = new { sessionId = id, cwd = h.WorkDirectory, mcpServers = Array.Empty<object>() },
        }));
        using (var reload = await h.ReadUntilIdAsync(6))
        {
            Assert.False(reload.RootElement.TryGetProperty("error", out _));
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok-2"));
        await h.SendAsync(PromptJson(7, id, "again"));
        Assert.Equal("ok-2", (await h.ReadPromptResultAsync(7)).Text);
        Assert.Equal(6, CountOccurrences(h.ModelServer.Requests[1].Body, "data:image/png;base64,"));
        Assert.Single(ReadLogEntries(log), e => e.Type == "reduction");
    }

    [Fact]
    public async Task UsageAnchor_PureAppend_UsesProviderUsageAnchor()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("reply", promptTokens: 1000));
        await h.SendAsync(PromptJson(3, sid, "hello"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("reply", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("second", promptTokens: 2000));
        await h.SendAsync(PromptJson(4, sid, "again"));
        var second = await h.ReadPromptResultAsync(4);

        // Anchor 1000 + appended assistant("reply") + new user("again"); no system/tools delta.
        var assistant = new ChatMessage("a", ChatRole.Assistant, [new TextPart("reply")]);
        var user = new ChatMessage("u", ChatRole.User, [new TextPart("again")]);
        var expected = 1000 + TokenEstimator.EstimateMessage(assistant) + TokenEstimator.EstimateMessage(user);

        var usage = second.Updates
            .Where(u => u.GetProperty("sessionUpdate").GetString() == "usage_update")
            .Select(u => u.GetProperty("used").GetInt64())
            .ToList();
        Assert.NotEmpty(usage);
        Assert.Equal(expected, usage[0]);
    }

    [Fact]
    public async Task SetModel_SendsUsageSnapshot_WithNewContextWindow()
    {
        var config = TwoModelConfig.Replace(
            "\"name\": \"Fake B\", \"contextWindow\": 200000",
            "\"name\": \"Fake B\", \"contextWindow\": 100000",
            StringComparison.Ordinal);
        Assert.Contains("100000", config, StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        var sizes = new List<long>();
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 30,
            method = "session/set_model",
            @params = new { sessionId = sid, modelId = "fake/b" },
        }));
        using (var response = await h.ReadUntilIdAsync(30, frame =>
        {
            if (frame.TryGetProperty("method", out var method) &&
                method.GetString() == "session/update" &&
                frame.GetProperty("params").GetProperty("update") is { } update &&
                update.TryGetProperty("sessionUpdate", out var kind) &&
                kind.GetString() == "usage_update")
            {
                sizes.Add(update.GetProperty("size").GetInt64());
            }
        }))
        {
            Assert.Equal("fake/b", response.RootElement.GetProperty("result").GetProperty("modelId").GetString());
        }

        Assert.Contains(100000L, sizes);
    }

    [Fact]
    public async Task WarmTurn_PureAppendSkipsAutoReduction_ButManualShakeRuns()
    {
        await using var h = await RealAcpHarness.StartAsync(TwoModelConfig);
        var sid = await h.InitializeAndNewSessionAsync();
        var fileName = WriteBigFile(h, "big.txt", 60_000);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_read", "read", JsonSerializer.Serialize(new { path = fileName })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done1"));
        await h.SendAsync(PromptJson(3, sid, "read big"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("done1", first.Text);
        Assert.Equal(2, h.ModelServer.Requests.Count);

        var filler = LargeText("RECENT-MARKER ", 160_000, 'f');
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done2"));
        await h.SendAsync(PromptJson(4, sid, filler));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("done2", second.Text);

        var log = SessionLogPath(h, sid);
        Assert.DoesNotContain(ReadLogEntries(log), e => e.Type == "reduction");

        await h.SendAsync(PromptJson(5, sid, "/shake"));
        var shake = await h.ReadPromptResultAsync(5);
        Assert.StartsWith("Shaken:", shake.Text);
        Assert.Contains(ReadLogEntries(log), e => e.Type == "reduction");
    }

    [Fact]
    public async Task ColdResume_NewModelShakesButSwitchingBackToWarmTargetDoesNot()
    {
        var config = TwoModelConfig.Replace("\"model\": \"fake/a\",", """
            "model": "fake/a",
            "compaction": { "idle": { "thresholdTokens": 1000 } },
            "context": { "reduction": { "protectRecentTokens": 0 } },
            """, StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        var file = WriteBigFile(h, "big.txt", 48_000);
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("c1", "read", JsonSerializer.Serialize(new { path = file })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));
        await h.SendAsync(PromptJson(3, sid, "read big"));
        Assert.Equal("done", (await h.ReadPromptResultAsync(3)).Text);
        await h.SendAsync(PromptJson(4, sid, "/model fake/b"));
        await h.ReadPromptResultAsync(4);
        await h.SendAsync(PromptJson(5, sid, "/model fake/a"));
        await h.ReadPromptResultAsync(5);
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("warm"));
        await h.SendAsync(PromptJson(6, sid, "again"));
        Assert.Equal("warm", (await h.ReadPromptResultAsync(6)).Text);
        await h.SendAsync(PromptJson(7, sid, "/model fake/b"));
        Assert.Equal("Model set to fake/b.", (await h.ReadPromptResultAsync(7)).Text);
        var log = SessionLogPath(h, sid);
        Assert.DoesNotContain(ReadLogEntries(log), e => e.Type == "reduction");
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("cold"));
        await h.SendAsync(PromptJson(8, sid, "continue"));
        Assert.Equal("cold", (await h.ReadPromptResultAsync(8)).Text);
        Assert.Contains("Output stored at local://", h.ModelServer.Requests[^1].Body);
        Assert.Single(ReadLogEntries(log), e => e.Type == "reduction");
    }

    [Fact]
    public async Task ShakePresets_16kProtectsMoreThan4k_AndInvalidModeErrors()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        var fileName = WriteBigFile(h, "medium.txt", 32_000);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_read", "read", JsonSerializer.Serialize(new { path = fileName })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done1"));
        await h.SendAsync(PromptJson(3, sid, "read medium"));
        Assert.Equal("done1", (await h.ReadPromptResultAsync(3)).Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done2"));
        await h.SendAsync(PromptJson(4, sid, LargeText("FILLER ", 60_000, 'f')));
        Assert.Equal("done2", (await h.ReadPromptResultAsync(4)).Text);

        await h.SendAsync(PromptJson(5, sid, "/shake 16k"));
        var protect16k = await h.ReadPromptResultAsync(5);
        Assert.StartsWith("Nothing to shake.", protect16k.Text);

        var log = SessionLogPath(h, sid);
        Assert.DoesNotContain(ReadLogEntries(log), e => e.Type == "reduction");

        await h.SendAsync(PromptJson(6, sid, "/shake 4k"));
        var protect4k = await h.ReadPromptResultAsync(6);
        Assert.StartsWith("Shaken:", protect4k.Text);
        Assert.Contains(ReadLogEntries(log), e => e.Type == "reduction");

        await h.SendAsync(PromptJson(7, sid, "/shake bogus"));
        var invalid = await h.ReadPromptResultAsync(7);
        Assert.Contains("Unknown shake mode", invalid.Text);
        Assert.Contains("[elide|images|thinking|16k|4k]", invalid.Text);
    }

    [Fact]
    public async Task IdleFlush_TriggersOnceAfter30Minutes_AndRecomputesFallback()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        await using var h = await RealAcpHarness.StartAsync(timeProvider: time);
        var sid = await h.InitializeAndNewSessionAsync();
        var runtime = h.Sessions.GetRuntime(sid)!;

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok", promptTokens: 1000));
        await h.SendAsync(PromptJson(3, sid, "hello"));
        var turn = await h.ReadPromptResultAsync(3);
        Assert.Equal("ok", turn.Text);

        var anchored = runtime.EstimateCurrentContextTokens();
        Assert.Equal(1000 + TokenEstimator.EstimateMessage(new ChatMessage("a", ChatRole.Assistant, [new TextPart("ok")])), anchored);

        time.Advance(TimeSpan.FromMinutes(29));
        Assert.False(runtime.MaybeFlushIdle());
        Assert.Equal(anchored, runtime.EstimateCurrentContextTokens());

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(runtime.MaybeFlushIdle());
        var flushed = runtime.EstimateCurrentContextTokens();
        Assert.NotEqual(anchored, flushed);
        Assert.True(flushed > 0);
        Assert.False(runtime.MaybeFlushIdle());

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("again", promptTokens: 5000));
        await h.SendAsync(PromptJson(4, sid, "next"));
        var next = await h.ReadPromptResultAsync(4);
        var usage = next.Updates
            .Where(u => u.GetProperty("sessionUpdate").GetString() == "usage_update")
            .Select(u => u.GetProperty("used").GetInt64())
            .ToList();
        Assert.NotEmpty(usage);
        var anchoredNext = 1000
            + TokenEstimator.EstimateMessage(new ChatMessage("a", ChatRole.Assistant, [new TextPart("ok")]))
            + TokenEstimator.EstimateMessage(new ChatMessage("u", ChatRole.User, [new TextPart("next")]));
        Assert.NotEqual(anchoredNext, usage[0]);
    }

    private static async Task LoadToolHistoryAsync(RealAcpHarness h, ManualTimeProvider time, string sid, int toolChars)
    {
        using (var store = SessionStore.Create(h.SessionRoot, h.WorkDirectory, sessionId: sid, model: "fake/test"))
        {
            store.AppendUserMessage("inspect");
            store.AppendAssistantMessage(null,
                toolCalls: [new SessionToolCall { CallId = "c1", Name = "shell", ArgumentsJson = "{}" }],
                stopReason: "toolUse", model: "fake/test");
            store.AppendToolResult("c1", "shell", LargeText("OLD-OUTPUT", toolChars, 'x'));
            store.AppendAssistantMessage(LargeText("RECENT-ANSWER", 180_000, 'a'), model: "fake/test");
            var last = DateTimeOffset.FromUnixTimeMilliseconds(store.Entries[^1].Timestamp);
            time.Advance(last - time.GetUtcNow());
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 50,
            method = "session/load",
            @params = new { sessionId = sid, cwd = h.WorkDirectory },
        }));
        using var load = await h.ReadUntilIdAsync(50);
        Assert.True(load.RootElement.TryGetProperty("result", out _));
    }

    [Theory]
    [InlineData(299, 680_000, false)]
    [InlineData(300, 680_000, true)]
    [InlineData(301, 200_000, false)]
    public async Task ColdResume_ReloadChecksPriorHistoryOnlyOnRealPrompt(int elapsed, int toolChars, bool reclaim)
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var h = await RealAcpHarness.StartAsync(LargeConfig(1_000_000, """{ "preSummary": false }"""), time);
        const string sid = "s-resume";
        await LoadToolHistoryAsync(h, time, sid, toolChars);
        time.Advance(TimeSpan.FromSeconds(elapsed));
        var log = SessionLogPath(h, sid);
        await h.SendAsync(PromptJson(51, sid, "/context"));
        await h.ReadPromptResultAsync(51);
        Assert.Empty(h.ModelServer.Requests);
        Assert.DoesNotContain(ReadLogEntries(log), e => e.Type is "reduction" or "compaction");

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));
        await h.SendAsync(PromptJson(52, sid, "continue"));
        Assert.Equal("done", (await h.ReadPromptResultAsync(52)).Text);
        var body = Assert.Single(h.ModelServer.Requests).Body;
        Assert.Contains("RECENT-ANSWER", body);
        Assert.Contains(reclaim ? "Output stored at local://" : "OLD-OUTPUT", body);
        var entries = ReadLogEntries(log);
        Assert.DoesNotContain(entries, e => e.Type == "compaction");
        if (reclaim)
        {
            Assert.DoesNotContain("OLD-OUTPUT", body);
            var index = entries.FindIndex(e => e.Type == "reduction");
            Assert.True(index >= 0);
            Assert.Equal("prune", entries[index].Root.GetProperty("kind").GetString());
            Assert.Equal("user", entries[index + 1].Root.GetProperty("role").GetString());
        }
        else
        {
            Assert.DoesNotContain(entries, e => e.Type == "reduction");
        }
    }

    [Theory]
    [InlineData(199_999, false)]
    [InlineData(200_000, true)]
    [InlineData(500_000, false)]
    public async Task ColdResume_UsesAnchoredUsageForBothThresholdAndSavings(int priorTokens, bool reclaim)
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var h = await RealAcpHarness.StartAsync(LargeConfig(1_000_000, """{ "preSummary": false }"""), time);
        const string sid = "s-anchor";
        await LoadToolHistoryAsync(h, time, sid, 480_000);
        var answerTokens = TokenEstimator.EstimateMessage(new ChatMessage("a", ChatRole.Assistant, [new TextPart("ok")]));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok", promptTokens: priorTokens - (int)answerTokens));
        await h.SendAsync(PromptJson(51, sid, "first"));
        await h.ReadPromptResultAsync(51);
        Assert.Equal(priorTokens, h.Sessions.GetRuntime(sid)!.EstimateCurrentContextTokens());
        time.Advance(TimeSpan.FromSeconds(300));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("next"));
        await h.SendAsync(PromptJson(52, sid, "continue"));
        Assert.Equal("next", (await h.ReadPromptResultAsync(52)).Text);
        Assert.Equal(2, h.ModelServer.Requests.Count);
        Assert.Contains(reclaim ? "Output stored at local://" : "OLD-OUTPUT", h.ModelServer.Requests[^1].Body);
    }

    [Theory]
    [InlineData(true, 30, 1000, true)]
    [InlineData(false, 30, 1000, false)]
    [InlineData(true, 0, 1000, false)]
    [InlineData(true, 30, 0, false)]
    public async Task ColdResume_HonorsIdleSettings(bool auto, int seconds, int threshold, bool reclaim)
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var config = LargeConfig(500_000, JsonSerializer.Serialize(new
        {
            auto, preSummary = false, idle = new { thresholdTokens = threshold, afterSeconds = seconds },
        }));
        await using var h = await RealAcpHarness.StartAsync(config, time);
        const string sid = "s-options";
        await LoadToolHistoryAsync(h, time, sid, 200_000);
        time.Advance(TimeSpan.FromSeconds(30));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("done"));
        await h.SendAsync(PromptJson(51, sid, "continue"));
        Assert.Equal("done", (await h.ReadPromptResultAsync(51)).Text);
        Assert.Contains(reclaim ? "Output stored at local://" : "OLD-OUTPUT", Assert.Single(h.ModelServer.Requests).Body);
    }

    [Fact]
    public async Task ColdResume_DoesNotRunWhileTurnActive()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var config = LargeConfig(400_000, """{ "keepRecentTokens": 10000, "preSummary": false }""");
        await using var h = await RealAcpHarness.StartAsync(config, time);
        var sid = await h.InitializeAndNewSessionAsync();
        var runtime = h.Sessions.GetRuntime(sid)!;

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(3, sid, LargeText("HUGE ", 900_000, 'h')));
        Assert.Equal("ok", (await h.ReadPromptResultAsync(3)).Text);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_wait", "shell", JsonSerializer.Serialize(new { command = "echo wait" })));
        await h.SendAsync(PromptJson(4, sid, "run wait"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");

        time.Advance(TimeSpan.FromSeconds(301));
        Assert.True(runtime.IsTurnActive);
        Assert.Equal(2, h.ModelServer.Requests.Count);

        await h.SendAsync(CancelJson(sid));
        using var cancelled = await h.ReadUntilIdAsync(4);
        Assert.Equal("cancelled", cancelled.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task ColdResume_PreservesAutoCompactCooldown()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var config = LargeConfig(40_000, """{ "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }""");
        await using var h = await RealAcpHarness.StartAsync(config, time);
        var sid = await h.InitializeAndNewSessionAsync();
        var runtime = h.Sessions.GetRuntime(sid)!;

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("first"));
        await h.SendAsync(PromptJson(3, sid, "hello"));
        Assert.Equal("first", (await h.ReadPromptResultAsync(3)).Text);

        // Turn 2 exceeds the auto-compact trigger; the summary call fails (empty) and enters cooldown.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse(""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("second"));
        await h.SendAsync(PromptJson(4, sid, LargeText("HUGE ", 160_000, 'h')));
        Assert.Equal("second", (await h.ReadPromptResultAsync(4)).Text);

        var requestsAfterTurn = h.ModelServer.Requests.Count;
        Assert.Equal(3, requestsAfterTurn);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");

        time.Advance(TimeSpan.FromSeconds(301));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("third"));
        await h.SendAsync(PromptJson(5, sid, "continue"));
        Assert.Equal("third", (await h.ReadPromptResultAsync(5)).Text);
        Assert.Equal(requestsAfterTurn + 1, h.ModelServer.Requests.Count);
    }

    [Fact]
    public async Task Dispose_CompletesPromptly_CancellingIdleBackgroundLoop()
    {
        var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(3, sid, "hello"));
        Assert.Equal("ok", (await h.ReadPromptResultAsync(3)).Text);

        var sw = Stopwatch.StartNew();
        await h.DisposeAsync();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"dispose took {sw.Elapsed}");
    }
}
