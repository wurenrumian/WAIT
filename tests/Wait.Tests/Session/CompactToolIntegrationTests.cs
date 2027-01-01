using System.Text.Json;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class CompactToolIntegrationTests
{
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

    private static string ConfigWithSmallKeep() =>
        RealAcpHarness.DefaultConfig
            .Replace("\"contextWindow\": 200000", "\"contextWindow\": 30000", StringComparison.Ordinal)
            .Replace(
                "\"mcp\": { \"servers\": {} }",
                "\"mcp\": { \"servers\": {} }, \"compaction\": { \"keepRecentTokens\": 1, \"preSummary\": false, \"reservePercent\": 10, \"reserveMinTokens\": 100, \"maxTokens\": 100000 }",
                StringComparison.Ordinal);

    private static string LongPrompt(string marker) =>
        marker + " " + new string('x', 45000);

    private static string MultiToolCallResponse(IReadOnlyList<(string CallId, string ToolName, string ArgumentsJson)> calls)
    {
        var toolCalls = calls
            .Select((call, index) => new
            {
                index,
                id = call.CallId,
                type = "function",
                function = new { name = call.ToolName, arguments = call.ArgumentsJson },
            })
            .ToArray();
        var delta = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { tool_calls = toolCalls },
                    finish_reason = (string?)null,
                },
            },
        });
        var finish = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
        });
        var usage = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = -1, completion_tokens = 8 },
        });
        return FakeModelServer.Sse(delta, finish, usage);
    }

    private static List<JsonElement> ReadLogEntries(string path)
    {
        var entries = new List<JsonElement>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            entries.Add(doc.RootElement.Clone());
        }

        return entries;
    }

    private static string SessionFile(RealAcpHarness h, string sessionId) =>
        Directory.EnumerateFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).Single();

    [Fact]
    public async Task CompactTool_RunsBeforeNextStep_WithGuidanceAndVerbatimNotes()
    {
        await using var h = await RealAcpHarness.StartAsync(ConfigWithSmallKeep());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-ANSWER"));
        await h.SendAsync(PromptJson(3, sid, LongPrompt("OLD-QUESTION-MARKER")));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-ANSWER", first.Text);
        Assert.Contains("context-usage", h.ModelServer.Requests[0].Body);

        var compactArgs = JsonSerializer.Serialize(new
        {
            focus = "parser rewrite",
            keep = new[] { "no new dependencies" },
            forNext = "add the regression test",
            notes = "NEXT: finish the parser change",
        });
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("call_compact", "compact", compactArgs));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-MAIN-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-PREFIX-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AFTER-COMPACT"));

        await h.SendAsync(PromptJson(4, sid, "please continue"));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("AFTER-COMPACT", second.Text);
        Assert.Equal("end_turn", second.StopReason);
        Assert.Equal(5, h.ModelServer.Requests.Count);

        var mainSummaryBody = h.ModelServer.Requests[2].Body;
        Assert.Contains("Focus especially on: parser rewrite.", mainSummaryBody);
        Assert.Contains("Facts that must be preserved verbatim in the summary:", mainSummaryBody);
        Assert.Contains("- no new dependencies", mainSummaryBody);
        Assert.Contains("The assistant will next work on: add the regression test.", mainSummaryBody);

        var afterBody = h.ModelServer.Requests[4].Body;
        Assert.Contains("[Conversation summary of earlier turns]", afterBody);
        Assert.Contains("AGENT-MAIN-SUMMARY", afterBody);
        Assert.Contains("AGENT-PREFIX-SUMMARY", afterBody);
        Assert.Contains("## Notes for next steps", afterBody);
        Assert.Contains("NEXT: finish the parser change", afterBody);
        Assert.Contains("context-usage", afterBody);
        Assert.DoesNotContain("OLD-QUESTION-MARKER", afterBody);

        Assert.Contains(second.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call" &&
            u.TryGetProperty("title", out var title) &&
            title.GetString() == "compact: summarize earlier turns");
        Assert.Contains(second.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.TryGetProperty("toolCallId", out var toolCallId) &&
            toolCallId.GetString() == "call_compact" &&
            u.TryGetProperty("status", out var toolStatus) &&
            toolStatus.GetString() == "completed");
        Assert.Contains(second.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "compaction_update" &&
            u.TryGetProperty("status", out var compactStatus) &&
            compactStatus.GetString() == "completed");
        Assert.Contains(second.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "compaction_summary_chunk");

        var entries = ReadLogEntries(SessionFile(h, sid));
        var compaction = Assert.Single(entries, e =>
            e.TryGetProperty("type", out var t) && t.GetString() == "compaction");
        Assert.Equal("agent", compaction.GetProperty("method").GetString());
        Assert.Equal("NEXT: finish the parser change", compaction.GetProperty("notes").GetString());
        Assert.Contains("AGENT-MAIN-SUMMARY", compaction.GetProperty("summary").GetString());
        Assert.False(string.IsNullOrEmpty(compaction.GetProperty("firstKeptEntryId").GetString()));

        var modelUsage = entries.Where(e =>
                e.TryGetProperty("type", out var t) && t.GetString() == "model_usage")
            .ToList();
        Assert.Contains(modelUsage, e => e.GetProperty("purpose").GetString() == "compaction:agent");
    }

    [Fact]
    public async Task CompactTool_SecondCallInSameTurn_IsRejectedWithToolError()
    {
        await using var h = await RealAcpHarness.StartAsync(ConfigWithSmallKeep());
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-ANSWER"));
        await h.SendAsync(PromptJson(3, sid, LongPrompt("OLD-QUESTION-MARKER")));
        await h.ReadPromptResultAsync(3);

        h.ModelServer.EnqueueSse(MultiToolCallResponse(
        [
            ("call_first", "compact", """{"focus":"first"}"""),
            ("call_second", "compact", """{"focus":"second"}"""),
        ]));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-MAIN-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-PREFIX-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("DONE"));

        await h.SendAsync(PromptJson(4, sid, "compact twice"));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("DONE", second.Text);
        Assert.Equal(5, h.ModelServer.Requests.Count);

        var entries = ReadLogEntries(SessionFile(h, sid));
        var toolResults = entries.Where(e =>
                e.TryGetProperty("type", out var t) && t.GetString() == "message" &&
                e.TryGetProperty("role", out var r) && r.GetString() == "toolResult")
            .ToList();
        var firstResult = Assert.Single(toolResults, e => e.GetProperty("toolCallId").GetString() == "call_first");
        Assert.False(firstResult.TryGetProperty("isError", out var firstErr) && firstErr.GetBoolean());
        Assert.Contains("Compaction requested", firstResult.GetRawText());

        var secondResult = Assert.Single(toolResults, e => e.GetProperty("toolCallId").GetString() == "call_second");
        Assert.True(secondResult.GetProperty("isError").GetBoolean());
        Assert.Contains("already requested", secondResult.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var compaction = Assert.Single(entries, e =>
            e.TryGetProperty("type", out var t) && t.GetString() == "compaction");
        Assert.Equal("agent", compaction.GetProperty("method").GetString());
    }

    [Fact]
    public async Task CompactTool_BelowThreshold_IsSkippedWithoutSummaryRequest()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("call_compact", "compact", """{"focus":"too early"}"""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("KEPT-GOING"));

        await h.SendAsync(PromptJson(3, sid, "short task"));
        var result = await h.ReadPromptResultAsync(3);

        Assert.Equal("KEPT-GOING", result.Text);
        Assert.Equal(2, h.ModelServer.Requests.Count);

        var entries = ReadLogEntries(SessionFile(h, sid));
        Assert.DoesNotContain(entries, e =>
            e.TryGetProperty("type", out var t) && t.GetString() == "compaction");
        var toolResult = Assert.Single(entries, e =>
            e.TryGetProperty("type", out var t) && t.GetString() == "message" &&
            e.TryGetProperty("role", out var r) && r.GetString() == "toolResult" &&
            e.TryGetProperty("toolCallId", out var id) && id.GetString() == "call_compact");
        Assert.False(toolResult.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        Assert.Contains("Compaction skipped", toolResult.GetRawText());
        Assert.Contains("threshold", toolResult.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompactTool_BelowDefaultThreshold_IsAllowedWhenAgentCompactMinRatioIsZero()
    {
        var config = RealAcpHarness.DefaultConfig
            .Replace("\"contextWindow\": 200000", "\"contextWindow\": 30000", StringComparison.Ordinal)
            .Replace(
                "\"mcp\": { \"servers\": {} }",
                "\"mcp\": { \"servers\": {} }, \"compaction\": { \"keepRecentTokens\": 1, \"preSummary\": false, \"reservePercent\": 10, \"reserveMinTokens\": 100, \"maxTokens\": 100000, \"agentCompactMinRatio\": 0 }",
                StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-ANSWER"));
        await h.SendAsync(PromptJson(3, sid, LongPrompt("OLD-QUESTION-MARKER")));
        await h.ReadPromptResultAsync(3);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse("call_compact", "compact", """{"focus":"early"}"""));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-MAIN-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("AGENT-PREFIX-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("DONE"));

        await h.SendAsync(PromptJson(4, sid, "compact early"));
        var second = await h.ReadPromptResultAsync(4);

        Assert.Equal("DONE", second.Text);
        var entries = ReadLogEntries(SessionFile(h, sid));
        var compaction = Assert.Single(entries, e =>
            e.TryGetProperty("type", out var t) && t.GetString() == "compaction");
        Assert.Equal("agent", compaction.GetProperty("method").GetString());
    }
}
