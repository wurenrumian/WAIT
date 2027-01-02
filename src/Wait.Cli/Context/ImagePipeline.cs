using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Providers;

namespace Wait.Cli.Context;

/// <summary>
/// L2 image pipeline: block/resize-or-pass images on the way into a request.
/// </summary>
public sealed class ImagePipeline
{
    private readonly ImagesConfig _options;
    private readonly IImageCodec _codec;

    public ImagePipeline(ImagesConfig options, IImageCodec codec)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(codec);
        _options = options;
        _codec = codec;
    }

    /// <summary>
    /// Returns a new list with images prepared for the next request. Returns null when
    /// <see cref="ImagesConfig.BlockImages"/> is set (with a warning explaining why).
    /// </summary>
    public IReadOnlyList<ImagePart>? Prepare(IReadOnlyList<ImagePart> images, out string? warning)
    {
        ArgumentNullException.ThrowIfNull(images);
        warning = null;

        if (_options.BlockImages)
        {
            warning = $"Images are disabled by images.blockImages; {images.Count} image(s) omitted.";
            return null;
        }

        var result = new List<ImagePart>(images.Count);
        if (_options.NoAutoResize)
        {
            // No codec calls at all: pass every image through untouched.
            result.AddRange(images);
            return result;
        }

        List<string>? warnings = null;
        foreach (var image in images)
        {
            if (image.Data is not { Length: > 0 })
            {
                result.Add(image);
                continue;
            }

            try
            {
                var needsResize = image.Data.Length > _options.MaxBytes;
                if (!needsResize)
                {
                    var (width, height) = _codec.GetDimensions(image.Data, image.MimeType);
                    needsResize = width > _options.MaxDimension || height > _options.MaxDimension;
                }

                if (!needsResize)
                {
                    result.Add(image);
                    continue;
                }

                var resized = _codec.ResizeToFit(image.Data, image.MimeType, _options.MaxDimension, _options.MaxBytes);
                result.Add(new ImagePart(resized.MimeType, resized.Data, image.Ref));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                warnings ??= [];
                warnings.Add($"Skipped unreadable/unsupported image ({image.MimeType}, {image.Data.Length} bytes): {ex.Message}");
            }
        }

        if (warnings is { Count: > 0 })
        {
            warning = string.Join("; ", warnings);
        }

        return result;
    }

    internal static int ComputeKeep(int maxImages, double evictionStep)
    {
        if (maxImages <= 0)
        {
            return 0;
        }

        var step = double.IsNaN(evictionStep) || double.IsInfinity(evictionStep) ? 0 : evictionStep;
        var raw = maxImages * step;
        var dropped = raw >= maxImages
            ? maxImages
            : Math.Max(1, (int)Math.Ceiling(Math.Max(0, raw)));
        return Math.Max(0, maxImages - dropped);
    }
}
