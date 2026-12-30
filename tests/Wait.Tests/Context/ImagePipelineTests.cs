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
        using var temp = new TempOverflow();
        var options = Options();
        options.BlockImages = true;
        var codec = new FakeCodec();
        var pipeline = new ImagePipeline(options, codec, temp.Store);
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
        using var temp = new TempOverflow();
        var options = Options();
        options.NoAutoResize = true;
        options.MaxBytes = 10;
        var codec = new FakeCodec { Dimensions = (5000, 5000) };
        var pipeline = new ImagePipeline(options, codec, temp.Store);
        var image = new ImagePart("image/png", new byte[1000], "local://1.png");
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.NotSame(images, result);
        Assert.Same(image, Assert.Single(result));
        Assert.Equal(0, codec.GetDimensionsCalls);
        Assert.Equal(0, codec.ResizeCalls);
    }

    [Fact]
    public void Prepare_SmallImage_PassesThroughWithoutResize()
    {
        using var temp = new TempOverflow();
        var codec = new FakeCodec { Dimensions = (800, 600) };
        var pipeline = new ImagePipeline(Options(), codec, temp.Store);
        var image = new ImagePart("image/png", [4, 5, 6]);
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Same(image, Assert.Single(result));
        Assert.Equal(1, codec.GetDimensionsCalls);
        Assert.Equal(0, codec.ResizeCalls);
    }

    [Fact]
    public void Prepare_OversizedDimension_ResizesAndPreservesRef()
    {
        using var temp = new TempOverflow();
        var codec = new FakeCodec { Dimensions = (2000, 1000) };
        var options = Options();
        var pipeline = new ImagePipeline(options, codec, temp.Store);
        var image = new ImagePart("image/png", [4, 5, 6], "local://7.png");
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Equal(1, codec.ResizeCalls);
        var resized = Assert.Single(result);
        Assert.NotSame(image, resized);
        Assert.Equal("image/jpeg", resized.MimeType);
        Assert.Equal(new byte[] { 1, 2, 3 }, resized.Data);
        Assert.Equal("local://7.png", resized.Ref);
        Assert.Same(image, Assert.Single(images));
    }

    [Fact]
    public void Prepare_OversizedBytes_Resizes()
    {
        using var temp = new TempOverflow();
        var codec = new FakeCodec { Dimensions = (100, 100) };
        var options = Options();
        options.MaxBytes = 16;
        var pipeline = new ImagePipeline(options, codec, temp.Store);
        var image = new ImagePart("image/png", new byte[32]);
        IReadOnlyList<ImagePart> images = [image];

        var result = pipeline.Prepare(images, out var warning);

        Assert.Null(warning);
        Assert.Equal(1, codec.ResizeCalls);
        Assert.NotSame(image, Assert.Single(result));
    }

    [Fact]
    public void PlanEviction_10Images_Max4_Step025_EvictsOldest7_KeepsNewest3()
    {
        using var temp = new TempOverflow();
        var options = Options();
        options.EvictionStep = 0.25;
        var pipeline = new ImagePipeline(options, new FakeCodec(), temp.Store);
        var messages = Enumerable.Range(0, 10)
            .Select(i => new ChatMessage(
                $"m{i}",
                ChatRole.User,
                [new TextPart("img"), new ImagePart("image/png", [1], $"local://{i}.png")]))
            .ToList();

        var evicted = pipeline.PlanEviction(messages, maxImages: 4);

        Assert.Equal(7, evicted.Count);
        Assert.Equal(Enumerable.Range(0, 7).Select(i => $"m{i}"), evicted.Select(e => e.MessageId));
        Assert.All(evicted, e => Assert.Equal(0, e.ImageIndex));
        Assert.Equal("local://0.png", evicted[0].Ref);
        Assert.Equal("local://6.png", evicted[6].Ref);
        Assert.DoesNotContain(evicted, e => e.MessageId is "m7" or "m8" or "m9");
    }

    [Fact]
    public void PlanEviction_WithinLimit_ReturnsEmpty()
    {
        using var temp = new TempOverflow();
        var pipeline = new ImagePipeline(Options(), new FakeCodec(), temp.Store);
        var messages = Enumerable.Range(0, 2)
            .Select(i => new ChatMessage($"m{i}", ChatRole.User, [new ImagePart("image/png", [1])]))
            .ToList();

        var evicted = pipeline.PlanEviction(messages, maxImages: 4);

        Assert.Empty(evicted);
    }

    [Fact]
    public void PlanEviction_ToolResultImages_UsePerMessageOrdinals()
    {
        using var temp = new TempOverflow();
        var pipeline = new ImagePipeline(Options(), new FakeCodec(), temp.Store);
        var toolMessage = new ChatMessage(
            "t1",
            ChatRole.Tool,
            [
                new ToolResultPart(
                    "c1",
                    "output",
                    Images:
                    [
                        new ImagePart("image/png", [1], "local://a.png"),
                        new ImagePart("image/png", [2], "local://b.png"),
                        new ImagePart("image/png", [3], "local://c.png"),
                    ]),
            ]);

        // maxImages=2, step=0.25 => keep = 2 - ceil(0.5) = 1, evict the 2 oldest.
        var evicted = pipeline.PlanEviction([toolMessage], maxImages: 2);

        Assert.Equal(2, evicted.Count);
        Assert.Equal("t1", evicted[0].MessageId);
        Assert.Equal(0, evicted[0].ImageIndex);
        Assert.Equal("local://a.png", evicted[0].Ref);
        Assert.Equal(1, evicted[1].ImageIndex);
        Assert.Equal("local://b.png", evicted[1].Ref);
    }
}
