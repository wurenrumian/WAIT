using System.Runtime.CompilerServices;
using System.Text;

namespace Wait.Cli.Providers;

/// <summary>A single server-sent event: optional event name and the newline-joined data payload.</summary>
public sealed record SseEvent(string? Event, string Data);

/// <summary>
/// Minimal text/event-stream reader. Reads UTF-8 lines, joins multi-line `data:` fields with '\n',
/// dispatches on blank lines, ignores `:` comments/heartbeats, and terminates on `data: [DONE]`.
/// </summary>
public sealed class SseReader(Stream stream)
{
    private readonly Stream _stream = stream ?? throw new ArgumentNullException(nameof(stream));

    public async IAsyncEnumerable<SseEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(
            _stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096,
            leaveOpen: true);

        var data = new StringBuilder();
        string? eventName = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    var payload = data.ToString();
                    data.Clear();
                    var name = eventName;
                    eventName = null;
                    if (IsDone(payload))
                    {
                        yield break;
                    }

                    yield return new SseEvent(name, payload);
                }
                else
                {
                    eventName = null;
                }

                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            ReadOnlySpan<char> field;
            ReadOnlySpan<char> value;
            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                field = line;
                value = default;
            }
            else
            {
                field = line.AsSpan(0, colon);
                value = line.AsSpan(colon + 1);
                if (value.Length > 0 && value[0] == ' ')
                {
                    value = value[1..];
                }
            }

            if (field.SequenceEqual("event"))
            {
                eventName = value.Length > 0 ? value.ToString() : null;
            }
            else if (field.SequenceEqual("data"))
            {
                if (data.Length == 0 && IsDone(value))
                {
                    yield break;
                }

                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(value);
            }
        }

        if (data.Length > 0)
        {
            var payload = data.ToString();
            if (!IsDone(payload))
            {
                yield return new SseEvent(eventName, payload);
            }
        }
    }

    private static bool IsDone(ReadOnlySpan<char> value)
        => value.Trim().SequenceEqual("[DONE]");

    private static bool IsDone(string value)
        => value.AsSpan().Trim().SequenceEqual("[DONE]");
}
