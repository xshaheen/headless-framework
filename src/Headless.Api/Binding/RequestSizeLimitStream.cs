// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.IO;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// A request body bounded by <see cref="SizeLimitedReadStream"/> that fails past its limit as a server does, with a 413
/// <see cref="BadHttpRequestException"/>, which model binding and the exception handler answer as such.
/// </summary>
internal sealed class RequestSizeLimitStream(Stream body, long limit) : Stream
{
    private readonly SizeLimitedReadStream _body = new(body, limit, leaveOpen: true);

    public override bool CanRead => _body.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public static BadHttpRequestException TooLarge(long limit, Exception? innerException = null)
    {
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Request body too large. The max request body size is {limit} bytes."
        );

        return innerException is null
            ? new BadHttpRequestException(message, StatusCodes.Status413PayloadTooLarge)
            : new BadHttpRequestException(message, StatusCodes.Status413PayloadTooLarge, innerException);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return _body.Read(buffer);
        }
        catch (StreamSizeLimitExceededException e)
        {
            throw TooLarge(_body.MaximumBytes, e);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamSizeLimitExceededException e)
        {
            throw TooLarge(_body.MaximumBytes, e);
        }
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _body.Dispose();
        }

        base.Dispose(disposing);
    }
}
