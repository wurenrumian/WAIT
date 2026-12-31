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
    private readonly Channel<string> _outbound;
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
        _outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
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
            await _outbound.Writer.WriteAsync(jsonLine, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new TransportClosedException("Outbound transport is closed.", ex);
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
                        var tailLine = DecodeLine(lineBytes);
                        if (tailLine.Length > 0)
                        {
                            _trace.Log("in", tailLine);
                            yield return tailLine;
                        }
                    }

                    yield break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var (newlineIndex, segmentLength) = FindNewline(buffer, offset, read);
                    AppendLineBytes(lineBytes, buffer, offset, segmentLength);
                    offset += segmentLength;
                    if (newlineIndex < 0)
                    {
                        break;
                    }

                    offset++; // consume '\n'
                    var line = DecodeLine(lineBytes);
                    if (line.Length > 0)
                    {
                        _trace.Log("in", line);
                        yield return line;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (int NewlineIndex, int SegmentLength) FindNewline(byte[] buffer, int offset, int read)
    {
        var span = buffer.AsSpan(offset, read - offset);
        var index = span.IndexOf((byte)'\n');
        return index < 0 ? (-1, read - offset) : (index, index);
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

    private static string DecodeLine(ArrayBufferWriter<byte> lineBytes)
    {
        var span = lineBytes.WrittenSpan;
        if (span.Length > 0 && span[^1] == (byte)'\r')
        {
            span = span[..^1];
        }

        var line = Utf8NoBom.GetString(span);
        lineBytes.Clear();
        return line;
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var line in _outbound.Reader.ReadAllAsync(_writerCts.Token).ConfigureAwait(false))
            {
                var bytes = Utf8NoBom.GetBytes(line + "\n");
                await _output.WriteAsync(bytes, _writerCts.Token).ConfigureAwait(false);
                await _output.FlushAsync(_writerCts.Token).ConfigureAwait(false);
                _trace.Log("out", line);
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
