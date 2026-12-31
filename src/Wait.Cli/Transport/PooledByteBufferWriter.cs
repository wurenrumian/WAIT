using System.Buffers;

namespace Wait.Cli.Transport;

/// <summary>
/// <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/>. Disposing returns the
/// rented array; ownership can be handed to <see cref="NdjsonTransport.SendUtf8FrameAsync"/>.
/// </summary>
public sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private const int MinimumCapacity = 256;

    private byte[]? _rented;
    private int _written;

    public PooledByteBufferWriter(int initialCapacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);

        _rented = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, MinimumCapacity));
    }

    public int WrittenCount => _written;

    public ReadOnlyMemory<byte> WrittenMemory => _rented is { } buffer ? buffer.AsMemory(0, _written) : default;

    public ReadOnlySpan<byte> WrittenSpan => _rented is { } buffer ? buffer.AsSpan(0, _written) : default;

    public void Advance(int count)
    {
        var buffer = _rented ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        if ((uint)count > (uint)(buffer.Length - _written))
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _rented!.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _rented!.AsSpan(_written);
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _rented![_written++] = value;
    }

    public void Clear() => _written = 0;

    private void EnsureCapacity(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

        if (sizeHint == 0)
        {
            sizeHint = 1;
        }

        var buffer = _rented ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        if (buffer.Length - _written >= sizeHint)
        {
            return;
        }

        var required = Math.Max((long)_written + sizeHint, (long)buffer.Length * 2);
        if (required > Array.MaxLength)
        {
            throw new InvalidOperationException($"Buffer size exceeds the maximum array length ({Array.MaxLength} bytes).");
        }

        var next = ArrayPool<byte>.Shared.Rent((int)required);
        buffer.AsSpan(0, _written).CopyTo(next);
        ArrayPool<byte>.Shared.Return(buffer);
        _rented = next;
    }

    public void Dispose()
    {
        var rented = _rented;
        if (rented is null)
        {
            return;
        }

        _rented = null;
        _written = 0;
        ArrayPool<byte>.Shared.Return(rented);
    }
}
