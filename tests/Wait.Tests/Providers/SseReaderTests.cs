using System.Text;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class SseReaderTests
{
    [Fact]
    public async Task Reads_MultilineData_EventField_Comments_And_StopsAtDone()
    {
        const string payload =
            ": heartbeat\n" +
            "\n" +
            "event: message\n" +
            "data: line1\n" +
            "data: line2\n" +
            "\n" +
            ": another comment\n" +
            "\n" +
            "data: {\"a\":1}\n" +
            "\n" +
            "data: [DONE]\n" +
            "\n" +
            "data: {\"ignored\":true}\n" +
            "\n";

        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)));
        var events = new List<SseEvent>();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("message", events[0].Event);
        Assert.Equal("line1\nline2", events[0].Data);
        Assert.Null(events[1].Event);
        Assert.Equal("{\"a\":1}", events[1].Data);
    }

    [Fact]
    public async Task Handles_CrLf_And_DataWithoutSpace()
    {
        const string payload = "event:delta\r\ndata:{\"x\":1}\r\n\r\ndata: tail\r\n\r\n";
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)));
        var events = new List<SseEvent>();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("delta", events[0].Event);
        Assert.Equal("{\"x\":1}", events[0].Data);
        Assert.Null(events[1].Event);
        Assert.Equal("tail", events[1].Data);
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsOnEnumeration()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("data: hi\n\n")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in reader.ReadEventsAsync(cts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task Cancellation_InterruptsBlockedRead()
    {
        var stream = new BlockingStream(Encoding.UTF8.GetBytes("data: first\n\n"));
        var reader = new SseReader(stream);
        using var cts = new CancellationTokenSource();
        await using var enumerator = reader.ReadEventsAsync(cts.Token).GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("first", enumerator.Current.Data);

        var pending = enumerator.MoveNextAsync().AsTask();
        await stream.Started.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task SplitMultiByteUtf8AcrossChunks_DecodesCleanly()
    {
        const string payload = "data: \u4f60\u597d\ud83c\udf89\n\n";
        var bytes = Encoding.UTF8.GetBytes(payload);
        var reader = new SseReader(new ChunkedStream(bytes, chunkSize: 1));
        var events = new List<SseEvent>();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            events.Add(ev);
        }

        var only = Assert.Single(events);
        Assert.Equal("\u4f60\u597d\ud83c\udf89", only.Data);
    }

    [Fact]
    public async Task EmptyDataLine_Preserved()
    {
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("event: ping\ndata:\n\ndata: tail\n\n")));
        var events = new List<SseEvent>();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("ping", events[0].Event);
        Assert.Equal(string.Empty, events[0].Data);
        Assert.Equal("tail", events[1].Data);
    }

    [Fact]
    public async Task OversizedEvent_ThrowsInsteadOfOom()
    {
        var payload = "data: " + new string('x', 200) + "\n\n";
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)), maxEventBytes: 64);

        await Assert.ThrowsAsync<ProviderRequestException>(async () =>
        {
            await foreach (var _ in reader.ReadEventsAsync())
            {
            }
        });
    }

    [Fact]
    public async Task OversizedLine_ThrowsInsteadOfOom()
    {
        var payload = new string('y', 200) + "\n";
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)), maxEventBytes: 64);

        await Assert.ThrowsAsync<ProviderRequestException>(async () =>
        {
            await foreach (var _ in reader.ReadEventsAsync())
            {
            }
        });
    }

    [Fact]
    public async Task SawDoneMarker_DistinguishesExplicitDoneFromPlainEof()
    {
        var withDone = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("data: hi\n\ndata: [DONE]\n\n")));
        await foreach (var _ in withDone.ReadEventsAsync())
        {
        }

        Assert.True(withDone.SawDoneMarker);

        var plainEof = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("data: hi\n\n")));
        await foreach (var _ in plainEof.ReadEventsAsync())
        {
        }

        Assert.False(plainEof.SawDoneMarker);
    }

    [Fact]
    public async Task TruncatedFrameAtEof_HandledSafely()
    {
        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("data: {\"partial\":true")));

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(async () =>
        {
            await foreach (var _ in reader.ReadEventsAsync())
            {
            }
        });
        Assert.True(ex.Retryable);
    }

    private sealed class ChunkedStream(byte[] data, int chunkSize) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var count = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _position);
            data.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingStream(byte[] initial) : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public Task Started => _started.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsSpan(_position, count).CopyTo(buffer.Span);
                _position += count;
                return count;
            }

            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
