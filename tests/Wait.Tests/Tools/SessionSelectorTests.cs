using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class SessionSelectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-selector-tests-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly WaitConfig _config = new()
    {
        ToolOutput = new ToolOutputConfig(),
        Shell = new ShellConfig(),
        Images = new ImagesConfig(),
    };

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

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private string Cwd
    {
        get
        {
            var dir = Path.Combine(_root, "work");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private ToolInvocation Invocation(string sessionId, JsonElement args, string? logsDirectory = null) =>
        new()
        {
            CallId = "call-1",
            Arguments = args,
            SessionId = sessionId,
            Cwd = Cwd,
            LogsDirectory = logsDirectory ?? Path.Combine(SessionsRoot, "logs"),
        };

    private void CreateSession(string id, Action<SessionStore> append)
    {
        using var store = SessionStore.Create(SessionsRoot, Cwd, sessionId: id, model: "fake/model");
        append(store);
    }

    [Fact]
    public async Task Read_WaitUri_CurrentAndExplicit_RendersTranscriptAndPaginates()
    {
        CreateSession("s-current", store =>
        {
            store.AppendUserMessage("hello from session");
            store.AppendAssistantMessage("answer text", stopReason: "stop");
            store.AppendToolResult("c1", "read", "tool output body");
        });
        CreateSession("s-other", store => store.AppendUserMessage("other session body"));

        var tool = new ReadTool(_config, PlatformServices.CreateImageCodec(), SessionsRoot);
        var current = await tool.ExecuteAsync(
            Invocation("s-current", Args("""{"path":"wait://session/current"}""")),
            CancellationToken.None);
        Assert.False(current.IsError);
        Assert.Equal("read", current.Kind);
        Assert.Contains("   1| # session s-current", current.Output);
        Assert.Contains("## message 1 [user]", current.Output);
        Assert.Contains("hello from session", current.Output);
        Assert.Contains("## message 2 [assistant]", current.Output);
        Assert.Contains("answer text", current.Output);
        Assert.Contains("## message 3 [toolResult] tool=read call=c1 error=false", current.Output);
        Assert.Contains("tool output body", current.Output);

        var explicitOther = await tool.ExecuteAsync(
            Invocation("s-current", Args("""{"path":"wait://session/s-other","offset":1,"limit":1}""")),
            CancellationToken.None);
        Assert.False(explicitOther.IsError);
        Assert.Contains("   1| # session s-other", explicitOther.Output);
        Assert.Contains("Showing lines 1-1 of", explicitOther.Output);
        Assert.DoesNotContain("other session body", explicitOther.Output);

        var missing = await tool.ExecuteAsync(
            Invocation("s-current", Args("""{"path":"wait://session/nope"}""")),
            CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Contains("Session not found", missing.Output);

        var invalid = await tool.ExecuteAsync(
            Invocation("s-current", Args("""{"path":"wait://session/../escape"}""")),
            CancellationToken.None);
        Assert.True(invalid.IsError);
        Assert.Contains("Invalid session id", invalid.Output);

        var missingCurrent = await tool.ExecuteAsync(
            Invocation("unknown-current", Args("""{"path":"wait://session/current"}""")),
            CancellationToken.None);
        Assert.True(missingCurrent.IsError);
        Assert.Contains("Session not found", missingCurrent.Output);
    }

    [Fact]
    public async Task Read_WaitUri_DerivesRootFromInvocationLogsDirectory_AndHidesBase64()
    {
        var base64 = Convert.ToBase64String([9, 8, 7, 6]);
        string logsDirectory;
        using (var store = SessionStore.Create(SessionsRoot, Cwd, sessionId: "s-logs"))
        {
            store.AppendUserMessage("with image", images: [new SessionImage { MimeType = "image/png", DataBase64 = base64 }]);
            logsDirectory = store.LogsDirectory;
        }

        // No explicit session root: root is derived from <root>/<cwd-dir>/logs.
        var tool = new ReadTool(_config, PlatformServices.CreateImageCodec());
        var result = await tool.ExecuteAsync(
            Invocation("s-logs", Args("""{"path":"wait://session/s-logs"}"""), logsDirectory),
            CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Contains("with image", result.Output);
        Assert.Contains("[image image/png 4 bytes blob=", result.Output);
        Assert.DoesNotContain(base64, result.Output);
    }

    [Fact]
    public void Read_WaitUri_PermissionMetadataKeepsRawUri()
    {
        var tool = new ReadTool(_config, PlatformServices.CreateImageCodec(), SessionsRoot);
        Assert.Equal("read", tool.PermissionAction);
        Assert.Equal("wait://session/current", tool.PermissionResource(Args("""{"path":"wait://session/current"}"""), Cwd));
        Assert.Equal("wait://session/abc-123", tool.PermissionResource(Args("""{"path":"wait://session/abc-123"}"""), Cwd));
    }

    [Fact]
    public async Task Grep_WaitUri_SearchesRenderedTextWithLiteralCaseContextAndLimit()
    {
        CreateSession("s-grep", store =>
        {
            store.AppendUserMessage("Alpha Line\nbeta line\nALPHA second");
        });

        var tool = new GrepTool(new ManagedSearchEngine(), _config, SessionsRoot);
        Assert.Equal("grep", tool.PermissionAction);
        Assert.Equal("alpha", tool.PermissionResource(Args("""{"pattern":"alpha","path":"wait://session/s-grep"}"""), Cwd));

        var insensitive = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"alpha","path":"wait://session/s-grep","literal":true,"caseSensitive":false}""")),
            CancellationToken.None);
        Assert.False(insensitive.IsError);
        Assert.Equal("search", insensitive.Kind);
        Assert.Contains("wait://session/s-grep:", insensitive.Output);
        Assert.Contains("Alpha Line", insensitive.Output);
        Assert.Contains("ALPHA second", insensitive.Output);
        Assert.DoesNotContain("beta line", insensitive.Output);

        var sensitive = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"Alpha","path":"wait://session/s-grep","literal":true,"caseSensitive":true}""")),
            CancellationToken.None);
        Assert.False(sensitive.IsError);
        Assert.Contains("Alpha Line", sensitive.Output);
        Assert.DoesNotContain("ALPHA second", sensitive.Output);

        var regex = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"Alpha|beta","path":"wait://session/s-grep","caseSensitive":true}""")),
            CancellationToken.None);
        Assert.False(regex.IsError);
        Assert.Contains("Alpha Line", regex.Output);
        Assert.Contains("beta line", regex.Output);

        var context = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"beta","path":"wait://session/s-grep","literal":true,"context":1}""")),
            CancellationToken.None);
        Assert.False(context.IsError);
        Assert.Contains("Alpha Line", context.Output);
        Assert.Contains("beta line", context.Output);

        var limited = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"alpha","path":"wait://session/s-grep","literal":true,"caseSensitive":false,"limit":1}""")),
            CancellationToken.None);
        Assert.False(limited.IsError);
        Assert.Contains("[Showing first 1 matches.", limited.Output);

        var badRegex = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"(","path":"wait://session/s-grep"}""")),
            CancellationToken.None);
        Assert.True(badRegex.IsError);
        Assert.Contains("Grep failed", badRegex.Output);

        var missing = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"x","path":"wait://session/missing"}""")),
            CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Contains("Session not found", missing.Output);

        var invalid = await tool.ExecuteAsync(
            Invocation("s-grep", Args("""{"pattern":"x","path":"wait://session/../escape"}""")),
            CancellationToken.None);
        Assert.True(invalid.IsError);
        Assert.Contains("Invalid session id", invalid.Output);
    }
}
