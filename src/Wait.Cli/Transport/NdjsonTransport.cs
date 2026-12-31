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
public sealed class NdjsonTransport : IAsyncDisposable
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    private const int StdOutputHandle = -11;

    public NdjsonTransport(Stream input, Stream output, TraceLogger trace)
    {
        _input = input;
        _output = output;
        _trace = trace;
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
    /// </summary>
    public async IAsyncEnumerable<string> ReadLinesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(_input, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);

        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            if (line is null)
            {
                yield break;
            }

            if (line.Length == 0)
            {
                continue;
            }

            if (Utf8NoBom.GetByteCount(line) > MaxLineBytes)
            {
                _trace.Log("error", $"Inbound NDJSON line exceeded {MaxLineBytes} bytes and was rejected.");
                throw new InvalidOperationException($"Inbound NDJSON line exceeds max {MaxLineBytes} bytes.");
            }

            _trace.Log("in", line);
            yield return line;
        }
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
        _writerCts.Dispose();
    }
}
