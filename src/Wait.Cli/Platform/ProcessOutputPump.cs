using System.Text;

namespace Wait.Cli.Platform;

/// <summary>
/// Shared bounded line pump for child process stdout/stderr pipes, used by both
/// <c>Win32JobProcessRunner</c> and <c>PosixProcessRunner</c>.
/// </summary>
internal static class ProcessOutputPump
{
    public const int OutputLimitChars = 8 * 1024 * 1024;
    public const int OutputKeepChars = 4 * 1024 * 1024;
    public const string TruncationMarker = "\n[...output truncated...]";

    public static async Task PumpAsync(StreamReader reader, BoundedOutput output)
    {
        var buffer = new char[4096];
        var line = new StringBuilder(256);
        var skipLineFeed = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch == '\r')
                    {
                        output.AddLine(line.ToString());
                        line.Clear();
                        skipLineFeed = true;
                        continue;
                    }

                    if (ch == '\n')
                    {
                        if (skipLineFeed)
                        {
                            skipLineFeed = false;
                            continue;
                        }

                        output.AddLine(line.ToString());
                        line.Clear();
                        continue;
                    }

                    skipLineFeed = false;
                    if (line.Length < OutputLimitChars)
                    {
                        line.Append(ch);
                    }
                }
            }

            if (line.Length > 0)
            {
                output.AddLine(line.ToString());
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal sealed class BoundedOutput
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _builder = new();
        private readonly Action<string>? _onLine;
        private bool _truncated;

        public BoundedOutput(Action<string>? onLine)
        {
            _onLine = onLine;
        }

        public void AddLine(string line)
        {
            _onLine?.Invoke(line);
            lock (_gate)
            {
                if (_truncated)
                {
                    return;
                }

                if (_builder.Length + line.Length + 1 > OutputLimitChars)
                {
                    var keep = Math.Min(OutputKeepChars, _builder.Length);
                    _builder.Length = keep;
                    _builder.Append(TruncationMarker);
                    _truncated = true;
                    return;
                }

                _builder.Append(line).Append('\n');
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _builder.ToString();
            }
        }
    }
}
