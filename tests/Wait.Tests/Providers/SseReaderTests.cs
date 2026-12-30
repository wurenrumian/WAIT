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
        const string payload = "event:delta\r\ndata:{\"x\":1}\r\n\r\ndata: tail";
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
