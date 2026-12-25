// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Headless.Tus.Models;

/// <summary>
/// An upload's content that keeps reading after the blob's metadata changed. The SDK resumes a dropped download only
/// while the blob has the ETag the download started with, and a metadata write, such as a claim's renewal or a new
/// removal deadline, changes the ETag and not the content. So when the SDK gives up on the ETag, this stream downloads
/// the rest itself.
/// </summary>
internal sealed class TusAzureContentStream : Stream
{
    /// <summary>How many downloads in a row may fail without bringing a byte before the read fails.</summary>
    private const int _MaxFruitlessReopenings = 3;

    private readonly BlobClient _blobClient;
    private readonly string _fileId;
    private readonly long _length;
    private readonly long _blobLength;
    private Stream _content;
    private long _position;
    private int _fruitlessReopenings;

    private TusAzureContentStream(BlobClient blobClient, string fileId, BlobDownloadStreamingResult download)
    {
        _blobClient = blobClient;
        _fileId = fileId;
        _content = download.Content;
        _length = download.Details.ContentLength;
        _blobLength = _GetBlobLength(download.Details);
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <summary>Starts reading the blob, or the part of it <paramref name="options"/> asks for.</summary>
    public static async Task<Stream> OpenAsync(
        BlobClient blobClient,
        string fileId,
        BlobDownloadOptions? options,
        CancellationToken cancellationToken
    )
    {
        var response = await blobClient.DownloadStreamingAsync(options, cancellationToken).ConfigureAwait(false);

        return new TusAzureContentStream(blobClient, fileId, response.Value);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_position < _length)
        {
            try
            {
                return _Advance(await _content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
            }
            catch (RequestFailedException e) when (_CanReopen(e))
            {
                var response = await _blobClient
                    .DownloadStreamingAsync(_Rest(), cancellationToken)
                    .ConfigureAwait(false);

                await _content.DisposeAsync().ConfigureAwait(false);
                _Continue(response.Value, e);
            }
        }

        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(Span<byte> buffer)
    {
        while (_position < _length)
        {
            try
            {
                return _Advance(_content.Read(buffer));
            }
            catch (RequestFailedException e) when (_CanReopen(e))
            {
                var response = _blobClient.DownloadStreaming(_Rest());

                _content.Dispose();
                _Continue(response.Value, e);
            }
        }

        return 0;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override async ValueTask DisposeAsync()
    {
        await _content.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _content.Dispose();
        }

        base.Dispose(disposing);
    }

    private int _Advance(int read)
    {
        if (read > 0)
        {
            _position += read;
            _fruitlessReopenings = 0;
        }

        return read;
    }

    private bool _CanReopen(RequestFailedException exception)
    {
        return exception.Status == 412 && _fruitlessReopenings++ < _MaxFruitlessReopenings;
    }

    private BlobDownloadOptions _Rest()
    {
        return new BlobDownloadOptions { Range = new HttpRange(_position, _length - _position) };
    }

    /// <summary>Goes on with <paramref name="download"/>, unless the blob is not the one the read started on.</summary>
    /// <exception cref="IOException">The blob's length changed, so its content did too.</exception>
    private void _Continue(BlobDownloadStreamingResult download, RequestFailedException cause)
    {
        _content = download.Content;

        if (_GetBlobLength(download.Details) != _blobLength)
        {
            throw new IOException($"The content of upload '{_fileId}' changed while it was being read.", cause);
        }
    }

    /// <summary>The length of the whole blob, which a ranged response reports beside the range.</summary>
    private static long _GetBlobLength(BlobDownloadDetails details)
    {
        return ContentRangeHeaderValue.TryParse(details.ContentRange, out var range) && range.Length is { } length
            ? length
            : details.ContentLength;
    }
}
