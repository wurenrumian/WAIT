using System.Text;
using System.Text.Json;
using Wait.Cli.Protocol;

namespace Wait.Cli.Transport;

/// <summary>
/// Diagnostic trace logger. Never writes to stdout (stdout is reserved exclusively for ACP frames).
/// </summary>
public sealed class TraceLogger : IDisposable
{
    private StreamWriter? _fileWriter;
    private readonly bool _echoToStderr;
    private readonly Lock _gate = new();
    private volatile bool _disposed;

    public TraceLogger(string? traceFilePath, bool echoToStderr = false)
    {
        _echoToStderr = echoToStderr;
        if (!string.IsNullOrWhiteSpace(traceFilePath))
        {
            var dir = Path.GetDirectoryName(traceFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var fs = new FileStream(traceFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _fileWriter = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
        }
    }

    public bool IsEnabled => !_disposed && (_fileWriter is not null || _echoToStderr);

    public void Log(string direction, string message)
    {
        if (!IsEnabled)
        {
            return;
        }

        var record = new TraceRecord(
            DateTimeOffset.Now.ToString("O"),
            direction,
            message);
        var line = JsonSerializer.Serialize(record, AcpJsonContext.Default.TraceRecord);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_fileWriter is { } writer)
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Trace must never take down the runtime (disk full, closed handle).
                }
            }

            if (_echoToStderr)
            {
                try
                {
                    Console.Error.WriteLine(line);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Broken stderr pipe is non-fatal.
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var writer = _fileWriter;
            _fileWriter = null;
            if (writer is not null)
            {
                try
                {
                    writer.Dispose();
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
