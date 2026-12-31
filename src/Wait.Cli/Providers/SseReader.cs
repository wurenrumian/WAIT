using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Wait.Cli.Providers;

/// <summary>A single server-sent event: optional event name and the newline-joined data payload.</summary>
public sealed record SseEvent(string? Event, string Data);

/// <summary>
/// Minimal text/event-stream reader. Decodes UTF-8 lines (stripping only a UTF-8 BOM), joins
/// multi-line `data:` fields with '\n', dispatches on blank lines, ignores `:` comments/heartbeats,
/// terminates on `data: [DONE]`, bounds line/event size, and treats a truncated final frame as a
/// retryable provider failure.
/// </summary>
public sealed class SseReader(Stream stream, int maxEventBytes = SseReader.DefaultMaxEventBytes)
{
    public const int DefaultMaxEventBytes = 8 * 1024 * 1024;

    private readonly Stream _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    private readonly int _maxEventBytes = maxEventBytes > 0
        ? maxEventBytes
        : throw new ArgumentOutOfRangeException(nameof(maxEventBytes));

    public async IAsyncEnumerable<SseEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Read the first three bytes up front so a UTF-8 BOM split across reads is stripped cleanly.
        var prefix = new byte[3];
        var prefixLength = 0;
        ct.ThrowIfCancellationRequested();
        while (prefixLength < prefix.Length)
        {
            var read = await _stream.ReadAsync(prefix.AsMemory(prefixLength, prefix.Length - prefixLength), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            prefixLength += read;
        }

        var prefixStart = prefixLength == 3 && prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF
            ? 3
            : 0;

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var line = new ArrayBufferWriter<byte>(256);
        var accumulator = new SseAccumulator();

        try
        {
            byte[] chunk = prefix;
            var chunkStart = prefixStart;
            var chunkEnd = prefixLength;
            var hasPrefixChunk = true;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (hasPrefixChunk)
                {
                    hasPrefixChunk = false;
                }
                else
                {
                    var read = await _stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    chunk = buffer;
                    chunkStart = 0;
                    chunkEnd = read;
                }

                var position = chunkStart;
                while (position < chunkEnd)
                {
                    var newline = Array.IndexOf(chunk, (byte)'\n', position, chunkEnd - position);
                    if (newline < 0)
                    {
                        EnsureLineCapacity(line, chunkEnd - position);
                        line.Write(new ReadOnlySpan<byte>(chunk, position, chunkEnd - position));
                        position = chunkEnd;
                        break;
                    }

                    var segmentLength = newline - position;
                    if (segmentLength > 0)
                    {
                        EnsureLineCapacity(line, segmentLength);
                        line.Write(new ReadOnlySpan<byte>(chunk, position, segmentLength));
                    }

                    position = newline + 1;
                    var result = accumulator.ProcessLine(line.WrittenSpan, _maxEventBytes);
                    line.Clear();

                    if (result.Kind == SseLineKind.Done)
                    {
                        yield break;
                    }

                    if (result.Kind == SseLineKind.Event)
                    {
                        yield return new SseEvent(result.EventName, result.Payload!);
                    }
                }
            }

            if (line.WrittenCount > 0)
            {
                var finalLine = accumulator.ProcessLine(line.WrittenSpan, _maxEventBytes);
                line.Clear();
                if (finalLine.Kind == SseLineKind.Done)
                {
                    yield break;
                }

                if (finalLine.Kind == SseLineKind.Event)
                {
                    yield return new SseEvent(finalLine.EventName, finalLine.Payload!);
                }
            }

            accumulator.Finish(_maxEventBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EnsureLineCapacity(ArrayBufferWriter<byte> line, int addition)
    {
        if ((long)line.WrittenCount + addition > _maxEventBytes)
        {
            throw new ProviderRequestException($"SSE line exceeded maximum size of {_maxEventBytes} bytes");
        }
    }

    private enum SseLineKind
    {
        Continue,
        Event,
        Done,
    }

    private readonly record struct SseLineResult(SseLineKind Kind, string? EventName = null, string? Payload = null);

    private sealed class SseAccumulator
    {
        private readonly ArrayBufferWriter<byte> _data = new(256);
        private string? _eventName;
        private bool _hasData;

        public SseLineResult ProcessLine(ReadOnlySpan<byte> line, int maxEventBytes)
        {
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            if (line.Length == 0)
            {
                if (_hasData)
                {
                    var payload = Encoding.UTF8.GetString(_data.WrittenSpan);
                    var name = _eventName;
                    _data.Clear();
                    _hasData = false;
                    _eventName = null;
                    if (IsDone(payload.AsSpan().Trim()))
                    {
                        return new SseLineResult(SseLineKind.Done);
                    }

                    return new SseLineResult(SseLineKind.Event, name, payload);
                }

                _eventName = null;
                return new SseLineResult(SseLineKind.Continue);
            }

            if (line[0] == (byte)':')
            {
                return new SseLineResult(SseLineKind.Continue);
            }

            ReadOnlySpan<byte> field;
            ReadOnlySpan<byte> value;
            var colon = line.IndexOf((byte)':');
            if (colon < 0)
            {
                field = line;
                value = default;
            }
            else
            {
                field = line[..colon];
                value = line[(colon + 1)..];
                if (value.Length > 0 && value[0] == (byte)' ')
                {
                    value = value[1..];
                }
            }

            if (field.SequenceEqual("event"u8))
            {
                _eventName = value.Length > 0 ? Encoding.UTF8.GetString(value) : null;
            }
            else if (field.SequenceEqual("data"u8))
            {
                if (!_hasData && IsDoneBytes(TrimBytes(value)))
                {
                    return new SseLineResult(SseLineKind.Done);
                }

                var addition = (long)value.Length + (_hasData ? 1 : 0);
                if ((long)_data.WrittenCount + addition > maxEventBytes)
                {
                    throw new ProviderRequestException($"SSE event exceeded maximum size of {maxEventBytes} bytes");
                }

                if (_hasData)
                {
                    var separator = _data.GetSpan(1);
                    separator[0] = (byte)'\n';
                    _data.Advance(1);
                }

                if (value.Length > 0)
                {
                    _data.Write(value);
                }

                _hasData = true;
            }

            return new SseLineResult(SseLineKind.Continue);
        }

        public void Finish(int maxEventBytes)
        {
            if (!_hasData)
            {
                return;
            }

            var payload = Encoding.UTF8.GetString(_data.WrittenSpan);
            if (payload.Length == 0 || IsDone(payload.AsSpan().Trim()))
            {
                return;
            }

            if ((long)_data.WrittenCount > maxEventBytes)
            {
                throw new ProviderRequestException($"SSE event exceeded maximum size of {maxEventBytes} bytes");
            }

            throw new ProviderRequestException(
                "Truncated SSE stream: received unterminated event at end of stream",
                retryable: true);
        }

        private static bool IsDone(ReadOnlySpan<char> value)
            => value.SequenceEqual("[DONE]");

        private static bool IsDoneBytes(ReadOnlySpan<byte> value)
            => value.SequenceEqual("[DONE]"u8);

        private static ReadOnlySpan<byte> TrimBytes(ReadOnlySpan<byte> value)
        {
            var start = 0;
            var end = value.Length;
            while (start < end && (value[start] == (byte)' ' || value[start] == (byte)'\t'))
            {
                start++;
            }

            while (end > start && (value[end - 1] == (byte)' ' || value[end - 1] == (byte)'\t'))
            {
                end--;
            }

            return value[start..end];
        }
    }
}
