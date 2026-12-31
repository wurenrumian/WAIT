using System.Security.Cryptography;

namespace Wait.Cli.Session;

/// <summary>
/// Content-addressed image blob store under &lt;sessionDir&gt;/blobs/&lt;sha256&gt;.
/// Blobs are written once; identical content is deduplicated.
/// </summary>
public sealed class SessionBlobStore
{
    public string BlobsDirectory { get; }

    public SessionBlobStore(string sessionDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        BlobsDirectory = Path.Combine(sessionDirectory, "blobs");
    }

    public static string ComputeSha256(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    public static bool IsValidKey(string? sha256) =>
        sha256 is { Length: 64 } && sha256.All(static c => Uri.IsHexDigit(c));

    public string? PathFor(string sha256)
    {
        if (!IsValidKey(sha256))
        {
            return null;
        }

        return Path.Combine(BlobsDirectory, sha256);
    }

    public bool Exists(string sha256)
    {
        var path = PathFor(sha256);
        return path is not null && File.Exists(path);
    }

    /// <summary>Writes the blob if absent and returns its sha256 key. Returns null on I/O failure.</summary>
    public string? Write(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var key = ComputeSha256(data);
        var path = PathFor(key)!;
        if (File.Exists(path))
        {
            return key;
        }

        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            Directory.CreateDirectory(BlobsDirectory);
            File.WriteAllBytes(tmp, data);
            try
            {
                File.Move(tmp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer won the race; content is identical by construction.
                TryDelete(tmp);
            }

            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return null;
        }
    }

    /// <summary>Reads a blob by sha256 key; returns null when missing or malformed.</summary>
    public byte[]? Read(string sha256)
    {
        var path = PathFor(sha256);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
