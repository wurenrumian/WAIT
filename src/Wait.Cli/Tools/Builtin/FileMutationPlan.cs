using System.Security.Cryptography;
using System.Text;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

internal enum TextFileEncoding
{
    Utf8,
    Utf8Bom,
    Utf16Le,
    Utf16Be,
    Utf32Le,
    Utf32Be,
}

internal readonly record struct FileSnapshot(bool Exists, byte[] Bytes, byte[] Hash)
{
    internal const long MaxSnapshotBytes = 32 * 1024 * 1024;

    /// <summary>Reads the whole file once so content and version come from the same snapshot.</summary>
    public static FileSnapshot Read(string fullPath)
    {
        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            var initialCapacity = 0;
            if (stream.CanSeek)
            {
                var length = stream.Length;
                if (length > MaxSnapshotBytes)
                {
                    throw new InvalidOperationException(
                        $"File exceeds the {MaxSnapshotBytes / (1024 * 1024)} MiB edit/write snapshot limit ({length} bytes).");
                }

                initialCapacity = (int)length;
            }

            using var buffer = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
            var chunk = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > MaxSnapshotBytes)
                {
                    throw new InvalidOperationException(
                        $"File exceeds the {MaxSnapshotBytes / (1024 * 1024)} MiB edit/write snapshot limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            return new FileSnapshot(true, bytes, SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileSnapshot(false, [], []);
        }
    }
}

/// <summary>Strict text decoding/encoding that preserves BOM and encoding for lossless edits.</summary>
internal static class TextFileCodec
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding Utf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UTF32Encoding Utf32Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true);
    private static readonly UTF32Encoding Utf32Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true);

    public static TextFileEncoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 &&
            bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return TextFileEncoding.Utf32Le;
        }

        if (bytes.Length >= 4 &&
            bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return TextFileEncoding.Utf32Be;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return TextFileEncoding.Utf8Bom;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return TextFileEncoding.Utf16Le;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return TextFileEncoding.Utf16Be;
        }

        return TextFileEncoding.Utf8;
    }

    public static bool TryDecode(byte[] bytes, out string text, out TextFileEncoding encoding, out string error)
    {
        encoding = DetectEncoding(bytes);
        var payload = bytes.AsSpan(PreambleLength(encoding));
        try
        {
            text = StrictEncoding(encoding).GetString(payload);
            error = string.Empty;
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            error = encoding is TextFileEncoding.Utf8 or TextFileEncoding.Utf8Bom
                ? "not valid UTF-8 text"
                : $"not valid {encoding} text";
            return false;
        }
    }

    public static byte[] Encode(string text, TextFileEncoding encoding)
    {
        var payload = StrictEncoding(encoding).GetBytes(text);
        var preambleLength = PreambleLength(encoding);
        if (preambleLength == 0)
        {
            return payload;
        }

        var result = new byte[preambleLength + payload.Length];
        WritePreamble(result.AsSpan(0, preambleLength), encoding);
        payload.CopyTo(result.AsSpan(preambleLength));
        return result;
    }

    private static Encoding StrictEncoding(TextFileEncoding encoding) => encoding switch
    {
        TextFileEncoding.Utf16Le => Utf16Le,
        TextFileEncoding.Utf16Be => Utf16Be,
        TextFileEncoding.Utf32Le => Utf32Le,
        TextFileEncoding.Utf32Be => Utf32Be,
        _ => Utf8,
    };

    private static int PreambleLength(TextFileEncoding encoding) => encoding switch
    {
        TextFileEncoding.Utf8 => 0,
        TextFileEncoding.Utf8Bom => 3,
        TextFileEncoding.Utf16Le or TextFileEncoding.Utf16Be => 2,
        TextFileEncoding.Utf32Le or TextFileEncoding.Utf32Be => 4,
        _ => 0,
    };

    private static void WritePreamble(Span<byte> destination, TextFileEncoding encoding)
    {
        switch (encoding)
        {
            case TextFileEncoding.Utf8Bom:
                destination[0] = 0xEF;
                destination[1] = 0xBB;
                destination[2] = 0xBF;
                break;
            case TextFileEncoding.Utf16Le:
                destination[0] = 0xFF;
                destination[1] = 0xFE;
                break;
            case TextFileEncoding.Utf16Be:
                destination[0] = 0xFE;
                destination[1] = 0xFF;
                break;
            case TextFileEncoding.Utf32Le:
                destination[0] = 0xFF;
                destination[1] = 0xFE;
                destination[2] = 0x00;
                destination[3] = 0x00;
                break;
            case TextFileEncoding.Utf32Be:
                destination[0] = 0x00;
                destination[1] = 0x00;
                destination[2] = 0xFE;
                destination[3] = 0xFF;
                break;
        }
    }
}

/// <summary>
/// Commits a file mutation only if the current file still matches the snapshot shown during
/// preview. Same-path commits are serialized within this process; external editors can still
/// race between the re-check and the atomic replace.
/// </summary>
internal sealed class FileMutationPlan : IToolPlan
{
    private static readonly SemaphoreSlim[] CommitGates =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IAtomicFileStore _fileStore;
    private readonly string _rawPath;
    private readonly string _fullPath;
    private readonly bool _existed;
    private readonly byte[] _baselineHash;
    private readonly int _baselineLength;
    private readonly byte[] _content;
    private readonly ToolResult _success;

    public FileMutationPlan(
        IAtomicFileStore fileStore,
        string rawPath,
        string fullPath,
        FileSnapshot baseline,
        byte[] content,
        ToolResult success,
        IReadOnlyList<ToolDiff>? diffs)
    {
        _fileStore = fileStore;
        _rawPath = rawPath;
        _fullPath = fullPath;
        _existed = baseline.Exists;
        _baselineHash = baseline.Hash;
        _baselineLength = baseline.Bytes.Length;
        _content = content;
        _success = success;
        Diffs = diffs;
    }

    public IReadOnlyList<ToolDiff>? Diffs { get; }

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gate = CommitGates[StripeIndex(_fullPath)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            FileSnapshot current;
            try
            {
                current = FileSnapshot.Read(_fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new ToolResult($"Failed to verify '{_rawPath}': {ex.Message}", IsError: true);
            }

            if (!MatchesBaseline(current))
            {
                return new ToolResult(
                    $"file_changed: '{_rawPath}' changed since it was read; re-read the file and prepare a new edit before retrying.",
                    IsError: true);
            }

            try
            {
                _fileStore.WriteAllBytes(_fullPath, _content);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new ToolResult($"Failed to write '{_rawPath}': {ex.Message}", IsError: true);
            }

            return _success;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool MatchesBaseline(FileSnapshot current)
    {
        if (_existed != current.Exists)
        {
            return false;
        }

        if (!_existed)
        {
            return true;
        }

        return current.Bytes.Length == _baselineLength &&
               current.Hash.AsSpan().SequenceEqual(_baselineHash);
    }

    private static int StripeIndex(string fullPath)
    {
        var normalized = OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
        uint hash = 2166136261;
        foreach (var c in normalized)
        {
            hash ^= c;
            hash *= 16777619;
        }

        return (int)(hash % (uint)CommitGates.Length);
    }
}
