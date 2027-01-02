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
                // Unique temp name: concurrent stores sharing one logs directory never collide on
                // the staging file, and a failed write never leaves an orphan ".tmp".
                var tmp = Path.Combine(LogsDirectory, $"{number}.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    try
                    {
                        // Atomic claim of the final name; Move without overwrite fails if another
                        // session already took this index.
                        File.Move(tmp, path, overwrite: false);
                        _nextNumber = number + 1;
                        return LocalUriFor(number);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Only a confirmed occupied log index justifies trying the next number.
                        _nextNumber = number + 1;
                        continue;
                    }
                    catch (IOException ex)
                    {
                        throw new IOException($"Failed to write overflow log '{path}': {ex.Message}", ex);
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmp))
                        {
                            File.Delete(tmp);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
    }

    public bool TryRead(string localUri, out string content)
    {
        content = string.Empty;
        if (!PermissionEngine.TryParseSafeLocalLog(localUri, out var number))
        {
            return false;
        }

        var path = PathFor(number);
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
