using System.Text;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// Atomic file replacement: write a unique temp file in the target directory, flush it, then
/// atomically move it over the destination.
/// </summary>
public sealed class Win32AtomicFileStore : IAtomicFileStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public void WriteAllText(string path, string content)
    {
        WriteAllBytes(path, Utf8NoBom.GetBytes(content));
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < maxAttempts)
            {
                // A concurrent writer may briefly hold the destination; retry the atomic replace.
                Thread.Sleep(10);
            }
        }
    }

    public string? ReadAllTextOrNull(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }
}
