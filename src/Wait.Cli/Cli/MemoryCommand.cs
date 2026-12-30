using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wait.Cli.Config;

namespace Wait.Cli.Cli;

public sealed class MemoryInfoDto
{
    [JsonPropertyName("pid")] public int Pid { get; init; }
    [JsonPropertyName("working_set_mb")] public double WorkingSetMb { get; init; }
    [JsonPropertyName("private_bytes_mb")] public double PrivateBytesMb { get; init; }
    [JsonPropertyName("managed_heap_mb")] public double ManagedHeapMb { get; init; }
    [JsonPropertyName("gc_committed_mb")] public double GcCommittedMb { get; init; }
    [JsonPropertyName("gc_gen0")] public int GcGen0 { get; init; }
    [JsonPropertyName("gc_gen1")] public int GcGen1 { get; init; }
    [JsonPropertyName("gc_gen2")] public int GcGen2 { get; init; }

    [JsonPropertyName("jint_heap_mb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? JintHeapMb { get; init; }
}

public static class MemoryCommand
{
    public static int Run(TextWriter output) => Run(output, json: false);

    public static int Run(TextWriter output, bool json = false)
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();

        var wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        var privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
        var managedMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        var gcInfo = GC.GetGCMemoryInfo();
        var committedMb = gcInfo.TotalCommittedBytes / (1024.0 * 1024.0);

        if (json)
        {
            var dto = new MemoryInfoDto
            {
                Pid = proc.Id,
                WorkingSetMb = Math.Round(wsMb, 2),
                PrivateBytesMb = Math.Round(privateMb, 2),
                ManagedHeapMb = Math.Round(managedMb, 2),
                GcCommittedMb = Math.Round(committedMb, 2),
                GcGen0 = GC.CollectionCount(0),
                GcGen1 = GC.CollectionCount(1),
                GcGen2 = GC.CollectionCount(2),
                JintHeapMb = null,
            };
            output.WriteLine(JsonSerializer.Serialize(dto, WaitJsonContext.Compact.MemoryInfoDto));
            return 0;
        }

        output.WriteLine($"pid: {proc.Id}");
        output.WriteLine($"working_set_mb: {wsMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"private_bytes_mb: {privateMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"managed_heap_mb: {managedMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"gc_committed_mb: {committedMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"gc_gen0_1_2: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        return 0;
    }
}
