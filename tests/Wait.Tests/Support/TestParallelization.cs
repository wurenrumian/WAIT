using Xunit;

// Cap parallel collections below the core count: the suite mixes synchronous CPU tests with
// pipe/timer-driven integration tests, and letting all cores run tests starves thread-pool
// continuations (10s harness timeouts start firing).
[assembly: CollectionBehavior(MaxParallelThreads = 8)]

namespace Wait.Tests.Support
{
    // Tests that assert tight wall-clock bounds, spawn real processes, or mutate process-global state
    // (environment variables, current culture) run one at a time in this collection; every other
    // collection runs in parallel (GUID-isolated temp dirs, ephemeral ports).
    [CollectionDefinition(TimingSensitiveDefinition.Name, DisableParallelization = true)]
    public sealed class TimingSensitiveDefinition
    {
        public const string Name = "TimingSensitive";
    }
}
