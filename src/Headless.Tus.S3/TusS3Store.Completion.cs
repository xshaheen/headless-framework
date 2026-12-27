// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Tus.Internal;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store
{
    /// <summary>
    /// Turns a completing upload into its finished object and completed record. Safe to run again, by the same or
    /// another request, after any step failed: every step derives from the completing state, which no request changes
    /// except to mark the upload gone or to record that its finished object is written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Once the finished object is written, the state moves to <see cref="TusS3UploadStatus.Committing"/> with
    /// <c>If-Match</c> on the ETag this request holds, before the record is published. Record publication copies that
    /// exact committing state to the completed record with <c>x-amz-copy-source-if-match</c> and moves the state to
    /// <see cref="TusS3UploadStatus.Committed"/> with <c>If-Match</c> on the same ETag before deleting it. The expiry
    /// sweep claims an abandoned completing or committing upload with <c>If-Match</c> on the state, so at most one
    /// side wins even if a completion stalls past the abandoned-commit grace: a sweep that claimed first makes the
    /// completion fail without leaving a completed record, and a completion that moved to committed first keeps the
    /// sweep from touching its objects. A completion that finds the upload already committing or committed only
    /// finishes recording it. A completion whose committing write fails because the upload is gone deletes the
    /// finished object again, since its own object write may have landed after the sweep deleted that key.
    /// </para>
    /// <para>
    /// The committing state carries the finished upload's removal deadline, so the completed record has it from its
    /// first byte on, and no process that stops can leave a finished upload without one.
    /// </para>
    /// <para>
    /// Storage calls take no request token. The bytes are durable before this starts, and a client that disconnects
    /// after sending its last byte should still get a finished upload rather than one it must finish by re-sending.
    /// </para>
    /// </remarks>
    /// <exception cref="TusStoreException">The provider no longer holds the upload's parts; the upload is now gone.</exception>
    /// <exception cref="InvalidDataException">The state's parts and segments do not add up to the upload length.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Another request changed or removed the state since this one read it, so the finished object is not recorded.
    /// Not translated, for the same reason as a stale append: tusdotnet answers it with a retryable 500.
    /// </exception>
    private async Task _FinishCompletionAsync(TusS3Keys keys, string fileId, TusS3LoadedUpload upload)
    {
        var state = upload.State ?? throw new InvalidOperationException("A completed upload needs no completion.");
        var length = state.UploadLength ?? throw new InvalidDataException("A completing upload has no length.");

        if (state.Status is not (TusS3UploadStatus.Committing or TusS3UploadStatus.Committed))
        {
            var parts = state.Parts.OrderBy(part => part.Number).ToList();

            _EnsureContiguous(fileId, parts, state.Segments, length);

            if (state.MultipartUploadId is null)
            {
                await _WriteFinishedObjectFromSegmentsAsync(keys, fileId, state, length).ConfigureAwait(false);
            }
            else
            {
                await _CompleteMultipartUploadAsync(keys, fileId, upload, parts, length).ConfigureAwait(false);
            }
        }

        await _RecordFinishedObjectAsync(keys, fileId, upload, _lifetimeScope?.Current).ConfigureAwait(false);

        await TusS3PartWriter
            .DeleteSegmentsAsync(_appendServices, fileId, state.Segments, CancellationToken.None)
            .ConfigureAwait(false);

        _logger.LogS3UploadCompleted(fileId, length);
    }

    /// <summary>
    /// Publishes the completed record of an upload whose finished object is written, and removes its state object.
    /// </summary>
    /// <param name="keys">the keys of the tenant the upload belongs to</param>
    /// <param name="fileId">the upload's file id</param>
    /// <param name="upload">the upload as this request last wrote it, with the ETag that fences the record</param>
    /// <param name="lifetime">how long the finished upload is kept, or <see langword="null"/> when nobody said</param>
    /// <exception cref="AmazonS3Exception">Another request, or the expiry sweep, changed or removed the state.</exception>
    private async Task _RecordFinishedObjectAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        TusUploadLifetime? lifetime
    )
    {
        var state = upload.State!;
        var recordsDeadline = false;

        // The record of a committed upload is already published and may have changed since, so nothing about its
        // deadline is decided here.
        if (state.Status != TusS3UploadStatus.Committed)
        {
            upload = await _WriteCommittingStateAsync(keys, fileId, upload, lifetime).ConfigureAwait(false);
            recordsDeadline = lifetime?.FinishedUploadRetention is not null;
        }

        var record = new TusS3CompletedRecord
        {
            UploadLength = state.UploadLength!.Value,
            Metadata = state.Metadata,
            Concat = state.Concat,
            ExpiresAt = state.ExpiresAt,
        };

        await _stateStore
            .CommitCompletionAsync(keys, fileId, upload, record, CancellationToken.None)
            .ConfigureAwait(false);

        if (recordsDeadline)
        {
            lifetime!.IsDeadlineRecorded = true;
        }
    }

    /// <summary>
    /// Writes the state the completed record is copied from, with the deadline the finished upload gets.
    /// </summary>
    /// <remarks>
    /// An upload that is already committing gets a new deadline and a new <see cref="TusS3UploadState.CommittingAt"/>:
    /// the process that wrote the old ones stopped, possibly long enough ago for that deadline to have passed. The
    /// old deadline's marker becomes a leftover that a pass deletes. The marker of the new one goes first, because a
    /// pass finds a finished upload only through it.
    /// </remarks>
    /// <returns>the upload as written, whose ETag fences the copy into the completed record</returns>
    /// <exception cref="AmazonS3Exception">Another request changed or removed the state.</exception>
    private async Task<TusS3LoadedUpload> _WriteCommittingStateAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        TusUploadLifetime? lifetime
    )
    {
        var state = upload.State!;
        var now = _timeProvider.GetUtcNow();
        DateTimeOffset? deadline;

        if (lifetime is not null)
        {
            deadline = lifetime.FinishedUploadRetention is { } retention
                ? TusUploadLifetime.After(now, retention)
                : null;
        }
        else
        {
            // Nobody told this call how long to keep the upload, so a deadline an earlier attempt recorded stays.
            // Before that, the value is the expiry of the unfinished upload, which must not reach the record: there
            // it would read as the finished upload's deadline.
            deadline = state.Status == TusS3UploadStatus.Committing ? state.ExpiresAt : null;
        }

        if (deadline is { } expiresAt)
        {
            await _stateStore
                .PutMarkerAsync(keys.ExpiringMarker(fileId, expiresAt), CancellationToken.None)
                .ConfigureAwait(false);
        }

        state.Status = TusS3UploadStatus.Committing;
        state.CommittingAt = now;
        state.ExpiresAt = deadline;
        // The finished object holds the parts, and the record must not carry their list.
        state.Parts.Clear();

        try
        {
            return await _stateStore.UpdateAsync(keys, fileId, upload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (TusS3StateStore.IsStaleWrite(e))
        {
            await _RemoveUnownedFinishedObjectAsync(keys, fileId).ConfigureAwait(false);

            throw;
        }
    }

    // An append commits parts and segments as one contiguous run, so anything else means the state was changed out of
    // band; assembling it would produce an object that silently differs from what the client sent.
    private static void _EnsureContiguous(
        string fileId,
        List<TusS3CommittedPart> parts,
        List<TusS3CommittedSegment> segments,
        long length
    )
    {
        var end = parts.Sum(part => part.Size);

        foreach (var segment in segments)
        {
            if (segment.Offset != end)
            {
                break;
            }

            end += segment.Length;
        }

        if (end != length)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The stored parts and tail of file {fileId} do not cover its {length}-byte upload length."
                )
            );
        }
    }

    // Without a multipart upload every byte sits in tail segments, which together stay below one part.
    private async Task _WriteFinishedObjectFromSegmentsAsync(
        TusS3Keys keys,
        string fileId,
        TusS3UploadState state,
        long length
    )
    {
        if (length > _options.MaxPartSize)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"File {fileId} holds {length} bytes in tail segments, more than one object write can take."
                )
            );
        }

        // The pool hands out and takes back only arrays of its bucket sizes, so an empty upload uses no pooled array.
        var buffer = length == 0 ? [] : _appendServices.PartPool.Rent((int)length);

        try
        {
            await TusS3PartWriter
                .ReadSegmentsAsync(_appendServices, state.Segments, buffer, CancellationToken.None)
                .ConfigureAwait(false);

            await _PutFinishedObjectAsync(keys, fileId, state.Metadata, buffer, (int)length).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.PreconditionFailed)
        {
            // An earlier attempt already wrote it; the object is only ever written from these same segments.
            if (!await _FinishedObjectHasLengthAsync(keys, fileId, length).ConfigureAwait(false))
            {
                throw;
            }

            _logger.LogS3FinishedObjectAlreadyWritten(fileId);
        }
        finally
        {
            if (buffer.Length > 0)
            {
                _appendServices.ReturnPartBuffer(buffer);
            }
        }
    }

    private async Task _CompleteMultipartUploadAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        List<TusS3CommittedPart> parts,
        long length
    )
    {
        var state = upload.State!;

        try
        {
            List<PartETag> etags = [.. parts.Select(part => new PartETag(part.Number, part.ETag))];

            // Normally empty: the final append uploads the last bytes as the last part. Segments remain when that
            // part failed and its bytes were kept as tail instead, or when a declared length ended the upload.
            if (state.Segments.Count > 0)
            {
                etags.AddRange(await _UploadSegmentsAsPartsAsync(keys, fileId, upload).ConfigureAwait(false));
            }

            var request = new CompleteMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = keys.FinishedObject(fileId),
                UploadId = state.MultipartUploadId,
                PartETags = etags,
            };

            // Unconditional: R2 documents no conditional complete, and the completing state already fences who may
            // get here. A second attempt meets NoSuchUpload below once the first has completed.
            await _s3.CompleteMultipartUploadAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.HasErrorCode(TusS3ErrorCodes.NoSuchUpload))
        {
            if (await _FinishedObjectHasLengthAsync(keys, fileId, length).ConfigureAwait(false))
            {
                _logger.LogS3FinishedObjectAlreadyWritten(fileId);

                return;
            }

            await _MarkGoneAsync(keys, fileId, upload, e.ErrorCode).ConfigureAwait(false);

            throw new TusStoreException($"File {fileId} does not exist: its multipart upload is gone");
        }
        catch (AmazonS3Exception e)
            when (e.HasErrorCode(TusS3ErrorCodes.InvalidPart)
                || e.HasErrorCode(TusS3ErrorCodes.InvalidPartOrder)
                || e.HasErrorCode(TusS3ErrorCodes.EntityTooSmall)
            )
        {
            // The provider lost or refuses the recorded parts; retrying cannot change that, so the upload is gone.
            await _MarkGoneAsync(keys, fileId, upload, e.ErrorCode).ConfigureAwait(false);

            throw new TusStoreException($"File {fileId} does not exist: its parts can no longer be assembled");
        }
    }

    // Uploads the tail as the upload's last parts, all of the part size but the last. The numbers start at the state's
    // counter, which no committed part uses; every attempt uploads the same bytes under the same numbers, so a repeat
    // replaces a part with identical content.
    private async Task<List<PartETag>> _UploadSegmentsAsPartsAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload
    )
    {
        var state = upload.State!;
        var partSize = state.PartSize;
        var tailLength = state.Segments.Sum(segment => segment.Length);
        var partCount = (int)((tailLength + partSize - 1) / partSize);

        if (state.NextPartNumber + partCount - 1 > TusS3PartSize.MaxPartCount)
        {
            _logger.LogS3PartNumbersExhausted(fileId);
            await _stateStore.TryMarkGoneAsync(keys, fileId, upload, CancellationToken.None).ConfigureAwait(false);

            throw new TusStoreException($"File {fileId} has used every part number and can no longer be completed");
        }

        var etags = new List<PartETag>(partCount);
        var buffer = _appendServices.PartPool.Rent(partSize);

        try
        {
            var filled = 0;
            var partNumber = state.NextPartNumber;

            foreach (var segment in state.Segments)
            {
                var copied = 0L;

                while (copied < segment.Length)
                {
                    var take = (int)Math.Min(partSize - filled, segment.Length - copied);
                    await TusS3PartWriter
                        .ReadSegmentAsync(
                            _appendServices,
                            segment,
                            copied,
                            buffer.AsMemory(filled, take),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                    copied += take;
                    filled += take;

                    if (filled == partSize)
                    {
                        etags.Add(
                            await _UploadPartAsync(keys, fileId, state, partNumber++, buffer, filled)
                                .ConfigureAwait(false)
                        );
                        filled = 0;
                    }
                }
            }

            if (filled > 0)
            {
                etags.Add(
                    await _UploadPartAsync(keys, fileId, state, partNumber, buffer, filled).ConfigureAwait(false)
                );
            }
        }
        finally
        {
            _appendServices.ReturnPartBuffer(buffer);
        }

        return etags;
    }

    private async Task<PartETag> _UploadPartAsync(
        TusS3Keys keys,
        string fileId,
        TusS3UploadState state,
        int partNumber,
        byte[] buffer,
        int length
    )
    {
        var etag = await TusS3Requests
            .UploadPartAsync(
                _s3,
                _options,
                keys.FinishedObject(fileId),
                state.MultipartUploadId,
                partNumber,
                buffer,
                length,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        return new PartETag(partNumber, etag);
    }

    private async Task<bool> _FinishedObjectHasLengthAsync(TusS3Keys keys, string fileId, long length)
    {
        try
        {
            var metadata = await _s3.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = _options.Bucket, Key = keys.FinishedObject(fileId) },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            return metadata.ContentLength == length;
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the finished object a completion that lost its committing write may have left behind, unless another
    /// request still owns it.
    /// </summary>
    /// <remarks>
    /// The loser's object write can land after the winner already removed the upload: the sweep deletes the finished
    /// key right after claiming the upload, so a single-object write still in flight then creates an object no state,
    /// record, or later pass refers to. Who won decides whether the object may go. An upload marked gone, or one with
    /// neither state nor completed record, owns nothing, and no request can make it own a finished object again. Any
    /// other state, or a completed record, belongs to a completion that moved the upload on (a second completion
    /// writes the same bytes under the same key), so its object stays. A failure here is logged and leaves the object
    /// to storage cost only: the caller rethrows the stale write either way.
    /// </remarks>
    private async Task _RemoveUnownedFinishedObjectAsync(TusS3Keys keys, string fileId)
    {
        try
        {
            var current = await _stateStore.LoadAsync(keys, fileId, CancellationToken.None).ConfigureAwait(false);

            if (current is { Completed: not null } || current?.State is { Status: not TusS3UploadStatus.Gone })
            {
                return;
            }

            await _s3.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = _options.Bucket, Key = keys.FinishedObject(fileId) },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            _logger.LogS3UnownedFinishedObjectRemoved(fileId);
        }
#pragma warning disable CA1031 // The stale write is what the caller reports; a failed cleanup only leaves storage cost.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogS3UnownedFinishedObjectRemoveFailed(e, fileId);
        }
    }

    private async Task _MarkGoneAsync(TusS3Keys keys, string fileId, TusS3LoadedUpload upload, string errorCode)
    {
        _logger.LogS3CompletionPartsRejected(fileId, errorCode);
        await _stateStore.TryMarkGoneAsync(keys, fileId, upload, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a finished object in one request, with the headers the provider chose for the upload. Every finished
    /// object the store writes outside a multipart upload goes through here. It takes no token: a cancelled write may
    /// still land, and its caller must know whether there is an object to record.
    /// </summary>
    /// <exception cref="AmazonS3Exception">A finished object already exists under the id (412).</exception>
    private async Task _PutFinishedObjectAsync(
        TusS3Keys keys,
        string fileId,
        string? metadata,
        byte[] content,
        int length
    )
    {
        await using var body = new MemoryStream(content, 0, length, writable: false);

        var request = new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = keys.FinishedObject(fileId),
            InputStream = body,
            AutoCloseStream = false,
            IfNoneMatch = "*",
        };

        _ApplyHeaders(await _GetObjectHeadersAsync(metadata).ConfigureAwait(false), request.Headers);
        TusS3RequestPresets.Apply(request, _options.Provider, _s3.Config?.ServiceURL);

        await _s3.PutObjectAsync(request, CancellationToken.None).ConfigureAwait(false);
    }

    private ValueTask<TusS3ObjectHeaders> _GetObjectHeadersAsync(string? metadata)
    {
        return _objectHeadersProvider.GetObjectHeadersAsync(TusS3File.DecodeMetadata(metadata));
    }

    private static void _ApplyHeaders(TusS3ObjectHeaders headers, HeadersCollection target)
    {
        if (headers.ContentType is not null)
        {
            target.ContentType = headers.ContentType;
        }

        if (headers.CacheControl is not null)
        {
            target.CacheControl = headers.CacheControl;
        }

        if (headers.ContentDisposition is not null)
        {
            target.ContentDisposition = headers.ContentDisposition;
        }

        if (headers.ContentEncoding is not null)
        {
            target.ContentEncoding = headers.ContentEncoding;
        }

        if (headers.ContentLanguage is not null)
        {
            target.ContentLanguage = headers.ContentLanguage;
        }
    }
}
