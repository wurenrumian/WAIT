using System.Buffers.Binary;
using System.IO.Compression;

namespace Wait.Cli.Cli;

/// <summary>
/// Minimal dependency-free PNG writer for benchmark images: 8-bit RGB, filter 0, zlib.
/// Rows are streamed into the compressor, so only one scanline is held in memory.
/// </summary>
internal static class BenchPng
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void WriteGradientPng(string path, int width, int height, int seed)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        var red = new byte[width];
        var maxX = Math.Max(1, width - 1);
        for (var x = 0; x < width; x++)
        {
            red[x] = (byte)((x * 255) / maxX);
        }

        using var compressedStream = new MemoryStream();
        using (var zlib = new ZLibStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + (width * 3)];
            var maxY = Math.Max(1, height - 1);
            var blueSeed = seed * 37;
            for (var y = 0; y < height; y++)
            {
                var offset = 0;
                row[offset++] = 0; // filter type: None
                var green = (byte)((y * 255) / maxY);
                for (var x = 0; x < width; x++)
                {
                    row[offset++] = red[x];
                    row[offset++] = green;
                    row[offset++] = (byte)((x + y + blueSeed) & 0xFF);
                }

                zlib.Write(row, 0, row.Length);
            }
        }

        if (!compressedStream.TryGetBuffer(out var compressed))
        {
            throw new InvalidOperationException("Compressed PNG buffer is not accessible.");
        }

        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // color type: truecolor RGB
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace

        WriteChunk(fs, "IHDR"u8, ihdr);
        WriteChunk(fs, "IDAT"u8, compressed.AsSpan());
        WriteChunk(fs, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)data.Length);
        stream.Write(buffer);
        stream.Write(type);
        stream.Write(data);

        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc ^ 0xFFFFFFFFu);
        stream.Write(buffer);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
