using Wait.Cli.Config;

namespace Wait.Cli.Context;

/// <summary>
/// Append-only overflow log store: large tool outputs are written to &lt;session&gt;/logs/N.log
/// and referenced from model context as local://N.log. Existing files are never overwritten.
/// </summary>
public sealed class OverflowStore
{
    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _gate = new();
    private int _nextNumber;

    public string LogsDirectory { get; }

    public OverflowStore(string logsDirectory)
    {
        LogsDirectory = logsDirectory;
        Directory.CreateDirectory(logsDirectory);
        _nextNumber = ScanNext();
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _nextNumber;
            }
        }
    }

    public string PathFor(int number) => Path.Combine(LogsDirectory, $"{number}.log");

    public static string LocalUriFor(int number) => $"local://{number}.log";

    /// <summary>Write content to the next free N.log and return its local:// URI.</summary>
    public string Write(string content)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        lock (_gate)
        {
            while (true)
            {
                var number = _nextNumber;
                var path = PathFor(number);
                // Atomically claim N.log using FileMode.CreateNew (O_CREAT|O_EXCL on Unix,
                // CREATE_NEW on Windows). Unlike File.Move(..., overwrite: false), which has a
                // TOCTOU race over POSIX rename(2), CreateNew guarantees concurrent sessions
                // sharing one logs directory can never overwrite each other.
                FileStream fs;
                try
                {
                    fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Only a confirmed occupied regular file justifies trying the next number.
                    _nextNumber = number + 1;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Failed to write overflow log '{path}': {ex.Message}", ex);
                }

                try
                {
                    using (fs)
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    _nextNumber = number + 1;
                    return LocalUriFor(number);
                }
                catch (Exception ex)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                    {
                    }

                    if (ex is IOException)
                    {
                        throw new IOException($"Failed to write overflow log '{path}': {ex.Message}", ex);
                    }

                    throw;
                }
            }
        }
    }

    public bool TryRead(string localUri, out string content) =>
        TryReadFromDirectory(LogsDirectory, localUri, out content);

    public static bool TryReadFromDirectory(string logsDirectory, string localUri, out string content)
    {
        content = string.Empty;
        if (string.IsNullOrWhiteSpace(logsDirectory) ||
            !PermissionEngine.TryParseSafeLocalLog(localUri, out var number))
        {
            return false;
        }

        var path = Path.Combine(logsDirectory, $"{number}.log");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            content = File.ReadAllText(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private int ScanNext()
    {
        var max = -1;
        if (!Directory.Exists(LogsDirectory))
        {
            return 0;
        }

        foreach (var file in Directory.EnumerateFiles(LogsDirectory, "*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (int.TryParse(name, out var n) && n > max)
            {
                max = n;
            }
        }

        return max + 1;
    }
}
