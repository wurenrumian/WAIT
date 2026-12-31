using System.Diagnostics;
using System.Text.Json;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class CodeModeEngineTests
{
    private static readonly JintCodeEngine Engine = new();

    private static CodeExecutionLimits Limits(
        int timeoutMs = 5000,
        int memoryMb = 64,
        int maxOutputTokens = 4000,
        long maxStatements = 1_000_000) =>
        new(timeoutMs, memoryMb, maxOutputTokens, maxStatements);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<CodeToolBinding>> NoBindings =
        new Dictionary<string, IReadOnlyList<CodeToolBinding>>(StringComparer.Ordinal);

    private static CodeToolBinding Binding(
        string server,
        string name,
        Func<string, CancellationToken, Task<ToolResult>> invoke) =>
        new(server, name, """{"type":"object"}""", invoke);

    private static Dictionary<string, IReadOnlyList<CodeToolBinding>> Bindings(params CodeToolBinding[] bindings)
    {
        var byServer = new Dictionary<string, List<CodeToolBinding>>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (!byServer.TryGetValue(binding.Server, out var list))
            {
                list = [];
                byServer[binding.Server] = list;
            }

            list.Add(binding);
        }

        var result = new Dictionary<string, IReadOnlyList<CodeToolBinding>>(StringComparer.Ordinal);
        foreach (var (server, list) in byServer)
        {
            result[server] = list;
        }

        return result;
    }

    [Fact]
    public async Task Execute_ConsoleLog_CapturesFormattedOutput()
    {
        var result = await Engine.ExecuteAsync(
            "console.log('hello', 42, true, {a: 1, b: [1, 'x']});",
            NoBindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.TimedOut);
        Assert.Equal("hello 42 true {\"a\":1,\"b\":[1,\"x\"]}", result.Output);
        Assert.True(result.StatementsExecuted > 0);
    }

    [Fact]
    public async Task Execute_EmptyScript_ReturnsEmptyOutput()
    {
        var result = await Engine.ExecuteAsync(string.Empty, NoBindings, Limits(), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.TimedOut);
        Assert.Equal(string.Empty, result.Output);
    }

    [Fact]
    public async Task Execute_McpTool_ReceivesJsonArgsAndReturnsOutput()
    {
        string? seenArgs = null;
        var bindings = Bindings(Binding("tools", "echo", (args, _) =>
        {
            seenArgs = args;
            return Task.FromResult(new ToolResult("echoed"));
        }));

        var result = await Engine.ExecuteAsync(
            "console.log(mcp.tools.echo({text: 'hi', n: 3, flag: true, arr: [1, 'x']}));",
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("""{"text":"hi","n":3,"flag":true,"arr":[1,"x"]}""", seenArgs);
        Assert.Equal("echoed", result.Output);
    }

    [Fact]
    public async Task Execute_McpTool_NoArgs_SendsEmptyObject()
    {
        string? seenArgs = null;
        var bindings = Bindings(Binding("tools", "ping", (args, _) =>
        {
            seenArgs = args;
            return Task.FromResult(new ToolResult("pong"));
        }));

        var result = await Engine.ExecuteAsync("console.log(mcp.tools.ping());", bindings, Limits(), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("{}", seenArgs);
        Assert.Equal("pong", result.Output);
    }

    [Fact]
    public async Task Execute_McpTool_BracketAccessAndDashNamesWork()
    {
        var calls = new List<string>();
        var bindings = Bindings(
            Binding("my-server", "do.thing", (args, _) =>
            {
                calls.Add("dash:" + args);
                return Task.FromResult(new ToolResult("dash-ok"));
            }),
            Binding("plain", "tool", (args, _) =>
            {
                calls.Add("plain:" + args);
                return Task.FromResult(new ToolResult("plain-ok"));
            }));

        var result = await Engine.ExecuteAsync(
            """
            var a = mcp["my-server"]["do.thing"]({a: 1});
            var b = mcp.plain.tool({b: 2});
            console.log(a, b);
            """,
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(["dash:{\"a\":1}", "plain:{\"b\":2}"], calls);
        Assert.Equal("dash-ok plain-ok", result.Output);
    }

    [Fact]
    public async Task Execute_McpTool_ErrorResult_ThrowsCatchableJsError()
    {
        var bindings = Bindings(Binding("srv", "boom", (_, _) =>
            Task.FromResult(new ToolResult("bad thing happened", IsError: true))));

        var caught = await Engine.ExecuteAsync(
            """
            let message = "";
            try { mcp.srv.boom({}); } catch (e) { message = e.message; }
            console.log(message);
            """,
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(caught.Error);
        Assert.Contains("bad thing happened", caught.Output);

        var uncaught = await Engine.ExecuteAsync("mcp.srv.boom({});", bindings, Limits(), CancellationToken.None);
        Assert.NotNull(uncaught.Error);
        Assert.Contains("bad thing happened", uncaught.Error);
        Assert.False(uncaught.TimedOut);
    }

    [Fact]
    public async Task Execute_SyntaxError_ReturnsError()
    {
        var result = await Engine.ExecuteAsync("function (", NoBindings, Limits(), CancellationToken.None);

        Assert.NotNull(result.Error);
        Assert.Contains("SyntaxError", result.Error);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Execute_ThrownException_ReturnsErrorAndKeepsConsoleOutput()
    {
        var result = await Engine.ExecuteAsync(
            "console.log('before'); throw new Error('kaboom');",
            NoBindings,
            Limits(),
            CancellationToken.None);

        Assert.Contains("kaboom", result.Error);
        Assert.Equal("before", result.Output);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Execute_InfiniteLoop_TimesOutQuickly()
    {
        var sw = Stopwatch.StartNew();
        var result = await Engine.ExecuteAsync(
            "while (true) {}",
            NoBindings,
            Limits(timeoutMs: 200, maxStatements: 100_000_000),
            CancellationToken.None);
        sw.Stop();

        Assert.True(result.TimedOut);
        Assert.NotNull(result.Error);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed.TotalMilliseconds} ms");
        Assert.True(result.StatementsExecuted > 0);
    }

    [Fact]
    public async Task StatementsOverflow_NotMarkedTimedOut()
    {
        var result = await Engine.ExecuteAsync(
            "let x = 0; while (true) { x++; }",
            NoBindings,
            Limits(timeoutMs: 10000, maxStatements: 5000),
            CancellationToken.None);

        Assert.False(result.TimedOut);
        Assert.Contains("statement limit", result.Error);
    }

    [Fact]
    public async Task BudgetConstraint_DoesNotResetDeadlineAcrossHostReentry()
    {
        var bindings = Bindings(Binding("srv", "noop", (_, _) => Task.FromResult(new ToolResult("ok"))));
        var sw = Stopwatch.StartNew();
        var result = await Engine.ExecuteAsync(
            "while (true) { mcp.srv.noop({}); }",
            bindings,
            Limits(timeoutMs: 150, memoryMb: 1024, maxStatements: 100_000_000),
            CancellationToken.None);
        sw.Stop();

        Assert.True(result.TimedOut, $"elapsed={sw.Elapsed.TotalMilliseconds}ms error={result.Error} statements={result.StatementsExecuted}");
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task ConsoleLog_DagFanOutObject_And_SparseArray_BoundedWithoutOom()
    {
        var dag = await Engine.ExecuteAsync(
            "let x = {a: 1}; for (let i = 0; i < 30; i++) x = {l: x, r: x}; console.log(x);",
            NoBindings,
            Limits(timeoutMs: 2000, maxStatements: 10_000_000),
            CancellationToken.None);

        Assert.Null(dag.Error);
        Assert.False(dag.TimedOut);
        Assert.True(dag.Output.Length < 1024, $"output length {dag.Output.Length}");
        Assert.Equal("[object]", dag.Output);

        var sparse = await Engine.ExecuteAsync(
            "let a = []; a[10000000] = 1; console.log(a);",
            NoBindings,
            Limits(timeoutMs: 2000, maxStatements: 10_000_000),
            CancellationToken.None);

        Assert.Null(sparse.Error);
        Assert.False(sparse.TimedOut);
        Assert.True(sparse.Output.Length < 1024, $"output length {sparse.Output.Length}");
        Assert.Equal("[object]", sparse.Output);

        var getter = await Engine.ExecuteAsync(
            "const o = { get a() { return 42; } }; console.log(o);",
            NoBindings,
            Limits(),
            CancellationToken.None);
        Assert.Null(getter.Error);
        Assert.Equal("{\"a\":42}", getter.Output);
    }

    [Fact]
    public async Task Execute_CancellationToken_InterruptsExecution()
    {
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Engine.ExecuteAsync(
                "while (true) {}",
                NoBindings,
                Limits(timeoutMs: 30_000, maxStatements: 100_000_000),
                cts.Token));

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task Execute_AlreadyCancelledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Engine.ExecuteAsync("console.log('never');", NoBindings, Limits(), cts.Token));
    }

    [Fact]
    public async Task Execute_SlowBinding_TimesOutAndCancelsToolToken()
    {
        var toolTokenCancelled = false;
        var bindings = Bindings(Binding("srv", "slow", async (_, ct) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                toolTokenCancelled = true;
                throw;
            }

            return new ToolResult("done");
        }));

        var sw = Stopwatch.StartNew();
        var result = await Engine.ExecuteAsync("mcp.srv.slow({});", bindings, Limits(timeoutMs: 150), CancellationToken.None);
        sw.Stop();

        Assert.True(result.TimedOut);
        Assert.True(toolTokenCancelled);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task Execute_MemoryLimitExceeded_ReturnsErrorWithoutCrash()
    {
        var result = await Engine.ExecuteAsync(
            "let s = 'x'; for (let i = 0; i < 26; i++) { s = s + s; } console.log(s.length);",
            NoBindings,
            Limits(timeoutMs: 5000, memoryMb: 1),
            CancellationToken.None);

        Assert.NotNull(result.Error);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task Execute_InfiniteRecursion_ReturnsErrorWithoutCrash()
    {
        var result = await Engine.ExecuteAsync(
            "function f() { return f(); } f();",
            NoBindings,
            Limits(timeoutMs: 5000),
            CancellationToken.None);

        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Execute_ConsoleOutput_CapsLongLinesAndTotalVolume()
    {
        var longLine = await Engine.ExecuteAsync(
            "console.log('a'.repeat(2000));",
            NoBindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(longLine.Error);
        Assert.True(longLine.Output.Length <= 769, $"line length {longLine.Output.Length}");
        Assert.EndsWith("…", longLine.Output);

        var total = await Engine.ExecuteAsync(
            "for (let i = 0; i < 200; i++) console.log('x'.repeat(700));",
            NoBindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(total.Error);
        Assert.Contains("[console output truncated]", total.Output);
        Assert.True(total.Output.Length < 70 * 1024, $"output length {total.Output.Length}");
        Assert.EndsWith("[console output truncated]", total.Output);
    }

    [Fact]
    public async Task Execute_MultipleToolCalls_UseReturnValuesInLoop()
    {
        var bindings = Bindings(Binding("srv", "num", (args, _) =>
        {
            using var doc = JsonDocument.Parse(args);
            var value = doc.RootElement.GetProperty("value").GetInt32();
            return Task.FromResult(new ToolResult((value * 2).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }));

        var result = await Engine.ExecuteAsync(
            """
            let total = 0;
            for (let i = 0; i < 4; i++) total += parseInt(mcp.srv.num({value: i}), 10);
            console.log(total);
            """,
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("12", result.Output);
    }

    [Fact]
    public async Task Execute_StringArguments_RoundTripEscapingAndUnicode()
    {
        string? seenArgs = null;
        var bindings = Bindings(Binding("srv", "echo", (args, _) =>
        {
            seenArgs = args;
            return Task.FromResult(new ToolResult("ok"));
        }));

        var result = await Engine.ExecuteAsync(
            """mcp.srv.echo({text: "quote: \" slash: \\ newline: \n unicode: \u4e2d\u6587"});""",
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        using var doc = JsonDocument.Parse(seenArgs!);
        Assert.Equal("quote: \" slash: \\ newline: \n unicode: 中文", doc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Execute_UndefinedAndNestedObjects_SerializeLikeJson()
    {
        string? seenArgs = null;
        var bindings = Bindings(Binding("srv", "echo", (args, _) =>
        {
            seenArgs = args;
            return Task.FromResult(new ToolResult("ok"));
        }));

        var result = await Engine.ExecuteAsync(
            "mcp.srv.echo({keep: 1, drop: undefined, fn: function () {}, nested: {a: null, b: [true, undefined]}});",
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("""{"keep":1,"nested":{"a":null,"b":[true,null]}}""", seenArgs);
    }

    [Fact]
    public async Task Execute_CircularArgument_ThrowsCatchableError()
    {
        var bindings = Bindings(Binding("srv", "echo", (_, _) => Task.FromResult(new ToolResult("ok"))));

        var result = await Engine.ExecuteAsync(
            """
            const a = {}; a.self = a;
            let message = "";
            try { mcp.srv.echo(a); } catch (e) { message = e.message; }
            console.log(message);
            """,
            bindings,
            Limits(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Contains("circular", result.Output, StringComparison.OrdinalIgnoreCase);
    }
}
