using System.Text;
using System.Text.Json;
using Wait.Cli.Protocol;

namespace Wait.Cli.Transport;

/// <summary>
/// Diagnostic trace logger. Never writes to stdout (stdout is reserved exclusively for ACP frames).
/// </summary>
public sealed class TraceLogger : IDisposable
{
    private readonly StreamWriter? _fileWriter;
    private readonly bool _echoToStderr;
    private readonly Lock _gate = new();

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

    public bool IsEnabled => _fileWriter is not null || _echoToStderr;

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
            _fileWriter?.WriteLine(line);
            if (_echoToStderr)
            {
                Console.Error.WriteLine(line);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _fileWriter?.Dispose();
        }
    }
}
