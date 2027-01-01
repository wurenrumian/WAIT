using System.Collections;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Transport;

public sealed class W1A_TransportHardeningTests
{
    [Fact]
    public async Task NdjsonTransport_InboundLineExceedingMaxBytes_RejectsBeforeReadingToEof()
    {
        using var trace = new TraceLogger(null);
        var input = new EndlessByteStream((byte)'a');
        using var output = new MemoryStream();
        await using var transport = new NdjsonTransport(input, output, trace);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in transport.ReadLinesAsync())
            {
            }
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("exceeds max", ex.Message, StringComparison.Ordinal);
        Assert.InRange(
            input.BytesRead,
            NdjsonTransport.MaxLineBytes + 1L,
            NdjsonTransport.MaxLineBytes + 256 * 1024L);
    }

    [Fact]
    public async Task NdjsonTransport_BareCarriageReturn_IsNotFrameDelimiter()
    {
        using var trace = new TraceLogger(null);
        var bytes = Encoding.UTF8.GetBytes("{\"a\":\"x\ry\"}\r\nsecond\rthird\n");
        var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        await using var transport = new NdjsonTransport(input, output, trace);

        var lines = new List<string>();
        await foreach (var line in transport.ReadLinesAsync())
        {
            lines.Add(line);
        }

        Assert.Equal(2, lines.Count);
        Assert.Equal("{\"a\":\"x\ry\"}", lines[0]);
        Assert.Equal("second\rthird", lines[1]);
    }

    [Fact]
    public async Task JsonRpcPeer_FastConcurrentInboundRequests_NoInflightLeak()
    {
        const int count = 100;
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            builder.Append("{\"jsonrpc\":\"2.0\",\"id\":")
                .Append(i)
                .Append(",\"method\":\"probe\",\"params\":{}}\n");
        }

        var input = new GatedInputStream(Encoding.UTF8.GetBytes(builder.ToString()));
        using var output = new LockedMemoryStream();
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(input, output, trace);
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });

        var runTask = peer.RunAsync();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (CountLines(output.Snapshot()) < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Only received {CountLines(output.Snapshot())} responses.");
            await Task.Delay(10);
        }

        Assert.Equal(0, GetInflightCount(peer));

        input.SignalEof();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, GetInflightCount(peer));
    }

    [Fact]
    public async Task JsonRpcPeer_MalformedErrorPayload_DoesNotKillReadLoop()
    {
        using var inputServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var inputClient = new AnonymousPipeClientStream(PipeDirection.In, inputServer.ClientSafePipeHandle);
        using var writer = new StreamWriter(inputServer, new UTF8Encoding(false)) { AutoFlush = true };
        using var output = new LockedMemoryStream();
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(inputClient, output, trace);
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });

        var runTask = peer.RunAsync();

        var first = peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
            "probe/first",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString,
            AcpJsonContext.Default.DictionaryStringString);
        await WaitForOutputAsync(output, "probe/first");
        await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"w8-1\",\"error\":{\"code\":\"not-an-int\"}}");

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(-32603, error.Code);

        var second = peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
            "probe/second",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString,
            AcpJsonContext.Default.DictionaryStringString);
        await WaitForOutputAsync(output, "probe/second");
        await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"w8-2\",\"result\":{}}");

        var result = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(result);

        await writer.DisposeAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(peer.CloseError);
    }

    [Fact]
    public async Task JsonRpcPeer_CloseRacingWithSendRequest_CancelsPromptly()
    {
        for (var round = 0; round < 20; round++)
        {
            using var trace = new TraceLogger(null);
            using var output = new MemoryStream();
            await using var transport = new NdjsonTransport(new MemoryStream(), output, trace);
            var peer = new JsonRpcPeer(
                transport,
                trace,
                static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
                static (_, _) => { });

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = new List<Task>(32);
            for (var i = 0; i < 32; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.Task.ConfigureAwait(false);
                    try
                    {
                        await peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
                            "probe/race",
                            new Dictionary<string, string>(),
                            AcpJsonContext.Default.DictionaryStringString,
                            AcpJsonContext.Default.DictionaryStringString).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (JsonRpcException)
                    {
                    }
                }));
            }

            gate.SetResult();
            if ((round & 1) == 0)
            {
                peer.Dispose();
            }
            else
            {
                await Task.Yield();
                peer.Dispose();
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            peer.Dispose();
            await transport.DisposeAsync();
        }
    }

    [Fact]
    public async Task TraceLogger_LogAfterDispose_DoesNotThrow()
    {
        var path = Path.Combine(Path.GetTempPath(), "w8-trace-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var logger = new TraceLogger(path);
            logger.Log("boot", "first");
            logger.Dispose();
            logger.Log("boot", "after-dispose");

            var concurrent = new TraceLogger(path);
            var tasks = new List<Task>();
            for (var i = 0; i < 8; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    for (var j = 0; j < 200; j++)
                    {
                        concurrent.Log("boot", "line");
                    }
                }));
            }

            tasks.Add(Task.Run(concurrent.Dispose));
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private static int GetInflightCount(JsonRpcPeer peer)
    {
        var field = typeof(JsonRpcPeer).GetField("_inflightInbound", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var inflight = Assert.IsAssignableFrom<ICollection>(field!.GetValue(peer));
        return inflight.Count;
    }

    private static int CountLines(byte[] data)
    {
        var count = 0;
        foreach (var b in data)
        {
            if (b == (byte)'\n')
            {
                count++;
            }
        }

        return count;
    }

    private static async Task WaitForOutputAsync(LockedMemoryStream output, string needle)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var text = Encoding.UTF8.GetString(output.Snapshot());
            if (text.Contains(needle, StringComparison.Ordinal))
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Output did not contain '{needle}'. Output so far: {text}");
            await Task.Delay(10);
        }
    }

    private sealed class EndlessByteStream : Stream
    {
        private readonly byte _value;

        public EndlessByteStream(byte value) => _value = value;

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesRead > 128L * 1024 * 1024)
            {
                throw new InvalidOperationException("Read far beyond the line limit; rejection was not immediate.");
            }

            var count = Math.Min(buffer.Length, 64 * 1024);
            buffer.Span[..count].Fill(_value);
            BytesRead += count;
            return ValueTask.FromResult(count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedInputStream : Stream
    {
        private readonly MemoryStream _data;
        private readonly TaskCompletionSource _eof = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedInputStream(byte[] data) => _data = new MemoryStream(data, writable: false);

        public void SignalEof() => _eof.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = _data.Read(buffer.Span);
            if (read > 0)
            {
                return read;
            }

            await _eof.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LockedMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public byte[] Snapshot()
        {
            lock (_inner)
            {
                return _inner.ToArray();
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Snapshot().Length;

        public override long Position
        {
            get => Snapshot().Length;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_inner)
            {
                _inner.Write(buffer, offset, count);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_inner)
            {
                _inner.Write(buffer.Span);
            }

            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
