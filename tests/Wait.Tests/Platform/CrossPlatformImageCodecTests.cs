using Wait.Cli.Platform;
using Wait.Cli.Platform.Unix;
using Xunit;

namespace Wait.Tests.Platform;

public sealed class CrossPlatformImageCodecTests
{
    [Fact]
    public void StbImageCodec_GetDimensions_ReadsPngHeaderDimensions()
    {
        var codec = new StbImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var (width, height) = codec.GetDimensions(png, "image/png");

        Assert.Equal(2000, width);
        Assert.Equal(1200, height);
    }

    [Fact]
    public void StbImageCodec_ResizeToFit_DownscalesLargePngToMaxDimension_AndEncodesJpeg()
    {
        var codec = new StbImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);

        Assert.Equal("image/jpeg", result.MimeType);
        Assert.Equal(1568, result.Width);
        Assert.Equal(941, result.Height);
        Assert.True(result.Data.Length <= 524288);
        Assert.True(result.Data.Length >= 2);
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);
        Assert.Equal(1, StbImageCodec.LastResizeDecodeCount);
        Assert.Equal(1, StbImageCodec.LastResizeScaleCount);
        Assert.Equal(1, StbImageCodec.LastResizeEncodeCount);
    }

    [Fact]
    public void StbImageCodec_ResizeToFit_DoesNotUpscaleSmallPng()
    {
        var codec = new StbImageCodec();
        var png = PngTestImage.CreateRgb(10, 8);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);

        Assert.Equal(10, result.Width);
        Assert.Equal(8, result.Height);
        Assert.True(result.Data.Length <= 524288);
    }

    [Fact]
    public void StbImageCodec_ResizeToFit_ShrinksUntilUnderMaxBytes_AndReusesScaledBuffer()
    {
        var codec = new StbImageCodec();
        var png = PngTestImage.CreateNoise(400, 400);
        const int maxBytes = 40000;

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: maxBytes);

        Assert.True(result.Data.Length <= maxBytes, $"Encoded size {result.Data.Length} exceeded {maxBytes}.");
        Assert.True(result.Width <= 400);
        Assert.True(result.Height <= 400);
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);
        Assert.Equal(1, StbImageCodec.LastResizeDecodeCount);
        Assert.True(StbImageCodec.LastResizeEncodeCount >= 2);
        Assert.True(StbImageCodec.LastResizeScaleCount < StbImageCodec.LastResizeEncodeCount);
    }

    [Fact]
    public void StbImageCodec_InvalidData_Throws()
    {
        var codec = new StbImageCodec();
        var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        Assert.ThrowsAny<Exception>(() => codec.GetDimensions(garbage, "image/png"));
        Assert.ThrowsAny<Exception>(() => codec.ResizeToFit(garbage, "image/png", 1568, 524288));
    }

    [Fact]
    public void PlatformDefaultCodec_RoundTripsAndResizesPng()
    {
        var codec = PlatformServices.CreateImageCodec();
        var png = PngTestImage.CreateRgb(2000, 1200);

        var (w, h) = codec.GetDimensions(png, "image/png");
        Assert.Equal((2000, 1200), (w, h));

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 524288);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.Equal(1568, result.Width);
        Assert.Equal(941, result.Height);
        Assert.True(result.Data.Length <= 524288);
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);

        var (rw, rh) = codec.GetDimensions(result.Data, "image/jpeg");
        Assert.Equal((1568, 941), (rw, rh));
    }

    [Fact]
    public void PlatformDefaultCodec_ShrinksNoisyPngUnderMaxBytes()
    {
        var codec = PlatformServices.CreateImageCodec();
        var png = PngTestImage.CreateNoise(400, 400);

        var result = codec.ResizeToFit(png, "image/png", maxDimension: 1568, maxBytes: 40000);

        Assert.True(result.Data.Length <= 40000, $"Encoded size {result.Data.Length} exceeded 40000.");
        Assert.Equal(0xFF, result.Data[0]);
        Assert.Equal(0xD8, result.Data[1]);
    }
}
