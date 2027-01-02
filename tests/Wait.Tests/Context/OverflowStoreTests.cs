using Wait.Cli.Context;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Context;

public sealed class OverflowStoreTests
{
    [Fact]
    public void Write_WhenTargetIndexHasNonLogDirectory_ThrowsInsteadOfLooping()
    {
        using var temp = new TempDirectory("w8-overflow-");
        var logs = temp.Combine("logs");
        var store = new OverflowStore(logs);
        Directory.CreateDirectory(store.PathFor(0));

        var ex = Assert.Throws<IOException>(() => store.Write("payload"));

        Assert.Contains("overflow log", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task Write_ConcurrentStores_NeverOverwriteExistingLogs()
    {
        using var temp = new TempDirectory("w8-overflow-");
        var logs = temp.Combine("logs");
        var stores = Enumerable.Range(0, 4).Select(_ => new OverflowStore(logs)).ToArray();
        var writes = Enumerable.Range(0, 12)
            .Select(i => Task.Run(() => (Uri: stores[i % stores.Length].Write($"payload-{i}"), Index: i)))
            .ToArray();

        var results = await Task.WhenAll(writes);

        Assert.Equal(12, results.Select(r => r.Uri).Distinct(StringComparer.Ordinal).Count());
        foreach (var (uri, index) in results)
        {
            var probe = new OverflowStore(logs);
            Assert.True(probe.TryRead(uri, out var content));
            Assert.Equal($"payload-{index}", content);
        }
    }
}
