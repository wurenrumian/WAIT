using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace Wait.Tests.Platform;

internal sealed class TempDirectory : IDisposable
{
    public string Root { get; }

    public TempDirectory(string prefix = "w8-test-")
    {
        Root = Path.Combine(Path.GetTempPath(), "w8-tests", prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Combine(params string[] parts)
    {
        var all = new string[parts.Length + 1];
        all[0] = Root;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return Path.Combine(all);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
            // Best effort temp cleanup.
        }
    }
}

internal static class PngTestImage
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] CreateRgb(int width, int height, Func<int, int, (byte R, byte G, byte B)>? pixel = null)
    {
        var rowSize = width * 3 + 1;
        var raw = new byte[rowSize * height];
        var offset = 0;
        for (var y = 0; y < height; y++)
        {
            raw[offset++] = 0;
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = pixel is null ? ((byte)30, (byte)120, (byte)220) : pixel(x, y);
                raw[offset++] = r;
                raw[offset++] = g;
                raw[offset++] = b;
            }
        }

        byte[] compressed;
        using (var compressedStream = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = compressedStream.ToArray();
        }

        using var output = new MemoryStream();
        output.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteUInt32BigEndian(ihdr, 0, (uint)width);
        WriteUInt32BigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(output, "IHDR", ihdr);
        WriteChunk(output, "IDAT", compressed);
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    public static byte[] CreateNoise(int width, int height, uint seed = 0x12345678u)
    {
        var state = seed;
        return CreateRgb(width, height, (_, _) =>
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return ((byte)(state >> 24), (byte)(state >> 16), (byte)(state >> 8));
        });
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        WriteUInt32BigEndian(stream, (uint)data.Length);
        stream.Write(typeBytes);
        stream.Write(data);
        WriteUInt32BigEndian(stream, ComputeCrc(typeBytes, data));
    }

    private static void WriteUInt32BigEndian(Stream stream, uint value)
    {
        var buffer = new byte[4];
        WriteUInt32BigEndian(buffer, 0, value);
        stream.Write(buffer, 0, 4);
    }

    private static void WriteUInt32BigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint ComputeCrc(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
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

internal static class ProcessTestUtil
{
    public static bool IsProcessAlive(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            // A zombie still has a /proc entry but is dead; container PID 1 may not reap orphans.
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var closeParen = stat.LastIndexOf(')');
                if (closeParen >= 0 && closeParen + 2 < stat.Length && stat[closeParen + 2] is 'Z' or 'X' or 'x')
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static async Task<bool> WaitUntilProcessGoneAsync(int pid, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }

            await Task.Delay(50);
        }

        return !IsProcessAlive(pid);
    }
}
