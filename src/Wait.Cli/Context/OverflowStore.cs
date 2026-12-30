using Wait.Cli.Config;

namespace Wait.Cli.Context;

/// <summary>
/// Append-only overflow log store: large tool outputs are written to &lt;session&gt;/logs/N.log
/// and referenced from model context as local://N.log. Existing files are never overwritten.
/// </summary>
public sealed class OverflowStore
{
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
        lock (_gate)
        {
            var number = _nextNumber++;
            var path = PathFor(number);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: false);
            return LocalUriFor(number);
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
