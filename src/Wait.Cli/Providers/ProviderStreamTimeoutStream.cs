namespace Wait.Cli.Providers;

/// <summary>
/// Internal streaming wait policy. Response headers keep using the provider timeout; after the
/// headers, the first valid event and each upstream idle gap have separate budgets.
/// </summary>
internal static class ProviderStreamTimeouts
{
    public static readonly TimeSpan FirstEvent = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Enforces first-event and stream-idle budgets on upstream reads. A timer only runs while a read
/// is actually pending, so time spent writing events to the host never counts as upstream idle.
/// </summary>
internal sealed class ProviderStreamTimeoutStream : Stream
{
    private readonly Stream _inner;
    private readonly TimeProvider _time;
    private readonly TimeSpan _firstEventTimeout;
    private readonly TimeSpan _idleTimeout;
    private TimeSpan _firstEventRemaining;
    private int _firstEventSeen;

    public ProviderStreamTimeoutStream(Stream inner, TimeProvider time, TimeSpan firstEventTimeout, TimeSpan idleTimeout)
    {
        _inner = inner;
        _time = time;
        _firstEventTimeout = firstEventTimeout > TimeSpan.Zero ? firstEventTimeout : ProviderStreamTimeouts.FirstEvent;
        _idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : ProviderStreamTimeouts.Idle;
        _firstEventRemaining = _firstEventTimeout;
    }

    /// <summary>Marks that the first valid protocol event was processed; subsequent reads use the idle budget.</summary>
    public void MarkFirstEvent() => Volatile.Write(ref _firstEventSeen, 1);

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _firstEventSeen) != 0)
        {
            return await ReadTimedAsync(buffer, _idleTimeout, firstEvent: false, cancellationToken).ConfigureAwait(false);
        }

        if (_firstEventRemaining <= TimeSpan.Zero)
        {
            throw CreateFirstEventTimeout();
        }

        var startedAt = _time.GetUtcNow();
        var read = await ReadTimedAsync(buffer, _firstEventRemaining, firstEvent: true, cancellationToken).ConfigureAwait(false);
        var elapsed = _time.GetUtcNow() - startedAt;
        if (elapsed > TimeSpan.Zero)
        {
            _firstEventRemaining -= elapsed;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private async ValueTask<int> ReadTimedAsync(
        Memory<byte> buffer,
        TimeSpan timeout,
        bool firstEvent,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flag = new TimeoutFlag();
        using var timer = _time.CreateTimer(
            state =>
            {
                var timeoutFlag = (TimeoutFlag)state!;
                Volatile.Write(ref timeoutFlag.Fired, 1);
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            },
            flag,
            timeout,
            Timeout.InfiniteTimeSpan);
        try
        {
            return await _inner.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Volatile.Read(ref flag.Fired) != 0 && !ct.IsCancellationRequested)
        {
            if (firstEvent)
            {
                throw CreateFirstEventTimeout();
            }

            throw new ProviderRequestException(
                $"Provider stream was idle for {_idleTimeout.TotalSeconds:0.##}s without data",
                retryable: true,
                inner: ex);
        }
    }

    private ProviderRequestException CreateFirstEventTimeout() => new(
        $"Provider stream timed out after {_firstEventTimeout.TotalSeconds:0.##}s waiting for the first event",
        retryable: true);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class TimeoutFlag
    {
        public int Fired;
    }
}
