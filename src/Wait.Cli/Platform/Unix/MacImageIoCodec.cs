using System.Runtime.InteropServices;

namespace Wait.Cli.Platform.Unix;

/// <summary>
/// macOS native image codec backed by ImageIO + CoreGraphics + CoreFoundation (zero external
/// dependencies, supports PNG/JPEG/WebP/HEIC/GIF). Decodes once, scales once per size tier with
/// alpha flattened onto white, and reuses the scaled CGImage across JPEG quality steps.
/// </summary>
public sealed unsafe partial class MacImageIoCodec : IImageCodec
{
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ImageIoLib = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

    private const uint CfStringEncodingUtf8 = 0x08000100;
    private const int CfNumberSInt32Type = 3;
    private const int CfNumberDoubleType = 13;
    private const uint CgImageAlphaNoneSkipLast = 5;
    private const int CgInterpolationHigh = 3;

    private const int MinDimension = 256;
    private const int MaxSourceDimension = 32_768;
    private const long MaxSourcePixels = 100_000_000L;
    private const int MaxEncodedBytes = 64 * 1024 * 1024;
    private static readonly int[] Qualities = { 85, 60, 40 };

    private static readonly Lazy<ImageIoConstants> Constants = new(LoadConstants, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static int LastResizeDecodeCount;
    internal static int LastResizeScaleCount;
    internal static int LastResizeEncodeCount;

    public (int Width, int Height) GetDimensions(byte[] source, string sourceMime)
    {
        if (source is null || source.Length == 0)
        {
            throw new ArgumentException("Image source is empty.", nameof(source));
        }

        var cfData = IntPtr.Zero;
        var imageSource = IntPtr.Zero;
        var props = IntPtr.Zero;
        var cgImage = IntPtr.Zero;
        try
        {
            fixed (byte* ptr = source)
            {
                cfData = CFDataCreate(IntPtr.Zero, (IntPtr)ptr, source.Length);
            }

            if (cfData == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFDataCreate failed.");
            }

            imageSource = CGImageSourceCreateWithData(cfData, IntPtr.Zero);
            if (imageSource == IntPtr.Zero)
            {
                throw new InvalidOperationException("CGImageSourceCreateWithData failed.");
            }

            var c = Constants.Value;
            if (c.PixelWidth != IntPtr.Zero && c.PixelHeight != IntPtr.Zero)
            {
                props = CGImageSourceCopyPropertiesAtIndex(imageSource, 0, IntPtr.Zero);
                if (props != IntPtr.Zero
                    && TryReadCfInt32(props, c.PixelWidth, out var w)
                    && TryReadCfInt32(props, c.PixelHeight, out var h)
                    && w > 0
                    && h > 0)
                {
                    return (w, h);
                }
            }

            cgImage = CGImageSourceCreateImageAtIndex(imageSource, 0, IntPtr.Zero);
            if (cgImage == IntPtr.Zero)
            {
                throw new InvalidOperationException("Unsupported or invalid image data.");
            }

            var width = (int)CGImageGetWidth(cgImage);
            var height = (int)CGImageGetHeight(cgImage);
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException("Image has invalid dimensions.");
            }

            return (width, height);
        }
        finally
        {
            if (cgImage != IntPtr.Zero) CGImageRelease(cgImage);
            if (props != IntPtr.Zero) CFRelease(props);
            if (imageSource != IntPtr.Zero) CFRelease(imageSource);
            if (cfData != IntPtr.Zero) CFRelease(cfData);
        }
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

        var cfData = IntPtr.Zero;
        var imageSource = IntPtr.Zero;
        var sourceImage = IntPtr.Zero;
        var colorSpace = IntPtr.Zero;
        var utiJpeg = IntPtr.Zero;
        try
        {
            fixed (byte* ptr = source)
            {
                cfData = CFDataCreate(IntPtr.Zero, (IntPtr)ptr, source.Length);
            }

            if (cfData == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFDataCreate failed.");
            }

            imageSource = CGImageSourceCreateWithData(cfData, IntPtr.Zero);
            if (imageSource == IntPtr.Zero)
            {
                throw new InvalidOperationException("CGImageSourceCreateWithData failed.");
            }

            var constants = Constants.Value;
            if (constants.PixelWidth != IntPtr.Zero && constants.PixelHeight != IntPtr.Zero)
            {
                var props = CGImageSourceCopyPropertiesAtIndex(imageSource, 0, IntPtr.Zero);
                try
                {
                    if (props != IntPtr.Zero
                        && TryReadCfInt32(props, constants.PixelWidth, out var propW)
                        && TryReadCfInt32(props, constants.PixelHeight, out var propH))
                    {
                        ValidateSourceDimensions(propW, propH);
                    }
                }
                finally
                {
                    if (props != IntPtr.Zero) CFRelease(props);
                }
            }

            sourceImage = CGImageSourceCreateImageAtIndex(imageSource, 0, IntPtr.Zero);
            if (sourceImage == IntPtr.Zero)
            {
                throw new InvalidOperationException("Failed to decode image.");
            }

            LastResizeDecodeCount = 1;

            var rawWidth = CGImageGetWidth(sourceImage);
            var rawHeight = CGImageGetHeight(sourceImage);
            if (rawWidth == 0 || rawHeight == 0 || rawWidth > MaxSourceDimension || rawHeight > MaxSourceDimension)
            {
                throw new InvalidOperationException($"Image dimensions {rawWidth}x{rawHeight} are invalid or exceed limits.");
            }

            var sourceWidth = (int)rawWidth;
            var sourceHeight = (int)rawHeight;
            ValidateSourceDimensions(sourceWidth, sourceHeight);

            colorSpace = CGColorSpaceCreateDeviceRGB();
            if (colorSpace == IntPtr.Zero)
            {
                throw new InvalidOperationException("CGColorSpaceCreateDeviceRGB failed.");
            }

            utiJpeg = CreateCfString("public.jpeg");
            var qualityKey = Constants.Value.CompressionQuality;

            var (width, height) = FitWithin(sourceWidth, sourceHeight, maxDimension);
            byte[]? last = null;
            var lastWidth = width;
            var lastHeight = height;

            while (true)
            {
                var scaledImage = RenderScaledOpaque(sourceImage, colorSpace, width, height);
                LastResizeScaleCount++;
                try
                {
                    foreach (var quality in Qualities)
                    {
                        var encoded = EncodeJpeg(scaledImage, utiJpeg, qualityKey, quality);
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
                    CGImageRelease(scaledImage);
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
        finally
        {
            if (utiJpeg != IntPtr.Zero) CFRelease(utiJpeg);
            if (colorSpace != IntPtr.Zero) CGColorSpaceRelease(colorSpace);
            if (sourceImage != IntPtr.Zero) CGImageRelease(sourceImage);
            if (imageSource != IntPtr.Zero) CFRelease(imageSource);
            if (cfData != IntPtr.Zero) CFRelease(cfData);
        }
    }

    private static IntPtr RenderScaledOpaque(IntPtr sourceImage, IntPtr colorSpace, int width, int height)
    {
        var context = CGBitmapContextCreate(
            IntPtr.Zero,
            (nuint)width,
            (nuint)height,
            8,
            (nuint)checked(width * 4),
            colorSpace,
            CgImageAlphaNoneSkipLast);
        if (context == IntPtr.Zero)
        {
            throw new InvalidOperationException("CGBitmapContextCreate failed.");
        }

        try
        {
            var rect = new CGRect(0, 0, width, height);
            CGContextSetRGBFillColor(context, 1.0, 1.0, 1.0, 1.0);
            CGContextFillRect(context, rect);
            CGContextSetInterpolationQuality(context, CgInterpolationHigh);
            CGContextDrawImage(context, rect, sourceImage);

            var scaled = CGBitmapContextCreateImage(context);
            if (scaled == IntPtr.Zero)
            {
                throw new InvalidOperationException("CGBitmapContextCreateImage failed.");
            }

            return scaled;
        }
        finally
        {
            CGContextRelease(context);
        }
    }

    private static byte[] EncodeJpeg(IntPtr cgImage, IntPtr utiJpeg, IntPtr qualityKey, int quality)
    {
        var mutableData = IntPtr.Zero;
        var destination = IntPtr.Zero;
        var qualityNum = IntPtr.Zero;
        var options = IntPtr.Zero;
        try
        {
            mutableData = CFDataCreateMutable(IntPtr.Zero, 0);
            if (mutableData == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFDataCreateMutable failed.");
            }

            destination = CGImageDestinationCreateWithData(mutableData, utiJpeg, 1, IntPtr.Zero);
            if (destination == IntPtr.Zero)
            {
                throw new InvalidOperationException("CGImageDestinationCreateWithData failed.");
            }

            if (qualityKey != IntPtr.Zero)
            {
                var q = quality / 100.0;
                qualityNum = CFNumberCreate(IntPtr.Zero, CfNumberDoubleType, &q);
                if (qualityNum != IntPtr.Zero)
                {
                    var key = qualityKey;
                    var val = qualityNum;
                    var callbacks = Constants.Value;
                    options = CFDictionaryCreate(
                        IntPtr.Zero,
                        &key,
                        &val,
                        1,
                        callbacks.DictKeyCallBacks,
                        callbacks.DictValueCallBacks);
                }
            }

            CGImageDestinationAddImage(destination, cgImage, options);
            if (!CGImageDestinationFinalize(destination))
            {
                throw new InvalidOperationException("CGImageDestinationFinalize failed.");
            }

            var rawLength = CFDataGetLength(mutableData);
            if (rawLength <= 0)
            {
                return Array.Empty<byte>();
            }

            if (rawLength > MaxEncodedBytes)
            {
                throw new InvalidOperationException($"Encoded JPEG exceeded {MaxEncodedBytes} byte limit.");
            }

            var length = (int)rawLength;

            var result = new byte[length];
            var ptr = CFDataGetBytePtr(mutableData);
            Marshal.Copy(ptr, result, 0, length);
            return result;
        }
        finally
        {
            if (options != IntPtr.Zero) CFRelease(options);
            if (qualityNum != IntPtr.Zero) CFRelease(qualityNum);
            if (destination != IntPtr.Zero) CFRelease(destination);
            if (mutableData != IntPtr.Zero) CFRelease(mutableData);
        }
    }

    private static bool TryReadCfInt32(IntPtr dict, IntPtr key, out int value)
    {
        value = 0;
        var num = CFDictionaryGetValue(dict, key);
        if (num == IntPtr.Zero)
        {
            return false;
        }

        int local = 0;
        if (!CFNumberGetValue(num, CfNumberSInt32Type, &local))
        {
            return false;
        }

        value = local;
        return true;
    }

    private static IntPtr CreateCfString(string value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            var str = CFStringCreateWithCString(IntPtr.Zero, utf8, CfStringEncodingUtf8);
            if (str == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CFStringCreateWithCString failed for '{value}'.");
            }

            return str;
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(utf8);
        }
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

    private static void ValidateSourceDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("Image has invalid dimensions.");
        }

        if (width > MaxSourceDimension || height > MaxSourceDimension || (long)width * height > MaxSourcePixels)
        {
            throw new InvalidOperationException(
                $"Image dimensions {width}x{height} exceed the {MaxSourceDimension}px / {MaxSourcePixels} pixel safety limit.");
        }
    }

    private readonly record struct ImageIoConstants(
        IntPtr CompressionQuality,
        IntPtr PixelWidth,
        IntPtr PixelHeight,
        IntPtr DictKeyCallBacks,
        IntPtr DictValueCallBacks);

    private static ImageIoConstants LoadConstants()
    {
        var compressionQuality = IntPtr.Zero;
        var pixelWidth = IntPtr.Zero;
        var pixelHeight = IntPtr.Zero;
        if (NativeLibrary.TryLoad(ImageIoLib, out var imageIo))
        {
            compressionQuality = ReadExportedPtr(imageIo, "kCGImageDestinationLossyCompressionQuality");
            pixelWidth = ReadExportedPtr(imageIo, "kCGImagePropertyPixelWidth");
            pixelHeight = ReadExportedPtr(imageIo, "kCGImagePropertyPixelHeight");
        }

        // kCFTypeDictionary*CallBacks are exported C structs (NOT pointers to structs): pass the
        // symbol address itself directly to CFDictionaryCreate.
        var keyCallBacks = IntPtr.Zero;
        var valueCallBacks = IntPtr.Zero;
        if (NativeLibrary.TryLoad(CoreFoundationLib, out var cf))
        {
            NativeLibrary.TryGetExport(cf, "kCFTypeDictionaryKeyCallBacks", out keyCallBacks);
            NativeLibrary.TryGetExport(cf, "kCFTypeDictionaryValueCallBacks", out valueCallBacks);
        }

        return new ImageIoConstants(
            compressionQuality,
            pixelWidth,
            pixelHeight,
            keyCallBacks,
            valueCallBacks);
    }

    private static IntPtr ReadExportedPtr(IntPtr lib, string symbol)
    {
        return NativeLibrary.TryGetExport(lib, symbol, out var addr) && addr != IntPtr.Zero
            ? Marshal.ReadIntPtr(addr)
            : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGRect(double x, double y, double width, double height)
    {
        public readonly double X = x;
        public readonly double Y = y;
        public readonly double Width = width;
        public readonly double Height = height;
    }

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataCreate(IntPtr allocator, IntPtr bytes, nint length);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataCreateMutable(IntPtr allocator, nint capacity);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetLength(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDataGetBytePtr(IntPtr data);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, IntPtr cStr, uint encoding);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFNumberCreate(IntPtr allocator, int theType, void* valuePtr);

    [LibraryImport(CoreFoundationLib)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool CFNumberGetValue(IntPtr number, int theType, void* valuePtr);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDictionaryCreate(
        IntPtr allocator,
        IntPtr* keys,
        IntPtr* values,
        nint numValues,
        IntPtr keyCallBacks,
        IntPtr valueCallBacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial IntPtr CFDictionaryGetValue(IntPtr dict, IntPtr key);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(IntPtr cf);

    [LibraryImport(ImageIoLib)]
    private static partial IntPtr CGImageSourceCreateWithData(IntPtr data, IntPtr options);

    [LibraryImport(ImageIoLib)]
    private static partial IntPtr CGImageSourceCopyPropertiesAtIndex(IntPtr src, nuint index, IntPtr options);

    [LibraryImport(ImageIoLib)]
    private static partial IntPtr CGImageSourceCreateImageAtIndex(IntPtr src, nuint index, IntPtr options);

    [LibraryImport(ImageIoLib)]
    private static partial IntPtr CGImageDestinationCreateWithData(IntPtr data, IntPtr type, nuint count, IntPtr options);

    [LibraryImport(ImageIoLib)]
    private static partial void CGImageDestinationAddImage(IntPtr idst, IntPtr image, IntPtr properties);

    [LibraryImport(ImageIoLib)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool CGImageDestinationFinalize(IntPtr idst);

    [LibraryImport(CoreGraphicsLib)]
    private static partial nuint CGImageGetWidth(IntPtr image);

    [LibraryImport(CoreGraphicsLib)]
    private static partial nuint CGImageGetHeight(IntPtr image);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGImageRelease(IntPtr image);

    [LibraryImport(CoreGraphicsLib)]
    private static partial IntPtr CGColorSpaceCreateDeviceRGB();

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGColorSpaceRelease(IntPtr space);

    [LibraryImport(CoreGraphicsLib)]
    private static partial IntPtr CGBitmapContextCreate(
        IntPtr data,
        nuint width,
        nuint height,
        nuint bitsPerComponent,
        nuint bytesPerRow,
        IntPtr space,
        uint bitmapInfo);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGContextSetRGBFillColor(IntPtr c, double red, double green, double blue, double alpha);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGContextFillRect(IntPtr c, CGRect rect);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGContextSetInterpolationQuality(IntPtr c, int quality);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGContextDrawImage(IntPtr c, CGRect rect, IntPtr image);

    [LibraryImport(CoreGraphicsLib)]
    private static partial IntPtr CGBitmapContextCreateImage(IntPtr c);

    [LibraryImport(CoreGraphicsLib)]
    private static partial void CGContextRelease(IntPtr c);
}
