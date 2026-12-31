using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ProbeSessionManagerTests
{
    private static ProbeSessionManager Create() =>
        new(new OrcaAcpDialect(), OmpCompatReader.Load(), new TraceLogger(null));

    private static OmpCompatSnapshot CompatWithModel() => new(
        AgentDir: null,
        DefaultModelId: "magpie/test-a",
        Providers: [],
        Models:
        [
            new CompatModelConfig("magpie/test-a", "magpie", "test-a", "openai-completions", "Test A", 200_000, 16_000, true, false, []),
        ],
        McpServers: new Dictionary<string, OmpMcpEntry>());

    [Fact]
    public async Task Initialize_AdvertisesNoSessionLoadInProbeMode()
    {
        await using var manager = Create();

        var response = await manager.HandleRequestAsync("initialize", null, CancellationToken.None);

        Assert.Equal(1, response.GetProperty("protocolVersion").GetInt32());
        Assert.False(response.GetProperty("agentCapabilities").GetProperty("loadSession").GetBoolean());
        Assert.Equal("wait", response.GetProperty("agentInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task SessionNew_CreatesProbeSessionWithoutPeerOrStore()
    {
        await using var manager = new ProbeSessionManager(
            new OrcaAcpDialect(),
            CompatWithModel(),
            new TraceLogger(null));

        var parameters = JsonSerializer.SerializeToElement(new { cwd = "C:\\work", mcpServers = Array.Empty<object>() });
        var response = await manager.HandleRequestAsync("session/new", parameters, CancellationToken.None);

        var sessionId = response.GetProperty("sessionId").GetString();
        Assert.NotNull(sessionId);
        Assert.StartsWith("w8-s", sessionId, StringComparison.Ordinal);
        var models = response.GetProperty("models");
        Assert.Equal("magpie/test-a", models.GetProperty("currentModelId").GetString());
        Assert.Equal(1, models.GetProperty("availableModels").GetArrayLength());
        Assert.Null(manager.GetRuntime(sessionId!));
    }

    [Fact]
    public async Task UnknownMethod_ThrowsMethodNotFound()
    {
        await using var manager = Create();

        var ex = await Assert.ThrowsAsync<JsonRpcException>(() =>
            manager.HandleRequestAsync("no/such/method", null, CancellationToken.None));
        Assert.Equal(-32601, ex.Code);
    }

    [Fact]
    public async Task SessionLoad_IsUnsupportedInProbeMode()
    {
        await using var manager = Create();

        var ex = await Assert.ThrowsAsync<JsonRpcException>(() =>
            manager.HandleRequestAsync("session/load", null, CancellationToken.None));
        Assert.Equal(-32603, ex.Code);
        Assert.Contains("Unsupported ACP session", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shutdown_RejectsFurtherRequests()
    {
        await using var manager = Create();
        await manager.ShutdownAsync(TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<JsonRpcException>(() =>
            manager.HandleRequestAsync("initialize", null, CancellationToken.None));
        Assert.Equal(-32603, ex.Code);
        Assert.Equal("Server is shutting down.", ex.Message);
    }

    [Fact]
    public async Task LegacySessionManagerProbeConstructor_DelegatesToProbeBehavior()
    {
        using var trace = new TraceLogger(null);
        await using var manager = new SessionManager(new OrcaAcpDialect(), CompatWithModel(), trace);
        Assert.IsAssignableFrom<IAcpSessionDispatcher>(manager);

        var init = await manager.HandleRequestAsync("initialize", null, CancellationToken.None);
        Assert.False(init.GetProperty("agentCapabilities").GetProperty("loadSession").GetBoolean());
        Assert.Null(manager.GetRuntime("unknown"));
    }
}
