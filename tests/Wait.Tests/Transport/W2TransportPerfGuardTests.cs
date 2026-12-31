using System.Text;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Transport;

public sealed class W2TransportPerfGuardTests
{
    [Fact]
    public async Task NdjsonTransport_DrainsQueuedFrames_WithSingleFlush()
    {
        using var output = new GatedFlushCountingStream();
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(new MemoryStream(), output, trace);

        var expectedLength = 0;
        ValueTask Send(int i)
        {
            var frame = new PooledByteBufferWriter(64);
            var json = Encoding.UTF8.GetBytes($"{{\"i\":{i}}}");
            frame.GetSpan(json.Length + 1);
            json.CopyTo(frame.GetSpan());
            frame.Advance(json.Length);
            frame.WriteByte((byte)'\n');
            expectedLength += json.Length + 1;
            return transport.SendUtf8FrameAsync(frame);
        }

        var first = Send(0);
        await output.FirstWriteStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var rest = new List<ValueTask>(15);
        for (var i = 1; i < 16; i++)
        {
            rest.Add(Send(i));
        }

        await Task.WhenAll(rest.Select(static v => v.AsTask()));
        output.ReleaseFirstWrite();

        await output.FirstFlushObserved.WaitAsync(TimeSpan.FromSeconds(5));
        await first.AsTask();

        Assert.Equal(1, output.FlushCount);
        var bytes = output.ToArray();
        Assert.Equal(expectedLength, bytes.Length);
        Assert.Equal(16, Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task NdjsonTransport_ReadUtf8Lines_DoesNotAllocateStrings()
    {
        const int lineCount = 1000;
        const int lineLength = 300;
        var builder = new StringBuilder((lineLength + 1) * lineCount);
        var line = new string('a', lineLength);
        for (var i = 0; i < lineCount; i++)
        {
            builder.Append(line).Append('\n');
        }

        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(
            new MemoryStream(Encoding.UTF8.GetBytes(builder.ToString())),
            new MemoryStream(),
            trace);

        // Warm up the async iterator state machine before measuring.
        await using (var warm = new NdjsonTransport(
            new MemoryStream(Encoding.UTF8.GetBytes("warm\n")),
            new MemoryStream(),
            trace).ReadUtf8LinesAsync().GetAsyncEnumerator())
        {
            await warm.MoveNextAsync();
        }

        long total = 0;
        var count = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await foreach (var payload in transport.ReadUtf8LinesAsync())
        {
            total += payload.Length;
            count++;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(lineCount, count);
        Assert.Equal((long)lineCount * lineLength, total);
        // A string-decoding reader would allocate ~624 KB here; the byte path only rents pooled buffers.
        Assert.True(allocated < 64 * 1024, $"ReadUtf8LinesAsync allocated {allocated} bytes for {lineCount} lines.");
    }

    [Fact]
    public async Task JsonRpcPeer_SendNotification_WhenClosed_IsZeroAllocation()
    {
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(new MemoryStream(), new MemoryStream(), trace);
        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });
        peer.Dispose();
        Assert.True(peer.IsClosed);

        var parameters = new Dictionary<string, string> { ["a"] = "b" };
        var typeInfo = AcpJsonContext.Default.DictionaryStringString;
        var warm = peer.SendNotificationAsync("probe", parameters, typeInfo);
        Assert.True(warm.IsCompletedSuccessfully);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var pending = peer.SendNotificationAsync("probe", parameters, typeInfo);
            if (!pending.IsCompletedSuccessfully)
            {
                await pending;
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024, $"Closed SendNotificationAsync allocated {allocated} bytes over 1000 calls.");
    }

    private sealed class GatedFlushCountingStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly TaskCompletionSource _firstWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstFlushObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCount;
        private int _flushCount;

        public Task FirstWriteStarted => _firstWriteStarted.Task;

        public Task FirstFlushObserved => _firstFlushObserved.Task;

        public int FlushCount => Volatile.Read(ref _flushCount);

        public void ReleaseFirstWrite() => _releaseFirstWrite.TrySetResult();

        public byte[] ToArray() => _inner.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writeCount) == 1)
            {
                _firstWriteStarted.TrySetResult();
                await _releaseFirstWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _writeCount);
            _inner.Write(buffer, offset, count);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _flushCount);
            _firstFlushObserved.TrySetResult();
            return Task.CompletedTask;
        }

        public override void Flush()
        {
            Interlocked.Increment(ref _flushCount);
            _firstFlushObserved.TrySetResult();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
