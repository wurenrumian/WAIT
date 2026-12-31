using System.Globalization;
using System.Text.Json;

namespace Wait.Cli.Cli;

public static class MemoryCommand
{
    public static int Run(TextWriter output) => Run(output, json: false);

    public static int Run(TextWriter output, bool json = false)
    {
        var snapshot = ProcessMemorySnapshot.Capture();

        if (json)
        {
            var dto = new MemoryInfoDto
            {
                Pid = snapshot.Pid,
                WorkingSetMb = Math.Round(snapshot.WorkingSetMb, 2),
                PrivateBytesMb = Math.Round(snapshot.PrivateBytesMb, 2),
                ManagedHeapMb = Math.Round(snapshot.ManagedHeapMb, 2),
                GcCommittedMb = Math.Round(snapshot.GcCommittedMb, 2),
                GcGen0 = snapshot.GcGen0,
                GcGen1 = snapshot.GcGen1,
                GcGen2 = snapshot.GcGen2,
            };
            output.WriteLine(JsonSerializer.Serialize(dto, CliJsonContext.Compact.MemoryInfoDto));
            return 0;
        }

        output.WriteLine($"pid: {snapshot.Pid}");
        output.WriteLine($"working_set_mb: {snapshot.WorkingSetMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"private_bytes_mb: {snapshot.PrivateBytesMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"managed_heap_mb: {snapshot.ManagedHeapMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"gc_committed_mb: {snapshot.GcCommittedMb.ToString("F2", CultureInfo.InvariantCulture)}");
        output.WriteLine($"gc_gen0_1_2: {snapshot.GcGen0}/{snapshot.GcGen1}/{snapshot.GcGen2}");
        return 0;
    }
}
