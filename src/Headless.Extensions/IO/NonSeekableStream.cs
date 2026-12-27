// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.IO;

/// <summary>
/// A <see cref="Stream"/> decorator that wraps an inner <paramref name="stream"/> and reports it as non-seekable,
/// forcing consumers down sequential read/write paths. Reading, writing, flushing, and closing are forwarded to the
/// inner stream, while all seek-related members (<see cref="Seek"/>, <see cref="SetLength"/>, <see cref="Length"/>,
/// and the <see cref="Position"/> setter) are unsupported.
/// </summary>
/// <param name="stream">The inner stream that read, write, flush, and close operations are delegated to.</param>
/// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is <see langword="null"/>.</exception>
#pragma warning disable CA1065 // Do not raise exceptions in property getters
public sealed class NonSeekableStream(Stream stream) : Stream, IHasIsDisposed
{
    private readonly Stream _stream = Argument.IsNotNull(stream);

    /// <summary>Gets a value indicating whether this stream has been disposed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Gets a value indicating whether the inner stream supports reading.</summary>
    public override bool CanRead => _stream.CanRead;

    /// <summary>Gets a value indicating whether this stream supports seeking. Always <see langword="false"/>.</summary>
    public override bool CanSeek => false;

    /// <summary>Gets a value indicating whether the inner stream supports writing.</summary>
    public override bool CanWrite => _stream.CanWrite;

    /// <summary>Gets a value indicating whether the inner stream can time out.</summary>
    public override bool CanTimeout => _stream.CanTimeout;

    /// <summary>Gets or sets the read timeout (in milliseconds) of the inner stream.</summary>
    public override int ReadTimeout
    {
        get => _stream.ReadTimeout;
        set => _stream.ReadTimeout = value;
    }

    /// <summary>Gets or sets the write timeout (in milliseconds) of the inner stream.</summary>
    public override int WriteTimeout
    {
        get => _stream.WriteTimeout;
        set => _stream.WriteTimeout = value;
    }

    /// <summary>This member is not supported because the stream is non-seekable.</summary>
    /// <exception cref="ObjectDisposedException">Thrown when this stream has been disposed.</exception>
    /// <exception cref="NotSupportedException">Thrown when this stream has not been disposed (seeking is never supported).</exception>
    public override long Length => throw _ThrowDisposedOrNotSupported();

    /// <summary>This member is not supported because the stream is non-seekable.</summary>
    /// <exception cref="ObjectDisposedException">Thrown when this stream has been disposed.</exception>
    /// <exception cref="NotSupportedException">Thrown when this stream has not been disposed (seeking is never supported).</exception>
    public override long Position
    {
        get => throw _ThrowDisposedOrNotSupported();
        set => throw _ThrowDisposedOrNotSupported();
    }

    /// <summary>Flushes any buffered data of the inner stream to its backing store.</summary>
    public override void Flush()
    {
        _stream.Flush();
    }

    /// <summary>Asynchronously flushes any buffered data of the inner stream to its backing store.</summary>
    /// <param name="cancellationToken">A token to observe while waiting for the flush to complete.</param>
    /// <returns>A task that represents the asynchronous flush operation.</returns>
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return _stream.FlushAsync(cancellationToken);
    }

    /// <summary>Reads a sequence of bytes from the inner stream into <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The buffer into which the data is read.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin storing data.</param>
    /// <param name="count">The maximum number of bytes to read.</param>
    /// <returns>The number of bytes read, or <c>0</c> at the end of the stream.</returns>
    public override int Read(byte[] buffer, int offset, int count)
    {
        return _stream.Read(buffer, offset, count);
    }

    /// <summary>Reads a sequence of bytes from the inner stream into <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The region of memory into which the data is read.</param>
    /// <returns>The number of bytes read, or <c>0</c> at the end of the stream.</returns>
    public override int Read(Span<byte> buffer)
    {
        return _stream.Read(buffer);
    }

    /// <summary>Asynchronously reads a sequence of bytes from the inner stream into <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The buffer into which the data is read.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin storing data.</param>
    /// <param name="count">The maximum number of bytes to read.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the read to complete.</param>
    /// <returns>A task whose result is the number of bytes read, or <c>0</c> at the end of the stream.</returns>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return _stream.ReadAsync(buffer, offset, count, cancellationToken);
    }

    /// <summary>Asynchronously reads a sequence of bytes from the inner stream into <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The region of memory into which the data is read.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the read to complete.</param>
    /// <returns>A task whose result is the number of bytes read, or <c>0</c> at the end of the stream.</returns>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return _stream.ReadAsync(buffer, cancellationToken);
    }

    /// <summary>Begins an asynchronous read operation on the inner stream.</summary>
    /// <param name="buffer">The buffer into which the data is read.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin storing data.</param>
    /// <param name="count">The maximum number of bytes to read.</param>
    /// <param name="callback">An optional callback invoked when the read completes.</param>
    /// <param name="state">A user-provided object that distinguishes this request from others.</param>
    /// <returns>An <see cref="IAsyncResult"/> representing the asynchronous read.</returns>
    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
    {
        return _stream.BeginRead(buffer, offset, count, callback, state);
    }

    /// <summary>Ends an asynchronous read operation on the inner stream.</summary>
    /// <param name="asyncResult">The reference to the pending asynchronous request to finish.</param>
    /// <returns>The number of bytes read, or <c>0</c> at the end of the stream.</returns>
    public override int EndRead(IAsyncResult asyncResult)
    {
        return _stream.EndRead(asyncResult);
    }

    /// <summary>Writes a sequence of bytes from <paramref name="buffer"/> to the inner stream.</summary>
    /// <param name="buffer">The buffer containing the data to write.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin copying bytes.</param>
    /// <param name="count">The number of bytes to write.</param>
    public override void Write(byte[] buffer, int offset, int count)
    {
        _stream.Write(buffer, offset, count);
    }

    /// <summary>Writes a sequence of bytes from <paramref name="buffer"/> to the inner stream.</summary>
    /// <param name="buffer">The region of memory containing the data to write.</param>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _stream.Write(buffer);
    }

    /// <summary>Asynchronously writes a sequence of bytes from <paramref name="buffer"/> to the inner stream.</summary>
    /// <param name="buffer">The buffer containing the data to write.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin copying bytes.</param>
    /// <param name="count">The number of bytes to write.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the write to complete.</param>
    /// <returns>A task that represents the asynchronous write operation.</returns>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return _stream.WriteAsync(buffer, offset, count, cancellationToken);
    }

    /// <summary>Asynchronously writes a sequence of bytes from <paramref name="buffer"/> to the inner stream.</summary>
    /// <param name="buffer">The region of memory containing the data to write.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the write to complete.</param>
    /// <returns>A task that represents the asynchronous write operation.</returns>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return _stream.WriteAsync(buffer, cancellationToken);
    }

    /// <summary>Begins an asynchronous write operation on the inner stream.</summary>
    /// <param name="buffer">The buffer containing the data to write.</param>
    /// <param name="offset">The zero-based offset in <paramref name="buffer"/> at which to begin copying bytes.</param>
    /// <param name="count">The number of bytes to write.</param>
    /// <param name="callback">An optional callback invoked when the write completes.</param>
    /// <param name="state">A user-provided object that distinguishes this request from others.</param>
    /// <returns>An <see cref="IAsyncResult"/> representing the asynchronous write.</returns>
    public override IAsyncResult BeginWrite(
        byte[] buffer,
        int offset,
        int count,
        AsyncCallback? callback,
        object? state
    )
    {
        return _stream.BeginWrite(buffer, offset, count, callback, state);
    }

    /// <summary>Ends an asynchronous write operation on the inner stream.</summary>
    /// <param name="asyncResult">The reference to the pending asynchronous request to finish.</param>
    public override void EndWrite(IAsyncResult asyncResult)
    {
        _stream.EndWrite(asyncResult);
    }

    // No Close() override: the base Stream.Close() routes to Dispose() -> Dispose(true), which disposes the inner
    // stream exactly once. Forwarding to _stream.Close() here as well would dispose the inner stream twice.

    /// <summary>
    /// Releases the resources used by the stream. On first disposal, marks the stream as disposed and disposes the
    /// inner stream; subsequent calls are no-ops.
    /// </summary>
    /// <param name="disposing">
    /// <see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release only
    /// unmanaged resources.
    /// </param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            IsDisposed = true;
            _stream.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Asynchronously releases the resources used by the stream. On first disposal, marks the stream as disposed and
    /// asynchronously disposes the inner stream; subsequent calls are no-ops.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> that represents the asynchronous dispose operation.</returns>
    public override async ValueTask DisposeAsync()
    {
        if (!IsDisposed)
        {
            IsDisposed = true;
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    #region Not Supported

    /// <summary>This member is not supported because the stream is non-seekable.</summary>
    /// <param name="offset">Unused.</param>
    /// <param name="origin">Unused.</param>
    /// <returns>This method never returns; it always throws.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when this stream has been disposed.</exception>
    /// <exception cref="NotSupportedException">Thrown when this stream has not been disposed (seeking is never supported).</exception>
    public override long Seek(long offset, SeekOrigin origin)
    {
        throw _ThrowDisposedOrNotSupported();
    }

    /// <summary>This member is not supported because the stream is non-seekable.</summary>
    /// <param name="value">Unused.</param>
    /// <exception cref="ObjectDisposedException">Thrown when this stream has been disposed.</exception>
    /// <exception cref="NotSupportedException">Thrown when this stream has not been disposed (changing the length is never supported).</exception>
    public override void SetLength(long value)
    {
        throw _ThrowDisposedOrNotSupported();
    }

    [DoesNotReturn]
    private Exception _ThrowDisposedOrNotSupported()
    {
        Ensure.NotDisposed(IsDisposed, this);

        throw new NotSupportedException();
    }

    #endregion
}
