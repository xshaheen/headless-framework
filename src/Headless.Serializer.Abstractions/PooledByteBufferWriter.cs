// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;

namespace Headless.Serializer;

/// <summary>
/// An <see cref="IBufferWriter{T}"/> backed by an <see cref="ArrayPool{T}"/> rental. Used by
/// <see cref="SerializerExtensions"/> to bridge the buffer-first <see cref="ISerializer"/> contract to the
/// <c>byte[]</c> / <see langword="string"/> / <see cref="Stream"/> convenience adapters without paying for a
/// <see cref="MemoryStream"/> plus its <c>ToArray()</c> copy, and available to consumers that want to serialize
/// into a pooled buffer and read the result via <see cref="WrittenSpan"/> / <see cref="WrittenMemory"/> with no
/// intermediate array. Always use inside a <see langword="using"/> block so the rented array returns to the pool; the written
/// span/memory is only valid until the next write or <see cref="Dispose"/>.
/// </summary>
/// <remarks>
/// The written portion of the rental is zeroed before it returns to the shared pool (on <see cref="Dispose"/> and on
/// growth), so serialized payloads — which may hold tokens or PII — do not linger in pool memory for the next renter
/// to over-read. <see cref="Advance"/> validates <c>count</c> against the granted span (matching
/// <see cref="System.Buffers.ArrayBufferWriter{T}"/>) and throws <see cref="InvalidOperationException"/> on
/// over-advance instead of silently corrupting the write index. Accessing the buffer after <see cref="Dispose"/>
/// throws <see cref="ObjectDisposedException"/>; calling <see cref="Dispose"/> more than once is a no-op.
/// </remarks>
[PublicAPI]
public sealed class PooledByteBufferWriter(int initialCapacity = PooledByteBufferWriter._DefaultInitialBufferSize)
    : IBufferWriter<byte>,
        IDisposable
{
    private const int _DefaultInitialBufferSize = 256;

    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, _DefaultInitialBufferSize));
    private int _index;

    // This package references nothing, so its two guards are written out instead of taken from Headless.Checks.
    private byte[] RentedBuffer => _buffer ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));

    /// <summary>The bytes written so far. Valid only until the next write or <see cref="Dispose"/>.</summary>
    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    public ReadOnlySpan<byte> WrittenSpan => RentedBuffer.AsSpan(0, _index);

    /// <summary>
    /// The bytes written so far, as memory backed by the pooled rental. Valid only until the next write or
    /// <see cref="Dispose"/> — do not retain it past the <see langword="using"/> scope.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    public ReadOnlyMemory<byte> WrittenMemory => RentedBuffer.AsMemory(0, _index);

    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="count"/> is negative or exceeds the granted buffer.</exception>
    public void Advance(int count)
    {
        // Validate the IBufferWriter contract in one predicted-not-taken branch: the unsigned comparison rejects a
        // negative count and any advance past what GetSpan/GetMemory granted (matching ArrayBufferWriter<T>). Without
        // it, over-advancing silently corrupts _index and only surfaces later at WrittenSpan/WrittenMemory.
        if ((uint)count > (uint)(RentedBuffer.Length - _index))
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _index += count;
    }

    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeHint"/> is negative.</exception>
    /// <exception cref="OutOfMemoryException">The requested capacity exceeds <see cref="Array.MaxLength"/>.</exception>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        return _EnsureCapacity(sizeHint).AsMemory(_index);
    }

    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeHint"/> is negative.</exception>
    /// <exception cref="OutOfMemoryException">The requested capacity exceeds <see cref="Array.MaxLength"/>.</exception>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        return _EnsureCapacity(sizeHint).AsSpan(_index);
    }

    public void Dispose()
    {
        var toReturn = _buffer;

        if (toReturn is null)
        {
            return;
        }

        var written = _index;
        _buffer = null;
        _index = 0;

        // Zero the serialized payload (possibly tokens/PII) before the rental rejoins the shared pool so a later
        // renter cannot over-read residual bytes. Clears only the written span, like STJ's PooledByteBufferWriter.
        toReturn.AsSpan(0, written).Clear();
        ArrayPool<byte>.Shared.Return(toReturn);
    }

    private byte[] _EnsureCapacity(int sizeHint)
    {
        var buffer = RentedBuffer;

        if (sizeHint < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeHint), sizeHint, "The size hint must not be negative.");
        }

        if (sizeHint == 0)
        {
            sizeHint = 1;
        }

        if (sizeHint <= buffer.Length - _index)
        {
            return buffer;
        }

        var required = (long)_index + sizeHint;

        if (required > Array.MaxLength)
        {
#pragma warning disable CA2201, MA0012 // Matches ArrayBufferWriter<T> contract when requested capacity exceeds Array.MaxLength
            throw new OutOfMemoryException(
                $"Cannot allocate a buffer of size {required.ToString(CultureInfo.InvariantCulture)}."
            );
#pragma warning restore CA2201, MA0012
        }

        // Grow geometrically (at least double) to amortize repeated small writes, honoring a large sizeHint
        // without overflowing 32-bit arithmetic or exceeding Array.MaxLength.
        var newSize = (int)Math.Min(Array.MaxLength, Math.Max((long)buffer.Length * 2, required));
        var newBuffer = ArrayPool<byte>.Shared.Rent(newSize);

        Array.Copy(buffer, newBuffer, _index);
        // Zero the copied-out payload before the old rental rejoins the shared pool (same rationale as Dispose).
        buffer.AsSpan(0, _index).Clear();
        ArrayPool<byte>.Shared.Return(buffer);
        _buffer = newBuffer;

        return newBuffer;
    }
}
