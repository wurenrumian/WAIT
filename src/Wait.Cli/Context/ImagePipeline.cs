using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Providers;

namespace Wait.Cli.Context;

/// <summary>An image selected for eviction, identified by its owning message, per-message image ordinal, and stored ref.</summary>
public sealed record EvictedImage(string MessageId, int ImageIndex, string? Ref);

/// <summary>
/// L2 image pipeline: block/resize-or-pass images on the way into a request, and plan oldest-first
/// evictions in <c>images.evictionStep</c> batches when a provider image cap is exceeded.
/// </summary>
public sealed class ImagePipeline
{
    private readonly ImagesConfig _options;
    private readonly IImageCodec _codec;

    public ImagePipeline(ImagesConfig options, IImageCodec codec, OverflowStore overflow)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(codec);
        _ = overflow;
        _options = options;
        _codec = codec;
    }

    /// <summary>
    /// Returns a new list with images prepared for the next request. Returns null when
    /// <see cref="ImagesConfig.BlockImages"/> is set (with a warning explaining why).
    /// </summary>
    public IReadOnlyList<ImagePart> Prepare(IReadOnlyList<ImagePart> images, out string? warning)
    {
        ArgumentNullException.ThrowIfNull(images);
        warning = null;

        if (_options.BlockImages)
        {
            warning = $"Images are disabled by images.blockImages; {images.Count} image(s) omitted.";
            return null!;
        }

        var result = new List<ImagePart>(images.Count);
        if (_options.NoAutoResize)
        {
            // No codec calls at all: pass every image through untouched.
            result.AddRange(images);
            return result;
        }

        foreach (var image in images)
        {
            if (image.Data is not { Length: > 0 })
            {
                result.Add(image);
                continue;
            }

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

        return result;
    }

    /// <summary>
    /// Returns the oldest images to drop so that at most <paramref name="maxImages"/> remain, keeping the newest
    /// <c>keep = max(0, maxImages - max(1, ceil(maxImages * evictionStep)))</c> images.
    /// </summary>
    public IReadOnlyList<EvictedImage> PlanEviction(IReadOnlyList<ChatMessage> messages, int maxImages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var all = new List<EvictedImage>();
        foreach (var message in messages)
        {
            if (message is null)
            {
                continue;
            }

            var imageIndex = 0;
            foreach (var part in message.Parts)
            {
                if (part is ImagePart image)
                {
                    all.Add(new EvictedImage(message.Id, imageIndex++, image.Ref));
                }
                else if (part is ToolResultPart { Images: { Count: > 0 } images })
                {
                    foreach (var toolImage in images)
                    {
                        all.Add(new EvictedImage(message.Id, imageIndex++, toolImage.Ref));
                    }
                }
            }
        }

        if (all.Count <= maxImages || all.Count == 0)
        {
            return [];
        }

        var keep = ComputeKeep(maxImages, _options.EvictionStep);
        var evictCount = all.Count - keep;
        if (evictCount <= 0)
        {
            return [];
        }

        return all.GetRange(0, evictCount);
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
