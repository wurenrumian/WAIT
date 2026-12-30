using System.Runtime.InteropServices;

namespace Wait.Cli.Platform.Windows;

/// <summary>
/// WIC-backed image codec (Windows Imaging Component). Decodes the first frame, scales with
/// high-quality cubic interpolation, flattens alpha onto white, and re-encodes as JPEG while
/// stepping quality and (when required) dimensions until the result fits maxBytes.
/// No unsafe code and no reflection: COM is invoked through manually indexed vtables.
/// </summary>
public sealed class Win32WicImageCodec : IImageCodec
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

        var comInitialized = EnterCom();
        var factory = IntPtr.Zero;
        try
        {
            factory = CreateFactory();
            var (sourceWidth, sourceHeight) = GetDimensionsWithFactory(factory, source);
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                throw new InvalidOperationException("Image has invalid dimensions.");
            }

            var (width, height) = FitWithin(sourceWidth, sourceHeight, maxDimension);
            byte[]? last = null;
            var lastWidth = width;
            var lastHeight = height;

            while (true)
            {
                foreach (var quality in Qualities)
                {
                    var encoded = EncodeJpeg(factory, source, width, height, quality);
                    last = encoded;
                    lastWidth = width;
                    lastHeight = height;
                    if (encoded.Length <= maxBytes)
                    {
                        return new ResizedImage("image/jpeg", encoded, width, height);
                    }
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
        try
        {
            factory = CreateFactory();
            return GetDimensionsWithFactory(factory, source);
        }
        finally
        {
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

    private static (int Width, int Height) GetDimensionsWithFactory(IntPtr factory, byte[] source)
    {
        var sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
        var stream = IntPtr.Zero;
        var decoder = IntPtr.Zero;
        var frame = IntPtr.Zero;
        try
        {
            var sourcePtr = sourceHandle.AddrOfPinnedObject();
            var hr = GetFn<CreateStreamFn>(factory, 14)(factory, out stream);
            CheckHr(hr, "CreateStream");
            hr = GetFn<StreamInitializeFromMemoryFn>(stream, 16)(stream, sourcePtr, (uint)source.Length);
            CheckHr(hr, "IWICStream.InitializeFromMemory");
            hr = GetFn<CreateDecoderFromStreamFn>(factory, 4)(factory, stream, IntPtr.Zero, 0, out decoder);
            CheckHr(hr, "CreateDecoderFromStream");
            hr = GetFn<DecoderGetFrameFn>(decoder, 13)(decoder, 0, out frame);
            CheckHr(hr, "IWICBitmapDecoder.GetFrame");
            hr = GetFn<SourceGetSizeFn>(frame, 3)(frame, out var width, out var height);
            CheckHr(hr, "IWICBitmapSource.GetSize");
            return ((int)width, (int)height);
        }
        finally
        {
            Release(frame);
            Release(decoder);
            Release(stream);
            sourceHandle.Free();
        }
    }

    private static byte[] EncodeJpeg(IntPtr factory, byte[] source, int width, int height, int quality)
    {
        var bgr = DecodeScaledBgr(factory, source, width, height);

        var pixelHandle = GCHandle.Alloc(bgr, GCHandleType.Pinned);
        var formatSeed = PixelFormat24BppBgr;
        var formatHandle = GCHandle.Alloc(formatSeed, GCHandleType.Pinned);

        var bitmap = IntPtr.Zero;
        var stream = IntPtr.Zero;
        var encoder = IntPtr.Zero;
        var frameEncode = IntPtr.Zero;
        var propBag = IntPtr.Zero;
        var namePtr = IntPtr.Zero;
        try
        {
            var hr = GetFn<CreateBitmapFromMemoryFn>(factory, 20)(
                factory,
                (uint)width,
                (uint)height,
                Pixel24BgrPtr,
                (uint)(width * 3),
                (uint)bgr.Length,
                pixelHandle.AddrOfPinnedObject(),
                out bitmap);
            CheckHr(hr, "CreateBitmapFromMemory");

            hr = CreateStreamOnHGlobal(IntPtr.Zero, 1 /* fDeleteOnRelease */, out stream);
            CheckHr(hr, "CreateStreamOnHGlobal");

            hr = GetFn<CreateEncoderFn>(factory, 8)(factory, JpegFormatPtr, IntPtr.Zero, out encoder);
            CheckHr(hr, "CreateEncoder");
            hr = GetFn<EncoderInitializeFn>(encoder, 3)(encoder, stream, 2 /* WICBitmapEncoderNoCache */);
            CheckHr(hr, "IWICBitmapEncoder.Initialize");
            hr = GetFn<EncoderCreateNewFrameFn>(encoder, 10)(encoder, out frameEncode, out propBag);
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
                    GetFn<PropBagWriteFn>(propBag, 4)(propBag, 1, ref bag, ref variant);
                }
                catch
                {
                    // Quality property is best effort; WIC default quality applies if unsupported.
                }
            }

            hr = GetFn<FrameEncodeInitializeFn>(frameEncode, 3)(frameEncode, propBag);
            CheckHr(hr, "IWICBitmapFrameEncode.Initialize");
            hr = GetFn<FrameEncodeSetSizeFn>(frameEncode, 4)(frameEncode, (uint)width, (uint)height);
            CheckHr(hr, "IWICBitmapFrameEncode.SetSize");
            hr = GetFn<FrameEncodeSetResolutionFn>(frameEncode, 5)(frameEncode, 96.0, 96.0);
            CheckHr(hr, "IWICBitmapFrameEncode.SetResolution");
            hr = GetFn<FrameEncodeSetPixelFormatFn>(frameEncode, 6)(frameEncode, formatHandle.AddrOfPinnedObject());
            CheckHr(hr, "IWICBitmapFrameEncode.SetPixelFormat");
            hr = GetFn<FrameEncodeWriteSourceFn>(frameEncode, 11)(frameEncode, bitmap, IntPtr.Zero);
            CheckHr(hr, "IWICBitmapFrameEncode.WriteSource");
            hr = GetFn<FrameEncodeCommitFn>(frameEncode, 12)(frameEncode);
            CheckHr(hr, "IWICBitmapFrameEncode.Commit");
            hr = GetFn<EncoderCommitFn>(encoder, 11)(encoder);
            CheckHr(hr, "IWICBitmapEncoder.Commit");

            hr = GetFn<StreamSeekFn>(stream, 5)(stream, 0, 2 /* STREAM_SEEK_END */, out var length);
            CheckHr(hr, "IStream.Seek(END)");
            if (length <= 0)
            {
                return Array.Empty<byte>();
            }

            hr = GetFn<StreamSeekFn>(stream, 5)(stream, 0, 0 /* STREAM_SEEK_SET */, out _);
            CheckHr(hr, "IStream.Seek(SET)");
            var result = new byte[(int)length];
            var resultHandle = GCHandle.Alloc(result, GCHandleType.Pinned);
            try
            {
                hr = GetFn<StreamReadFn>(stream, 3)(
                    stream,
                    resultHandle.AddrOfPinnedObject(),
                    (uint)result.Length,
                    out var read);
                CheckHr(hr, "IStream.Read");
                if (read < result.Length)
                {
                    Array.Resize(ref result, (int)read);
                }
            }
            finally
            {
                resultHandle.Free();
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
            formatHandle.Free();
            pixelHandle.Free();
        }
    }

    private static byte[] DecodeScaledBgr(IntPtr factory, byte[] source, int width, int height)
    {
        var sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
        var pixelHandle = default(GCHandle);
        var hasPixels = false;
        var stream = IntPtr.Zero;
        var decoder = IntPtr.Zero;
        var frame = IntPtr.Zero;
        var scaler = IntPtr.Zero;
        var converter = IntPtr.Zero;
        try
        {
            var sourcePtr = sourceHandle.AddrOfPinnedObject();
            var hr = GetFn<CreateStreamFn>(factory, 14)(factory, out stream);
            CheckHr(hr, "CreateStream");
            hr = GetFn<StreamInitializeFromMemoryFn>(stream, 16)(stream, sourcePtr, (uint)source.Length);
            CheckHr(hr, "IWICStream.InitializeFromMemory");
            hr = GetFn<CreateDecoderFromStreamFn>(factory, 4)(factory, stream, IntPtr.Zero, 0, out decoder);
            CheckHr(hr, "CreateDecoderFromStream");
            hr = GetFn<DecoderGetFrameFn>(decoder, 13)(decoder, 0, out frame);
            CheckHr(hr, "IWICBitmapDecoder.GetFrame");

            hr = GetFn<CreateBitmapScalerFn>(factory, 11)(factory, out scaler);
            CheckHr(hr, "CreateBitmapScaler");
            hr = GetFn<ScalerInitializeFn>(scaler, 8)(scaler, frame, (uint)width, (uint)height, 4 /* HighQualityCubic */);
            CheckHr(hr, "IWICBitmapScaler.Initialize");

            hr = GetFn<CreateFormatConverterFn>(factory, 10)(factory, out converter);
            CheckHr(hr, "CreateFormatConverter");
            hr = GetFn<ConverterInitializeFn>(converter, 8)(
                converter,
                scaler,
                Pixel32BgraPtr,
                0 /* WICBitmapDitherTypeNone */,
                IntPtr.Zero,
                0.0,
                0 /* WICBitmapPaletteTypeCustom */);
            CheckHr(hr, "IWICFormatConverter.Initialize");

            var bgra = new byte[checked(width * height * 4)];
            pixelHandle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            hasPixels = true;
            hr = GetFn<SourceCopyPixelsFn>(converter, 7)(
                converter,
                IntPtr.Zero,
                (uint)(width * 4),
                (uint)bgra.Length,
                pixelHandle.AddrOfPinnedObject());
            CheckHr(hr, "IWICBitmapSource.CopyPixels");

            var bgr = new byte[checked(width * height * 3)];
            var src = 0;
            var dst = 0;
            var count = width * height;
            for (var i = 0; i < count; i++)
            {
                var b = bgra[src];
                var g = bgra[src + 1];
                var r = bgra[src + 2];
                var a = bgra[src + 3];
                src += 4;
                if (a == 255)
                {
                    bgr[dst] = b;
                    bgr[dst + 1] = g;
                    bgr[dst + 2] = r;
                }
                else
                {
                    var inv = 255 - a;
                    bgr[dst] = (byte)((b * a + 255 * inv + 127) / 255);
                    bgr[dst + 1] = (byte)((g * a + 255 * inv + 127) / 255);
                    bgr[dst + 2] = (byte)((r * a + 255 * inv + 127) / 255);
                }

                dst += 3;
            }

            return bgr;
        }
        finally
        {
            if (hasPixels)
            {
                pixelHandle.Free();
            }

            Release(converter);
            Release(scaler);
            Release(frame);
            Release(decoder);
            Release(stream);
            sourceHandle.Free();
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
            GetFn<ComReleaseFn>(comObject, 2)(comObject);
        }
        catch
        {
            // Ignore release errors during cleanup.
        }
    }

    private static T GetFn<T>(IntPtr comObject, int slot)
        where T : Delegate
    {
        var vtbl = Marshal.ReadIntPtr(comObject);
        var fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateStreamFn(IntPtr self, out IntPtr stream);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDecoderFromStreamFn(
        IntPtr self,
        IntPtr stream,
        IntPtr vendor,
        int metadataOptions,
        out IntPtr decoder);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateEncoderFn(IntPtr self, IntPtr containerFormat, IntPtr vendor, out IntPtr encoder);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateFormatConverterFn(IntPtr self, out IntPtr converter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBitmapScalerFn(IntPtr self, out IntPtr scaler);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBitmapFromMemoryFn(
        IntPtr self,
        uint width,
        uint height,
        IntPtr pixelFormat,
        uint stride,
        uint bufferSize,
        IntPtr buffer,
        out IntPtr bitmap);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamInitializeFromMemoryFn(IntPtr self, IntPtr buffer, uint size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamReadFn(IntPtr self, IntPtr buffer, uint count, out uint bytesRead);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamSeekFn(IntPtr self, long move, uint origin, out long newPosition);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DecoderGetFrameFn(IntPtr self, uint index, out IntPtr frame);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SourceGetSizeFn(IntPtr self, out uint width, out uint height);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SourceCopyPixelsFn(IntPtr self, IntPtr rect, uint stride, uint bufferSize, IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ScalerInitializeFn(IntPtr self, IntPtr source, uint width, uint height, int mode);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ConverterInitializeFn(
        IntPtr self,
        IntPtr source,
        IntPtr destinationFormat,
        int dither,
        IntPtr palette,
        double alphaThresholdPercent,
        int paletteTranslate);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EncoderInitializeFn(IntPtr self, IntPtr stream, int cacheOption);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EncoderCreateNewFrameFn(IntPtr self, out IntPtr frameEncode, out IntPtr propBag);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EncoderCommitFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeInitializeFn(IntPtr self, IntPtr propBag);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeSetSizeFn(IntPtr self, uint width, uint height);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeSetResolutionFn(IntPtr self, double dpiX, double dpiY);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeSetPixelFormatFn(IntPtr self, IntPtr pixelFormat);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeWriteSourceFn(IntPtr self, IntPtr source, IntPtr rect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FrameEncodeCommitFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PropBagWriteFn(IntPtr self, uint count, ref PropBag2 bag, ref Variant value);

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
