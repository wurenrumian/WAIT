using Wait.Cli.Platform.Windows;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class Win32WicImageCodecTests
{
    private static int ReadCounter(string name) =>
        (int)typeof(Win32WicImageCodec)
            .GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
    [Fact]
    public void GetDimensions_ReadsPngHeaderDimensions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var (width, height) = codec.GetDimensions(png, "image/png");

        Assert.Equal(2000, width);
        Assert.Equal(1200, height);
    }

    [Fact]
    public void ResizeToFit_DownscalesLargePngToMaxDimension_AndEncodesJpeg()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);

        Assert.Equal("image/jpeg", result.MimeType);
        Assert.Equal(1568, result.Width);
        Assert.True(result.Height > 0 && result.Height <= 941);
        Assert.Equal(941, result.Height);
        Assert.True(result.Data.Length <= 524288);
        Assert.True(result.Data.Length >= 2, $"encoded length={result.Data.Length}");
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);
    }

    [Fact]
    public void ResizeToFit_DoesNotUpscaleSmallPng()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateRgb(10, 8);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);

        Assert.Equal(10, result.Width);
        Assert.Equal(8, result.Height);
        Assert.True(result.Data.Length <= 524288);
    }

    [Fact]
    public void ResizeToFit_ShrinksUntilUnderMaxBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateNoise(400, 400);
        const int maxBytes = 40000;

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: maxBytes);

        Assert.True(result.Data.Length <= maxBytes, $"Encoded size {result.Data.Length} exceeded {maxBytes}.");
        Assert.True(result.Width <= 400);
        Assert.True(result.Height <= 400);
        Assert.True(result.Data.Length >= 2, $"encoded length={result.Data.Length}");
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);
    }

    [Fact]
    public void ResizeToFit_SingleQualitySuccess_DecodesAndScalesOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);

        Assert.Equal(1568, result.Width);
        Assert.Equal(1, ReadCounter("LastResizeDecodeCount"));
        Assert.Equal(1, ReadCounter("LastResizeScaleCount"));
        Assert.Equal(1, ReadCounter("LastResizeEncodeCount"));
    }

    [Fact]
    public void ResizeToFit_QualityRetries_ReuseScaledBuffer()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var png = PngTestImage.CreateNoise(400, 400);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 40000);

        Assert.True(result.Data.Length <= 40000);
        var decodes = ReadCounter("LastResizeDecodeCount");
        var scales = ReadCounter("LastResizeScaleCount");
        var encodes = ReadCounter("LastResizeEncodeCount");
        Assert.Equal(1, decodes);
        Assert.True(encodes >= 3, $"expected multiple quality/size encodes, got {encodes}");
        Assert.True(scales < encodes, $"scale tier ran per quality: scales={scales}, encodes={encodes}");
    }

    [Fact]
    public void InvalidData_Throws()
    {
        if (!OperatingSystem.IsWindows()) return;
        var codec = new Win32WicImageCodec();
        var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        Assert.ThrowsAny<Exception>(() => codec.GetDimensions(garbage, "image/png"));
        Assert.ThrowsAny<Exception>(() => codec.ResizeToFit(garbage, "image/png", 1568, 524288));
    }
}
