using System.Buffers;
using StbImageSharp;
using StbImageWriteSharp;

namespace Wait.Cli.Platform.Unix;

/// <summary>
/// Pure managed image codec backed by StbImageSharp (decode) and StbImageWriteSharp (JPEG encode),
/// with zero native library dependencies so Linux <c>.deb</c>/<c>.rpm</c> packages need no external
/// image shared libraries. Decodes once, scales once per size tier (area-box downscale with alpha
/// flattened onto white), and reuses a pooled RGB buffer across quality steps.
/// </summary>
public sealed class StbImageCodec : IImageCodec
{
    private const int MinDimension = 256;
    private static readonly int[] Qualities = { 85, 60, 40 };

    internal static int LastResizeDecodeCount;
    internal static int LastResizeScaleCount;
    internal static int LastResizeEncodeCount;

    public (int Width, int Height) GetDimensions(byte[] source, string sourceMime)
    {
        if (source is null || source.Length == 0)
        {
            throw new ArgumentException("Image source is empty.", nameof(source));
        }

        using var ms = new MemoryStream(source, writable: false);
        var info = ImageInfo.FromStream(ms);
        if (info is null || info.Value.Width <= 0 || info.Value.Height <= 0)
        {
            throw new InvalidOperationException("Unsupported or invalid image data.");
        }

        return (info.Value.Width, info.Value.Height);
    }

    public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes)
    {
        if (source is null || source.Length == 0)
        {
            throw new ArgumentException("Image source is empty.", nameof(source));
        }

        if (maxDimension <= 0)
        {
            maxDimension = 1568;
        }

        if (maxBytes <= 0)
        {
            maxBytes = 524288;
        }

        LastResizeDecodeCount = 0;
        LastResizeScaleCount = 0;
        LastResizeEncodeCount = 0;

        const int maxSourceDimension = 32_768;
        const long maxSourcePixels = 100_000_000L;
        try
        {
            using var probeStream = new MemoryStream(source, writable: false);
            var info = ImageInfo.FromStream(probeStream);
            if (info is { Width: > 0, Height: > 0 } &&
                (info.Value.Width > maxSourceDimension ||
                 info.Value.Height > maxSourceDimension ||
                 (long)info.Value.Width * info.Value.Height > maxSourcePixels))
            {
                throw new InvalidOperationException(
                    $"Image dimensions {info.Value.Width}x{info.Value.Height} exceed safety limits.");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Fall through to full decode error reporting below.
        }

        ImageResult decoded;
        try
        {
            decoded = ImageResult.FromMemory(source, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            throw new InvalidOperationException("Failed to decode image.", ex);
        }

        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0 || decoded.Data is null)
        {
            throw new InvalidOperationException("Image has invalid dimensions.");
        }

        if (decoded.Width > maxSourceDimension ||
            decoded.Height > maxSourceDimension ||
            (long)decoded.Width * decoded.Height > maxSourcePixels)
        {
            throw new InvalidOperationException(
                $"Image dimensions {decoded.Width}x{decoded.Height} exceed safety limits.");
        }

        LastResizeDecodeCount = 1;

        var (width, height) = FitWithin(decoded.Width, decoded.Height, maxDimension);
        byte[]? last = null;
        var lastWidth = width;
        var lastHeight = height;
        var writer = new ImageWriter();

        while (true)
        {
            var rgbLength = checked(width * height * 3);
            var rgbBuffer = ArrayPool<byte>.Shared.Rent(rgbLength);
            try
            {
                ResizeRgbaToRgbWhiteBg(
                    decoded.Data,
                    decoded.Width,
                    decoded.Height,
                    rgbBuffer,
                    width,
                    height);
                LastResizeScaleCount++;

                foreach (var quality in Qualities)
                {
                    using var stream = new MemoryStream(Math.Min(maxBytes, Math.Max(4096, rgbLength / 4)));
                    writer.WriteJpg(
                        rgbBuffer,
                        width,
                        height,
                        StbImageWriteSharp.ColorComponents.RedGreenBlue,
                        stream,
                        quality);
                    var encoded = stream.ToArray();
                    LastResizeEncodeCount++;
                    last = encoded;
                    lastWidth = width;
                    lastHeight = height;
                    if (encoded.Length <= maxBytes)
                    {
                        return new ResizedImage("image/jpeg", encoded, width, height);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgbBuffer);
            }

            if (Math.Max(width, height) <= MinDimension)
            {
                break;
            }

            var nextWidth = Math.Max(1, (int)Math.Round(width * 0.9));
            var nextHeight = Math.Max(1, (int)Math.Round(height * 0.9));
            if (Math.Max(nextWidth, nextHeight) < MinDimension)
            {
                if (width >= height)
                {
                    nextWidth = MinDimension;
                    nextHeight = Math.Max(1, (int)Math.Round(height * (double)MinDimension / width));
                }
                else
                {
                    nextHeight = MinDimension;
                    nextWidth = Math.Max(1, (int)Math.Round(width * (double)MinDimension / height));
                }
            }

            if (nextWidth == width && nextHeight == height)
            {
                break;
            }

            width = nextWidth;
            height = nextHeight;
        }

        return new ResizedImage("image/jpeg", last ?? Array.Empty<byte>(), lastWidth, lastHeight);
    }

    private static (int Width, int Height) FitWithin(int width, int height, int maxDimension)
    {
        if (width <= maxDimension && height <= maxDimension)
        {
            return (width, height);
        }

        if (width >= height)
        {
            var scaled = Math.Max(1, (int)Math.Round(height * (double)maxDimension / width));
            return (maxDimension, scaled);
        }

        var scaledWidth = Math.Max(1, (int)Math.Round(width * (double)maxDimension / height));
        return (scaledWidth, maxDimension);
    }

    /// <summary>
    /// Resamples RGBA pixels into RGB with alpha composited over white. Uses exact copy for 1:1
    /// dimensions and area-box averaging for downscaling so screenshots/UI text stay crisp.
    /// </summary>
    private static void ResizeRgbaToRgbWhiteBg(
        byte[] src,
        int srcWidth,
        int srcHeight,
        byte[] dst,
        int dstWidth,
        int dstHeight)
    {
        if (srcWidth == dstWidth && srcHeight == dstHeight)
        {
            var count = srcWidth * srcHeight;
            var s = 0;
            var d = 0;
            for (var i = 0; i < count; i++)
            {
                var r = src[s];
                var g = src[s + 1];
                var b = src[s + 2];
                var a = src[s + 3];
                s += 4;
                if (a == 255)
                {
                    dst[d] = r;
                    dst[d + 1] = g;
                    dst[d + 2] = b;
                }
                else
                {
                    var inv = 255 - a;
                    dst[d] = (byte)((r * a + 255 * inv + 127) / 255);
                    dst[d + 1] = (byte)((g * a + 255 * inv + 127) / 255);
                    dst[d + 2] = (byte)((b * a + 255 * inv + 127) / 255);
                }

                d += 3;
            }

            return;
        }

        var scaleX = (double)srcWidth / dstWidth;
        var scaleY = (double)srcHeight / dstHeight;
        var dstIndex = 0;

        for (var dy = 0; dy < dstHeight; dy++)
        {
            var sy0 = dy * scaleY;
            var sy1 = (dy + 1) * scaleY;
            var yStart = Math.Clamp((int)Math.Floor(sy0), 0, srcHeight - 1);
            var yEnd = Math.Clamp((int)Math.Ceiling(sy1) - 1, yStart, srcHeight - 1);

            for (var dx = 0; dx < dstWidth; dx++)
            {
                var sx0 = dx * scaleX;
                var sx1 = (dx + 1) * scaleX;
                var xStart = Math.Clamp((int)Math.Floor(sx0), 0, srcWidth - 1);
                var xEnd = Math.Clamp((int)Math.Ceiling(sx1) - 1, xStart, srcWidth - 1);

                double sumR = 0, sumG = 0, sumB = 0, sumWeight = 0;
                for (var sy = yStart; sy <= yEnd; sy++)
                {
                    var wy = Math.Min(sy + 1.0, sy1) - Math.Max(sy, sy0);
                    if (wy <= 0)
                    {
                        wy = 1.0;
                    }

                    var rowOffset = checked(sy * srcWidth * 4);
                    for (var sx = xStart; sx <= xEnd; sx++)
                    {
                        var wx = Math.Min(sx + 1.0, sx1) - Math.Max(sx, sx0);
                        if (wx <= 0)
                        {
                            wx = 1.0;
                        }

                        var w = wx * wy;
                        var idx = rowOffset + (sx * 4);
                        var r = src[idx];
                        var g = src[idx + 1];
                        var b = src[idx + 2];
                        var a = src[idx + 3];
                        if (a < 255)
                        {
                            var inv = 255 - a;
                            r = (byte)((r * a + 255 * inv + 127) / 255);
                            g = (byte)((g * a + 255 * inv + 127) / 255);
                            b = (byte)((b * a + 255 * inv + 127) / 255);
                        }

                        sumR += r * w;
                        sumG += g * w;
                        sumB += b * w;
                        sumWeight += w;
                    }
                }

                if (sumWeight > 0)
                {
                    dst[dstIndex] = (byte)Math.Clamp((int)Math.Round(sumR / sumWeight), 0, 255);
                    dst[dstIndex + 1] = (byte)Math.Clamp((int)Math.Round(sumG / sumWeight), 0, 255);
                    dst[dstIndex + 2] = (byte)Math.Clamp((int)Math.Round(sumB / sumWeight), 0, 255);
                }
                else
                {
                    dst[dstIndex] = 255;
                    dst[dstIndex + 1] = 255;
                    dst[dstIndex + 2] = 255;
                }

                dstIndex += 3;
            }
        }
    }
}
