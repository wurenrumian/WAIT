using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class CompactionCutAndRecoveryTests
{
    private const string BaseCompaction = """
        { "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }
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

    private static string BuildConfig(string? compactionJson = null, int contextWindow = 40_000)
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"contextWindow\": 200000",
            $"\"contextWindow\": {contextWindow}",
            StringComparison.Ordinal);
        var compaction = compactionJson ?? BaseCompaction;
        return config.Replace(
            "\"mcp\": { \"servers\": {} }",
            $"\"mcp\": {{ \"servers\": {{}} }}, \"compaction\": {compaction}",
            StringComparison.Ordinal);
    }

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
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            result.Add((type, doc.RootElement.Clone()));
        }

        return result;
    }

    private static string ErrorSse(string message, int? numericCode = null, string? stringCode = null)
    {
        object error;
        if (numericCode is { } numeric)
        {
            error = new { message, code = numeric };
        }
        else if (stringCode is not null)
        {
            error = new { message, code = stringCode };
        }
        else
        {
            error = new { message };
        }

        return FakeModelServer.Sse(JsonSerializer.Serialize(new { error }));
    }

    private static string EmptyLengthResponse()
    {
        var finish = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            @object = "chat.completion.chunk",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "length" } },
        });
        var usage = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = -1, completion_tokens = 1 },
        });
        return FakeModelServer.Sse(finish, usage);
    }

    private static string ToolCallSse(string callId, string toolName, string argumentsJson) =>
        FakeModelServer.ToolCallResponse(callId, toolName, argumentsJson);

    [Fact]
    public async Task Compact_WithToolExchange_KeepsPairsAndReopenedViewIsValid()
    {
        var config = BuildConfig("""{ "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }""");
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        await File.WriteAllTextAsync(Path.Combine(h.WorkDirectory, "tool.txt"), "TOOL-RESULT-MARKER");

        h.ModelServer.EnqueueSse(ToolCallSse("call_1", "read", """{"path":"tool.txt"}"""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("DONE-1"));
        await h.SendAsync(PromptJson(3, sid, "please read tool.txt"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("DONE-1", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SUMMARY-TOOL"));
        await h.SendAsync(PromptJson(4, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(4);
        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("SUMMARY-TOOL", comp.Root.GetProperty("summary").GetString());
        Assert.Equal("manual", comp.Root.GetProperty("method").GetString());
        var firstKept = comp.Root.GetProperty("firstKeptEntryId").GetString()!;
        Assert.False(string.IsNullOrEmpty(firstKept));

        // Reopened view must pair every tool_use with its tool_result.
        using var reopened = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(reopened);
        var raw = reopened!.BuildRawMessages();
        Assert.Empty(ReductionReplayer.FindInvariantViolations(raw));
        Assert.Contains(raw, m => m.Role == ChatRole.Assistant && m.Parts.OfType<ToolUsePart>().Any(p => p.CallId == "call_1"));
        Assert.Contains(raw, m => m.Role == ChatRole.Tool && m.Parts.OfType<ToolResultPart>().Any(p => p.CallId == "call_1"));

        // Next request carries the summary plus the retained, paired tool exchange.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AFTER"));
        await h.SendAsync(PromptJson(5, sid, "next question"));
        var next = await h.ReadPromptResultAsync(5);
        Assert.Equal("AFTER", next.Text);
        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("SUMMARY-TOOL", lastBody);
        Assert.Contains("call_1", lastBody);
        Assert.Contains("TOOL-RESULT-MARKER", lastBody);
    }

    [Fact]
    public async Task Compact_AtUserBoundary_UsesSingleMainSummary()
    {
        await using var h = await RealAcpHarness.StartAsync(
            BuildConfig("""{ "keepRecentTokens": 150, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }"""));
        var sid = await h.InitializeAndNewSessionAsync();

        // a1 (~1000 tokens) is big enough that the cut lands at the User boundary u2.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse(LargeText("BIG-ANSWER ", 4000, 'a')));
        await h.SendAsync(PromptJson(3, sid, "first question"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.StartsWith("BIG-ANSWER", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SECOND"));
        await h.SendAsync(PromptJson(4, sid, "second question"));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("SECOND", second.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("MAIN-ONLY"));
        await h.SendAsync(PromptJson(5, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(5);
        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        var summary = comp.Root.GetProperty("summary").GetString()!;
        Assert.Equal("MAIN-ONLY", summary);
        Assert.DoesNotContain("Turn Context (split turn)", summary);

        var summaryBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("You are summarizing an earlier part of a conversation", summaryBody);
        Assert.DoesNotContain("Summarize the earlier part of the current turn", summaryBody);
    }

    [Fact]
    public async Task Compact_MidTurn_UsesSplitTurnAndKeepsTail()
    {
        await using var h = await RealAcpHarness.StartAsync(
            BuildConfig("""{ "keepRecentTokens": 200, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }"""));
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-ANSWER"));
        await h.SendAsync(PromptJson(3, sid, "first question"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-ANSWER", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("TAIL-ASSISTANT-MARKER"));
        await h.SendAsync(PromptJson(4, sid, LargeText("U2-BIG-MARKER ", 12_000, 'b')));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("TAIL-ASSISTANT-MARKER", second.Text);

        // Cut lands on the assistant reply of turn 2: main = turn 1, turnPrefix = [u2].
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("MAIN-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("TURN-PREFIX-SUMMARY"));
        await h.SendAsync(PromptJson(5, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(5);
        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);

        var requests = h.ModelServer.Requests;
        Assert.Contains("You are summarizing an earlier part of a conversation", requests[^2].Body);
        Assert.Contains("Summarize the earlier part of the current turn", requests[^1].Body);
        Assert.Contains("U2-BIG-MARKER", requests[^1].Body);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        var summary = comp.Root.GetProperty("summary").GetString()!;
        Assert.Contains("MAIN-SUMMARY", summary);
        Assert.Contains("---\n\n**Turn Context (split turn):**\n\n", summary);
        Assert.Contains("TURN-PREFIX-SUMMARY", summary);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AFTER-SPLIT"));
        await h.SendAsync(PromptJson(6, sid, "follow up"));
        var after = await h.ReadPromptResultAsync(6);
        Assert.Equal("AFTER-SPLIT", after.Text);

        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("Turn Context (split turn)", lastBody);
        Assert.Contains("MAIN-SUMMARY", lastBody);
        Assert.Contains("TURN-PREFIX-SUMMARY", lastBody);
        Assert.Contains("TAIL-ASSISTANT-MARKER", lastBody);
        Assert.DoesNotContain("U2-BIG-MARKER", lastBody);
    }

    [Fact]
    public async Task Compact_NothingToCompact_ManualIsNoOp()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(PromptJson(3, sid, "/compact"));
        var reply = await h.ReadPromptResultAsync(3);

        Assert.StartsWith("Nothing to compact", reply.Text);
        Assert.Empty(h.ModelServer.Requests);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task Compact_NothingToCompact_AutoDoesNotWriteCompaction()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("BIG-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("HUGE ", 150_000, 'z')));
        var reply = await h.ReadPromptResultAsync(3);

        Assert.Equal("BIG-REPLY", reply.Text);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
        Assert.Single(h.ModelServer.Requests);
    }

    [Fact]
    public void RebuildView_WithCompactionAndReductions_AppliesBothCorrectly()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-compaction-reductions-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "work");
        Directory.CreateDirectory(cwd);
        var sessionsRoot = Path.Combine(root, "sessions");
        try
        {
            string sessionId;
            using (var store = SessionStore.Create(sessionsRoot, cwd))
            {
                sessionId = store.SessionId;
                var u1 = store.AppendUserMessage("old user");
                var a1 = store.AppendAssistantMessage("old answer");
                var u2 = store.AppendUserMessage("kept user");
                var a2 = store.AppendAssistantMessage("kept answer");

                store.AppendReduction(new ReductionEntry(
                    "red-1",
                    "supersede",
                    [u1, u2],
                    "[reduced]",
                    null,
                    null,
                    10,
                    5,
                    0));
                store.AppendCompaction("OLD-SUMMARY", 100, 20, [u1, a1], firstKeptEntryId: u2, method: "manual");
                _ = a2;
            }

            using var reopened = SessionStore.Open(sessionsRoot, sessionId);
            Assert.NotNull(reopened);
            var raw = reopened!.BuildRawMessages();
            var view = ReductionReplayer.Apply(raw, reopened.Reductions);

            Assert.Empty(ReductionReplayer.FindInvariantViolations(view));
            Assert.Equal(3, view.Count);
            Assert.Contains("OLD-SUMMARY", Assert.Single(view[0].Parts).ToString());
            Assert.Equal(raw[1].Id, view[1].Id);
            var reducedText = Assert.IsType<TextPart>(Assert.Single(view[1].Parts));
            Assert.Equal("[reduced]", reducedText.Text);
            var keptAnswer = Assert.IsType<TextPart>(Assert.Single(view[2].Parts));
            Assert.Equal("kept answer", keptAnswer.Text);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Overflow_Recovery_CompactsOnceAndRetriesRequest()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a');
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, u1));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(ErrorSse("This model's maximum context length is 40000 tokens", stringCode: "context_length_exceeded"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("OVERFLOW-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("RECOVERED-REPLY"));
        await h.SendAsync(PromptJson(4, sid, "continue"));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("RECOVERED-REPLY", second.Text);
        Assert.Equal("end_turn", second.StopReason);
        Assert.Equal(4, h.ModelServer.Requests.Count);
        Assert.Contains("You are summarizing an earlier part of a conversation", h.ModelServer.Requests[2].Body);
        Assert.Contains("U1-MARKER", h.ModelServer.Requests[2].Body);
        Assert.Contains("OVERFLOW-SUMMARY", h.ModelServer.Requests[3].Body);
        Assert.DoesNotContain("U1-MARKER", h.ModelServer.Requests[3].Body);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("overflow", comp.Root.GetProperty("method").GetString());
        Assert.Equal("OVERFLOW-SUMMARY", comp.Root.GetProperty("summary").GetString());
        Assert.Equal(1, comp.Root.GetProperty("targetEventIds").GetArrayLength());
    }

    [Fact]
    public async Task Overflow_RetryStillOverflows_ReturnsRecoveryError()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(ErrorSse("context length exceeded", stringCode: "context_length_exceeded"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("OVERFLOW-SUMMARY"));
        h.ModelServer.EnqueueSse(ErrorSse("context length exceeded", stringCode: "context_length_exceeded"));
        await h.SendAsync(PromptJson(4, sid, "continue"));
        using var response = await h.ReadUntilIdAsync(4);

        Assert.True(response.RootElement.TryGetProperty("error", out var error));
        var details = error.GetProperty("data").GetProperty("details").GetString() ?? error.GetProperty("message").GetString();
        Assert.Contains("Context overflow recovery failed", details);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("overflow", comp.Root.GetProperty("method").GetString());
        Assert.Equal(4, h.ModelServer.Requests.Count);
    }

    [Fact]
    public async Task Overflow_PayloadTooLarge_IsNotTreatedAsOverflow()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(ErrorSse("payload too large", numericCode: 413));
        await h.SendAsync(PromptJson(4, sid, "continue"));
        using var response = await h.ReadUntilIdAsync(4);

        Assert.True(response.RootElement.TryGetProperty("error", out var error));
        var details = error.GetProperty("data").GetProperty("details").GetString() ?? error.GetProperty("message").GetString();
        Assert.Contains("payload too large", details);
        Assert.DoesNotContain("Context overflow recovery failed", details);
        Assert.Equal(2, h.ModelServer.Requests.Count);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task Overflow_AutoDisabled_DoesNotCompact()
    {
        await using var h = await RealAcpHarness.StartAsync(
            BuildConfig("""{ "auto": false, "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }"""));
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(ErrorSse("context length exceeded", stringCode: "context_length_exceeded"));
        await h.SendAsync(PromptJson(4, sid, "continue"));
        using var response = await h.ReadUntilIdAsync(4);

        Assert.True(response.RootElement.TryGetProperty("error", out var error));
        var details = error.GetProperty("data").GetProperty("details").GetString() ?? error.GetProperty("message").GetString();
        Assert.Contains("context length exceeded", details);
        Assert.DoesNotContain("Context overflow recovery failed", details);
        Assert.Equal(2, h.ModelServer.Requests.Count);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task SummaryOverflow_HalvesWindowBudgetAndRetries()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(ErrorSse("context length exceeded", stringCode: "context_length_exceeded"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SUMMARY-AFTER-HALF"));
        await h.SendAsync(PromptJson(4, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(4);

        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);
        Assert.Equal(3, h.ModelServer.Requests.Count);
        Assert.True(
            h.ModelServer.Requests[2].Body.Length < h.ModelServer.Requests[1].Body.Length,
            "halved window budget should shrink the summary request");

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("SUMMARY-AFTER-HALF", comp.Root.GetProperty("summary").GetString());
        Assert.Equal("manual", comp.Root.GetProperty("method").GetString());
    }

    [Fact]
    public async Task SummaryOverflow_AfterThreeRetries_ManualReportsFailure()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        for (var i = 0; i < 4; i++)
        {
            h.ModelServer.EnqueueSse(ErrorSse("context length exceeded", stringCode: "context_length_exceeded"));
        }

        await h.SendAsync(PromptJson(4, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(4);

        Assert.StartsWith("compaction failed:", compact.Text);
        Assert.Equal(5, h.ModelServer.Requests.Count);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task IncompleteLengthEmpty_CompactsWithIncompleteMethodAndRetries()
    {
        await using var h = await RealAcpHarness.StartAsync(
            BuildConfig("""{ "keepRecentTokens": 12000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }"""));
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("TURN1-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("TURN1-REPLY", first.Text);

        // Auto compaction fails with an empty summary first (enters cooldown, no compaction entry),
        // then the model request returns an empty max_tokens stream; recovery compacts synchronously.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse(""));
        h.ModelServer.EnqueueSse(EmptyLengthResponse());
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("INCOMPLETE-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("RECOVERED-AFTER-LENGTH"));
        await h.SendAsync(PromptJson(4, sid, LargeText("U2-MARKER ", 40_000, 'b')));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("RECOVERED-AFTER-LENGTH", second.Text);
        Assert.Equal("end_turn", second.StopReason);
        Assert.Equal(5, h.ModelServer.Requests.Count);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("incomplete", comp.Root.GetProperty("method").GetString());
        Assert.Equal("INCOMPLETE-SUMMARY", comp.Root.GetProperty("summary").GetString());

        // The empty max_tokens assistant turn was never persisted.
        var assistants = entries
            .Where(e => e.Type == "message" && e.Root.TryGetProperty("role", out var r) && r.GetString() == "assistant")
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.DoesNotContain(assistants, a => a.Root.GetProperty("stopReason").GetString() == "length");

        var retryBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("INCOMPLETE-SUMMARY", retryBody);
        Assert.Contains("U2-MARKER", retryBody);
        Assert.DoesNotContain("U1-MARKER", retryBody);
    }

    [Fact]
    public async Task IncompleteLengthEmpty_ExceedingRetryCap_ReturnsRecoveryError()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, "hi"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        // Turn 2 is huge: auto compaction keeps the oversized latest user message, so tokens stay
        // above the trigger threshold and every empty max_tokens response triggers recovery.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("TINY-SUMMARY"));
        for (var i = 0; i < 4; i++)
        {
            h.ModelServer.EnqueueSse(EmptyLengthResponse());
        }

        await h.SendAsync(PromptJson(4, sid, LargeText("BIG ", 150_000, 'z')));
        using var response = await h.ReadUntilIdAsync(4);

        Assert.True(response.RootElement.TryGetProperty("error", out var error));
        var details = error.GetProperty("data").GetProperty("details").GetString() ?? error.GetProperty("message").GetString();
        Assert.Contains("Incomplete response recovery failed", details);
        Assert.Equal(6, h.ModelServer.Requests.Count);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("auto", comp.Root.GetProperty("method").GetString());
    }

    [Fact]
    public async Task AutoCompact_InsufficientProgress_SetsCooldownAndSkipsNextStep()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("TURN1"));
        await h.SendAsync(PromptJson(3, sid, "hi"));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("TURN1", first.Text);

        // Compaction summarizes [u1, a1] but keeps the huge latest user message: tokensAfter stays
        // above 0.8*trigger, so auto-compact must cool down instead of re-triggering on the next step.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("HALF-SUMMARY"));
        h.ModelServer.EnqueueSse(ToolCallSse("call_w", "write", """{"path":"a.txt","content":"x"}"""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SECOND-DONE"));
        await h.SendAsync(PromptJson(4, sid, LargeText("BIG2 ", 150_000, 'z')));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("SECOND-DONE", second.Text);
        Assert.Equal(4, h.ModelServer.Requests.Count);
        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var comp = Assert.Single(entries, e => e.Type == "compaction");
        Assert.Equal("auto", comp.Root.GetProperty("method").GetString());
    }

    [Fact]
    public async Task AutoCompact_EmptySummaryFailure_DoesNotThrowAndEntersCooldown()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(3, sid, LargeText("U1-MARKER ", 120_000, 'a')));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse(""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("STILL-OK"));
        await h.SendAsync(PromptJson(4, sid, LargeText("U2-MARKER ", 40_000, 'b')));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("STILL-OK", second.Text);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");

        // Cooldown skips the failed auto-compact on the next turn: the single queued SSE is the model reply.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("THIRD-OK"));
        await h.SendAsync(PromptJson(5, sid, "tiny follow-up"));
        var third = await h.ReadPromptResultAsync(5);
        Assert.Equal("THIRD-OK", third.Text);
        Assert.Equal(4, h.ModelServer.Requests.Count);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }
}
