// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Web;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.Util;
using Headless.Checks;
using Headless.IO;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Blobs.S3;

/// <summary>
/// <see cref="IBlobStorage"/> implementation backed by Amazon S3 (or any S3-compatible endpoint).
/// Also implements <see cref="IPresignedUrlBlobStorage"/> using AWS Signature Version 4 (SigV4) pre-signing.
/// </summary>
/// <remarks>
/// Container/bucket lifecycle (create/exists/delete) is intentionally <b>not</b> implemented here — it lives on the
/// separately-registered <see cref="IBlobContainerManager"/> capability (<see cref="S3BlobContainerManager"/>). This
/// type is reused as-is by the Cloudflare R2 provider, which cannot manage buckets; keeping bucket lifecycle off this
/// type is what lets R2 stay honestly capability-less. <see cref="UploadAsync"/> never auto-creates a missing bucket.
/// </remarks>
internal class S3BlobStorage(
    IAmazonS3 s3,
    IMimeTypeProvider mimeTypeProvider,
    TimeProvider timeProvider,
    IOptions<S3BlobStorageOptions> optionsAccessor,
    IBlobNamingNormalizer normalizer,
    ILogger<S3BlobStorage>? logger = null
) : IBlobStorage, IPresignedUrlBlobStorage, IStorageJsonOptionsSource
{
    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    private const string _MetaDataHeaderPrefix = "x-amz-meta-";
    private const int _MaxDeleteObjectsBatchSize = 1000;

    // The S3 minimum size of every part but the last, so a non-seekable upload's parts are exactly this size.
    private const int _NonSeekablePartSize = 5 * 1024 * 1024;

    // S3 refuses a single CopyObject whose source exceeds 5 GiB, and also caps one multipart part at 5 GiB.
    private const long _MaxSingleCopySize = 5L * 1024 * 1024 * 1024;
    private const long _MinCopyPartSize = 5L * 1024 * 1024;
    private const int _MaxCopyParts = 10_000;

    // Part copies run server side, so a few in flight shorten a large copy without moving bytes through this host.
    private const int _CopyPartParallelism = 4;

    private readonly S3BlobStorageOptions _options = optionsAccessor.Value;

    /// <summary>
    /// Source size above which <see cref="CopyAsync"/> and <see cref="MoveAsync"/> switch from one
    /// <c>CopyObject</c> to a multipart copy. Defaults to the S3 single-copy limit; tests lower it to reach the
    /// multipart branch without a 5 GiB object.
    /// </summary>
    internal long MultipartCopyThreshold { get; init; } = _MaxSingleCopySize;

    protected IBlobNamingNormalizer Normalizer => normalizer;

    /// <summary>
    /// Whether <see cref="DisposeAsync"/> disposes the injected <see cref="IAmazonS3"/> client. Defaults to
    /// <see langword="true"/> (owned by this store); set to <see langword="false"/> when a DI holder shares and
    /// disposes the client across the store and its readiness health check.
    /// </summary>
    internal bool OwnsClient { get; init; } = true;

    /// <summary>
    /// Whether the endpoint honours the ETag preconditions a multipart part copy (<c>x-amz-copy-source-if-match</c>)
    /// and a move's source delete (<c>If-Match</c>) send. Cloudflare R2 documents neither, so its registration
    /// turns them off rather than risk an endpoint that rejects the header failing every move.
    /// </summary>
    internal bool SupportsSourcePreconditions { get; init; } = true;
    private readonly ILogger _logger = logger ?? NullLogger<S3BlobStorage>.Instance;

    // S3 rejects PutObject against a missing bucket (NoSuchBucket) and this type never creates one — R2 reuse
    // depends on that (object-scoped tokens cannot create buckets).
    public bool RequiresContainerProvisioning => true;

    #region Upload

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(content);

        var (bucket, objectKey) = BlobLocationResolver.Resolve(location, normalizer);

        if (!content.CanSeek)
        {
            // S3 PutObject needs a seekable stream of known length, so non-seekable content streams through a
            // multipart upload over two pooled part buffers: a single PutObject when the content fits one part, and
            // S3-assembled parts otherwise, with no whole-content buffer in memory.
            await _UploadNonSeekableAsync(
                    bucket,
                    objectKey,
                    location,
                    content,
                    contentType,
                    metadata,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        content.Position = 0;

        if (content.Length > _NonSeekablePartSize)
        {
            await _UploadSeekableMultipartAsync(
                    bucket,
                    objectKey,
                    location,
                    content,
                    contentType,
                    metadata,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = objectKey,
            InputStream = content,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            // S3 serves the object with this Content-Type on every GET and presigned URL, so a caller's explicit
            // type must win over the key-extension guess (an extension-less key would otherwise serve octet-stream).
            ContentType = contentType ?? mimeTypeProvider.GetMimeType(location.Path),
            UseChunkEncoding = _options.UseChunkEncoding,
            CannedACL = _options.CannedAcl,
            DisablePayloadSigning = _options.DisablePayloadSigning,
        };

        if (!string.IsNullOrWhiteSpace(_options.CacheControl))
        {
            request.Headers.CacheControl = _options.CacheControl;
        }

        // Copy the caller's metadata + framework keys into the S3 request (the helper never mutates the caller's
        // dictionary); S3 needs the entries in its MetadataCollection, which prefixes keys with "x-amz-meta-".
        foreach (
            var pair in BlobStorageHelpers.BuildEffectiveMetadata(metadata, timeProvider.GetUtcNow(), location.Path)
        )
        {
            request.Metadata[pair.Key] = pair.Value;
        }

        var response = await s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);

        response.HttpStatusCode.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Uploads non-seekable content over a multipart upload: sequential parts are read into two pooled buffers that
    /// alternate, so the look-ahead read that decides which part is last never overwrites a part still waiting to be
    /// uploaded, and memory stays at two part buffers regardless of content size. A failure or cancellation at any
    /// point aborts the upload, so no incomplete object parts are left billed on the bucket.
    /// </summary>
    /// <remarks>
    /// S3 requires every part but the last to be at least 5 MiB, so <see cref="_NonSeekablePartSize" /> is exactly
    /// that minimum; part lengths are tracked separately because a pooled rental is rounded up to a power of two.
    /// </remarks>
    private async ValueTask _UploadNonSeekableAsync(
        string bucket,
        string objectKey,
        BlobLocation location,
        Stream content,
        string? contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        var bufferA = ArrayPool<byte>.Shared.Rent(_NonSeekablePartSize);
        var bufferB = ArrayPool<byte>.Shared.Rent(_NonSeekablePartSize);
        string? uploadId = null;

        try
        {
            var lengthA = await _FillBufferAsync(content, bufferA, cancellationToken).ConfigureAwait(false);
            var partNumber = 0;
            var partETags = new List<PartETag>();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Look ahead into the other buffer: buffer A still holds its part untouched.
                var lengthB = await _FillBufferAsync(content, bufferB, cancellationToken).ConfigureAwait(false);

                if (lengthB == 0)
                {
                    // The stream ended: buffer A holds the final part, or — before any upload began — the whole
                    // content, which a single PutObject carries without multipart's initiate and complete calls. An
                    // empty content uploads an empty object, like a seekable empty stream would.
                    if (uploadId is null)
                    {
                        await _PutObjectAsync(
                                bucket,
                                objectKey,
                                location,
                                bufferA.AsMemory(0, lengthA),
                                contentType,
                                metadata,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        return;
                    }

                    partETags.Add(
                        await _UploadPartAsync(
                                bucket,
                                objectKey,
                                uploadId,
                                ++partNumber,
                                bufferA.AsMemory(0, lengthA),
                                isLastPart: true,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );

                    break;
                }

                uploadId ??= await _InitiateMultipartAsync(
                        bucket,
                        objectKey,
                        location,
                        contentType,
                        metadata,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                partETags.Add(
                    await _UploadPartAsync(
                            bucket,
                            objectKey,
                            uploadId,
                            ++partNumber,
                            bufferA.AsMemory(0, lengthA),
                            isLastPart: false,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                );

                if (lengthB < _NonSeekablePartSize)
                {
                    // A short look-ahead is the final part: the stream ended inside buffer B. Compared against the
                    // part size, not the rental's length, because a pooled rental is longer than the part.
                    partETags.Add(
                        await _UploadPartAsync(
                                bucket,
                                objectKey,
                                uploadId,
                                ++partNumber,
                                bufferB.AsMemory(0, lengthB),
                                isLastPart: true,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );

                    break;
                }

                // Both buffers are full parts: continue with B as the pending part and A as the look-ahead.
                (bufferA, bufferB) = (bufferB, bufferA);
                lengthA = lengthB;
            }

            await _CompleteMultipartAsync(bucket, objectKey, uploadId!, partETags, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            if (uploadId is not null)
            {
                await _AbortMultipartAsync(bucket, objectKey, uploadId).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufferA);
            ArrayPool<byte>.Shared.Return(bufferB);
        }
    }

    /// <summary>
    /// Fills <paramref name="buffer" /> from <paramref name="content" /> until the part size is reached or the stream
    /// ends, returning how many bytes were read. A pooled rental is longer than the part size, so only the part-size
    /// prefix is ever filled.
    /// </summary>
    private static async ValueTask<int> _FillBufferAsync(
        Stream content,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        var total = 0;

        while (total < _NonSeekablePartSize)
        {
            var read = await content
                .ReadAsync(buffer.AsMemory(total, _NonSeekablePartSize - total), cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private async ValueTask _PutObjectAsync(
        string bucket,
        string objectKey,
        BlobLocation location,
        ReadOnlyMemory<byte> content,
        string? contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = objectKey,
            InputStream = new ReadOnlySequence<byte>(content).ToStream(),
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            ContentType = contentType ?? mimeTypeProvider.GetMimeType(location.Path),
            UseChunkEncoding = _options.UseChunkEncoding,
            CannedACL = _options.CannedAcl,
            DisablePayloadSigning = _options.DisablePayloadSigning,
        };

        if (!string.IsNullOrWhiteSpace(_options.CacheControl))
        {
            request.Headers.CacheControl = _options.CacheControl;
        }

        _AddMetadata(request.Metadata, metadata, location);

        var response = await s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);

        response.HttpStatusCode.EnsureSuccessStatusCode();
    }

    private async ValueTask<string> _InitiateMultipartAsync(
        string bucket,
        string objectKey,
        BlobLocation location,
        string? contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        var request = new InitiateMultipartUploadRequest
        {
            BucketName = bucket,
            Key = objectKey,
            ContentType = contentType ?? mimeTypeProvider.GetMimeType(location.Path),
            CannedACL = _options.CannedAcl,
        };

        if (!string.IsNullOrWhiteSpace(_options.CacheControl))
        {
            request.Headers.CacheControl = _options.CacheControl;
        }

        _AddMetadata(request.Metadata, metadata, location);

        var response = await s3.InitiateMultipartUploadAsync(request, cancellationToken).ConfigureAwait(false);

        response.HttpStatusCode.EnsureSuccessStatusCode();

        return response.UploadId
            ?? throw new InvalidOperationException("S3 initiated a multipart upload without returning an upload id.");
    }

    private async ValueTask _UploadSeekableMultipartAsync(
        string bucket,
        string objectKey,
        BlobLocation location,
        Stream content,
        string? contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        var ranges = ComputeCopyPartRanges(content.Length);
        var uploadId = await _InitiateMultipartAsync(
                bucket,
                objectKey,
                location,
                contentType,
                metadata,
                cancellationToken
            )
            .ConfigureAwait(false);

        try
        {
            var partETags = new List<PartETag>(ranges.Count);

            for (var i = 0; i < ranges.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (firstByte, lastByte) = ranges[i];
                var partSize = lastByte - firstByte + 1;
                var partNumber = i + 1;
                var isLastPart = i == ranges.Count - 1;

                await using var slice = new BoundedSeekableStream(content, firstByte, partSize);
                partETags.Add(
                    await _UploadPartStreamAsync(
                            bucket,
                            objectKey,
                            uploadId,
                            partNumber,
                            slice,
                            partSize,
                            isLastPart,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                );
            }

            await _CompleteMultipartAsync(bucket, objectKey, uploadId, partETags, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await _AbortMultipartAsync(bucket, objectKey, uploadId).ConfigureAwait(false);
            throw;
        }
    }

    private ValueTask<PartETag> _UploadPartAsync(
        string bucket,
        string objectKey,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> part,
        bool isLastPart,
        CancellationToken cancellationToken
    )
    {
        return _UploadPartStreamAsync(
            bucket,
            objectKey,
            uploadId,
            partNumber,
            new ReadOnlySequence<byte>(part).ToStream(),
            part.Length,
            isLastPart,
            cancellationToken
        );
    }

    private async ValueTask<PartETag> _UploadPartStreamAsync(
        string bucket,
        string objectKey,
        string uploadId,
        int partNumber,
        Stream inputStream,
        long partSize,
        bool isLastPart,
        CancellationToken cancellationToken
    )
    {
        var request = new UploadPartRequest
        {
            BucketName = bucket,
            Key = objectKey,
            UploadId = uploadId,
            PartNumber = partNumber,
            PartSize = partSize,
            IsLastPart = isLastPart,
            InputStream = inputStream,
            UseChunkEncoding = _options.UseChunkEncoding,
            DisablePayloadSigning = _options.DisablePayloadSigning,
        };

        var response = await s3.UploadPartAsync(request, cancellationToken).ConfigureAwait(false);

        response.HttpStatusCode.EnsureSuccessStatusCode();

        return new PartETag(partNumber, response.ETag!);
    }

    /// <summary>
    /// Exposes a fixed byte range of a seekable stream as an independent read-only stream so multipart uploads stream
    /// directly from the caller's source without copying each part into memory and without closing the underlying stream.
    /// </summary>
    private sealed class BoundedSeekableStream : Stream
    {
#pragma warning disable CA2213 // False positive: non-owning slice over the caller's stream; disposing it leaves the caller's stream open.
        private readonly Stream _inner;
#pragma warning restore CA2213
        private readonly long _offset;
        private readonly long _length;
        private long _position;

        public BoundedSeekableStream(Stream inner, long offset, long length)
        {
            _inner = inner;
            _offset = offset;
            _length = length;
            _inner.Position = offset;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                Argument.IsPositiveOrZero(value);
                Argument.IsLessThanOrEqualTo(value, _length);
                _position = value;
                _inner.Position = _offset + value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _length - _position;

            if (remaining <= 0 || count <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(count, remaining);
            var read = _inner.Read(buffer, offset, toRead);
            _position += read;

            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var remaining = _length - _position;

            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            var slice = buffer.Length > remaining ? buffer[..(int)remaining] : buffer;
            var read = _inner.Read(slice);
            _position += read;

            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var remaining = _length - _position;

            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            var slice = buffer.Length > remaining ? buffer[..(int)remaining] : buffer;
            var read = await _inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
            _position += read;

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            Position = target;

            return _position;
        }

        public override void Flush() { }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async ValueTask _CompleteMultipartAsync(
        string bucket,
        string objectKey,
        string uploadId,
        List<PartETag> partETags,
        CancellationToken cancellationToken
    )
    {
        var request = new CompleteMultipartUploadRequest
        {
            BucketName = bucket,
            Key = objectKey,
            UploadId = uploadId,
            PartETags = partETags,
        };

        var response = await s3.CompleteMultipartUploadAsync(request, cancellationToken).ConfigureAwait(false);

        response.HttpStatusCode.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Aborts an abandoned multipart upload. The upload's own failure or cancellation must not skip the abort, so
    /// this call observes neither the token it follows nor the failure it reports through.
    /// </summary>
    private async ValueTask _AbortMultipartAsync(string bucket, string objectKey, string uploadId)
    {
        try
        {
            var request = new AbortMultipartUploadRequest
            {
                BucketName = bucket,
                Key = objectKey,
                UploadId = uploadId,
            };
            var response = await s3.AbortMultipartUploadAsync(request, CancellationToken.None).ConfigureAwait(false);
            response.HttpStatusCode.EnsureSuccessStatusCode();
        }
        catch (Exception e)
        {
            _logger.LogMultipartAbortFailed(e, bucket, objectKey);
        }
    }

    private void _AddMetadata(
        MetadataCollection collection,
        IReadOnlyDictionary<string, string>? metadata,
        BlobLocation location
    )
    {
        // Copy the caller's metadata + framework keys into the S3 request (the helper never mutates the caller's
        // dictionary); S3 needs the entries in its MetadataCollection, which prefixes keys with "x-amz-meta-".
        foreach (
            var pair in BlobStorageHelpers.BuildEffectiveMetadata(metadata, timeProvider.GetUtcNow(), location.Path)
        )
        {
            collection[pair.Key] = pair.Value;
        }
    }

    #endregion

    #region Bulk Upload

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(blobs);

        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                blobs,
                _options.MaxBulkParallelism,
                static blob => blob.Path,
                async (location, blob, ct) =>
                {
                    await UploadAsync(location, blob.Stream, blob.ContentType, blob.Metadata, ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Delete

    public async ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (bucket, objectKey) = BlobLocationResolver.Resolve(location, normalizer);

        return await _DeleteResolvedAsync(bucket, objectKey, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> _DeleteResolvedAsync(
        string bucket,
        string objectKey,
        CancellationToken cancellationToken
    )
    {
        if (!await _ExistsAsync(bucket, objectKey, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var request = new DeleteObjectRequest { BucketName = bucket, Key = objectKey };

        DeleteObjectResponse response;

        try
        {
            response = await s3.DeleteObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return true;
        }

        response.HttpStatusCode.EnsureSuccessStatusCode();

        return true;
    }

    #endregion

    #region Bulk Delete

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(paths);
        cancellationToken.ThrowIfCancellationRequested();

        if (paths.Count == 0)
        {
            return [];
        }

        var items = paths.AsIReadOnlyList();
        var results = new BlobBulkResult[items.Count];

        var batchEntries = new List<(int Index, BlobLocation Location, string Bucket, string Key)>(items.Count);

        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // H1 fold: build the location (validates) and resolve the bucket + key through the single seam, so a
                // bulk delete can never target an un-normalized bucket or a raw, un-validated key. An unaddressable key
                // fails that one item without aborting the batch.
                var location = new BlobLocation(container, items[i]);
                var (bucket, key) = BlobLocationResolver.Resolve(location, normalizer);
                batchEntries.Add((i, location, bucket, key));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                results[i] = BlobBulkResult.Failed(container, items[i], e);
            }
        }

        // S3 DeleteObjects is idempotent (a missing key reports as deleted), so to honor the cross-provider
        // not-found contract we HEAD each key first. Parallelize that pre-check up to MaxBulkParallelism
        // (mirroring BulkUploadAsync) instead of issuing N sequential HEADs. Each index writes a disjoint slot, so the
        // bodies need no synchronization; deleteEntries is rebuilt in input order afterward.
        var keyExists = new bool[batchEntries.Count];

        var existsOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxBulkParallelism,
            CancellationToken = cancellationToken,
        };

        await Parallel
            .ForAsync(0, batchEntries.Count, existsOptions, async (j, ct) =>
            {
                var entry = batchEntries[j];

                try
                {
                    if (await _ExistsAsync(entry.Bucket, entry.Key, ct).ConfigureAwait(false))
                    {
                        keyExists[j] = true;
                    }
                    else
                    {
                        results[entry.Index] = BlobBulkResult.NotFound(entry.Location);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    results[entry.Index] = BlobBulkResult.Failed(entry.Location, e);
                }
            })
            .ConfigureAwait(false);

        var deleteEntries = new List<(int Index, BlobLocation Location, string Bucket, string Key)>(batchEntries.Count);

        for (var j = 0; j < batchEntries.Count; j++)
        {
            if (keyExists[j])
            {
                deleteEntries.Add(batchEntries[j]);
            }
        }

        foreach (var bucketGroup in deleteEntries.GroupBy(static entry => entry.Bucket, StringComparer.Ordinal))
        {
            foreach (var chunk in bucketGroup.Chunk(_MaxDeleteObjectsBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var request = new DeleteObjectsRequest
                {
                    BucketName = bucketGroup.Key,
                    Objects = [.. chunk.Select(static entry => new KeyVersion { Key = entry.Key })],
                    Quiet = false,
                };

                try
                {
                    var response = await _DeleteObjectsAsync(request, cancellationToken).ConfigureAwait(false);
                    Dictionary<string, DeleteError> errors = [with(StringComparer.Ordinal)];

                    foreach (var error in response.DeleteErrors ?? [])
                    {
                        if (error.Key is not null)
                        {
                            errors.TryAdd(error.Key, error);
                        }
                    }

                    foreach (var entry in chunk)
                    {
                        results[entry.Index] = errors.TryGetValue(entry.Key, out var error)
                            ? BlobBulkResult.Failed(entry.Location, _ToDeleteException(error))
                            : BlobBulkResult.Succeeded(entry.Location);
                    }
                }
                catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
                {
                    foreach (var entry in chunk)
                    {
                        results[entry.Index] = BlobBulkResult.NotFound(entry.Location);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    foreach (var entry in chunk)
                    {
                        results[entry.Index] = BlobBulkResult.Failed(entry.Location, e);
                    }
                }
            }
        }

        return results;
    }

    public async ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        // Resolve the bucket + prefix through the single seam (the prefix was already path-security validated at
        // BlobQuery construction), so delete-by-prefix cannot escape into traversal or an un-normalized bucket.
        var (bucket, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);

        var listRequest = new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = prefix,
            MaxKeys = query.PageSize,
        };

        List<Exception>? failures = null;
        var count = 0;

        ListObjectsV2Response listResponse;

        do
        {
            try
            {
                listResponse = await s3.ListObjectsV2Async(listRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
            {
                break; // A missing bucket means there is nothing to delete.
            }

            // Paginate via the native S3 continuation token.
            listRequest.ContinuationToken = listResponse.NextContinuationToken;

            var keys = (listResponse.S3Objects ?? [])
                .Where(o => o is not null)
                .Select(o => new KeyVersion { Key = o.Key })
                .ToArray();

            if (keys.Length == 0)
            {
                continue;
            }

            var deleteRequest = new DeleteObjectsRequest
            {
                BucketName = bucket,
                Objects = [.. keys],
                Quiet = false,
            };

            _logger.LogDeletingFiles(keys.Length, prefix);

            DeleteObjectsResponse deleteResponse;

            try
            {
                deleteResponse = await _DeleteObjectsAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                (failures ??= []).Add(e);

                continue;
            }

            var pageDeleted = deleteResponse.DeletedObjects?.Count ?? 0;
            count += pageDeleted;

            if (deleteResponse.DeleteErrors is { Count: > 0 } pageErrors)
            {
                // Retry the failed keys once, then surface anything still failing.
                var retryObjects = pageErrors.ConvertAll(static e => new KeyVersion { Key = e.Key });
                var retryRequest = new DeleteObjectsRequest
                {
                    BucketName = bucket,
                    Objects = retryObjects,
                    Quiet = false,
                };

                try
                {
                    var retryResponse = await _DeleteObjectsAsync(retryRequest, cancellationToken)
                        .ConfigureAwait(false);

                    // Objects deleted on retry must be counted too; the contract returns the actual deleted count.
                    var retryDeleted = retryResponse.DeletedObjects?.Count ?? 0;
                    pageDeleted += retryDeleted;
                    count += retryDeleted;

                    if (retryResponse.DeleteErrors is { Count: > 0 } retryErrors)
                    {
                        failures ??= [];

                        foreach (var error in retryErrors)
                        {
                            failures.Add(_ToDeleteAllException(error));
                        }
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // If the retry request fails as a whole, keep the first response's per-key errors as the failures.
                    failures ??= [];

                    foreach (var error in pageErrors)
                    {
                        failures.Add(_ToDeleteAllException(error));
                    }
                }
            }

            _logger.LogDeletedFiles(pageDeleted, prefix);
        } while (listResponse.IsTruncated is true);

        cancellationToken.ThrowIfCancellationRequested();

        if (failures is { Count: > 0 })
        {
            throw new AggregateException($"DeleteAllAsync failed for {failures.Count} blob(s).", failures);
        }

        _logger.LogFinishedDeletingFiles(count, prefix);

        return count;
    }

    // AWSSDK.S3 throws DeleteObjectsException whenever the XML DeleteResult carries any <Error> entry, even though
    // other keys in the same batch were deleted; exception.Response holds both DeletedObjects and DeleteErrors.
    private async Task<DeleteObjectsResponse> _DeleteObjectsAsync(
        DeleteObjectsRequest request,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await s3.DeleteObjectsAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (DeleteObjectsException e) when (e.Response is not null)
        {
            return e.Response;
        }
    }

    private static InvalidOperationException _ToDeleteAllException(DeleteError error) =>
        new($"Unable to delete S3 object \"{error.Key}\": {error.Code} {error.Message}");

    #endregion

    #region Move / Copy

    public async ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (oldBucket, oldKey) = BlobLocationResolver.Resolve(source, normalizer);
        var (newBucket, newKey) = BlobLocationResolver.Resolve(destination, normalizer);

        if (
            string.Equals(oldBucket, newBucket, StringComparison.Ordinal)
            && string.Equals(oldKey, newKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-copy is a no-op (S3 rejects an identical CopyObject); there is nothing to copy.
            return true;
        }

        var copied = await _CopyResolvedAsync(oldBucket, oldKey, newBucket, newKey, cancellationToken)
            .ConfigureAwait(false);

        return copied is not null;
    }

    /// <summary>
    /// Copies one object to another key and returns the source version it copied, or <see langword="null"/> when
    /// the source is missing. A source up to <see cref="MultipartCopyThreshold"/> takes one <c>CopyObject</c>; a
    /// larger one takes a multipart copy, which S3 requires above 5 GiB.
    /// </summary>
    private async ValueTask<CopiedSource?> _CopyResolvedAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        CancellationToken cancellationToken
    )
    {
        GetObjectMetadataResponse head;

        try
        {
            head = await s3.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = sourceBucket, Key = sourceKey },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        if (head.HttpStatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        head.HttpStatusCode.EnsureSuccessStatusCode();

        // A bucket without versioning reports no version, and a suspended one reports the literal "null" version;
        // neither names a version a copy can pin, so those sources bind by ETag instead.
        var copied = new CopiedSource(
            head.ETag,
            string.IsNullOrEmpty(head.VersionId) || string.Equals(head.VersionId, "null", StringComparison.Ordinal)
                ? null
                : head.VersionId
        );

        var copiedAll =
            head.ContentLength > MultipartCopyThreshold
                ? await _MultipartCopyAsync(
                        sourceBucket,
                        sourceKey,
                        destinationBucket,
                        destinationKey,
                        head,
                        copied,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : await _SingleCopyAsync(sourceBucket, sourceKey, destinationBucket, destinationKey, cancellationToken)
                    .ConfigureAwait(false);

        return copiedAll ? copied : null;
    }

    private async ValueTask<bool> _SingleCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        CancellationToken cancellationToken
    )
    {
        // One CopyObject reads the source atomically, so it needs no version binding: it copies whichever version
        // is current when S3 serves it.
        var request = new CopyObjectRequest
        {
            CannedACL = _options.CannedAcl,
            SourceBucket = sourceBucket,
            SourceKey = sourceKey,
            DestinationBucket = destinationBucket,
            DestinationKey = destinationKey,
            MetadataDirective = S3MetadataDirective.COPY,
        };

        CopyObjectResponse response;

        try
        {
            response = await s3.CopyObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return false;
        }

        return response.HttpStatusCode.IsSuccessStatusCode();
    }

    /// <summary>
    /// Copies a source above <see cref="MultipartCopyThreshold"/> as a multipart upload of <c>UploadPartCopy</c>
    /// ranges. Every part is pinned to the version the metadata read captured, so a source overwritten mid-copy
    /// fails the copy instead of assembling parts of two versions. Any failure aborts the upload, so no incomplete
    /// parts stay billed on the bucket.
    /// </summary>
    /// <returns><see langword="false"/> when the source disappeared during the copy.</returns>
    private async ValueTask<bool> _MultipartCopyAsync(
        string sourceBucket,
        string sourceKey,
        string destinationBucket,
        string destinationKey,
        GetObjectMetadataResponse head,
        CopiedSource copied,
        CancellationToken cancellationToken
    )
    {
        // A multipart upload has no COPY metadata directive, so the initiate request carries what a single
        // CopyObject would have kept: the user metadata verbatim (uploadDate included) and the system headers.
        var initiate = new InitiateMultipartUploadRequest
        {
            BucketName = destinationBucket,
            Key = destinationKey,
            ContentType = head.Headers.ContentType,
            CannedACL = _options.CannedAcl,
            Headers =
            {
                CacheControl = head.Headers.CacheControl,
                ContentDisposition = head.Headers.ContentDisposition,
                ContentEncoding = head.Headers.ContentEncoding,
                ContentLanguage = head.Headers.ContentLanguage,
            },
        };

        foreach (var key in head.Metadata.Keys)
        {
            // MetadataCollection keeps an "x-amz-meta-" key as is and prefixes any other, so this adds no prefix.
            initiate.Metadata[key] = head.Metadata[key];
        }

        InitiateMultipartUploadResponse initiated;

        try
        {
            initiated = await s3.InitiateMultipartUploadAsync(initiate, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            // A missing destination bucket reports false, as the single CopyObject's 404 does.
            return false;
        }

        initiated.HttpStatusCode.EnsureSuccessStatusCode();

        var uploadId = initiated.UploadId
            ?? throw new InvalidOperationException("S3 initiated a multipart copy without returning an upload id.");

        var ranges = ComputeCopyPartRanges(head.ContentLength);
        var parts = new PartETag[ranges.Count];

        try
        {
            await Parallel
                .ForAsync(
                    0,
                    ranges.Count,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = _CopyPartParallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (index, ct) =>
                    {
                        var (firstByte, lastByte) = ranges[index];
                        var partNumber = index + 1;

                        var request = new CopyPartRequest
                        {
                            SourceBucket = sourceBucket,
                            SourceKey = sourceKey,
                            DestinationBucket = destinationBucket,
                            DestinationKey = destinationKey,
                            UploadId = uploadId,
                            PartNumber = partNumber,
                            FirstByte = firstByte,
                            LastByte = lastByte,
                        };

                        if (copied.VersionId is not null)
                        {
                            // A version ID names immutable bytes, so every part reads the same version even when
                            // the key is overwritten mid-copy.
                            request.SourceVersionId = copied.VersionId;
                        }
                        else if (SupportsSourcePreconditions && copied.ETag is not null)
                        {
                            // An unversioned source can only be checked: a part copied after an overwrite fails
                            // with 412 instead of taking bytes from the newer object.
                            request.ETagToMatch = [copied.ETag];
                        }

                        var response = await s3.CopyPartAsync(request, ct).ConfigureAwait(false);
                        response.HttpStatusCode.EnsureSuccessStatusCode();

                        parts[index] = new PartETag(partNumber, response.ETag!);
                    }
                )
                .ConfigureAwait(false);

            // Parts land by index, so the list is already in the ascending part order S3 requires.
            await _CompleteMultipartAsync(destinationBucket, destinationKey, uploadId, [.. parts], cancellationToken)
                .ConfigureAwait(false);

            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            // The source (or its pinned version) was deleted mid-copy: report it missing, as a single copy would.
            await _AbortMultipartAsync(destinationBucket, destinationKey, uploadId).ConfigureAwait(false);

            return false;
        }
        catch
        {
            await _AbortMultipartAsync(destinationBucket, destinationKey, uploadId).ConfigureAwait(false);

            throw;
        }
    }

    /// <summary>
    /// Splits an object of <paramref name="size"/> bytes into inclusive byte ranges for <c>UploadPartCopy</c>. The
    /// part size is the larger of the 5 MiB S3 minimum and <c>ceil(size / 10,000)</c>, because S3 accepts at most
    /// 10,000 parts, capped at the 5 GiB part maximum.
    /// </summary>
    internal static IReadOnlyList<(long FirstByte, long LastByte)> ComputeCopyPartRanges(long size)
    {
        Argument.IsPositive(size);

        var partSize = Math.Min(
            Math.Max(_MinCopyPartSize, (size + _MaxCopyParts - 1) / _MaxCopyParts),
            _MaxSingleCopySize
        );
        var ranges = new List<(long FirstByte, long LastByte)>((int)((size + partSize - 1) / partSize));

        for (var firstByte = 0L; firstByte < size; firstByte += partSize)
        {
            ranges.Add((firstByte, Math.Min(firstByte + partSize, size) - 1));
        }

        return ranges;
    }

    public async ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (sourceBucket, sourceKey) = BlobLocationResolver.Resolve(source, normalizer);
        var (destinationBucket, destinationKey) = BlobLocationResolver.Resolve(destination, normalizer);

        if (
            string.Equals(sourceBucket, destinationBucket, StringComparison.Ordinal)
            && string.Equals(sourceKey, destinationKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-move is a no-op: copy-then-delete on the same key would delete the blob.
            return true;
        }

        CopiedSource? copied = null;

        // Non-atomic copy-then-delete; the shared helper owns reject-occupied and rolls the destination copy back
        // only when the source delete throws with the source confirmed intact (see MoveViaCopyThenDeleteAsync).
        return await BlobStorageHelpers
            .MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: ct => _ExistsAsync(destinationBucket, destinationKey, ct),
                copyAsync: async ct =>
                {
                    copied = await _CopyResolvedAsync(sourceBucket, sourceKey, destinationBucket, destinationKey, ct)
                        .ConfigureAwait(false);

                    return copied is not null;
                },
                deleteSourceAsync: async ct =>
                {
                    // Delete only the version that was copied. A source overwritten after the metadata read fails
                    // this delete with 412, the helper finds the source intact and rolls the destination back, so
                    // the newer source is never deleted in favour of an older copy.
                    var deleteRequest = new DeleteObjectRequest
                    {
                        BucketName = sourceBucket,
                        Key = sourceKey,
                        IfMatch = SupportsSourcePreconditions ? copied?.ETag : null,
                    };
                    var deleteResponse = await s3.DeleteObjectAsync(deleteRequest, ct).ConfigureAwait(false);

                    // Without If-Match, S3 returns 204 even for a missing key. With it, a source deleted since the
                    // copy throws 404; the helper then finds the source gone and keeps the destination copy.
                    return deleteResponse.HttpStatusCode.IsSuccessStatusCode();
                },
                sourceExistsAsync: ct => _ExistsAsync(sourceBucket, sourceKey, ct),
                rollbackDestinationAsync: _ => _RollbackMoveCopyAsync(destination),
                logDestinationKeptSourceGone: e => _logger.LogMoveKeptDestinationSourceGone(e, sourceBucket, sourceKey),
                logSourceCheckFailed: e => _logger.LogMoveSourceCheckFailed(e, sourceBucket, sourceKey),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>The source version a copy read: its ETag, and its version ID when the bucket is versioned.</summary>
    private sealed record CopiedSource(string? ETag, string? VersionId);

    private async ValueTask _RollbackMoveCopyAsync(BlobLocation destination)
    {
        try
        {
            var (newBucket, newKey) = BlobLocationResolver.Resolve(destination, normalizer);
            var compensate = new DeleteObjectRequest { BucketName = newBucket, Key = newKey };
            await s3.DeleteObjectAsync(compensate, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogMoveRollbackFailed(e, destination.ToString());
        }
    }

    #endregion

    #region Exists

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (bucket, key) = BlobLocationResolver.Resolve(location, normalizer);

        return _ExistsAsync(bucket, key, cancellationToken);
    }

    private async ValueTask<bool> _ExistsAsync(string bucket, string key, CancellationToken cancellationToken = default)
    {
        GetObjectMetadataResponse? response;

        try
        {
            response = await s3.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
        }
        // A missing object or a missing bucket both surface as 404 here.
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return false;
        }

        if (response.HttpStatusCode is HttpStatusCode.NotFound)
        {
            return false;
        }

        response.HttpStatusCode.EnsureSuccessStatusCode();

        return true;
    }

    #endregion

    #region Download / Info

    public async ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        var (bucket, key) = BlobLocationResolver.Resolve(location, normalizer);

        var request = new GetObjectRequest { BucketName = bucket, Key = key };

        GetObjectResponse response;

        try
        {
            response = await s3.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        // A missing object or a missing bucket both surface as 404 here.
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.HttpStatusCode is HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        try
        {
            response.HttpStatusCode.EnsureSuccessStatusCode();
        }
        catch
        {
            response.Dispose();

            throw;
        }

        var stream = new ActionableStream(response.ResponseStream, response.Dispose);

        // The GET response already carries the length and type, so forward them rather than make callers ask again.
        return new(
            stream,
            location.Path,
            BlobStorageHelpers.ToUserMetadata(_ToDictionary(response.Metadata)),
            response.ContentLength,
            string.IsNullOrEmpty(response.Headers.ContentType) ? null : response.Headers.ContentType
        );
    }

    public async ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        // M3 fold: argument validation is owned by the BlobLocation constructor, so there is no IsNotNull vs
        // IsNotNullOrEmpty divergence between this method and the rest of the surface.
        var (bucket, objectKey) = BlobLocationResolver.Resolve(location, normalizer);

        var request = new GetObjectMetadataRequest { BucketName = bucket, Key = objectKey };

        GetObjectMetadataResponse? response;

        try
        {
            response = await s3.GetObjectMetadataAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.HttpStatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }

        response.HttpStatusCode.EnsureSuccessStatusCode();

        var metadata = _ToDictionary(response.Metadata);
        var created = BlobStorageHelpers.ParseUploadDate(metadata, DateTimeOffset.MinValue);
        var modified = response.LastModified is null ? created : _ToUtcOffset(response.LastModified.Value);

        return new BlobInfo
        {
            BlobKey = objectKey,
            Created = created,
            Modified = modified,
            Size = response.ContentLength,
            // M2 fold: the HEAD response carries the per-object metadata; surface the caller's keys only (the
            // framework uploadDate/extension keys are stripped). The list API cannot, which is why ListAsync leaves it null.
            Metadata = BlobStorageHelpers.ToUserMetadata(metadata),
        };
    }

    #endregion

    #region List

    public async ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        var (bucket, prefix) = BlobLocationResolver.ResolveQuery(query, normalizer);

        var request = new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = prefix,
            MaxKeys = query.PageSize,
            // Unwrap the shared opaque envelope before handing the native cursor to S3, so a malformed/forged caller
            // token fails as a clean ArgumentException instead of surfacing a raw AmazonS3Exception.
            ContinuationToken = BlobStorageHelpers.DecodeContinuationToken(query.ContinuationToken),
        };

        ListObjectsV2Response response;

        try
        {
            response = await s3.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return BlobPage.Empty;
        }

        response.HttpStatusCode.EnsureSuccessStatusCode();

        var items = new List<BlobInfo>(response.S3Objects?.Count ?? 0);

        foreach (var s3Object in response.S3Objects ?? [])
        {
            if (s3Object is null)
            {
                continue;
            }

            var blobInfo = _ToBlobInfo(s3Object);

            // Filter directory placeholder keys (zero-byte objects whose key ends with '/').
            if (!_IsDirectory(blobInfo))
            {
                items.Add(blobInfo);
            }
        }

        // Wrap S3's NextContinuationToken in the shared opaque envelope (symmetric with the decode above); null when
        // not truncated.
        var continuationToken =
            response.IsTruncated is true && response.NextContinuationToken is not null
                ? BlobStorageHelpers.EncodeContinuationToken(response.NextContinuationToken)
                : null;

        // ListObjectsV2 cannot return user metadata; populate it with a per-object HEAD only when the caller opts in
        // via BlobQuery.IncludeMetadata (the documented per-object cost on object stores). The default listing path
        // issues no HEADs and returns null metadata, uniform with the other providers.
        if (query.IncludeMetadata && items.Count > 0)
        {
            var enriched = await _PopulateListMetadataAsync(bucket, items, cancellationToken).ConfigureAwait(false);

            return new BlobPage(enriched, continuationToken);
        }

        return new BlobPage(items, continuationToken);
    }

    // HEADs each listed key (parallelized up to MaxBulkParallelism) to attach per-object metadata that ListObjectsV2
    // omits. Writes into a fresh array at disjoint indices so the parallel bodies need no synchronization; an object
    // that vanished between the list and the HEAD keeps its null metadata.
    private async ValueTask<BlobInfo[]> _PopulateListMetadataAsync(
        string bucket,
        List<BlobInfo> items,
        CancellationToken cancellationToken
    )
    {
        var enriched = new BlobInfo[items.Count];

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.MaxBulkParallelism,
            CancellationToken = cancellationToken,
        };

        await Parallel
            .ForAsync(0, items.Count, options, async (i, ct) =>
            {
                var item = items[i];
                var request = new GetObjectMetadataRequest { BucketName = bucket, Key = item.BlobKey };

                try
                {
                    var response = await s3.GetObjectMetadataAsync(request, ct).ConfigureAwait(false);
                    var metadata = _ToDictionary(response.Metadata);
                    enriched[i] = new BlobInfo
                    {
                        BlobKey = item.BlobKey,
                        Created = BlobStorageHelpers.ParseUploadDate(metadata, DateTimeOffset.MinValue),
                        Modified = item.Modified,
                        Size = item.Size,
                        Metadata = BlobStorageHelpers.ToUserMetadata(metadata),
                    };
                }
                catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
                {
                    enriched[i] = item;
                }
            })
            .ConfigureAwait(false);

        return enriched;
    }

    /// <summary>
    /// Converts an S3 <c>Last-Modified</c> value into a UTC <see cref="DateTimeOffset"/>.
    /// </summary>
    /// <remarks>
    /// S3 always reports <c>Last-Modified</c> in UTC, but the AWS SDK hands it back with
    /// <see cref="DateTimeKind.Unspecified"/> when the header carries no zone (aws/aws-sdk-net#1224, #1885).
    /// <c>new DateTimeOffset(DateTime)</c> treats an Unspecified value as LOCAL and applies the host's UTC
    /// offset, so on any non-UTC host the timestamp silently shifts by that offset. Stamp the kind explicitly
    /// instead of trusting the SDK.
    /// </remarks>
    private static DateTimeOffset _ToUtcOffset(DateTime lastModified)
    {
        return new DateTimeOffset(DateTime.SpecifyKind(lastModified, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private static BlobInfo _ToBlobInfo(S3Object blob)
    {
        var modified = blob.LastModified is null ? DateTimeOffset.MinValue : _ToUtcOffset(blob.LastModified.Value);

        return new BlobInfo
        {
            BlobKey = blob.Key,
            // L3 fold: the S3 ListObjectsV2 API does not return per-object user metadata, so the true upload date
            // (stored in object metadata) is unavailable here and Created falls back to LastModified. Call
            // GetBlobInfoAsync for the authoritative Created timestamp and metadata.
            Created = modified,
            Modified = modified,
            Size = blob.Size ?? 0,
            Metadata = null,
        };
    }

    private static bool _IsDirectory(BlobInfo file)
    {
        return file.Size is 0 && file.BlobKey.EndsWith('/', StringComparison.Ordinal);
    }

    #endregion

    #region Metadata Converters

    private static InvalidOperationException _ToDeleteException(DeleteError error)
    {
        var message = string.IsNullOrEmpty(error.Message)
            ? $"S3 failed to delete object '{error.Key}'."
            : error.Message;

        return new(message);
    }

    private static Dictionary<string, string>? _ToDictionary(MetadataCollection? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        // OrdinalIgnoreCase preserves MetadataCollection's own case-insensitive key lookup: S3 lowercases metadata
        // keys on the wire ("x-amz-meta-uploaddate"), so ParseUploadDate must still find the camelCase framework key
        // after the prefix is stripped.
        var dictionary = new Dictionary<string, string>(metadata.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var awsMetadataKey in metadata.Keys)
        {
            var key = awsMetadataKey.StartsWith(_MetaDataHeaderPrefix, StringComparison.OrdinalIgnoreCase)
                ? awsMetadataKey[_MetaDataHeaderPrefix.Length..]
                : awsMetadataKey;

            dictionary[key] = metadata[awsMetadataKey] ?? string.Empty;
        }

        return dictionary;
    }

    #endregion

    #region Presigned Urls

    /// <inheritdoc />
    /// <remarks>S3 signs the content type into the URL, but a presigned PUT cannot bound the upload's size.</remarks>
    public PresignedUploadConstraintKinds SupportedUploadConstraints => PresignedUploadConstraintKinds.ContentType;

    /// <inheritdoc />
    /// <remarks>
    /// The <paramref name="options"/> are signed into the URL as the <c>response-content-disposition</c> and
    /// <c>response-content-type</c> query parameters, which S3 and Cloudflare R2 return as the response's
    /// <c>Content-Disposition</c> and <c>Content-Type</c>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    public ValueTask<Uri> GetPresignedDownloadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return _GetPresignedUrlAsync(location, expiry, HttpVerb.GET, contentType: null, options, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the S3 client returns a URL that carries no signed expiry.</exception>
    public async ValueTask<PresignedBlobUrl> GetPresignedDownloadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var url = await GetPresignedDownloadUrlAsync(location, expiry, options, cancellationToken)
            .ConfigureAwait(false);

        return new PresignedBlobUrl(url, _ReadSignedExpiry(url));
    }

    /// <inheritdoc />
    /// <remarks>
    /// A <see cref="PresignedUploadConstraints.ContentType"/> is signed into the URL, so the upload must send that exact
    /// <c>Content-Type</c> header or S3 rejects the signature. S3 cannot bound the size of a presigned PUT, so a
    /// <see cref="PresignedUploadConstraints.MaxLength"/> is ignored.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    public ValueTask<Uri> GetPresignedUploadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        return _GetPresignedUrlAsync(
            location,
            expiry,
            HttpVerb.PUT,
            constraints?.ContentType,
            downloadOptions: null,
            cancellationToken
        );
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="expiry"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the S3 client returns a URL that carries no signed expiry.</exception>
    public async ValueTask<PresignedBlobUrl> GetPresignedUploadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        var url = await GetPresignedUploadUrlAsync(location, expiry, constraints, cancellationToken)
            .ConfigureAwait(false);

        return new PresignedBlobUrl(url, _ReadSignedExpiry(url));
    }

    private async ValueTask<Uri> _GetPresignedUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        HttpVerb verb,
        string? contentType,
        PresignedDownloadOptions? downloadOptions,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(expiry);

        // Route the validated location through the same BlobLocation seam as the data plane so the bucket/key are
        // validated and normalized identically.
        var (bucket, key) = BlobLocationResolver.Resolve(location, normalizer);

        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = verb,
            // AWSSDK.S3 stamps X-Amz-Date and computes X-Amz-Expires = Expires - AWSSDKUtils.CorrectedUtcNow
            // against its own wall-clock source rather than DI's TimeProvider. Computing Expires from the same
            // clock avoids negative X-Amz-Expires or SigV4 7-day cap exceptions when a FakeTimeProvider is
            // skewed from wall-clock UTC.
            Expires = AWSSDKUtils.CorrectedUtcNow.Add(expiry),
        };

        if (contentType is not null)
        {
            request.ContentType = contentType;
        }

        if (downloadOptions?.FileName is { } fileName)
        {
            request.ResponseHeaderOverrides.ContentDisposition = BlobStorageHelpers.BuildAttachmentContentDisposition(
                fileName
            );
        }

        if (downloadOptions?.ContentType is { } responseContentType)
        {
            request.ResponseHeaderOverrides.ContentType = responseContentType;
        }

        // Honor the configured endpoint scheme. When the client targets a plaintext http:// endpoint (an
        // S3-compatible emulator such as LocalStack/MinIO), the SDK would otherwise rewrite the signed URL
        // scheme to https:// and the request would fail against the http endpoint. Real S3 is https, so the
        // default HTTPS is preserved there.
        if (
            s3.Config.ServiceURL is { Length: > 0 } serviceUrl
            && serviceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        )
        {
            request.Protocol = Protocol.HTTP;
        }

        var url = await s3.GetPreSignedURLAsync(request).ConfigureAwait(false);

        return new Uri(url);
    }

    // The SDK reads its clock again when it signs, so an expiry computed before the call can differ from the signed one
    // by a second. Only the URL says what was signed.
    private static DateTimeOffset _ReadSignedExpiry(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);

        // SigV4 and SigV4a sign a start and a lifetime.
        if (
            DateTimeOffset.TryParseExact(
                query["X-Amz-Date"],
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var signedAt
            )
            && long.TryParse(
                query["X-Amz-Expires"],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var lifetimeSeconds
            )
            && lifetimeSeconds <= (DateTimeOffset.MaxValue - signedAt).Ticks / TimeSpan.TicksPerSecond
        )
        {
            return signedAt.AddSeconds(lifetimeSeconds);
        }

        // SigV2 signs an absolute instant. The SDK still picks it for lifetimes over 7 days where the region allows it.
        if (
            long.TryParse(query["Expires"], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresUnixSeconds)
            && expiresUnixSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
        )
        {
            return DateTimeOffset.FromUnixTimeSeconds(expiresUnixSeconds);
        }

        // The URL is a credential, so the message leaves it out.
        throw new InvalidOperationException(
            "The S3 client returned a presigned URL without a readable signed expiry (X-Amz-Date and X-Amz-Expires, or Expires)."
        );
    }

    #endregion

    #region Dispose

    private bool _disposed;

    public ValueTask DisposeAsync()
    {
        // The keyed IPresignedUrlBlobStorage forward and the keyed IBlobStorage resolve to this same instance, so
        // the DI container tracks it twice and disposes it twice — guard so the dispose path stays idempotent.
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;

        if (OwnsClient)
        {
            s3?.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    #endregion
}

internal static partial class S3BlobStorageLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "DeletingFiles",
        Level = LogLevel.Information,
        Message = "Deleting {FileCount} files under prefix {Prefix}"
    )]
    internal static partial void LogDeletingFiles(this ILogger logger, int fileCount, string? prefix);

    [LoggerMessage(
        EventId = 2,
        EventName = "DeletedFiles",
        Level = LogLevel.Trace,
        Message = "Deleted {FileCount} files under prefix {Prefix}"
    )]
    internal static partial void LogDeletedFiles(this ILogger logger, int fileCount, string? prefix);

    [LoggerMessage(
        EventId = 3,
        EventName = "FinishedDeletingFiles",
        Level = LogLevel.Trace,
        Message = "Finished deleting {FileCount} files under prefix {Prefix}"
    )]
    internal static partial void LogFinishedDeletingFiles(this ILogger logger, int fileCount, string? prefix);

    [LoggerMessage(
        EventId = 4,
        EventName = "MoveKeptDestinationSourceGone",
        Level = LogLevel.Warning,
        Message = "Move source {Bucket}/{Key} was already gone after its delete faulted; kept the destination copy"
    )]
    internal static partial void LogMoveKeptDestinationSourceGone(
        this ILogger logger,
        Exception exception,
        string bucket,
        string key
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "MoveRollbackFailed",
        Level = LogLevel.Error,
        Message = "Move rollback failed for {Blob}: could not delete the copied blob; a duplicate may remain"
    )]
    internal static partial void LogMoveRollbackFailed(this ILogger logger, Exception exception, string blob);

    [LoggerMessage(
        EventId = 6,
        EventName = "MoveSourceCheckFailed",
        Level = LogLevel.Warning,
        Message = "Could not verify move source {Bucket}/{Key} after its delete faulted; skipping the destination rollback (both copies may remain)"
    )]
    internal static partial void LogMoveSourceCheckFailed(
        this ILogger logger,
        Exception exception,
        string bucket,
        string key
    );

    [LoggerMessage(
        EventId = 7,
        EventName = "MultipartAbortFailed",
        Level = LogLevel.Warning,
        Message = "Failed to abort the multipart upload of {Bucket}/{Key}; incomplete parts may remain billed until the bucket's abort rules collect them"
    )]
    internal static partial void LogMultipartAbortFailed(
        this ILogger logger,
        Exception exception,
        string bucket,
        string key
    );
}
