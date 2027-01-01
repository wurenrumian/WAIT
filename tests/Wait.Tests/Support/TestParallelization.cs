using Xunit;

// Tests that assert tight wall-clock bounds, spawn real processes, or mutate process-global state
// (environment variables, current culture) run one at a time in this collection; every other
// collection runs in parallel (GUID-isolated temp dirs, ephemeral ports).
[CollectionDefinition(TimingSensitiveCollection.Name, DisableParallelization = true)]
public sealed class TimingSensitiveCollection
{
    public const string Name = "TimingSensitive";
}
