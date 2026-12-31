using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Transport;

public sealed class IFrameTransportTests
{
    private sealed class MemoryFrameTransport : IFrameTransport
    {
        private readonly Channel<ReadOnlyMemory<byte>> _inbound = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<Exception?> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Exception?> Faulted => _faulted.Task;

        public void PushLine(string line) => _inbound.Writer.TryWrite(Encoding.UTF8.GetBytes(line));

        public void Complete() => _inbound.Writer.TryComplete();

        public void Fail(Exception error)
        {
            _faulted.TrySetResult(error);
            _inbound.Writer.TryComplete();
        }

        public ValueTask<string> ReadSentAsync(CancellationToken ct = default) => _sent.Reader.ReadAsync(ct);

        public ValueTask SendUtf8FrameAsync(PooledByteBufferWriter frame, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(frame.WrittenSpan);
            frame.Dispose();
            _sent.Writer.TryWrite(text);
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadUtf8LinesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var line in _inbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return line;
            }
        }
    }

    private sealed class RecordingTraceSink : ITraceSink
    {
        public bool IsEnabled => true;
        public List<(string Direction, string Message)> Records { get; } = [];
        public TaskCompletionSource<(string Direction, string Message)> FirstLog { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Log(string direction, string message)
        {
            Records.Add((direction, message));
            FirstLog.TrySetResult((direction, message));
        }
    }

    [Fact]
    public async Task InboundRequestAndNotification_AreHandledOverInMemoryTransport()
    {
        var transport = new MemoryFrameTransport();
        var trace = new RecordingTraceSink();
        var notificationSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var peer = new JsonRpcPeer(
            transport,
            trace,
            (method, _, _) =>
            {
                requestSeen.TrySetResult(method);
                return Task.FromResult(JsonDocument.Parse("""{"ok":true}""").RootElement.Clone());
            },
            (method, _) => notificationSeen.TrySetResult(method));

        var runTask = peer.RunAsync();
        transport.PushLine("""{"jsonrpc":"2.0","id":7,"method":"echo","params":{"x":1}}""");

        var sent = await transport.ReadSentAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using (var response = JsonDocument.Parse(sent))
        {
            Assert.Equal(7, response.RootElement.GetProperty("id").GetInt32());
            Assert.True(response.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());
        }

        Assert.Equal("echo", await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        transport.PushLine("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"s1"}}""");
        Assert.Equal("session/cancel", await notificationSeen.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        transport.Complete();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(peer.IsClosed);
    }

    [Fact]
    public async Task OutboundRequest_RoundTripsResponseOverInMemoryTransport()
    {
        var transport = new MemoryFrameTransport();
        var trace = new RecordingTraceSink();
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });

        var runTask = peer.RunAsync();
        var requestTask = peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
            "probe/request",
            new Dictionary<string, string> { ["k"] = "v" },
            AcpJsonContext.Default.DictionaryStringString,
            AcpJsonContext.Default.DictionaryStringString);

        var outbound = await transport.ReadSentAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        string id;
        using (var doc = JsonDocument.Parse(outbound))
        {
            Assert.Equal("probe/request", doc.RootElement.GetProperty("method").GetString());
            id = doc.RootElement.GetProperty("id").GetString()!;
        }

        transport.PushLine("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":{\"a\":\"b\"}}");
        var result = await requestTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("b", result["a"]);

        transport.Complete();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendNotification_WritesSerializedFrame()
    {
        var transport = new MemoryFrameTransport();
        var trace = new RecordingTraceSink();
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });

        await peer.SendNotificationAsync(
            "probe/notify",
            new Dictionary<string, string> { ["a"] = "b" },
            AcpJsonContext.Default.DictionaryStringString);

        var sent = await transport.ReadSentAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        using var doc = JsonDocument.Parse(sent);
        Assert.Equal("probe/notify", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal("b", doc.RootElement.GetProperty("params").GetProperty("a").GetString());
        peer.Dispose();
    }

    [Fact]
    public async Task MalformedInboundFrame_LogsViaTraceSink_AndKeepsReading()
    {
        var transport = new MemoryFrameTransport();
        var trace = new RecordingTraceSink();
        var handled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            (method, _, _) =>
            {
                handled.TrySetResult(method);
                return Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());
            },
            static (_, _) => { });

        var runTask = peer.RunAsync();
        transport.PushLine("not-json");
        var (direction, message) = await trace.FirstLog.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("error", direction);
        Assert.Contains("Invalid JSON-RPC frame", message, StringComparison.Ordinal);

        transport.PushLine("""{"jsonrpc":"2.0","id":1,"method":"still-alive"}""");
        await transport.ReadSentAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("still-alive", await handled.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        transport.Complete();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TransportFault_MarksPeerClosedWithError()
    {
        var transport = new MemoryFrameTransport();
        var trace = new RecordingTraceSink();
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Closed += () => closed.TrySetResult();

        var fault = new IOException("stdout broken");
        transport.Fail(fault);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(peer.IsClosed);
        Assert.Same(fault, peer.CloseError);
    }
}
