using System.Text;
using System.Threading.Channels;

namespace Wait.Cli.Transport;

/// <summary>
/// Full-duplex UTF-8 NDJSON transport over stdio (or test streams).
/// Enforces single-writer serialization on outbound frames and Orca's 16 MiB line limit.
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

        await _outbound.Writer.WriteAsync(jsonLine, ct).ConfigureAwait(false);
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
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (IOException ex)
        {
            _trace.Log("error", $"Stdout writer closed with IO error: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _outbound.Writer.TryComplete();
        try
        {
            await _writerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            await _writerCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _writerCts.Dispose();
        }
    }
}
