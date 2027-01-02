using System.Buffers;
using System.Runtime.InteropServices;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// WIC-backed image codec (Windows Imaging Component). Decodes the first frame, scales with
/// high-quality cubic interpolation, flattens alpha onto white, and re-encodes as JPEG while
/// stepping quality and (when required) dimensions until the result fits maxBytes.
/// The source frame is decoded once and each size tier is scaled once, reusing a pooled pixel
/// buffer across quality steps. COM is invoked through raw vtables and unmanaged function
/// pointers (no managed delegates, no reflection).
/// </summary>
public sealed unsafe class Win32WicImageCodec : IImageCodec
{
    private const int MinDimension = 256;
    private static readonly int[] Qualities = { 85, 60, 40 };

    private static readonly Guid ClsidImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IidImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid ContainerFormatJpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    private static readonly Guid PixelFormat24BppBgr = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");
    private static readonly Guid PixelFormat32BppBgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    private static readonly IntPtr JpegFormatPtr = AllocGuid(ContainerFormatJpeg);
    private static readonly IntPtr Pixel24BgrPtr = AllocGuid(PixelFormat24BppBgr);
    private static readonly IntPtr Pixel32BgraPtr = AllocGuid(PixelFormat32BppBgra);

    // Per-call work counters observable by tests (guards against per-quality re-decode regressions).
    internal static int LastResizeDecodeCount;
    internal static int LastResizeScaleCount;
    internal static int LastResizeEncodeCount;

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

        var comInitialized = EnterCom();
        var factory = IntPtr.Zero;
        var sourceHandle = default(GCHandle);
        var hasSource = false;
        var stream = IntPtr.Zero;
        var decoder = IntPtr.Zero;
        var frame = IntPtr.Zero;
        try
        {
            factory = CreateFactory();
            sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
            hasSource = true;
            frame = OpenFrame(
                factory,
                sourceHandle.AddrOfPinnedObject(),
                source.Length,
                out stream,
                out decoder);
            LastResizeDecodeCount = 1;

            GetFrameSize(frame, out var sourceWidth, out var sourceHeight);
            if (sourceWidth == 0 || sourceHeight == 0)
            {
                throw new InvalidOperationException("Image has invalid dimensions.");
            }

            const uint maxSourceDimension = 32_768;
            const ulong maxSourcePixels = 100_000_000UL;
            if (sourceWidth > maxSourceDimension ||
                sourceHeight > maxSourceDimension ||
                (ulong)sourceWidth * sourceHeight > maxSourcePixels)
            {
                throw new InvalidOperationException(
                    $"Image dimensions {sourceWidth}x{sourceHeight} exceed safety limits.");
            }

            var (width, height) = FitWithin((int)sourceWidth, (int)sourceHeight, maxDimension);
            byte[]? last = null;
            var lastWidth = width;
            var lastHeight = height;

            while (true)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(width * height * 4));
                try
                {
                    var bgrLength = DecodeScaledBgr(factory, frame, width, height, buffer);
                    foreach (var quality in Qualities)
                    {
                        var encoded = EncodeJpegFromBgr(factory, buffer, width, height, bgrLength, quality);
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
                    ArrayPool<byte>.Shared.Return(buffer);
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
            Release(frame);
            Release(decoder);
            Release(stream);
            if (hasSource)
            {
                sourceHandle.Free();
            }

            Release(factory);
            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    public (int Width, int Height) GetDimensions(byte[] source, string sourceMime)
    {
        if (source is null || source.Length == 0)
        {
            throw new ArgumentException("Image source is empty.", nameof(source));
        }

        var comInitialized = EnterCom();
        var factory = IntPtr.Zero;
        var sourceHandle = default(GCHandle);
        var hasSource = false;
        var stream = IntPtr.Zero;
        var decoder = IntPtr.Zero;
        var frame = IntPtr.Zero;
        try
        {
            factory = CreateFactory();
            sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
            hasSource = true;
            frame = OpenFrame(
                factory,
                sourceHandle.AddrOfPinnedObject(),
                source.Length,
                out stream,
                out decoder);
            GetFrameSize(frame, out var width, out var height);
            return ((int)width, (int)height);
        }
        finally
        {
            Release(frame);
            Release(decoder);
            Release(stream);
            if (hasSource)
            {
                sourceHandle.Free();
            }

            Release(factory);
            if (comInitialized)
            {
                CoUninitialize();
            }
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
        else
        {
            var scaled = Math.Max(1, (int)Math.Round(width * (double)maxDimension / height));
            return (scaled, maxDimension);
        }
    }

    private static IntPtr OpenFrame(
        IntPtr factory,
        IntPtr sourcePtr,
        int sourceLength,
        out IntPtr stream,
        out IntPtr decoder)
    {
        stream = IntPtr.Zero;
        decoder = IntPtr.Zero;
        var localStream = IntPtr.Zero;
        var localDecoder = IntPtr.Zero;
        var frame = IntPtr.Zero;
        try
        {
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetFnPtr(factory, 14))(factory, &localStream);
            CheckHr(hr, "CreateStream");
            stream = localStream;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)GetFnPtr(localStream, 16))(localStream, sourcePtr, (uint)sourceLength);
            CheckHr(hr, "IWICStream.InitializeFromMemory");
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr*, int>)GetFnPtr(factory, 4))(
                factory,
                localStream,
                IntPtr.Zero,
                0,
                &localDecoder);
            CheckHr(hr, "CreateDecoderFromStream");
            decoder = localDecoder;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetFnPtr(localDecoder, 13))(localDecoder, 0, &frame);
            CheckHr(hr, "IWICBitmapDecoder.GetFrame");
            return frame;
        }
        catch
        {
            Release(localDecoder);
            Release(localStream);
            decoder = IntPtr.Zero;
            stream = IntPtr.Zero;
            throw;
        }
    }

    private static void GetFrameSize(IntPtr frame, out uint width, out uint height)
    {
        uint localWidth = 0;
        uint localHeight = 0;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)GetFnPtr(frame, 3))(frame, &localWidth, &localHeight);
        CheckHr(hr, "IWICBitmapSource.GetSize");
        width = localWidth;
        height = localHeight;
    }

    private static byte[] EncodeJpegFromBgr(
        IntPtr factory,
        byte[] bgr,
        int width,
        int height,
        int bgrLength,
        int quality)
    {
        var bitmap = IntPtr.Zero;
        var stream = IntPtr.Zero;
        var encoder = IntPtr.Zero;
        var frameEncode = IntPtr.Zero;
        var propBag = IntPtr.Zero;
        var namePtr = IntPtr.Zero;
        fixed (byte* pixels = bgr)
        {
            try
            {
                var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, uint, IntPtr, IntPtr*, int>)GetFnPtr(factory, 20))(
                    factory,
                    (uint)width,
                    (uint)height,
                    Pixel24BgrPtr,
                    (uint)checked(width * 3),
                    (uint)bgrLength,
                    (IntPtr)pixels,
                    &bitmap);
                CheckHr(hr, "CreateBitmapFromMemory");

                hr = CreateStreamOnHGlobal(IntPtr.Zero, 1 /* fDeleteOnRelease */, out stream);
                CheckHr(hr, "CreateStreamOnHGlobal");

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)GetFnPtr(factory, 8))(
                    factory,
                    JpegFormatPtr,
                    IntPtr.Zero,
                    &encoder);
                CheckHr(hr, "CreateEncoder");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)GetFnPtr(encoder, 3))(encoder, stream, 2 /* WICBitmapEncoderNoCache */);
                CheckHr(hr, "IWICBitmapEncoder.Initialize");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, IntPtr*, int>)GetFnPtr(encoder, 10))(encoder, &frameEncode, &propBag);
                CheckHr(hr, "IWICBitmapEncoder.CreateNewFrame");

                if (propBag != IntPtr.Zero)
                {
                    namePtr = Marshal.StringToHGlobalUni("ImageQuality");
                    var bag = new PropBag2 { pstrName = namePtr, vt = 0 };
                    var variant = new Variant
                    {
                        vt = 4, // VT_R4
                        data = BitConverter.SingleToUInt32Bits(quality / 100f),
                    };
                    try
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, uint, PropBag2*, Variant*, int>)GetFnPtr(propBag, 4))(propBag, 1, &bag, &variant);
                    }
                    catch
                    {
                        // Quality property is best effort; WIC default quality applies if unsupported.
                    }
                }

                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)GetFnPtr(frameEncode, 3))(frameEncode, propBag);
                CheckHr(hr, "IWICBitmapFrameEncode.Initialize");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)GetFnPtr(frameEncode, 4))(frameEncode, (uint)width, (uint)height);
                CheckHr(hr, "IWICBitmapFrameEncode.SetSize");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, double, double, int>)GetFnPtr(frameEncode, 5))(frameEncode, 96.0, 96.0);
                CheckHr(hr, "IWICBitmapFrameEncode.SetResolution");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)GetFnPtr(frameEncode, 6))(frameEncode, Pixel24BgrPtr);
                CheckHr(hr, "IWICBitmapFrameEncode.SetPixelFormat");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)GetFnPtr(frameEncode, 11))(frameEncode, bitmap, IntPtr.Zero);
                CheckHr(hr, "IWICBitmapFrameEncode.WriteSource");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetFnPtr(frameEncode, 12))(frameEncode);
                CheckHr(hr, "IWICBitmapFrameEncode.Commit");
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetFnPtr(encoder, 11))(encoder);
                CheckHr(hr, "IWICBitmapEncoder.Commit");

                long length;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, long*, int>)GetFnPtr(stream, 5))(stream, 0, 2 /* STREAM_SEEK_END */, &length);
                CheckHr(hr, "IStream.Seek(END)");
                if (length <= 0)
                {
                    return Array.Empty<byte>();
                }

                if (length > int.MaxValue)
                {
                    throw new InvalidOperationException("Encoded image is too large.");
                }

                long newPosition = 0;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, long*, int>)GetFnPtr(stream, 5))(stream, 0, 0 /* STREAM_SEEK_SET */, &newPosition);
                CheckHr(hr, "IStream.Seek(SET)");
                var result = new byte[(int)length];
                fixed (byte* resultPtr = result)
                {
                    uint read;
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, int>)GetFnPtr(stream, 3))(
                        stream,
                        (IntPtr)resultPtr,
                        (uint)result.Length,
                        &read);
                    CheckHr(hr, "IStream.Read");
                    if (read < result.Length)
                    {
                        Array.Resize(ref result, (int)read);
                    }
                }

                return result;
            }
            finally
            {
                if (namePtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(namePtr);
                }

                Release(frameEncode);
                Release(propBag);
                Release(encoder);
                Release(stream);
                Release(bitmap);
            }
        }
    }

    /// <summary>
    /// Scales the already-open source frame to width x height, converts to BGRA into the pooled
    /// buffer, then compacts BGRA to BGR in place (alpha flattened onto white). Returns the BGR
    /// byte length; the caller reuses the same buffer for every quality step.
    /// </summary>
    private static int DecodeScaledBgr(IntPtr factory, IntPtr frame, int width, int height, byte[] buffer)
    {
        var scaler = IntPtr.Zero;
        var converter = IntPtr.Zero;
        try
        {
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetFnPtr(factory, 11))(factory, &scaler);
            CheckHr(hr, "CreateBitmapScaler");
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, int, int>)GetFnPtr(scaler, 8))(
                scaler,
                frame,
                (uint)width,
                (uint)height,
                4 /* HighQualityCubic */);
            CheckHr(hr, "IWICBitmapScaler.Initialize");

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetFnPtr(factory, 10))(factory, &converter);
            CheckHr(hr, "CreateFormatConverter");
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr, double, int, int>)GetFnPtr(converter, 8))(
                converter,
                scaler,
                Pixel32BgraPtr,
                0 /* WICBitmapDitherTypeNone */,
                IntPtr.Zero,
                0.0,
                0 /* WICBitmapPaletteTypeCustom */);
            CheckHr(hr, "IWICFormatConverter.Initialize");

            var pixelCount = checked(width * height);
            var byteCount = checked(pixelCount * 4);
            fixed (byte* pixels = buffer)
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, IntPtr, int>)GetFnPtr(converter, 7))(
                    converter,
                    IntPtr.Zero,
                    (uint)checked(width * 4),
                    (uint)byteCount,
                    (IntPtr)pixels);
                CheckHr(hr, "IWICBitmapSource.CopyPixels");

                var src = 0;
                var dst = 0;
                for (var i = 0; i < pixelCount; i++)
                {
                    var b = pixels[src];
                    var g = pixels[src + 1];
                    var r = pixels[src + 2];
                    var a = pixels[src + 3];
                    src += 4;
                    if (a == 255)
                    {
                        pixels[dst] = b;
                        pixels[dst + 1] = g;
                        pixels[dst + 2] = r;
                    }
                    else
                    {
                        var inv = 255 - a;
                        pixels[dst] = (byte)((b * a + 255 * inv + 127) / 255);
                        pixels[dst + 1] = (byte)((g * a + 255 * inv + 127) / 255);
                        pixels[dst + 2] = (byte)((r * a + 255 * inv + 127) / 255);
                    }

                    dst += 3;
                }
            }

            LastResizeScaleCount++;
            return checked(pixelCount * 3);
        }
        finally
        {
            Release(converter);
            Release(scaler);
        }
    }

    private static IntPtr CreateFactory()
    {
        var hr = CoCreateInstance(
            in ClsidImagingFactory,
            IntPtr.Zero,
            1 /* CLSCTX_INPROC_SERVER */,
            in IidImagingFactory,
            out var factory);
        if (hr < 0 || factory == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to create WIC imaging factory (HRESULT 0x{hr:X8}).");
        }

        return factory;
    }

    private static bool EnterCom()
    {
        var hr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        return hr >= 0;
    }

    private static void CheckHr(int hr, string step)
    {
        if (hr < 0)
        {
            throw new InvalidOperationException($"WIC {step} failed (HRESULT 0x{hr:X8}).");
        }
    }

    private static void Release(IntPtr comObject)
    {
        if (comObject == IntPtr.Zero)
        {
            return;
        }

        try
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)GetFnPtr(comObject, 2))(comObject);
        }
        catch
        {
            // Ignore release errors during cleanup.
        }
    }

    private static void* GetFnPtr(IntPtr comObject, int slot)
    {
        var vtbl = *(IntPtr*)comObject;
        return (void*)(*(IntPtr*)((byte*)vtbl + (slot * IntPtr.Size)));
    }

    private static IntPtr AllocGuid(Guid value)
    {
        var ptr = Marshal.AllocHGlobal(16);
        var bytes = value.ToByteArray();
        Marshal.Copy(bytes, 0, ptr, 16);
        return ptr;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CreateStreamOnHGlobal(IntPtr hGlobal, int fDeleteOnRelease, out IntPtr ppstm);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropBag2
    {
        public uint dwType;
        public ushort vt;
        public ushort cfType;
        public uint dwHint;
        public IntPtr pstrName;
        public Guid clsid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Variant
    {
        public ushort vt;
        public ushort reserved1;
        public ushort reserved2;
        public ushort reserved3;
        public ulong data;
        public ulong reserved4;
    }
}
