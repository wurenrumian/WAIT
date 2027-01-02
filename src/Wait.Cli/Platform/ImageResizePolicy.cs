namespace Wait.Cli.Platform;

/// <summary>
/// Shared safety limits, JPEG quality ladder, and 0.9x dimension stepping geometry used across
/// <c>Win32WicImageCodec</c>, <c>MacImageIoCodec</c>, and <c>StbImageCodec</c>.
/// </summary>
internal static class ImageResizePolicy
{
    public const int DefaultMaxDimension = 1568;
    public const int DefaultMaxBytes = 524_288;
    public const int MinDimension = 256;
    public const int MaxSourceDimension = 32_768;
    public const long MaxSourcePixels = 100_000_000L;

    public static readonly int[] Qualities = [85, 60, 40];

    public static (int MaxDimension, int MaxBytes) NormalizeLimits(int maxDimension, int maxBytes) =>
        (maxDimension <= 0 ? DefaultMaxDimension : maxDimension,
         maxBytes <= 0 ? DefaultMaxBytes : maxBytes);

    public static void ValidateSourceDimensions(long width, long height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("Image has invalid dimensions.");
        }

        if (width > MaxSourceDimension ||
            height > MaxSourceDimension ||
            width * height > MaxSourcePixels)
        {
            throw new InvalidOperationException(
                $"Image dimensions {width}x{height} exceed safety limits.");
        }
    }

    public static (int Width, int Height) FitWithin(int width, int height, int maxDimension)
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

    public static bool TryStepDown(int width, int height, out int nextWidth, out int nextHeight)
    {
        nextWidth = width;
        nextHeight = height;
        if (Math.Max(width, height) <= MinDimension)
        {
            return false;
        }

        nextWidth = Math.Max(1, (int)Math.Round(width * 0.9));
        nextHeight = Math.Max(1, (int)Math.Round(height * 0.9));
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

        return nextWidth != width || nextHeight != height;
    }
}
