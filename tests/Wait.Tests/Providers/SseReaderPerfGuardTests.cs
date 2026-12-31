using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Providers;

public sealed class SseReaderPerfGuardTests
{
    [Fact]
    public async Task ReadEvents_DataUtf8_IsParsedWithoutStringRoundTrip()
    {
        const int eventCount = 100;
        var payload = new string('x', 2000);
        var builder = new StringBuilder();
        for (var i = 0; i < eventCount; i++)
        {
            builder.Append("data: {\"v\":\"").Append(payload).Append("\"}\n\n");
        }

        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(builder.ToString())));
        long total = 0;
        var count = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            total += ev.DataUtf8.Length;
            count++;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(eventCount, count);
        Assert.True(total > 200_000);
        // Old reader materialized an UTF-16 string per event (~400 KB here) plus record allocations;
        // the byte path allocates only the stable UTF-8 payload copy plus buffering slack.
        Assert.True(
            allocated <= total + 64 * 1024,
            $"SseReader allocated {allocated} bytes for {total} payload bytes.");

        // Consumers parse the UTF-8 memory directly with JsonDocument.
        var parser = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes(builder.ToString())));
        await foreach (var ev in parser.ReadEventsAsync())
        {
            using var doc = JsonDocument.Parse(ev.DataUtf8);
            Assert.Equal(payload.Length, doc.RootElement.GetProperty("v").GetString()!.Length);
        }
    }

    [Fact]
    public async Task ReadEvents_DataProperty_RemainsCompatibleAndEventIsValueType()
    {
        Assert.True(typeof(SseEvent).IsValueType);

        var reader = new SseReader(new MemoryStream(Encoding.UTF8.GetBytes("event: delta\ndata: {\"a\":1}\n\ndata:\n\n")));
        var events = new List<SseEvent>();
        await foreach (var ev in reader.ReadEventsAsync())
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("delta", events[0].Event);
        Assert.Equal("{\"a\":1}", events[0].Data);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(events[0].DataUtf8.Span));
        Assert.Equal(string.Empty, events[1].Data);
    }
}
