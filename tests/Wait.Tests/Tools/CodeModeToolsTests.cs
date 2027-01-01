using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;
using Wait.Cli.Tools.Mcp;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class CodeModeToolsTests
{
    private sealed class FakeMcpTool : IMcpTool
    {
        private readonly Func<JsonElement, ToolResult> _execute;

        public FakeMcpTool(
            string name,
            string description = "Fake MCP tool",
            string schema = """{"type":"object","properties":{"text":{"type":"string"}}}""",
            Func<JsonElement, ToolResult>? execute = null)
        {
            Name = name;
            var slash = name.IndexOf('/');
            ServerName = slash > 0 ? name[..slash] : name;
            ToolName = slash > 0 && slash < name.Length - 1 ? name[(slash + 1)..] : string.Empty;
            Description = description;
            ParametersJsonSchema = schema;
            _execute = execute ?? (_ => new ToolResult($"tool:{name}"));
        }

        public string Name { get; }
        public string ServerName { get; }
        public string ToolName { get; }
        public string Description { get; }
        public string ParametersJsonSchema { get; }
        public string PermissionAction => $"{ServerName}_{ToolName}";
        public int Calls { get; private set; }
        public JsonElement? LastArgs { get; private set; }

        public string PermissionResource(JsonElement arguments, string cwd) => "*";

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
        {
            Calls++;
            LastArgs = invocation.Arguments;
            return Task.FromResult(_execute(invocation.Arguments));
        }
    }

    private sealed class PlainTool : ITool
    {
        public PlainTool(string name, string action)
        {
            Name = name;
            PermissionAction = action;
        }
        public string Name { get; }
        public string Description => "Not an MCP tool";
        public string ParametersJsonSchema => """{"type":"object"}""";
        public string PermissionAction { get; }
        public string PermissionResource(JsonElement arguments, string cwd) => Name;
        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
            Task.FromResult(new ToolResult("plain"));
    }

    private static ToolRegistry NewRegistry(params ITool[] tools)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }

        return registry;
    }

    private static ToolInvocation NewInvocation(
        string argsJson,
        Func<string, string, CancellationToken, Task<ToolResult>>? subToolCaller = null)
    {
        using var doc = JsonDocument.Parse(argsJson);
        return new ToolInvocation
        {
            CallId = "call-1",
            Arguments = doc.RootElement.Clone(),
            SessionId = "session-1",
            Cwd = Path.GetTempPath(),
            LogsDirectory = Path.GetTempPath(),
            SubToolCaller = subToolCaller,
        };
    }

    private static CodeModeConfig Config(
        int timeoutMs = 5000,
        int memoryLimitMb = 64,
        int maxOutputTokens = 4000,
        string targets = "mcp") => new()
    {
        Enabled = true,
        Engine = "jint",
        Targets = targets,
        TimeoutMs = timeoutMs,
        MemoryLimitMb = memoryLimitMb,
        MaxOutputTokens = maxOutputTokens,
    };

    private static CodeExecuteTool NewExecuteTool(ToolRegistry registry, CodeModeConfig? config = null) =>
        new(registry, new JintCodeEngine(), config ?? Config());

    // ---------------- mcp_search ----------------

    [Fact]
    public async Task McpSearch_EmptyQuery_ReturnsAllCappedWithHintAndExcludesNonMcp()
    {
        var registry = new ToolRegistry();
        for (var i = 0; i < 35; i++)
        {
            registry.Register(new FakeMcpTool($"srv/tool_{i:00}", $"Description {i}"));
        }

        registry.Register(new PlainTool("read", "read"));
        var search = new McpSearchTool(registry);

        var result = await search.ExecuteAsync(NewInvocation("""{"query":""}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("search", result.Kind);
        Assert.Contains("srv/tool_00", result.Output);
        Assert.Contains("srv/tool_29", result.Output);
        Assert.DoesNotContain("srv/tool_30", result.Output);
        Assert.DoesNotContain("\nread", result.Output);
        Assert.Contains("showing 30 of 35", result.Output);
        Assert.Equal("read", search.PermissionAction);
    }

    [Fact]
    public async Task McpSearch_MissingQuery_ReturnsAll()
    {
        var registry = NewRegistry(new FakeMcpTool("srv/one", "One tool"));
        var search = new McpSearchTool(registry);

        var result = await search.ExecuteAsync(NewInvocation("{}"), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("srv/one", result.Output);
    }

    [Fact]
    public async Task McpSearch_MultiTermQuery_RequiresAllTermsCaseInsensitive()
    {
        var registry = NewRegistry(
            new FakeMcpTool("github/get_issue", "Fetch an issue from GitHub"),
            new FakeMcpTool("github/list_prs", "List pull requests"),
            new FakeMcpTool("docs/search", "Search documentation"));
        var search = new McpSearchTool(registry);

        var issue = await search.ExecuteAsync(NewInvocation("""{"query":"ISSUE github"}"""), CancellationToken.None);
        Assert.Contains("github/get_issue", issue.Output);
        Assert.DoesNotContain("github/list_prs", issue.Output);
        Assert.DoesNotContain("docs/search", issue.Output);

        var github = await search.ExecuteAsync(NewInvocation("""{"query":"GITHUB"}"""), CancellationToken.None);
        Assert.Contains("github/get_issue", github.Output);
        Assert.Contains("github/list_prs", github.Output);
        Assert.DoesNotContain("docs/search", github.Output);

        var missing = await search.ExecuteAsync(NewInvocation("""{"query":"issue nonexistent"}"""), CancellationToken.None);
        Assert.Equal("No matching MCP tools.", missing.Output);
        Assert.False(missing.IsError);
        Assert.Equal("search", missing.Kind);
    }

    [Fact]
    public async Task McpSearch_ServerFilter_IsCaseInsensitiveAndExact()
    {
        var registry = NewRegistry(
            new FakeMcpTool("github/get_issue", "Fetch an issue"),
            new FakeMcpTool("github/list_prs", "List pull requests"),
            new FakeMcpTool("docs/search", "Search documentation"));
        var search = new McpSearchTool(registry);

        var result = await search.ExecuteAsync(
            NewInvocation("""{"query":"","server":"GITHUB"}"""),
            CancellationToken.None);

        Assert.Contains("github/get_issue", result.Output);
        Assert.Contains("github/list_prs", result.Output);
        Assert.DoesNotContain("docs/search", result.Output);

        var none = await search.ExecuteAsync(
            NewInvocation("""{"query":"issue","server":"docs"}"""),
            CancellationToken.None);
        Assert.Equal("No matching MCP tools.", none.Output);

        var unknown = await search.ExecuteAsync(
            NewInvocation("""{"query":"","server":"nope"}"""),
            CancellationToken.None);
        Assert.Equal("No matching MCP tools.", unknown.Output);
    }

    [Fact]
    public async Task McpSearch_FormatsCompactSingleLineSchemaAndDescription()
    {
        var prettySchema = """
            {
              "type": "object",
              "properties": {
                "text": { "type": "string" }
              },
              "required": ["text"]
            }
            """;
        var registry = NewRegistry(new FakeMcpTool("srv/echo", "Echoes text\nback", prettySchema));
        var search = new McpSearchTool(registry);

        var result = await search.ExecuteAsync(NewInvocation("""{"query":"echo"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("srv/echo", result.Output);
        Assert.Contains("Echoes text back", result.Output);
        Assert.Contains(
            "  schema: {\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}",
            result.Output);
        var schemaLine = result.Output.Split('\n').Single(l => l.StartsWith("  schema: ", StringComparison.Ordinal));
        Assert.DoesNotContain('\n', schemaLine);
    }

    [Fact]
    public async Task McpSearch_InvalidArguments_ReturnError()
    {
        var search = new McpSearchTool(NewRegistry(new FakeMcpTool("srv/one")));

        var notObject = await search.ExecuteAsync(NewInvocation("[]"), CancellationToken.None);
        Assert.True(notObject.IsError);
        Assert.Contains("JSON object", notObject.Output);

        var badQuery = await search.ExecuteAsync(NewInvocation("""{"query":5}"""), CancellationToken.None);
        Assert.True(badQuery.IsError);
        Assert.Contains("query", badQuery.Output);

        var badServer = await search.ExecuteAsync(NewInvocation("""{"query":"","server":5}"""), CancellationToken.None);
        Assert.True(badServer.IsError);
        Assert.Contains("server", badServer.Output);
    }

    [Fact]
    public async Task McpSearch_PermissionResource_IsQuery()
    {
        var search = new McpSearchTool(new ToolRegistry());
        using var doc = JsonDocument.Parse("""{"query":"issue search","server":"github"}""");

        Assert.Equal("issue search", search.PermissionResource(doc.RootElement, Path.GetTempPath()));
    }

    [Fact]
    public async Task McpSearch_MatchOutput_IsMuchSmallerThanAllSchemas()
    {
        var bigSchema = """{"type":"object","properties":{""" +
            string.Join(',', Enumerable.Range(0, 30).Select(i => $"\"field_{i:00}\":{{\"type\":\"string\",\"description\":\"A long description for field number {i}\"}}")) +
            "}}";
        var registry = new ToolRegistry();
        for (var i = 0; i < 30; i++)
        {
            registry.Register(new FakeMcpTool($"srv/tool_{i:00}", $"Alpha beta gamma tool {i}", bigSchema));
        }

        var fullChars = registry.All.Sum(t => t.Description.Length + t.ParametersJsonSchema.Length);
        var search = new McpSearchTool(registry);
        var result = await search.ExecuteAsync(NewInvocation("""{"query":"tool_07"}"""), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("srv/tool_07", result.Output);
        Assert.DoesNotContain("srv/tool_08", result.Output);
        Assert.True(result.Output.Length < fullChars / 10, $"search output {result.Output.Length} vs full {fullChars}");
    }

    [Fact]
    public async Task DeferredMcpTools_AreSearchableAndCallableThroughCodeExecute()
    {
        var registry = new ToolRegistry();
        registry.Register(new PlainTool("read", "read"));
        registry.RegisterDeferred(new FakeMcpTool("big/echo"));
        Func<string, string, CancellationToken, Task<ToolResult>> caller =
            (name, args, _) => Task.FromResult(new ToolResult($"called:{name}:{args}"));

        var search = new McpSearchTool(registry);
        var found = await search.ExecuteAsync(NewInvocation("""{"query":"echo"}"""), CancellationToken.None);
        Assert.Contains("big/echo", found.Output);
        Assert.DoesNotContain("read", found.Output);

        var execute = NewExecuteTool(registry);
        var result = await execute.ExecuteAsync(
            NewInvocation("""{"code":"console.log(mcp.big.echo({text:\"hi\"}));"}""", caller),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("""called:big/echo:{"text":"hi"}""", result.Output);
    }

    // ---------------- code_execute ----------------

    [Fact]
    public async Task CodeExecute_CallsSubToolCallerForDotAndBracketSyntax()
    {
        var registry = NewRegistry(
            new FakeMcpTool("fake-server/echo"),
            new FakeMcpTool("good/echo"),
            new PlainTool("read", "read"));
        var calls = new List<(string Name, string Args)>();
        Func<string, string, CancellationToken, Task<ToolResult>> caller = async (name, args, ct) =>
        {
            await Task.Yield();
            calls.Add((name, args));
            return new ToolResult($"echo:{name}");
        };

        var tool = NewExecuteTool(registry);
        var result = await tool.ExecuteAsync(
            NewInvocation(
                """{"code":"console.log(mcp[\"fake-server\"].echo({text:\"hi\"}) + \"|\" + mcp.good.echo({n:2}));"}""",
                caller),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("execute", result.Kind);
        Assert.Equal(
            [("fake-server/echo", """{"text":"hi"}"""), ("good/echo", """{"n":2}""")],
            calls);
        Assert.Equal("echo:fake-server/echo|echo:good/echo", result.Output);
    }

    [Fact]
    public async Task CodeExecute_SubToolError_ThrowsJsErrorAndPropagatesIsError()
    {
        var registry = NewRegistry(new FakeMcpTool("fake-server/boom"));
        Func<string, string, CancellationToken, Task<ToolResult>> caller =
            (_, _, _) => Task.FromResult(new ToolResult("tool exploded", IsError: true));
        var tool = NewExecuteTool(registry);

        var caught = await tool.ExecuteAsync(
            NewInvocation(
                """{"code":"try { mcp[\"fake-server\"].boom({}); } catch (e) { console.log(\"caught:\" + e.message); }"}""",
                caller),
            CancellationToken.None);

        Assert.False(caught.IsError, caught.Output);
        Assert.StartsWith("caught:", caught.Output);
        Assert.Contains("tool exploded", caught.Output);

        var uncaught = await tool.ExecuteAsync(
            NewInvocation("""{"code":"mcp[\"fake-server\"].boom({});"}""", caller),
            CancellationToken.None);

        Assert.True(uncaught.IsError);
        Assert.Contains("[code error]", uncaught.Output);
        Assert.Contains("tool exploded", uncaught.Output);
        Assert.Equal("execute", uncaught.Kind);
    }

    [Fact]
    public async Task CodeExecute_UsesSubToolCallerNotDirectToolExecution()
    {
        var fake = new FakeMcpTool("fake-server/echo");
        var registry = NewRegistry(fake);
        Func<string, string, CancellationToken, Task<ToolResult>> caller =
            (_, args, _) => Task.FromResult(new ToolResult("via-caller:" + args));
        var tool = NewExecuteTool(registry);

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(mcp[\"fake-server\"].echo({a:1}));"}""", caller),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("via-caller:{\"a\":1}", result.Output);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task CodeExecute_WithoutSubToolCaller_FailsWithClearError()
    {
        var registry = NewRegistry(new FakeMcpTool("fake-server/echo"));
        var tool = NewExecuteTool(registry);

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"mcp[\"fake-server\"].echo({});"}"""),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("[code error]", result.Output);
        Assert.Contains("unavailable", result.Output);
        Assert.Contains("sub-tool", result.Output);
    }

    [Fact]
    public async Task CodeExecute_ConsoleOutputAndScriptError_AreComposed()
    {
        var tool = NewExecuteTool(new ToolRegistry());

        var ok = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(\"line1\"); console.log(\"line2\", 42);"}"""),
            CancellationToken.None);

        Assert.False(ok.IsError);
        Assert.Equal("line1\nline2 42", ok.Output);

        var failed = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(\"before\"); throw new Error(\"bad\");"}"""),
            CancellationToken.None);

        Assert.True(failed.IsError);
        Assert.StartsWith("before\n[code error] ", failed.Output);
        Assert.Contains("bad", failed.Output);
        Assert.Equal("execute", failed.Kind);
    }

    [Fact]
    public async Task CodeExecute_OutputExceedingMaxOutputTokens_IsTruncatedWithHint()
    {
        var tool = NewExecuteTool(new ToolRegistry(), Config(maxOutputTokens: 10));

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(\"x\".repeat(500));"}"""),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("[Output truncated to ~10 tokens.]", result.Output);
        Assert.DoesNotContain(new string('x', 100), result.Output);
        Assert.True(result.Output.Length < 200, $"length {result.Output.Length}");
    }

    [Fact]
    public async Task CodeExecute_InfiniteLoop_ReturnsTimeoutErrorQuickly()
    {
        var tool = NewExecuteTool(new ToolRegistry(), Config(timeoutMs: 150));
        var sw = Stopwatch.StartNew();

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"while (true) {}"}"""),
            CancellationToken.None);

        sw.Stop();
        Assert.True(result.IsError);
        Assert.Contains("[code error]", result.Output);
        Assert.True(
            result.Output.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            result.Output.Contains("statement limit", StringComparison.OrdinalIgnoreCase),
            result.Output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task CodeExecute_InvalidArguments_ReturnErrors()
    {
        var tool = NewExecuteTool(NewRegistry(new FakeMcpTool("srv/echo")));

        var notObject = await tool.ExecuteAsync(NewInvocation("[]"), CancellationToken.None);
        Assert.True(notObject.IsError);
        Assert.Equal("execute", notObject.Kind);
        Assert.Contains("JSON object", notObject.Output);

        var missing = await tool.ExecuteAsync(NewInvocation("{}"), CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Contains("Missing required argument 'code'", missing.Output);

        var wrongType = await tool.ExecuteAsync(NewInvocation("""{"code":5}"""), CancellationToken.None);
        Assert.True(wrongType.IsError);
        Assert.Contains("must be a string", wrongType.Output);

        var empty = await tool.ExecuteAsync(NewInvocation("""{"code":""}"""), CancellationToken.None);
        Assert.False(empty.IsError);
        Assert.Equal(string.Empty, empty.Output);
    }

    [Fact]
    public async Task CodeExecute_OnlyMcpToolsAreBound()
    {
        var registry = NewRegistry(
            new FakeMcpTool("fake-server/echo"),
            new PlainTool("read", "read"));
        Func<string, string, CancellationToken, Task<ToolResult>> caller =
            (_, _, _) => Task.FromResult(new ToolResult("ok"));
        var tool = NewExecuteTool(registry);

        var result = await tool.ExecuteAsync(
            NewInvocation(
                """{"code":"console.log(typeof mcp[\"read\"], Object.keys(mcp).join(\",\"), typeof mcp[\"fake-server\"].echo);"}""",
                caller),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("undefined fake-server function", result.Output);
    }

    [Fact]
    public async Task CodeExecute_NoMcpTools_StillExposesMcpObject()
    {
        var tool = NewExecuteTool(new ToolRegistry());

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(typeof mcp, Object.keys(mcp).length);"}"""),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("object 0", result.Output);
    }

    [Fact]
    public async Task CodeExecute_TargetsOtherThanMcp_StillBindMcpTools()
    {
        var registry = NewRegistry(new FakeMcpTool("srv/echo"));
        Func<string, string, CancellationToken, Task<ToolResult>> caller =
            (_, _, _) => Task.FromResult(new ToolResult("bound"));
        var tool = NewExecuteTool(registry, Config(targets: "builtin"));

        var result = await tool.ExecuteAsync(
            NewInvocation("""{"code":"console.log(mcp.srv.echo({}));"}""", caller),
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("bound", result.Output);
    }

    [Fact]
    public void CodeExecute_PermissionMetadataAndDescription()
    {
        var tool = NewExecuteTool(new ToolRegistry());
        using var doc = JsonDocument.Parse("{}");

        Assert.Equal("code_execute", tool.Name);
        Assert.Equal("execute", tool.PermissionAction);
        Assert.Equal("*", tool.PermissionResource(doc.RootElement, Path.GetTempPath()));
        Assert.Contains("mcp.<server>.<tool>", tool.Description);
        Assert.Contains("synchronous", tool.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"code\"", tool.ParametersJsonSchema);
    }
}
