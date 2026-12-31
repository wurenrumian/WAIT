using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Context;

public sealed class ImagePipelineTests
{
    private sealed class FakeCodec : IImageCodec
    {
        public int GetDimensionsCalls { get; private set; }
        public int ResizeCalls { get; private set; }
        public (int Width, int Height) Dimensions { get; set; } = (100, 100);

        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes)
        {
            ResizeCalls++;
            return new ResizedImage("image/jpeg", [1, 2, 3], 64, 48);
        }

        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime)
        {
            GetDimensionsCalls++;
            return Dimensions;
        }
    }

    private static ImagesConfig Options() => new();

    [Fact]
    public void Prepare_BlockImages_ReturnsNullWithWarning()
    {
        var options = Options();
        options.BlockImages = true;
        var codec = new FakeCodec();
        var pipeline = new ImagePipeline(options, codec);
        IReadOnlyList<ImagePart> images = [new("image/png", [1, 2, 3])];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(result);
        Assert.NotNull(warning);
        Assert.Contains("blockImages", warning);
        Assert.Equal(0, codec.ResizeCalls);
        Assert.Equal(0, codec.GetDimensionsCalls);
    }

    [Fact]
    public void Prepare_NoAutoResize_DoesNotCallCodecAndReturnsNewList()
    {
        var options = Options();
        options.NoAutoResize = true;
        options.MaxBytes = 10;
        var codec = new FakeCodec { Dimensions = (5000, 5000) };
        var pipeline = new ImagePipeline(options, codec);
        var image = new ImagePart("image/png", new byte[1000], "local://1.png");
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.NotSame(images, result);
        Assert.Same(image, Assert.Single(result!));
        Assert.Equal(0, codec.GetDimensionsCalls);
        Assert.Equal(0, codec.ResizeCalls);
    }

    [Fact]
    public void Prepare_SmallImage_PassesThroughWithoutResize()
    {
        var codec = new FakeCodec { Dimensions = (800, 600) };
        var pipeline = new ImagePipeline(Options(), codec);
        var image = new ImagePart("image/png", [4, 5, 6]);
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Same(image, Assert.Single(result!));
        Assert.Equal(1, codec.GetDimensionsCalls);
        Assert.Equal(0, codec.ResizeCalls);
    }

    [Fact]
    public void Prepare_OversizedDimension_ResizesAndPreservesRef()
    {
        var codec = new FakeCodec { Dimensions = (2000, 1000) };
        var options = Options();
        var pipeline = new ImagePipeline(options, codec);
        var image = new ImagePart("image/png", [4, 5, 6], "local://7.png");
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Equal(1, codec.ResizeCalls);
        var resized = Assert.Single(result!);
        Assert.NotSame(image, resized);
        Assert.Equal("image/jpeg", resized.MimeType);
        Assert.Equal(new byte[] { 1, 2, 3 }, resized.Data);
        Assert.Equal("local://7.png", resized.Ref);
        Assert.Same(image, Assert.Single(images));
    }

    [Fact]
    public void Prepare_OversizedBytes_Resizes()
    {
        var codec = new FakeCodec { Dimensions = (100, 100) };
        var options = Options();
        options.MaxBytes = 16;
        var pipeline = new ImagePipeline(options, codec);
        var image = new ImagePart("image/png", new byte[32]);
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Equal(1, codec.ResizeCalls);
        Assert.NotSame(image, Assert.Single(result!));
    }
}
