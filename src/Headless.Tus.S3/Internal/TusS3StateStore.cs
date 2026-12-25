// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;

namespace Headless.Tus.Internal;

/// <summary>
/// Reads and writes an upload's state object and completed record, with every state write
/// conditional on the ETag the request holds. Every call names the keys of the tenant the upload belongs to, so one
/// instance serves every tenant.
/// </summary>
internal sealed class TusS3StateStore(
    IAmazonS3 s3,
    TusS3StoreOptions options,
    TusRequestMemo<TusS3LoadedUpload> memo,
    ILogger logger
)
{
    private const string _JsonContentType = "application/json";

    /// <summary>
    /// Loads an upload: its state when it is incomplete, its completed record when it is finished, or
    /// <see langword="null"/> when neither exists. An incomplete upload costs one request and a completed one two.
    /// </summary>
    public async Task<TusS3LoadedUpload?> LoadAsync(TusS3Keys keys, string fileId, CancellationToken cancellationToken)
    {
        if (memo.TryGet(_MemoKey(keys, fileId), out var memoized))
        {
            return memoized;
        }

        TusS3LoadedUpload upload;
        var info = await _TryGetAsync(keys.Info(fileId), cancellationToken).ConfigureAwait(false);

        if (info is not null)
        {
            upload = TusS3LoadedUpload.Incomplete(TusS3UploadState.FromJson(info.Value.Content), info.Value.ETag);
        }
        else
        {
            var record = await _TryGetAsync(keys.CompletedRecord(fileId), cancellationToken).ConfigureAwait(false);

            if (record is null)
            {
                return null;
            }

            upload = TusS3LoadedUpload.Finished(TusS3CompletedRecord.FromJson(record.Value.Content));
        }

        memo.Set(_MemoKey(keys, fileId), upload);

        return upload;
    }

    /// <summary>
    /// Reads an incomplete upload's state straight from storage, bypassing the request memo, or returns
    /// <see langword="null"/> when no state object exists.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored state is not one this build can read.</exception>
    public async Task<TusS3LoadedUpload?> ReadIncompleteAsync(
        TusS3Keys keys,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var info = await _TryGetAsync(keys.Info(fileId), cancellationToken).ConfigureAwait(false);

        return info is null
            ? null
            : TusS3LoadedUpload.Incomplete(TusS3UploadState.FromJson(info.Value.Content), info.Value.ETag);
    }

    /// <summary>Drops what this request remembers about an upload, after its objects were removed.</summary>
    public void Forget(TusS3Keys keys, string fileId)
    {
        memo.Remove(_MemoKey(keys, fileId));
    }

    /// <summary>
    /// Writes a new upload's state, only if no state exists under its id. The condition keeps a repeated id from
    /// replacing the state of the upload that has it.
    /// </summary>
    /// <param name="keys">the keys of the tenant the upload belongs to</param>
    /// <param name="fileId">the new upload's file id</param>
    /// <param name="state">the state the upload starts with</param>
    /// <param name="isOwnId">whether the store generated <paramref name="fileId"/> itself, so that it never repeats</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>the upload as written, carrying the ETag the next write of this request must send</returns>
    /// <remarks>
    /// The SDK sends a write again when the connection broke before the answer. If the first send had landed, storage
    /// refuses the second one. Under an id the store generated, the state that is there can only be this upload's own,
    /// so the creation goes on with it; under an id of the application it can be another upload's, so the refusal
    /// stands. The condition holds for the store's own ids too, because a first send can also arrive after the second
    /// one and would then set an upload in progress back to its beginning.
    /// </remarks>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused the write (412 or 409), and the state it holds is not one to go on with: the id is the
    /// application's, an earlier send is still being stored, or the upload expired and the sweep already claimed it.
    /// </exception>
    public async Task<TusS3LoadedUpload> CreateAsync(
        TusS3Keys keys,
        string fileId,
        TusS3UploadState state,
        bool isOwnId,
        CancellationToken cancellationToken
    )
    {
        TusS3LoadedUpload written;

        try
        {
            var etag = await _PutAsync(keys.Info(fileId), state.ToJson(), PutCondition.Create, cancellationToken)
                .ConfigureAwait(false);

            written = TusS3LoadedUpload.Incomplete(state, etag);
        }
        catch (AmazonS3Exception e) when (isOwnId && IsStaleWrite(e))
        {
            var stored = await ReadIncompleteAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            // The expiry sweep deletes an upload it marked gone without looking again, so going on would report an
            // upload as created that is about to disappear.
            if (stored is null or { State.Status: TusS3UploadStatus.Gone })
            {
                throw;
            }

            written = stored;
        }

        // Creation-with-upload runs its append in the same request, which then needs no read.
        memo.Set(_MemoKey(keys, fileId), written);

        return written;
    }

    /// <summary>
    /// Replaces the upload's state with <paramref name="upload"/>'s, only if storage still holds the ETag the upload
    /// was loaded or last written with.
    /// </summary>
    /// <returns>the upload as written, carrying the ETag the next write of this request must send</returns>
    /// <exception cref="AmazonS3Exception">
    /// Another request wrote the state after this one read it (412 or 409), or removed it (404). The exception is not
    /// translated: tusdotnet answers it with a 500, which tus clients retry by asking HEAD for the committed offset,
    /// whereas a <c>TusStoreException</c> would become a 400 that clients treat as fatal.
    /// </exception>
    public async Task<TusS3LoadedUpload> UpdateAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        CancellationToken cancellationToken
    )
    {
        var state = upload.State ?? throw new InvalidOperationException("A completed upload has no state to update.");

        try
        {
            var etag = await _PutAsync(
                    keys.Info(fileId),
                    state.ToJson(),
                    PutCondition.Match(upload.ETag!),
                    cancellationToken
                )
                .ConfigureAwait(false);

            var written = TusS3LoadedUpload.Incomplete(state, etag);
            memo.Set(_MemoKey(keys, fileId), written);

            return written;
        }
        catch (Exception e)
        {
            // The caller changed the memoized state for a write that did not land, so the next call must re-read.
            memo.Remove(_MemoKey(keys, fileId));

            if (e is AmazonS3Exception s3Exception && IsStaleWrite(s3Exception))
            {
                logger.LogS3StaleWriteRejected(fileId);
            }

            throw;
        }
    }

    /// <summary>
    /// Records a finished upload: copies its committing state into the completed record only if that exact committing
    /// ETag still owns the state, marks the state committed with <c>If-Match</c> on the same ETag, then deletes the
    /// state object.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both the record publication and the commit fence work on Amazon S3, Cloudflare R2, and S3-compatible servers
    /// without relying on conditional <c>DeleteObject</c> (which R2 does not support). <c>CopyObject</c> with
    /// <c>x-amz-copy-source-if-match</c> refuses to create the completed record if the expiry sweep already claimed or
    /// removed the state object. Marking the state <see cref="TusS3UploadStatus.Committed"/> with <c>If-Match</c>
    /// before deleting it ensures that a completion stalled between the copy and the delete fails as stale if the
    /// sweep reclaimed the upload in between, and once committed the sweep never deletes the upload's objects even if
    /// the final state delete stalls.
    /// </para>
    /// </remarks>
    /// <exception cref="AmazonS3Exception">
    /// Another request changed or removed the state since this completion marked it committing (see
    /// <see cref="IsStaleWrite"/>).
    /// </exception>
    public async Task CommitCompletionAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        TusS3CompletedRecord record,
        CancellationToken cancellationToken
    )
    {
        var state = upload.State ?? throw new InvalidOperationException("A completed upload needs no completion.");

        if (state.Status != TusS3UploadStatus.Committed)
        {
            var committingEtag = upload.ETag
                ?? throw new InvalidOperationException("A committing upload has no ETag to fence its record.");

            try
            {
                await s3.CopyObjectAsync(
                        new CopyObjectRequest
                        {
                            SourceBucket = options.Bucket,
                            SourceKey = keys.Info(fileId),
                            DestinationBucket = options.Bucket,
                            DestinationKey = keys.CompletedRecord(fileId),
                            ETagToMatch = committingEtag,
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (IsStaleWrite(e))
            {
                memo.Remove(_MemoKey(keys, fileId));
                logger.LogS3StaleWriteRejected(fileId);

                throw;
            }

            state.Status = TusS3UploadStatus.Committed;

            try
            {
                await UpdateAsync(keys, fileId, upload, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (IsStaleWrite(e))
            {
                // If the copy landed in the narrow window after a winning sweep already deleted the record key, remove
                // the unowned record before rethrowing the stale write.
                await _RemoveUnownedCompletedRecordAsync(keys, fileId).ConfigureAwait(false);

                throw;
            }
        }

        await s3.DeleteObjectAsync(
                new DeleteObjectRequest { BucketName = options.Bucket, Key = keys.Info(fileId) },
                cancellationToken
            )
            .ConfigureAwait(false);

        memo.Set(_MemoKey(keys, fileId), TusS3LoadedUpload.Finished(record));
    }

    private async Task _RemoveUnownedCompletedRecordAsync(TusS3Keys keys, string fileId)
    {
        try
        {
            var current = await ReadIncompleteAsync(keys, fileId, CancellationToken.None).ConfigureAwait(false);

            if (current is { State.Status: not TusS3UploadStatus.Gone })
            {
                return;
            }

            if (current is null && await _ObjectExistsAsync(keys.FinishedObject(fileId)).ConfigureAwait(false))
            {
                return;
            }

            await s3.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = options.Bucket, Key = keys.CompletedRecord(fileId) },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            logger.LogS3UnownedCompletedRecordRemoved(fileId);
        }
#pragma warning disable CA1031 // The stale write is what the caller reports; a failed cleanup only leaves storage cost.
        catch (Exception e)
#pragma warning restore CA1031
        {
            logger.LogS3UnownedCompletedRecordRemoveFailed(e, fileId);
        }
    }

    private async Task<bool> _ObjectExistsAsync(string key)
    {
        try
        {
            await s3.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = options.Bucket, Key = key },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a completed upload's record straight from storage with the ETag that fences its next write, or returns
    /// <see langword="null"/> when no record exists.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored record is not one this build can read.</exception>
    public async Task<(TusS3CompletedRecord Record, string ETag)?> ReadCompletedAsync(
        TusS3Keys keys,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var record = await _TryGetAsync(keys.CompletedRecord(fileId), cancellationToken).ConfigureAwait(false);

        return record is null ? null : (TusS3CompletedRecord.FromJson(record.Value.Content), record.Value.ETag);
    }

    /// <summary>
    /// Rewrites a completed upload's record, only if storage still holds the version <paramref name="etag"/> names.
    /// </summary>
    /// <returns>the ETag of the record as written</returns>
    /// <exception cref="AmazonS3Exception">Another writer changed or deleted the record first (see <see cref="IsStaleWrite"/>).</exception>
    public async Task<string> UpdateCompletedRecordAsync(
        TusS3Keys keys,
        string fileId,
        TusS3CompletedRecord record,
        string etag,
        CancellationToken cancellationToken
    )
    {
        // Whatever this request remembered is older than the write, whether or not the write succeeds.
        memo.Remove(_MemoKey(keys, fileId));

        return await WriteCompletedRecordAsync(keys, fileId, record, etag, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rewrites a completed upload's record as <see cref="UpdateCompletedRecordAsync"/> does, and leaves the request
    /// memo alone: a claim's renewals run beside the request, and the memo is not safe for two flows. What the request
    /// remembers stays right, because it never answers from the claim.
    /// </summary>
    /// <returns><inheritdoc cref="UpdateCompletedRecordAsync" path="/returns"/></returns>
    /// <exception cref="AmazonS3Exception"><inheritdoc cref="UpdateCompletedRecordAsync" path="/exception"/></exception>
    public Task<string> WriteCompletedRecordAsync(
        TusS3Keys keys,
        string fileId,
        TusS3CompletedRecord record,
        string etag,
        CancellationToken cancellationToken
    )
    {
        return _PutAsync(keys.CompletedRecord(fileId), record.ToJson(), PutCondition.Match(etag), cancellationToken);
    }

    /// <summary>Writes an empty object at <paramref name="key"/>, replacing any object already there.</summary>
    public Task PutMarkerAsync(string key, CancellationToken cancellationToken)
    {
        return _PutAsync(key, [], PutCondition.None, cancellationToken);
    }

    /// <summary>Deletes the object at <paramref name="key"/>; one that does not exist is already deleted.</summary>
    public Task DeleteKeyAsync(string key, CancellationToken cancellationToken)
    {
        return s3.DeleteObjectAsync(
            new DeleteObjectRequest { BucketName = options.Bucket, Key = key },
            cancellationToken
        );
    }

    /// <summary>
    /// Marks the upload gone, unless another request already moved it on (finished it, or marked it gone itself), in
    /// which case that request meets the same missing parts itself.
    /// </summary>
    /// <returns>the upload as written, or <paramref name="upload"/> when the write lost to another request</returns>
    public async Task<TusS3LoadedUpload> TryMarkGoneAsync(
        TusS3Keys keys,
        string fileId,
        TusS3LoadedUpload upload,
        CancellationToken cancellationToken
    )
    {
        upload.State!.Status = TusS3UploadStatus.Gone;

        try
        {
            return await UpdateAsync(keys, fileId, upload, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (IsStaleWrite(e) || e.StatusCode is HttpStatusCode.NotFound)
        {
            return upload;
        }
    }

    /// <summary>
    /// Whether a conditional write failed because storage no longer holds the version the writer read. Matched by
    /// status and error code: the SDK does not throw a dedicated exception type for these.
    /// </summary>
    public static bool IsStaleWrite(AmazonS3Exception exception)
    {
        return exception.StatusCode switch
        {
            HttpStatusCode.PreconditionFailed => true,
            // S3 answers 409 when a concurrent conditional write to the same key is still in flight.
            HttpStatusCode.Conflict => exception.HasErrorCode(TusS3ErrorCodes.ConditionalRequestConflict),
            // If-Match on a key another writer deleted (completion or termination won the race).
            HttpStatusCode.NotFound => exception.HasErrorCode(TusS3ErrorCodes.NoSuchKey),
            _ => false,
        };
    }

    private async Task<string> _PutAsync(
        string key,
        byte[] content,
        PutCondition condition,
        CancellationToken cancellationToken
    )
    {
        await using var body = new MemoryStream(content, writable: false);

        var request = new PutObjectRequest
        {
            BucketName = options.Bucket,
            Key = key,
            InputStream = body,
            AutoCloseStream = false,
            ContentType = _JsonContentType,
        };

        if (condition.IsCreate)
        {
            request.IfNoneMatch = "*";
        }
        else if (condition.ETag is not null)
        {
            request.IfMatch = condition.ETag;
        }

        TusS3RequestPresets.Apply(request, options.Provider, s3.Config?.ServiceURL);

        var response = await s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);

        return response.ETag;
    }

    /// <summary>
    /// The memo key of one tenant's upload. Neither a tenant id nor a file id can hold a slash, so the two parts
    /// cannot run into each other.
    /// </summary>
    private static string _MemoKey(TusS3Keys keys, string fileId)
    {
        return keys.Tenant is null ? fileId : keys.Tenant + "/" + fileId;
    }

    private readonly record struct PutCondition(bool IsCreate, string? ETag)
    {
        public static PutCondition None => default;

        public static PutCondition Create => new(IsCreate: true, ETag: null);

        public static PutCondition Match(string etag) => new(IsCreate: false, etag);
    }

    private async Task<(byte[] Content, string ETag)?> _TryGetAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await s3.GetObjectAsync(
                    new GetObjectRequest { BucketName = options.Bucket, Key = key },
                    cancellationToken
                )
                .ConfigureAwait(false);

            // A state object is small, so sizing the buffer from the declared length avoids regrowing it, and a buffer
            // filled exactly is handed over without the copy ToArray makes.
            var capacity = response.ContentLength is > 0 and <= int.MaxValue ? (int)response.ContentLength : 0;
            await using var buffer = new MemoryStream(capacity);
            await response.ResponseStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

            var content = buffer.Length == capacity && capacity > 0 ? buffer.GetBuffer() : buffer.ToArray();

            return (content, response.ETag);
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}

/// <summary>An upload as one read found it: either incomplete, with its state and ETag, or completed.</summary>
internal sealed class TusS3LoadedUpload
{
    private TusS3LoadedUpload(TusS3UploadState? state, string? etag, TusS3CompletedRecord? completed)
    {
        State = state;
        ETag = etag;
        Completed = completed;
    }

    /// <summary>The state of an incomplete upload; <see langword="null"/> when <see cref="Completed"/> is set.</summary>
    public TusS3UploadState? State { get; }

    /// <summary>The ETag the state was read or last written with, the fence for the next write.</summary>
    public string? ETag { get; }

    /// <summary>The record of a completed upload; <see langword="null"/> when <see cref="State"/> is set.</summary>
    public TusS3CompletedRecord? Completed { get; }

    /// <summary>
    /// When this request's append committed the state, so an expiry refresh later in the same request can tell how far
    /// past the commit tusdotnet set it; <see langword="null"/> when no append committed in this request.
    /// </summary>
    public DateTimeOffset? AppendCommittedAt { get; set; }

    public static TusS3LoadedUpload Incomplete(TusS3UploadState state, string etag)
    {
        return new(state, etag, completed: null);
    }

    public static TusS3LoadedUpload Finished(TusS3CompletedRecord record)
    {
        return new(state: null, etag: null, record);
    }
}
