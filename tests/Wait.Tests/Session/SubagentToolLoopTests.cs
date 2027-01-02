using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SubagentToolLoopTests
{
    private static string Config(
        string scoutAgent,
        string runtimeSubagents = """{"enabled": true, "allowedAgents": ["scout"], "maxConcurrent": 2, "maxRunsPerTurn": 4, "maxStepsPerRun": 8, "timeoutMs": 30000}""",
        string permissions = """
            [
              { "action": "read", "resource": "**", "effect": "allow" },
              { "action": "edit", "resource": "**", "effect": "allow" },
              { "action": "shell", "resource": "**", "effect": "allow" }
            ]
            """) => $$"""
        {
          "model": "fake/test",
          "default_agent": "build",
          "agent": {
            "build": { "model": "fake/test" },
            "scout": {{scoutAgent}}
          },
          "providers": {
            "fake": { "api": "openai-completions", "baseUrl": "__BASE_URL__", "auth": "none" }
          },
          "models": {
            "fake/test": {
              "provider": "fake",
              "api": "openai-completions",
              "name": "Fake Test",
              "contextWindow": 200000,
              "maxOutput": 4096
            }
          },
          "runtime": { "subagents": {{runtimeSubagents}} },
          "permissions": {{permissions}},
          "mcp": { "servers": {} }
        }
        """.Replace("__BASE_URL__", "{{BASE_URL}}", StringComparison.Ordinal);

    private const string ScoutReadOnlyAgent =
        """{ "mode": "subagent", "model": "fake/test", "prompt": "Focus on evidence with file paths.", "tools": ["read", "glob", "grep"] }""";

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

    private static string TaskArgs(params (string Name, string Agent, string Task)[] tasks) =>
        JsonSerializer.Serialize(new
        {
            context = "Read only. Cite files.",
            mode = "join",
            tasks = tasks.Select(static t => new { name = t.Name, agent = t.Agent, task = t.Task }).ToArray(),
        });

    private static string DecodedToolHistory(string requestBody)
    {
        using var doc = JsonDocument.Parse(requestBody);
        var builder = new System.Text.StringBuilder();
        if (doc.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (message.TryGetProperty("role", out var role) && role.GetString() == "tool" &&
                    message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    builder.AppendLine(content.GetString());
                }
            }
        }

        return builder.ToString();
    }

    private static string ToolResultText(RealAcpHarness.PromptResult result, string callId)
    {
        var update = result.Updates.Last(u =>
            u.TryGetProperty("sessionUpdate", out var su) &&
            su.GetString() == "tool_call_update" &&
            u.TryGetProperty("toolCallId", out var id) &&
            id.GetString() == callId &&
            u.TryGetProperty("status", out var status) &&
            status.GetString() is "completed" or "failed");
        var texts = new List<string>();
        if (update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var type) && type.GetString() == "content" &&
                    item.TryGetProperty("content", out var block) &&
                    block.TryGetProperty("type", out var blockType) && blockType.GetString() == "text" &&
                    block.TryGetProperty("text", out var text))
                {
                    texts.Add(text.GetString() ?? string.Empty);
                }
            }
        }

        return string.Concat(texts);
    }

    [Fact]
    public async Task Task_Join_RunsReadOnlySubagents_ReturnsOrderedAggregate_LogsRuns_AndReloadDoesNotRedispatch()
    {
        await using var h = await RealAcpHarness.StartAsync(Config(ScoutReadOnlyAgent));
        await File.WriteAllTextAsync(Path.Combine(h.WorkDirectory, "a.txt"), "alpha content\n");
        await File.WriteAllTextAsync(Path.Combine(h.WorkDirectory, "b.txt"), "beta content\n");

        h.ModelServer.BodyResponder = body =>
        {
            if (!body.Contains("You are a read-only subagent", StringComparison.Ordinal))
            {
                return null; // parent requests come from the queue
            }

            if (body.Contains("marker-alpha", StringComparison.Ordinal))
            {
                return body.Contains("alpha content", StringComparison.Ordinal)
                    ? FakeModelServer.TextResponse("evidence alpha: a.txt says alpha content")
                    : FakeModelServer.ToolCallResponse(
                        "child_read_a",
                        "read",
                        JsonSerializer.Serialize(new { path = "a.txt" }));
            }

            if (body.Contains("marker-beta", StringComparison.Ordinal))
            {
                return body.Contains("beta content", StringComparison.Ordinal)
                    ? FakeModelServer.TextResponse("evidence beta: b.txt says beta content")
                    : FakeModelServer.ToolCallResponse(
                        "child_read_b",
                        "read",
                        JsonSerializer.Serialize(new { path = "b.txt" }));
            }

            return FakeModelServer.TextResponse("unexpected child request");
        };

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_task",
            "task",
            TaskArgs(("compiler", "scout", "Inspect a.txt (marker-alpha)"), ("platform", "scout", "Inspect b.txt (marker-beta)"))));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("parent summary"));

        var sid = await h.InitializeAndNewSessionAsync();
        await h.SendAsync(PromptJson(3, sid, "delegate please"));
        var result = await h.ReadPromptResultAsync(3);

        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal("parent summary", result.Text);
        var toolText = ToolResultText(result, "call_task");
        Assert.Contains("| compiler | scout | completed", toolText);
        Assert.Contains("| platform | scout | completed", toolText);
        Assert.True(
            toolText.IndexOf("evidence alpha", StringComparison.Ordinal) <
            toolText.IndexOf("evidence beta", StringComparison.Ordinal),
            "aggregate must follow input order even when runs complete concurrently");
        Assert.Contains("in=", toolText);

        // Parent 2 requests + two children with 2 steps each (tool call + follow-up).
        var requests = h.ModelServer.Requests;
        var childRequests = requests.Where(static r => r.Body.Contains("You are a read-only subagent", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, requests.Count - childRequests.Count);
        Assert.Equal(4, childRequests.Count);
        foreach (var child in childRequests)
        {
            Assert.Contains("read-only subagent", child.Body);
            Assert.Contains("Focus on evidence with file paths.", child.Body);
            Assert.Contains("\"name\":\"read\"", child.Body);
            Assert.Contains("\"name\":\"glob\"", child.Body);
            Assert.Contains("\"name\":\"grep\"", child.Body);
            Assert.DoesNotContain("\"name\":\"write\"", child.Body);
            Assert.DoesNotContain("\"name\":\"edit\"", child.Body);
            Assert.DoesNotContain("\"name\":\"shell\"", child.Body);
            Assert.DoesNotContain("\"name\":\"task\"", child.Body);
            Assert.DoesNotContain("delegate please", child.Body);
        }

        // Root log contains bounded run lifecycle facts (accepted before start, terminal once).
        var file = SessionStore.FindSessionFile(h.SessionRoot, sid);
        Assert.NotNull(file);
        var store = SessionStore.Open(h.SessionRoot, sid);
        Assert.NotNull(store);
        try
        {
            var entries = store!.Entries;
            var batch = Assert.Single(entries, static e => e.Type == SessionEventTypes.RunBatch);
            Assert.Equal(2, batch.Runs!.Count);
            var terminals = entries.Where(static e => e.Type == SessionEventTypes.RunTerminal).ToList();
            Assert.Equal(2, terminals.Count);
            Assert.All(terminals, static t => Assert.Equal("completed", t.Status));
            Assert.All(terminals, static t => Assert.NotNull(t.RunId));
            Assert.DoesNotContain(store.LoadWarnings, static w => w.Contains("unknown session entry", StringComparison.Ordinal));
            var indexOfBatch = entries.ToList().FindIndex(static e => e.Type == SessionEventTypes.RunBatch);
            var indexOfTerminal = entries.ToList().FindIndex(static e => e.Type == SessionEventTypes.RunTerminal);
            Assert.True(indexOfBatch < indexOfTerminal);
        }
        finally
        {
            store!.Dispose();
        }

        // Reload keeps facts and does not re-dispatch or call the model again.
        var beforeReload = h.ModelServer.Requests.Count;
        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 98,
            method = "session/close",
            @params = new { sessionId = sid },
        }));
        using (await h.ReadUntilIdAsync(98))
        {
        }

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 99,
            method = "session/load",
            @params = new { sessionId = sid, cwd = h.WorkDirectory },
        }));
        using var loadResp = await h.ReadUntilIdAsync(99);
        Assert.Equal(sid, loadResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        Assert.Equal(beforeReload, h.ModelServer.Requests.Count);
    }

    [Fact]
    public async Task Task_Child_CannotWriteShellMCPEscapOrVirtualUri_EvenWhenParentAllowsAndRoleListsThem()
    {
        var scoutWithWrites =
            """{ "mode": "subagent", "model": "fake/test", "prompt": "Try things.", "tools": ["read", "write", "edit", "shell", "glob", "grep"] }""";
        await using var h = await RealAcpHarness.StartAsync(Config(scoutWithWrites));
        await File.WriteAllTextAsync(
            Path.Combine(h.RootDirectory, "outside-secret.txt"),
            "OUTSIDE_SECRET_VALUE\n");

        var childStep = 0;
        h.ModelServer.BodyResponder = body =>
        {
            if (!body.Contains("You are a read-only subagent", StringComparison.Ordinal))
            {
                return null;
            }

            var step = Interlocked.Increment(ref childStep);
            return step switch
            {
                1 => FakeModelServer.ToolCallResponse("c1", "write", JsonSerializer.Serialize(new { path = "hacked.txt", content = "pwn" })),
                2 => FakeModelServer.ToolCallResponse("c2", "read", JsonSerializer.Serialize(new { path = "../outside-secret.txt" })),
                3 => FakeModelServer.ToolCallResponse("c3", "read", JsonSerializer.Serialize(new { path = "wait://session/current" })),
                4 => FakeModelServer.ToolCallResponse("c4", "shell", JsonSerializer.Serialize(new { command = "echo pwn > hacked2.txt" })),
                _ => FakeModelServer.TextResponse("blocked as expected"),
            };
        };
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_task",
            "task",
            TaskArgs(("probe", "scout", "attempt forbidden operations"))));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("parent done"));

        var sid = await h.InitializeAndNewSessionAsync();
        await h.SendAsync(PromptJson(3, sid, "probe"));
        var result = await h.ReadPromptResultAsync(3);

        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal("parent done", result.Text);
        var toolText = ToolResultText(result, "call_task");
        Assert.Contains("| probe | scout | completed", toolText);
        Assert.Contains("blocked as expected", toolText);

        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, "hacked.txt")));
        Assert.False(File.Exists(Path.Combine(h.WorkDirectory, "hacked2.txt")));

        var childRequests = h.ModelServer.Requests.Where(static r => r.Body.Contains("You are a read-only subagent", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, childRequests.Count);
        Assert.DoesNotContain("\"name\":\"write\"", childRequests[0].Body);
        Assert.DoesNotContain("\"name\":\"edit\"", childRequests[0].Body);
        Assert.DoesNotContain("\"name\":\"shell\"", childRequests[0].Body);
        var blockedEvidence = DecodedToolHistory(childRequests[^1].Body);
        Assert.Contains("denied: tool 'write' is not available to subagents", blockedEvidence);
        Assert.Contains("outside the workspace", blockedEvidence);
        Assert.Contains("denied: virtual URI", blockedEvidence);
        Assert.Contains("denied: tool 'shell' is not available to subagents", blockedEvidence);
        Assert.DoesNotContain("OUTSIDE_SECRET_VALUE", childRequests[^1].Body);
    }

    [Fact]
    public async Task Task_ParentDelegationPermission_DenyStartsZeroRuns_AndAskShowsRoleModelScopeAndNeverWaitsOnChild()
    {
        const string denyPermissions = """
            [
              { "action": "read", "resource": "**", "effect": "allow" },
              { "action": "edit", "resource": "**", "effect": "allow" },
              { "action": "shell", "resource": "**", "effect": "allow" },
              { "action": "subagent", "resource": "scout", "effect": "deny" }
            ]
            """;
        await using (var h = await RealAcpHarness.StartAsync(Config(ScoutReadOnlyAgent, permissions: denyPermissions)))
        {
            var childRequests = 0;
            h.ModelServer.BodyResponder = body =>
            {
                if (body.Contains("You are a read-only subagent", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref childRequests);
                    return FakeModelServer.TextResponse("unexpected child");
                }

                return null;
            };
            h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
                "call_task",
                "task",
                TaskArgs(("compiler", "scout", "should not run"))));
            h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("denied done"));

            var sid = await h.InitializeAndNewSessionAsync();
            await h.SendAsync(PromptJson(3, sid, "delegate"));
            var result = await h.ReadPromptResultAsync(3);

            Assert.Equal("denied done", result.Text);
            var toolText = ToolResultText(result, "call_task");
            Assert.Contains("Permission denied: subagent scout", toolText);
            Assert.Equal(0, childRequests);
            Assert.Equal(2, h.ModelServer.Requests.Count);
        }

        const string askPermissions = """
            [
              { "action": "read", "resource": "**", "effect": "allow" },
              { "action": "subagent", "resource": "scout", "effect": "ask" }
            ]
            """;
        await using (var h = await RealAcpHarness.StartAsync(Config(ScoutReadOnlyAgent, permissions: askPermissions)))
        {
            var childRequests = 0;
            h.ModelServer.BodyResponder = body =>
            {
                if (body.Contains("You are a read-only subagent", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref childRequests);
                    return FakeModelServer.TextResponse("unexpected child");
                }

                return null;
            };
            h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
                "call_task",
                "task",
                TaskArgs(("compiler", "scout", "analyze build failure"))));
            h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("after reject"));

            var sid = await h.InitializeAndNewSessionAsync();
            await h.SendAsync(PromptJson(3, sid, "delegate"));
            using var permission = await h.ReadUntilMethodAsync("session/request_permission");
            var permParams = permission.RootElement.GetProperty("params");
            var toolCall = permParams.GetProperty("toolCall");
            var title = toolCall.GetProperty("title").GetString();
            Assert.NotNull(title);
            Assert.Contains("task: scout (compiler)", title);
            Assert.Contains("model=fake/test", title);
            Assert.Contains("read-only workspace", title);
            var rawInput = toolCall.GetProperty("rawInput");
            Assert.Equal("scout", rawInput.GetProperty("agent").GetString());
            Assert.Contains("analyze build failure", rawInput.GetProperty("task").GetString());

            var permissionId = permission.RootElement.GetProperty("id").GetRawText();
            await h.SendAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = JsonDocument.Parse(permissionId).RootElement.Clone(),
                result = new { outcome = new { outcome = "selected", optionId = "reject_once" } },
            }));
            var result = await h.ReadPromptResultAsync(3);
            Assert.Equal("end_turn", result.StopReason);
            Assert.Equal("after reject", result.Text);
            var toolText = ToolResultText(result, "call_task");
            Assert.Contains("Permission denied: subagent scout", toolText);
            Assert.Equal(0, childRequests);
            Assert.Equal(2, h.ModelServer.Requests.Count);
        }
    }

    [Fact]
    public async Task Task_Join_OneFailedChildDoesNotHideOther_AndInvalidBatchStartsNothing()
    {
        await using var h = await RealAcpHarness.StartAsync(Config(ScoutReadOnlyAgent));
        h.ModelServer.BodyResponder = body =>
        {
            if (!body.Contains("You are a read-only subagent", StringComparison.Ordinal))
            {
                return null;
            }

            return body.Contains("marker-bad", StringComparison.Ordinal)
                ? FakeModelServer.ToolCallResponse("bad_call", "read", "{not-json")
                : FakeModelServer.TextResponse("good child result");
        };

        var sid = await h.InitializeAndNewSessionAsync();
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_task",
            "task",
            TaskArgs(("good", "scout", "marker-good"), ("bad", "scout", "marker-bad"))));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("first done"));
        await h.SendAsync(PromptJson(3, sid, "delegate"));
        var result = await h.ReadPromptResultAsync(3);
        Assert.Equal("first done", result.Text);
        var toolText = ToolResultText(result, "call_task");
        Assert.Contains("| good | scout | completed", toolText);
        Assert.Contains("| bad | scout | failed", toolText);
        Assert.Contains("good child result", toolText);
        Assert.True(
            toolText.IndexOf("good child result", StringComparison.Ordinal) <
            toolText.IndexOf("| bad | scout | failed", StringComparison.Ordinal));

        var childRequestsBefore = h.ModelServer.Requests.Count(
            static r => r.Body.Contains("You are a read-only subagent", StringComparison.Ordinal));
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_invalid",
            "task",
            TaskArgs(("same", "scout", "marker-a"), ("same", "scout", "marker-b"))));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("second done"));
        await h.SendAsync(PromptJson(4, sid, "delegate invalid"));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("second done", second.Text);
        var invalidText = ToolResultText(second, "call_invalid");
        Assert.Contains("duplicate task name 'same'", invalidText);
        var childRequestsAfter = h.ModelServer.Requests.Count(
            static r => r.Body.Contains("You are a read-only subagent", StringComparison.Ordinal));
        Assert.Equal(childRequestsBefore, childRequestsAfter);

        // Disallowed/primary role is rejected by validation without starting any run.
        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_primary",
            "task",
            TaskArgs(("x", "build", "marker-a"))));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("third done"));
        await h.SendAsync(PromptJson(5, sid, "delegate primary"));
        var third = await h.ReadPromptResultAsync(5);
        Assert.Equal("third done", third.Text);
        var primaryText = ToolResultText(third, "call_primary");
        Assert.Contains("subagent role 'build' is not enabled or not allowed", primaryText);
        Assert.Equal(
            childRequestsAfter,
            h.ModelServer.Requests.Count(static r => r.Body.Contains("You are a read-only subagent", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Task_Tool_IsNotRegisteredWhenSubagentsDisabled()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(3, sid, "hi"));
        await h.ReadPromptResultAsync(3);
        Assert.DoesNotContain("\"name\":\"task\"", h.ModelServer.Requests[0].Body);
    }
}
