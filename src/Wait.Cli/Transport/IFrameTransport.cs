namespace Wait.Cli.Transport;

/// <summary>
/// Minimal framing surface used by <see cref="JsonRpcPeer"/>: outbound serialized UTF-8 NDJSON
/// frames plus inbound UTF-8 lines. Abstracted so the peer can be unit tested over an in-memory
/// implementation without pipes or a writer loop.
/// </summary>
public interface IFrameTransport
{
    /// <summary>Completes when the writer loop stops; non-null for a transport/write failure.</summary>
    Task<Exception?> Faulted { get; }

    /// <summary>Enqueues an owned serialized frame (UTF-8 JSON plus a trailing <c>\n</c>).</summary>
    ValueTask SendUtf8FrameAsync(PooledByteBufferWriter frame, CancellationToken ct = default);

    /// <summary>Streams inbound UTF-8 lines as raw bytes until EOF or cancellation.</summary>
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadUtf8LinesAsync(CancellationToken ct = default);
}
