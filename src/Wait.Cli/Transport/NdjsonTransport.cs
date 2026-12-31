using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Wait.Cli.Transport;

/// <summary>Raised when the outbound transport is closed or broken (e.g. host closed stdout / EPIPE).</summary>
public sealed class TransportClosedException : IOException
{
    public TransportClosedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Full-duplex UTF-8 NDJSON transport over stdio (or test streams).
/// Enforces single-writer serialization on outbound frames and Orca's 16 MiB line limit.
/// Write failures (EPIPE / disposed stream / IO error) are surfaced through <see cref="Faulted"/>
/// instead of escaping the writer loop; the peer treats them as a graceful close.
/// </summary>
public sealed partial class NdjsonTransport : IAsyncDisposable
{
    public const int MaxLineBytes = 16 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly TraceLogger _trace;
    private readonly Channel<PooledByteBufferWriter> _outbound;
    private readonly CancellationTokenSource _writerCts = new();
    private readonly Task _writerTask;
    private readonly TaskCompletionSource<Exception?> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _leaveOpen;
    private int _disposed;

    /// <summary>
    /// Opens stdout for ACP frames. On Windows redirected stdout, Console.OpenStandardOutput()
    /// silently swallows ERROR_BROKEN_PIPE; a FileStream over the same handle surfaces the write
    /// failure so the peer can perform a graceful close instead of hanging forever.
    /// </summary>
    public static Stream OpenStandardOutput()
    {
        if (OperatingSystem.IsWindows() && Console.IsOutputRedirected)
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                return new FileStream(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Write, bufferSize: 4096, isAsync: false);
            }
        }

        return Console.OpenStandardOutput();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int nStdHandle);

    private const int StdOutputHandle = -11;

    public NdjsonTransport(Stream input, Stream output, TraceLogger trace, bool leaveOpen = true)
    {
        _input = input;
        _output = output;
        _trace = trace;
        _leaveOpen = leaveOpen;
        _outbound = Channel.CreateBounded<PooledByteBufferWriter>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    /// <summary>Completes when the writer loop stops; result is non-null for a write failure, null for normal stop.</summary>
    public Task<Exception?> Faulted => _faulted.Task;

    /// <summary>Non-null when stdout failed with an IO/closed-stream error.</summary>
    public Exception? Fault => _faulted.Task.IsCompletedSuccessfully ? _faulted.Task.Result : null;

    public bool IsFaulted => Fault is not null;

    public async ValueTask SendLineAsync(string jsonLine, CancellationToken ct = default)
    {
        if (jsonLine.Contains('\n') || jsonLine.Contains('\r'))
        {
            throw new InvalidOperationException("NDJSON frame must not contain raw newline characters.");
        }

        var byteCount = Utf8NoBom.GetByteCount(jsonLine);
        if (byteCount > MaxLineBytes)
        {
            throw new InvalidOperationException(
                $"Outbound NDJSON line exceeds max {MaxLineBytes} bytes ({byteCount} bytes encoded).");
        }

        var frame = new PooledByteBufferWriter(byteCount + 1);
        try
        {
            var span = frame.GetSpan(byteCount + 1);
            var written = Utf8NoBom.GetBytes(jsonLine, span);
            frame.Advance(written);
            frame.WriteByte((byte)'\n');
        }
        catch
        {
            frame.Dispose();
            throw;
        }

        await SendUtf8FrameAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Enqueues an already-serialized UTF-8 NDJSON frame (UTF-8 JSON followed by a single <c>\n</c>).
    /// Takes ownership of <paramref name="frame"/>: the pooled buffer is returned by the writer loop
    /// (or immediately when the frame cannot be accepted).
    /// </summary>
    public async ValueTask SendUtf8FrameAsync(PooledByteBufferWriter frame, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        PooledByteBufferWriter? owned = frame;
        try
        {
            var byteCount = frame.WrittenCount;
            if (byteCount > MaxLineBytes)
            {
                throw new InvalidOperationException(
                    $"Outbound NDJSON line exceeds max {MaxLineBytes} bytes ({byteCount} bytes encoded).");
            }

            if (byteCount == 0 || frame.WrittenSpan[^1] != (byte)'\n')
            {
                throw new InvalidOperationException("UTF-8 NDJSON frame must end with a newline byte.");
            }

            if (Fault is { } fault)
            {
                throw new TransportClosedException("Outbound transport is closed: " + fault.Message, fault);
            }

            if (_outbound.Reader.Completion.IsCompleted)
            {
                throw new TransportClosedException("Outbound transport is closed.");
            }

            try
            {
                await _outbound.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
                owned = null; // ownership transferred to the writer loop
            }
            catch (ChannelClosedException ex)
            {
                throw new TransportClosedException("Outbound transport is closed.", ex);
            }
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Reads UTF-8 NDJSON lines sequentially until EOF or cancellation.
    /// Lines are delimited by a single <c>\n</c> (an optional immediately preceding <c>\r</c> is stripped);
    /// bare <c>\r</c> bytes are payload, and a line growing past <see cref="MaxLineBytes"/> is rejected
    /// immediately without buffering the rest of the stream.
    /// </summary>
    public async IAsyncEnumerable<string> ReadLinesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var line in ReadUtf8LinesAsync(ct).ConfigureAwait(false))
        {
            yield return Utf8NoBom.GetString(line.Span);
        }
    }

    /// <summary>
    /// Reads UTF-8 NDJSON lines as raw bytes until EOF or cancellation. Each yielded memory is a
    /// slice of the internal pooled buffer and is only valid until the next <c>MoveNextAsync</c>;
    /// consumers must parse or copy it before advancing. Delimiter semantics match <see cref="ReadLinesAsync"/>.
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadUtf8LinesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var lineBytes = new ArrayBufferWriter<byte>(1024);
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    yield break;
                }

                int read;
                try
                {
                    read = await _input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                if (read <= 0)
                {
                    if (lineBytes.WrittenCount > 0)
                    {
                        var tailLine = TrimCarriageReturn(lineBytes.WrittenMemory);
                        if (tailLine.Length > 0)
                        {
                            if (_trace.IsEnabled)
                            {
                                _trace.Log("in", Utf8NoBom.GetString(tailLine.Span));
                            }

                            yield return tailLine;
                        }

                        lineBytes.Clear();
                    }

                    yield break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var remaining = buffer.AsSpan(offset, read - offset);
                    var newlineIndex = remaining.IndexOf((byte)'\n');
                    var segmentLength = newlineIndex < 0 ? remaining.Length : newlineIndex;
                    if (newlineIndex >= 0 && lineBytes.WrittenCount == 0)
                    {
                        var direct = TrimCarriageReturn(buffer.AsMemory(offset, segmentLength));
                        offset += segmentLength + 1;
                        if (direct.Length > 0)
                        {
                            if (_trace.IsEnabled)
                            {
                                _trace.Log("in", Utf8NoBom.GetString(direct.Span));
                            }

                            yield return direct;
                        }

                        continue;
                    }

                    AppendLineBytes(lineBytes, buffer, offset, segmentLength);
                    if (newlineIndex < 0)
                    {
                        break;
                    }

                    offset += segmentLength + 1;
                    var complete = TrimCarriageReturn(lineBytes.WrittenMemory);
                    if (complete.Length > 0)
                    {
                        if (_trace.IsEnabled)
                        {
                            _trace.Log("in", Utf8NoBom.GetString(complete.Span));
                        }

                        yield return complete;
                    }

                    lineBytes.Clear();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ReadOnlyMemory<byte> TrimCarriageReturn(ReadOnlyMemory<byte> line)
    {
        if (line.Length > 0 && line.Span[^1] == (byte)'\r')
        {
            return line[..^1];
        }

        return line;
    }

    private void AppendLineBytes(ArrayBufferWriter<byte> lineBytes, byte[] buffer, int offset, int count)
    {
        if (count == 0)
        {
            return;
        }

        if (count > MaxLineBytes - lineBytes.WrittenCount)
        {
            _trace.Log("error", $"Inbound NDJSON line exceeded {MaxLineBytes} bytes and was rejected.");
            throw new InvalidOperationException($"Inbound NDJSON line exceeds max {MaxLineBytes} bytes.");
        }

        lineBytes.Write(buffer.AsSpan(offset, count));
    }

    private async Task WriteLoopAsync()
    {
        var reader = _outbound.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_writerCts.Token).ConfigureAwait(false))
            {
                var wroteAny = false;
                while (reader.TryRead(out var frame))
                {
                    try
                    {
                        await _output.WriteAsync(frame.WrittenMemory, _writerCts.Token).ConfigureAwait(false);
                        wroteAny = true;
                        if (_trace.IsEnabled)
                        {
                            var payload = frame.WrittenMemory;
                            if (payload.Length > 0 && payload.Span[^1] == (byte)'\n')
                            {
                                payload = payload[..^1];
                            }

                            _trace.Log("out", Utf8NoBom.GetString(payload.Span));
                        }
                    }
                    finally
                    {
                        frame.Dispose();
                    }
                }

                if (wroteAny)
                {
                    await _output.FlushAsync(_writerCts.Token).ConfigureAwait(false);
                }
            }

            _faulted.TrySetResult(null);
        }
        catch (OperationCanceledException)
        {
            _faulted.TrySetResult(null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            _trace.Log("error", $"Stdout writer closed with IO error: {ex.Message}");
            _faulted.TrySetResult(ex);
        }
        catch (Exception ex)
        {
            _trace.Log("error", $"Stdout writer failed: {ex.Message}");
            _faulted.TrySetResult(ex);
        }
        finally
        {
            _outbound.Writer.TryComplete();
            while (reader.TryRead(out var leftover))
            {
                leftover.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _outbound.Writer.TryComplete();
        try
        {
            await _writerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            await _writerCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await _writerTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // Writer ignores cancellation or is blocked on a dead stream; abandon it.
            }
        }

        _faulted.TrySetResult(null);
        while (_outbound.Reader.TryRead(out var leftover))
        {
            leftover.Dispose();
        }

        if (_writerTask.IsCompleted)
        {
            _writerCts.Dispose();
        }
        else
        {
            // The abandoned writer still observes _writerCts.Token; dispose only after it exits.
            _ = _writerTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _writerCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (!_leaveOpen)
        {
            try
            {
                _input.Dispose();
            }
            catch (IOException)
            {
            }

            try
            {
                _output.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }
}
