using System.Text;

namespace Wait.Cli.Platform;

/// <summary>
/// Atomic file replacement: write a unique temp file in the target directory, flush it, then
/// atomically move it over the destination (<c>rename(2)</c> on Unix, replace-move with transient
/// share-conflict retry on Windows).
/// </summary>
public sealed class AtomicFileStore : IAtomicFileStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public void WriteAllText(string path, string content)
    {
        WriteAtomic(path, stream =>
        {
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true);
            writer.Write(content);
            writer.Flush();
        });
    }

    private static void WriteAtomic(string path, Action<FileStream> write)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{fullPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }

            MoveWithRetry(tempPath, fullPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort cleanup of temp file.
            }

            throw;
        }
    }

    public void WriteAllBytes(string path, ReadOnlySpan<byte> content)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{fullPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            MoveWithRetry(tempPath, fullPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort cleanup of temp file.
            }

            throw;
        }
    }

    private static void MoveWithRetry(string tempPath, string destinationPath)
    {
        const int maxAttempts = 20;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && IsTransientShareConflict(ex) && attempt < maxAttempts)
            {
                // A concurrent writer may briefly hold the destination; retry only real sharing conflicts on Windows.
                Thread.Sleep(10);
            }
        }
    }

    private static bool IsTransientShareConflict(Exception ex)
    {
        if (ex is not (IOException or UnauthorizedAccessException))
        {
            return false;
        }

        var code = ex.HResult & 0xFFFF;
        // ERROR_ACCESS_DENIED (5, replace racing an open destination on Windows),
        // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33).
        return code is 5 or 32 or 33;
    }

    public string? ReadAllTextOrNull(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
