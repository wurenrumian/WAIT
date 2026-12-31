using Xunit;

// Timing-sensitive integration tests (process timeouts, gateway probes, MCP stdio) share CPU with
// the rest of the suite; run collections sequentially so wall-clock assertions are deterministic.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
