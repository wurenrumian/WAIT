using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Protocol;

public sealed class FullDuplexAcpTests
{
    [Fact]
    public async Task Handshake_Prompt_ModelSwitch_AndContextReport_EndToEnd()
    {
        await using var harness = await AcpTestHarness.StartAsync();

        // 1. initialize
        await harness.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var initResp = await harness.ReadFrameAsync();
        Assert.Equal(1, initResp.RootElement.GetProperty("result").GetProperty("protocolVersion").GetInt32());
        Assert.True(initResp.RootElement.GetProperty("result").GetProperty("agentCapabilities").GetProperty("mcpCapabilities").GetProperty("http").GetBoolean());

        // 2. session/new
        await harness.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"D:\\Project\\WAIT","mcpServers":[]}}""");
        using var newResp = await harness.ReadFrameAsync();
        var sessionId = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        Assert.False(string.IsNullOrEmpty(sessionId));
        var models = newResp.RootElement.GetProperty("result").GetProperty("models");
        Assert.Equal("magpie/test-a", models.GetProperty("currentModelId").GetString());

        // 3. session/prompt (/model switch)
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":3,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"/model magpie/test-b"}]}}""");
        var (chunks, promptResp) = await harness.ReadUntilResponseAsync(expectedId: 3);
        Assert.Equal("Model set to magpie/test-b.", string.Concat(chunks));
        Assert.Equal("end_turn", promptResp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
        promptResp.Dispose();

        // 4. session/prompt (/context)
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":4,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"/context"}]}}""");
        var (ctxChunks, ctxResp) = await harness.ReadUntilResponseAsync(expectedId: 4);
        var ctxText = string.Concat(ctxChunks);
        Assert.StartsWith("Context window: 500000 tokens (", ctxText);
        ctxResp.Dispose();
    }

    [Fact]
    public async Task ConcurrentPrompt_ReturnsSessionBusyError_AndCancelUnblocksTurn()
    {
        await using var harness = await AcpTestHarness.StartAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var _ = await harness.ReadFrameAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"D:\\Project\\WAIT"}}""");
        using var newResp = await harness.ReadFrameAsync();
        var sessionId = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        // Start a slow turn.
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":10,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"slow"}]}}""");

        // Wait until first chunk proves the turn is active.
        using var firstChunk = await harness.ReadFrameAsync();
        Assert.Equal("session/update", firstChunk.RootElement.GetProperty("method").GetString());

        // Fire a concurrent prompt -> must get -32003 session_busy immediately.
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":11,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"hi"}]}}""");
        using var busyResp = await harness.ReadUntilIdAsync(11);
        Assert.Equal(-32003, busyResp.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("session_busy", busyResp.RootElement.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        // Cancel the slow turn -> must complete with stopReason = "cancelled".
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"{{{sessionId}}}"}}""");
        using var cancelledResp = await harness.ReadUntilIdAsync(10);
        Assert.Equal("cancelled", cancelledResp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task PendingReversePermissionRequest_CancelledBySessionCancel_DoesNotDeadlock()
    {
        await using var harness = await AcpTestHarness.StartAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var _ = await harness.ReadFrameAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"D:\\Project\\WAIT"}}""");
        using var newResp = await harness.ReadFrameAsync();
        var sessionId = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        // Trigger reverse session/request_permission.
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":20,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"perm"}]}}""");

        // Wait until the agent sends outbound session/request_permission.
        using var permReq = await harness.ReadUntilMethodAsync("session/request_permission");
        Assert.Equal(sessionId, permReq.RootElement.GetProperty("params").GetProperty("sessionId").GetString());

        // Do NOT answer the permission request; send session/cancel instead!
        await harness.SendAsync($$$"""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"{{{sessionId}}}"}}""");

        using var cancelledResp = await harness.ReadUntilIdAsync(20);
        Assert.Equal("cancelled", cancelledResp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task PendingReversePermissionRequest_ApprovedByHost_CompletesTurn()
    {
        await using var harness = await AcpTestHarness.StartAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var _ = await harness.ReadFrameAsync();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"D:\\Project\\WAIT"}}""");
        using var newResp = await harness.ReadFrameAsync();
        var sessionId = newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        await harness.SendAsync($$$"""{"jsonrpc":"2.0","id":30,"method":"session/prompt","params":{"sessionId":"{{{sessionId}}}","prompt":[{"type":"text","text":"perm"}]}}""");

        using var permReq = await harness.ReadUntilMethodAsync("session/request_permission");
        var permId = permReq.RootElement.GetProperty("id").GetString()!;

        // Host approves permission.
        await harness.SendAsync($$$$"""{"jsonrpc":"2.0","id":"{{{{permId}}}}","result":{"outcome":{"outcome":"selected","optionId":"allow_once"}}}""");

        var (chunks, doneResp) = await harness.ReadUntilResponseAsync(expectedId: 30);
        Assert.Contains("allow_once", string.Concat(chunks));
        Assert.Equal("end_turn", doneResp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
        doneResp.Dispose();
    }

    private sealed class AcpTestHarness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _clientToServerWrite;
        private readonly AnonymousPipeClientStream _clientToServerRead;
        private readonly AnonymousPipeServerStream _serverToClientWrite;
        private readonly AnonymousPipeClientStream _serverToClientRead;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;
        private readonly TraceLogger _trace;
        private readonly NdjsonTransport _transport;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(10));
        private readonly Task _peerTask;

        private AcpTestHarness()
        {
            _clientToServerWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _clientToServerRead = new AnonymousPipeClientStream(PipeDirection.In, _clientToServerWrite.ClientSafePipeHandle);
            _serverToClientWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, _serverToClientWrite.ClientSafePipeHandle);

            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(_clientToServerWrite, utf8) { AutoFlush = true };
            _reader = new StreamReader(_serverToClientRead, utf8);

            _trace = new TraceLogger(null);
            _transport = new NdjsonTransport(_clientToServerRead, _serverToClientWrite, _trace);

            var compat = new OmpCompatSnapshot(
                AgentDir: null,
                DefaultModelId: "magpie/test-a",
                Providers: [],
                Models:
                [
                    new CompatModelConfig("magpie/test-a", "magpie", "test-a", "openai-completions", "Test A", 200_000, 16_000, true, false, []),
                    new CompatModelConfig("magpie/test-b", "magpie", "test-b", "openai-responses", "Test B", 500_000, 32_000, true, true, ["low", "high"]),
                ],
                McpServers: new Dictionary<string, OmpMcpEntry>());

            var launch = new SessionLaunchContext(["acp"], [], null, null, null);
            var sessions = new SessionManager(new OrcaOmpDialect(), compat, launch, _trace);
            var peer = new JsonRpcPeer(_transport, _trace, sessions.HandleRequestAsync, sessions.HandleNotification);
            sessions.AttachPeer(peer);
            _peerTask = Task.Run(() => peer.RunAsync(_cts.Token));
        }

        public static Task<AcpTestHarness> StartAsync() => Task.FromResult(new AcpTestHarness());

        public Task SendAsync(string line) => _writer.WriteLineAsync(line);

        public async Task<JsonDocument> ReadFrameAsync()
        {
            var line = await _reader.ReadLineAsync(_cts.Token);
            Assert.NotNull(line);
            return JsonDocument.Parse(line);
        }

        public async Task<JsonDocument> ReadUntilIdAsync(int expectedId)
        {
            while (true)
            {
                var doc = await ReadFrameAsync();
                if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.GetInt32() == expectedId)
                {
                    return doc;
                }

                doc.Dispose();
            }
        }

        public async Task<JsonDocument> ReadUntilMethodAsync(string method)
        {
            while (true)
            {
                var doc = await ReadFrameAsync();
                if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == method)
                {
                    return doc;
                }

                doc.Dispose();
            }
        }

        public async Task<(List<string> Chunks, JsonDocument Response)> ReadUntilResponseAsync(int expectedId)
        {
            var chunks = new List<string>();
            while (true)
            {
                var doc = await ReadFrameAsync();
                if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.GetInt32() == expectedId)
                {
                    return (chunks, doc);
                }

                if (doc.RootElement.TryGetProperty("method", out var m) &&
                    m.GetString() == "session/update" &&
                    doc.RootElement.TryGetProperty("params", out var p) &&
                    p.TryGetProperty("update", out var u) &&
                    u.TryGetProperty("sessionUpdate", out var su) &&
                    su.GetString() == "agent_message_chunk" &&
                    u.TryGetProperty("content", out var c) &&
                    c.TryGetProperty("text", out var t))
                {
                    chunks.Add(t.GetString() ?? string.Empty);
                }

                doc.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _writer.Dispose();
            _clientToServerWrite.Dispose();
            await _cts.CancelAsync();
            try { await _peerTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            await _transport.DisposeAsync();
            _reader.Dispose();
            _clientToServerRead.Dispose();
            _serverToClientWrite.Dispose();
            _serverToClientRead.Dispose();
            _trace.Dispose();
            _cts.Dispose();
        }
    }
}
