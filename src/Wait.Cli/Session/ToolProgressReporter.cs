using System.Text;
using System.Text.RegularExpressions;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Tools;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// Session-side progress sink for one running tool call. Tools only update bounded state
/// synchronously; this reporter coalesces updates (at most every 250 ms, plus a 5 s elapsed-only
/// refresh when silent) and sends them to a progress-capable host. The caller stops the reporter
/// before sending the terminal tool frame so progress can never arrive after completion.
/// </summary>
internal sealed partial class ToolProgressReporter : IToolProgress, IAsyncDisposable
{
    internal static readonly TimeSpan CoalesceInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan SilentRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly ISessionHostSink _host;
    private readonly string _sessionId;
    private readonly string _callId;
    private readonly string _baseTitle;
    private readonly TimeProvider _time;
    private readonly TraceLogger _trace;
    private readonly bool _wantPreview;
    private readonly int _maxPreviewBytes;
    private readonly long _startedTimestamp;
    private readonly Lock _gate = new();
    private readonly StringBuilder _tail = new();
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _loop;
    private string _stage = "running";
    private int? _lines;
    private long? _bytes;
    private long _lastEmitTimestamp;
    private long _lastOutputTimestamp;
    private bool _dirty;
    private bool _stopped;

    public ToolProgressReporter(
        ISessionHostSink host,
        string sessionId,
        string callId,
        string baseTitle,
        ToolProgressConfig config,
        TimeProvider time,
        TraceLogger trace)
    {
        _host = host;
        _sessionId = sessionId;
        _callId = callId;
        _baseTitle = baseTitle;
        _time = time;
        _trace = trace;
        _wantPreview = config.Preview && config.PreviewMaxBytes > 0;
        _maxPreviewBytes = _wantPreview
            ? Math.Min(config.PreviewMaxBytes, ToolProgressConfig.MaxPreviewMaxBytes)
            : 0;
        _startedTimestamp = _time.GetTimestamp();
        _lastEmitTimestamp = _startedTimestamp;
        _lastOutputTimestamp = _startedTimestamp;
    }

    public bool WantPreview => _wantPreview;

    public void Report(ToolProgressUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.Stage))
        {
            return;
        }

        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            var changed = false;
            if (!string.Equals(_stage, update.Stage, StringComparison.Ordinal))
            {
                _stage = update.Stage;
                changed = true;
            }

            if (update.Lines is { } lines && _lines != lines)
            {
                _lines = lines;
                changed = true;
            }

            if (update.Bytes is { } bytes && _bytes != bytes)
            {
                _bytes = bytes;
                changed = true;
            }

            if (_wantPreview && update.PreviewLine is not null)
            {
                var line = ToolProgressRedactor.Redact(update.PreviewLine);
                if (Encoding.UTF8.GetByteCount(line) > _maxPreviewBytes)
                {
                    line = TrimUtf8Suffix(line, _maxPreviewBytes);
                }

                if (line.Length > 0)
                {
                    _tail.Append(line).Append('\n');
                    if (_tail.Length > _maxPreviewBytes * 2)
                    {
                        _tail.Remove(0, _tail.Length - _maxPreviewBytes * 2);
                    }

                    changed = true;
                }
            }

            if (changed)
            {
                _dirty = true;
                _lastOutputTimestamp = _time.GetTimestamp();
            }

            // Lazy-start the coalescing loop only once a tool actually emits progress so
            // instant tools (read/edit/glob) allocate no background task or timer.
            _loop ??= Task.Run(RunAsync);
        }
    }

    internal static string FormatTitle(string baseTitle, ToolProgressSnapshot snapshot)
    {
        var builder = new StringBuilder(baseTitle.Length + 48);
        builder.Append(baseTitle).Append(" · ").Append(snapshot.Stage).Append(" · ")
            .Append(FormatElapsed(snapshot.ElapsedMs));
        if (snapshot.Lines is { } lines)
        {
            builder.Append(" · ").Append(lines).Append(" lines");
        }

        if (snapshot.Bytes is { } bytes)
        {
            builder.Append(" · ").Append(FormatBytes(bytes));
        }

        return builder.ToString();
    }

    private static string FormatElapsed(long elapsedMs)
    {
        var totalSeconds = Math.Max(0, elapsedMs) / 1000.0;
        if (totalSeconds < 60)
        {
            return totalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "s";
        }

        var seconds = (long)totalSeconds;
        return $"{seconds / 60}m{seconds % 60:00}s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + "B";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "KB";
        }

        return (bytes / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "MB";
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                try
                {
                    await Task.Delay(CoalesceInterval, _time, _loopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                ToolProgressSnapshot? snapshot = null;
                string? title = null;
                lock (_gate)
                {
                    if (_stopped)
                    {
                        break;
                    }

                    var now = _time.GetTimestamp();
                    var sinceEmit = _time.GetElapsedTime(_lastEmitTimestamp, now);
                    var sinceOutput = _time.GetElapsedTime(_lastOutputTimestamp, now);
                    if (_dirty || (sinceEmit >= SilentRefreshInterval && sinceOutput >= SilentRefreshInterval))
                    {
                        snapshot = BuildSnapshotLocked(now);
                        title = FormatTitle(_baseTitle, snapshot);
                        _dirty = false;
                        _lastEmitTimestamp = now;
                    }
                }

                if (snapshot is null)
                {
                    continue;
                }

                try
                {
                    await _host.SendToolUpdateAsync(
                        _sessionId,
                        ToolUpdate.RunningProgress(_callId, snapshot, title!),
                        _loopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_loopCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _trace.Log("warn", $"tool progress update failed: {ex.Message}");
                    lock (_gate)
                    {
                        _stopped = true;
                    }

                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _trace.Log("warn", $"tool progress loop failed: {ex.Message}");
        }
    }

    private ToolProgressSnapshot BuildSnapshotLocked(long now)
    {
        var elapsedMs = (long)_time.GetElapsedTime(_startedTimestamp, now).TotalMilliseconds;
        string? preview = null;
        if (_wantPreview && _tail.Length > 0)
        {
            preview = TrimUtf8Suffix(_tail.ToString(), _maxPreviewBytes);
        }

        return new ToolProgressSnapshot(_stage, elapsedMs, _lines, _bytes, preview);
    }

    private static string TrimUtf8Suffix(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var start = text.Length;
        var bytes = 0;
        while (start > 0)
        {
            var next = start - 1;
            // Keep surrogate pairs intact.
            if (next > 0 && char.IsLowSurrogate(text[next]) && char.IsHighSurrogate(text[next - 1]))
            {
                next--;
            }

            var charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(next, start - next));
            if (bytes + charBytes > maxBytes)
            {
                break;
            }

            bytes += charBytes;
            start = next;
        }

        return text[start..];
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate)
        {
            _stopped = true;
            loop = _loop;
        }

        try
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _loopCts.Dispose();
    }
}

/// <summary>Redacts common credential shapes from opt-in shell progress preview lines.</summary>
internal static partial class ToolProgressRedactor
{
    public static string Redact(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        var redacted = BearerRegex().Replace(line, "Bearer ***");
        redacted = SecretKeyValueRegex().Replace(redacted, "$1***");
        redacted = KnownTokenRegex().Replace(redacted, "***");
        return redacted;
    }

    [GeneratedRegex(@"Bearer\s+[^\s""',}\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(
        @"\b((?:api[_-]?key|access[_-]?key|private[_-]?key|client[_-]?secret|secret|token|password|passwd|authorization|cookie)\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,;]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_\-]{8,}|AIza[0-9A-Za-z_\-]{8,}|ghp_[A-Za-z0-9]{8,})", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenRegex();
}
