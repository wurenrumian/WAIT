using System.Diagnostics;

namespace Wait.Cli.Cli;

public static class MemoryCommand
{
    public static int Run(TextWriter output)
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();

        var wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        var privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
        var managedMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
        var gcInfo = GC.GetGCMemoryInfo();

        output.WriteLine($"pid: {proc.Id}");
        output.WriteLine($"working_set_mb: {wsMb:F2}");
        output.WriteLine($"private_bytes_mb: {privateMb:F2}");
        output.WriteLine($"managed_heap_mb: {managedMb:F2}");
        output.WriteLine($"gc_committed_mb: {gcInfo.TotalCommittedBytes / (1024.0 * 1024.0):F2}");
        output.WriteLine($"gc_gen0_1_2: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        return 0;
    }
}
