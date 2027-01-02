using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Platform;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ToolLoopIntegrationTests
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

    private static string PermissionResponse(string rawId, string optionId)
    {
        using var doc = JsonDocument.Parse(rawId);
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = doc.RootElement.Clone(),
            result = new { outcome = new { outcome = "selected", optionId } },
        });
    }

    private static string CancelJson(string sessionId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId },
        });

    [Fact]
    public async Task TextTurn_StreamsMessage_ReportsUsageAndTitle()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Hello from fake model"));
        await h.SendAsync(PromptJson(3, sid, "hi there"));
        var res = await h.ReadPromptResultAsync(3);

        Assert.Equal("Hello from fake model", res.Text);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Contains(res.Updates, u => u.GetProperty("sessionUpdate").GetString() == "usage_update");
        Assert.Contains(res.Updates, u => u.GetProperty("sessionUpdate").GetString() == "session_info_update");
        Assert.Single(h.ModelServer.Requests);
        Assert.Contains("hi there", h.ModelServer.Requests[0].Body);
    }

    [Fact]
    public async Task AgentToolSwitches_HideDisabledTool_AndTemperatureReachesRequest()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"build\": { \"model\": \"fake/test\" }",
            "\"build\": { \"model\": \"fake/test\", \"tools\": { \"write\": false }, \"temperature\": 0.35 }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(3, sid, "hi"));
        await h.ReadPromptResultAsync(3);

        var body = Assert.Single(h.ModelServer.Requests).Body;
        Assert.Contains("\"temperature\":0.35", body);
        Assert.DoesNotContain("\"name\":\"write\"", body);
        Assert.Contains("\"name\":\"read\"", body);
    }

    [Fact]
    public async Task ToolLoop_Shell_AskPermissionAllowOnce_ExecutesThenFinishes()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_1", "shell", JsonSerializer.Serialize(new { command = "echo hello-from-tool" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));

        await h.SendAsync(PromptJson(3, sid, "run echo"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        var permId = perm.RootElement.GetProperty("id").GetRawText();
        await h.SendAsync(PermissionResponse(permId, "allow_once"));

        var res = await h.ReadPromptResultAsync(3);

        Assert.Equal("Done.", res.Text);
        Assert.Equal("end_turn", res.StopReason);
        Assert.Contains(res.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.GetProperty("status").GetString() == "completed" &&
            u.GetProperty("rawOutput").GetProperty("stdout").GetString()!.Contains("hello-from-tool", StringComparison.Ordinal));

        Assert.True(h.ModelServer.Requests.Count >= 2, "model should be called again with the tool result");
        Assert.Contains("call_1", h.ModelServer.Requests[1].Body);
        Assert.Contains("hello-from-tool", h.ModelServer.Requests[1].Body);
    }

    [Fact]
    public async Task ToolLoop_RepeatedIdenticalToolResult_AddsEphemeralStrategyHint()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        await File.WriteAllTextAsync(Path.Combine(h.WorkDirectory, "same.txt"), "constant\n");

        for (var i = 1; i <= 3; i++)
        {
            h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
                $"call_repeat_{i}", "read", JsonSerializer.Serialize(new { path = "same.txt" })));
        }

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("stopped repeating"));
        await h.SendAsync(PromptJson(3, sid, "read repeatedly"));
        var result = await h.ReadPromptResultAsync(3);

        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal(4, h.ModelServer.Requests.Count);
        Assert.DoesNotContain("tool-loop-hint", h.ModelServer.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("tool-loop-hint", h.ModelServer.Requests[3].Body, StringComparison.Ordinal);
        // The hint is ephemeral: never persisted in the session log.
        var log = Directory.GetFiles(h.SessionRoot, "*.jsonl", SearchOption.AllDirectories).Single();
        Assert.DoesNotContain("tool-loop-hint", SessionTestFile.ReadAllText(log), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolLoop_ReadImage_EmitsAcpImageContentBlock()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        var bytes = PngTestImage.CreateRgb(4, 4);
        await File.WriteAllBytesAsync(Path.Combine(h.WorkDirectory, "shot.png"), bytes);

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_img", "read", JsonSerializer.Serialize(new { path = "shot.png" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("seen"));

        await h.SendAsync(PromptJson(3, sid, "look at the image"));
        var res = await h.ReadPromptResultAsync(3);

        Assert.Equal("seen", res.Text);
        var completed = Assert.Single(res.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.TryGetProperty("status", out var status) && status.GetString() == "completed");
        var content = completed.GetProperty("content").EnumerateArray().ToList();
        var imageItem = Assert.Single(
            content,
            item => item.GetProperty("type").GetString() == "content" &&
                    item.GetProperty("content").GetProperty("type").GetString() == "image").GetProperty("content");

        Assert.Equal("image/png", imageItem.GetProperty("mimeType").GetString());
        Assert.Equal(bytes, Convert.FromBase64String(imageItem.GetProperty("data").GetString()!));
        // Text summary stays alongside the image block.
        Assert.Contains(content, item =>
            item.GetProperty("type").GetString() == "content" &&
            item.GetProperty("content").GetProperty("type").GetString() == "text" &&
            item.GetProperty("content").GetProperty("text").GetString()!.Contains("shot.png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolLoop_EmitsMidTurnUsageUpdates_BeforeTurnEnds()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_usage", "shell", JsonSerializer.Serialize(new { command = "echo usage-mid-turn" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));

        await h.SendAsync(PromptJson(5, sid, "run echo and report usage"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(PermissionResponse(perm.RootElement.GetProperty("id").GetRawText(), "allow_once"));

        var res = await h.ReadPromptResultAsync(5);
        var usageIndices = res.Updates
            .Select((u, i) => (Update: u, Index: i))
            .Where(x => x.Update.GetProperty("sessionUpdate").GetString() == "usage_update")
            .ToList();
        var completedToolIndex = res.Updates
            .Select((u, i) => (Update: u, Index: i))
            .First(x =>
                x.Update.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
                x.Update.TryGetProperty("status", out var s) && s.GetString() == "completed")
            .Index;

        var answerIndex = res.Updates
            .Select((u, i) => (Update: u, Index: i))
            .First(x =>
                x.Update.GetProperty("sessionUpdate").GetString() == "agent_message_chunk" &&
                x.Update.GetProperty("content").GetProperty("text").GetString() == "Done.")
            .Index;

        Assert.True(usageIndices.Count >= 2, $"expected post-tool and post-step usage updates, got {usageIndices.Count}");
        Assert.True(usageIndices[0].Index < completedToolIndex, "usage_update must arrive during the turn, before tool execution completes");
        Assert.True(usageIndices[0].Index < answerIndex, "usage_update must arrive before the final answer of the turn");
        foreach (var entry in usageIndices)
        {
            Assert.True(entry.Update.GetProperty("used").GetInt64() > 0);
            Assert.True(entry.Update.GetProperty("size").GetInt64() > 0);
        }
    }

    private static string SseTextDelta(string text) => "data: " + JsonSerializer.Serialize(new
    {
        id = "chatcmpl-test",
        @object = "chat.completion.chunk",
        choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = (string?)null } },
    }) + "\n\n";

    [Fact]
    public async Task StreamingTurn_EmitsThrottledUsageEstimateBeforeStepCompletes()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var h = await RealAcpHarness.StartAsync(timeProvider: time);
        var sid = await h.InitializeAndNewSessionAsync();

        var finish = "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
        }) + "\n\n";
        var usage = "data: " + JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = 50000, completion_tokens = 12 },
        }) + "\n\ndata: [DONE]\n\n";

        h.ModelServer.EnqueueSseChunks(
            [SseTextDelta("first chunk "), SseTextDelta("second chunk"), finish, usage],
            afterChunk: _ => time.Advance(TimeSpan.FromSeconds(6)));

        await h.SendAsync(PromptJson(9, sid, "stream slowly"));
        var res = await h.ReadPromptResultAsync(9);

        Assert.Equal("first chunk second chunk", res.Text);
        var updates = res.Updates.ToList();
        var firstChunkIndex = updates.FindIndex(u =>
            u.GetProperty("sessionUpdate").GetString() == "agent_message_chunk");
        var stepEndUsageIndex = updates.FindLastIndex(u =>
            u.GetProperty("sessionUpdate").GetString() == "usage_update" &&
            u.GetProperty("used").GetInt64() == 50012);
        Assert.True(firstChunkIndex >= 0);
        Assert.True(stepEndUsageIndex > firstChunkIndex, $"step-end usage index {stepEndUsageIndex} must follow the first chunk {firstChunkIndex}");

        var midStream = updates
            .Select((u, i) => (Update: u, Index: i))
            .Where(x => x.Index > firstChunkIndex
                && x.Index < stepEndUsageIndex
                && x.Update.GetProperty("sessionUpdate").GetString() == "usage_update")
            .Select(x => x.Update.GetProperty("used").GetInt64())
            .ToList();
        Assert.NotEmpty(midStream);
        for (var i = 1; i < midStream.Count; i++)
        {
            Assert.True(midStream[i] >= midStream[i - 1], $"streamed usage estimates must not decrease: {string.Join(", ", midStream)}");
        }
    }

    private static string PermissionDismissedResponse(string rawId)
    {
        using var doc = JsonDocument.Parse(rawId);
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = doc.RootElement.Clone(),
            result = new { outcome = new { outcome = "cancelled" } },
        });
    }

    private static string MultiToolCallResponse(
        IReadOnlyList<(string CallId, string ToolName, string ArgumentsJson)> calls)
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
        var call = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            @object = "chat.completion.chunk",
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
        return FakeModelServer.Sse(call, finish, usage);
    }

    [Fact]
    public async Task MultiToolTurn_CancelDuringFirstTool_SynthesizesResultsForAllRemainingTools()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var calls = new List<(string CallId, string ToolName, string ArgumentsJson)>
        {
            ("call_m1", "shell", JsonSerializer.Serialize(new { command = "echo one" })),
            ("call_m2", "shell", JsonSerializer.Serialize(new { command = "echo two" })),
            ("call_m3", "shell", JsonSerializer.Serialize(new { command = "echo three" })),
        };
        h.ModelServer.EnqueueSse(MultiToolCallResponse(calls));

        await h.SendAsync(PromptJson(20, sid, "run three tools"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(CancelJson(sid));
        using var cancelled = await h.ReadUntilIdAsync(20);
        Assert.Equal("cancelled", cancelled.RootElement.GetProperty("result").GetProperty("stopReason").GetString());

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("continued"));
        await h.SendAsync(PromptJson(21, sid, "continue"));
        var second = await h.ReadPromptResultAsync(21);
        Assert.Equal("continued", second.Text);
        Assert.Equal("end_turn", second.StopReason);

        using (var store = Wait.Cli.Session.SessionStore.Open(h.SessionRoot, sid))
        {
            Assert.NotNull(store);
            var raw = store!.BuildRawMessages();
            Assert.Empty(Wait.Cli.Session.ReductionReplayer.FindInvariantViolations(raw));
            var results = raw
                .Where(static m => m.Role == Wait.Cli.Providers.ChatRole.Tool)
                .SelectMany(static m => m.Parts.OfType<Wait.Cli.Providers.ToolResultPart>())
                .Select(static p => p.CallId)
                .ToList();
            Assert.Contains("call_m1", results);
            Assert.Contains("call_m2", results);
            Assert.Contains("call_m3", results);
        }

        var body = h.ModelServer.Requests[^1].Body;
        Assert.Contains("call_m1", body);
        Assert.Contains("call_m2", body);
        Assert.Contains("call_m3", body);
        Assert.Contains("Tool execution cancelled", body);
    }

    [Fact]
    public async Task PermissionDismissedByHost_ReturnsCancelledStopReason_NotInternalError()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_dismiss", "shell", JsonSerializer.Serialize(new { command = "echo dismissed" })));
        await h.SendAsync(PromptJson(30, sid, "run shell"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(PermissionDismissedResponse(perm.RootElement.GetProperty("id").GetRawText()));

        using var resp = await h.ReadUntilIdAsync(30);
        Assert.False(resp.RootElement.TryGetProperty("error", out _));
        Assert.Equal("cancelled", resp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task ToolLoop_PermissionReject_ReturnsDeniedResultToModel()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_deny", "shell", JsonSerializer.Serialize(new { command = "echo nope" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Refused."));

        await h.SendAsync(PromptJson(4, sid, "run nope"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        var permId = perm.RootElement.GetProperty("id").GetRawText();
        await h.SendAsync(PermissionResponse(permId, "reject_once"));

        var res = await h.ReadPromptResultAsync(4);
        Assert.Equal("Refused.", res.Text);
        Assert.True(h.ModelServer.Requests.Count >= 2);
        Assert.Contains("Permission denied", h.ModelServer.Requests[1].Body);
    }

    [Fact]
    public async Task CancelWhilePermissionPending_ReturnsCancelledWithoutDeadlock()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_wait", "shell", JsonSerializer.Serialize(new { command = "echo wait" })));

        await h.SendAsync(PromptJson(5, sid, "run wait"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");
        await h.SendAsync(CancelJson(sid));

        using var resp = await h.ReadUntilIdAsync(5);
        Assert.Equal("cancelled", resp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task WriteTool_RunsWithoutPrompt_AndTitleIsNormalizedToWrite()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_w", "write", JsonSerializer.Serialize(new { path = "note.txt", content = "hello write" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Wrote it."));

        await h.SendAsync(PromptJson(6, sid, "write a file"));
        var res = await h.ReadPromptResultAsync(6);

        Assert.Equal("Wrote it.", res.Text);
        Assert.Contains(res.Updates, u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call" &&
            (u.GetProperty("title").GetString() ?? string.Empty).StartsWith("write:", StringComparison.Ordinal));
        var written = Path.Combine(h.WorkDirectory, "note.txt");
        Assert.True(File.Exists(written));
        Assert.Equal("hello write", await File.ReadAllTextAsync(written));
    }

    [Fact]
    public async Task ToolLoop_EditAndWrite_ExposeFullDiffAndLocations()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        var fullPath = Path.Combine(h.WorkDirectory, "note.txt");

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_w", "write", JsonSerializer.Serialize(new { path = "note.txt", content = "hello write" })));
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_e", "edit", JsonSerializer.Serialize(new { path = "note.txt", oldString = "hello", newString = "bye" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done."));

        await h.SendAsync(PromptJson(7, sid, "write then edit"));
        var res = await h.ReadPromptResultAsync(7);

        var writeUpdate = res.Updates.Single(u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.GetProperty("toolCallId").GetString() == "call_w" &&
            u.GetProperty("status").GetString() == "completed");
        var writeDiff = writeUpdate.GetProperty("content").EnumerateArray()
            .Single(c => c.GetProperty("type").GetString() == "diff");
        Assert.Equal(fullPath, writeDiff.GetProperty("path").GetString());
        Assert.False(writeDiff.TryGetProperty("oldText", out _));
        Assert.Equal("hello write", writeDiff.GetProperty("newText").GetString());
        Assert.Equal(fullPath, writeUpdate.GetProperty("locations")[0].GetProperty("path").GetString());

        var editUpdate = res.Updates.Single(u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call_update" &&
            u.GetProperty("toolCallId").GetString() == "call_e" &&
            u.GetProperty("status").GetString() == "completed");
        var editDiff = editUpdate.GetProperty("content").EnumerateArray()
            .Single(c => c.GetProperty("type").GetString() == "diff");
        Assert.Equal(fullPath, editDiff.GetProperty("path").GetString());
        Assert.Equal("hello write", editDiff.GetProperty("oldText").GetString());
        Assert.Equal("bye write", editDiff.GetProperty("newText").GetString());
        Assert.Equal(fullPath, editUpdate.GetProperty("locations")[0].GetProperty("path").GetString());
        Assert.Equal(1, editUpdate.GetProperty("locations")[0].GetProperty("line").GetInt32());

        var editCall = res.Updates.Single(u =>
            u.GetProperty("sessionUpdate").GetString() == "tool_call" &&
            u.GetProperty("toolCallId").GetString() == "call_e");
        Assert.Equal(fullPath, editCall.GetProperty("locations")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task SlashContext_ReportsWindow_AndShakeReplies()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(7, sid, "hello"));
        var first = await h.ReadPromptResultAsync(7);
        Assert.Equal("ok", first.Text);

        await h.SendAsync(PromptJson(8, sid, "/context"));
        var ctx = await h.ReadPromptResultAsync(8);
        Assert.StartsWith("Context window: 200000 tokens (", ctx.Text);
        Assert.Matches(
            @"^Context window: (\d+) tokens \((\d+)% used\)$",
            ctx.Text.Split('\n')[0]);

        await h.SendAsync(PromptJson(9, sid, "/shake"));
        var shake = await h.ReadPromptResultAsync(9);
        Assert.True(shake.Text.StartsWith("Nothing to shake.", StringComparison.Ordinal) ||
                    shake.Text.StartsWith("Shaken:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolLoop_DefaultMaxToolSteps_IsUnlimited()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        const int steps = 60;
        for (var i = 0; i < steps; i++)
        {
            h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
                $"call_{i}", "write", JsonSerializer.Serialize(new { path = $"f{i}.txt", content = $"n{i}" })));
        }
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Done after many steps."));

        await h.SendAsync(PromptJson(7, sid, "write many files"));
        var res = await h.ReadPromptResultAsync(7);

        Assert.Equal("Done after many steps.", res.Text);
        Assert.Equal("end_turn", res.StopReason);
        Assert.DoesNotContain("maximum tool steps reached", res.Text, StringComparison.Ordinal);
        Assert.Equal(steps + 1, h.ModelServer.Requests.Count);
        Assert.True(File.Exists(Path.Combine(h.WorkDirectory, $"f{steps - 1}.txt")));
    }

    [Fact]
    public async Task ToolLoop_ExplicitMaxToolSteps_CapsAndReportsStopReason()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"runtime\": { \"maxToolSteps\": 2 }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_a", "write", JsonSerializer.Serialize(new { path = "a.txt", content = "a" })));
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_b", "write", JsonSerializer.Serialize(new { path = "b.txt", content = "b" })));

        await h.SendAsync(PromptJson(8, sid, "keep writing"));
        var res = await h.ReadPromptResultAsync(8);

        Assert.Equal("max_turn_requests", res.StopReason);
        Assert.Contains("maximum tool steps reached", res.Text, StringComparison.Ordinal);
        Assert.Equal(2, h.ModelServer.Requests.Count);
        Assert.True(File.Exists(Path.Combine(h.WorkDirectory, "b.txt")));
    }

    [Fact]
    public async Task ToolLoop_IncompleteToolArguments_AreNotExecuted()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var delta = JsonSerializer.Serialize(new
        {
            choices = new object[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        tool_calls = new object[]
                        {
                            new
                            {
                                index = 0,
                                id = "call_bad",
                                type = "function",
                                function = new { name = "write", arguments = "{\"path\":\"marker.txt\",\"content\":\"ex" },
                            },
                        },
                    },
                    finish_reason = (string?)null,
                },
            },
        });
        var finish = JsonSerializer.Serialize(new
        {
            choices = new object[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
        });
        h.ModelServer.EnqueueSse(FakeModelServer.Sse(delta, finish));

        await h.SendAsync(PromptJson(3, sid, "write marker"));
        using var response = await h.ReadUntilIdAsync(3);

        Assert.True(response.RootElement.TryGetProperty("error", out _));
        Assert.Single(h.ModelServer.Requests);
        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, "marker.txt")));
        var lines = SessionTestFile.ReadAllLines(SessionStore.FindSessionFile(h.SessionRoot, sid)!);
        Assert.DoesNotContain(lines, line => line.Contains("toolResult", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolLoop_TruncatedStream_MarksPartialTextAbortedAndDoesNotExecuteTools()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var textDelta = JsonSerializer.Serialize(new
        {
            choices = new object[] { new { index = 0, delta = new { content = "partial " } } },
        });
        var toolDelta = JsonSerializer.Serialize(new
        {
            choices = new object[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        tool_calls = new object[]
                        {
                            new
                            {
                                index = 0,
                                id = "call_truncated",
                                type = "function",
                                function = new { name = "write", arguments = "{\"path\":\"marker.txt\",\"content\":\"x\"}" },
                            },
                        },
                    },
                },
            },
        });
        // No finish_reason and no [DONE]: the connection closes mid-response.
        h.ModelServer.EnqueueSse($"data: {textDelta}\n\ndata: {toolDelta}\n\n");

        await h.SendAsync(PromptJson(3, sid, "write marker"));
        using var response = await h.ReadUntilIdAsync(3);

        Assert.True(response.RootElement.TryGetProperty("error", out _));
        Assert.Single(h.ModelServer.Requests);
        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, "marker.txt")));
        var path = SessionStore.FindSessionFile(h.SessionRoot, sid)!;
        var lines = SessionTestFile.ReadAllLines(path);
        Assert.DoesNotContain(lines, line => line.Contains("toolResult", StringComparison.Ordinal));
        using var assistant = JsonDocument.Parse(Assert.Single(
            lines.Skip(1),
            line => line.Contains("\"role\":\"assistant\"", StringComparison.Ordinal)));
        Assert.Equal("aborted", assistant.RootElement.GetProperty("stopReason").GetString());
        Assert.Contains("partial ", lines.Single(line => line.Contains("\"role\":\"assistant\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ToolLoop_LengthFinishWithToolCall_DoesNotExecuteTools()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        var delta = JsonSerializer.Serialize(new
        {
            choices = new object[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        tool_calls = new object[]
                        {
                            new
                            {
                                index = 0,
                                id = "call_len",
                                type = "function",
                                function = new { name = "write", arguments = "{\"path\":\"marker.txt\",\"content\":\"x\"}" },
                            },
                        },
                    },
                },
            },
        });
        var finish = JsonSerializer.Serialize(new
        {
            choices = new object[] { new { index = 0, delta = new { }, finish_reason = "length" } },
        });
        h.ModelServer.EnqueueSse(FakeModelServer.Sse(delta, finish));

        await h.SendAsync(PromptJson(3, sid, "write marker"));
        var res = await h.ReadPromptResultAsync(3);

        Assert.Equal("max_tokens", res.StopReason);
        Assert.Single(h.ModelServer.Requests);
        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, "marker.txt")));
        var lines = SessionTestFile.ReadAllLines(SessionStore.FindSessionFile(h.SessionRoot, sid)!);
        Assert.DoesNotContain(lines, line => line.Contains("toolResult", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("\"stopReason\":\"length\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelWithoutToolCall_SendsNoToolSchemas_AndSwitchingBackRestoresThem()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"models\": {",
            "\"models\": {\n        \"fake/notools\": { \"provider\": \"fake\", \"api\": \"openai-completions\", \"name\": \"No Tools\", \"contextWindow\": 200000, \"maxOutput\": 4096, \"toolCall\": false },",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(PromptJson(3, sid, "/model fake/notools"));
        Assert.Contains("Model set to fake/notools", (await h.ReadPromptResultAsync(3)).Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("no tools answer"));
        await h.SendAsync(PromptJson(4, sid, "hi"));
        Assert.Equal("no tools answer", (await h.ReadPromptResultAsync(4)).Text);
        Assert.Single(h.ModelServer.Requests);
        Assert.DoesNotContain("\"tools\":", h.ModelServer.Requests[0].Body, StringComparison.Ordinal);

        await h.SendAsync(PromptJson(5, sid, "/model fake/test"));
        await h.ReadPromptResultAsync(5);
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("with tools answer"));
        await h.SendAsync(PromptJson(6, sid, "hi again"));
        Assert.Equal("with tools answer", (await h.ReadPromptResultAsync(6)).Text);
        Assert.Contains("\"tools\":", h.ModelServer.Requests[1].Body, StringComparison.Ordinal);

        // Back to the tool-less model: the capability-dependent system prompt/tool cache rebuilt.
        await h.SendAsync(PromptJson(7, sid, "/model fake/notools"));
        await h.ReadPromptResultAsync(7);
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("no tools again"));
        await h.SendAsync(PromptJson(8, sid, "hi third"));
        await h.ReadPromptResultAsync(8);
        Assert.DoesNotContain("\"tools\":", h.ModelServer.Requests[2].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualCompact_SummarizesOlderTurns_AndNextRequestCarriesSummary()
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"mcp\": { \"servers\": {} }",
            "\"mcp\": { \"servers\": {} }, \"compaction\": { \"keepRecentTokens\": 1 }",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SENTINEL-OLD-CONTENT first answer"));
        await h.SendAsync(PromptJson(10, sid, "first question SENTINEL-OLD-CONTENT"));
        var first = await h.ReadPromptResultAsync(10);
        Assert.Contains("first answer", first.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SUMMARY-ABCD"));
        await h.SendAsync(PromptJson(11, sid, "/compact"));
        var compact = await h.ReadPromptResultAsync(11);
        Assert.StartsWith("Compaction complete. Tokens: ", compact.Text);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("after compaction"));
        await h.SendAsync(PromptJson(12, sid, "next question"));
        var next = await h.ReadPromptResultAsync(12);
        Assert.Equal("after compaction", next.Text);

        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("Conversation summary", lastBody);
        Assert.Contains("SUMMARY-ABCD", lastBody);
    }
}
