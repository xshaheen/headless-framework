// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Amazon.S3.Model;
using Headless.Tus.Internal;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store
{
    /// <summary>
    /// Removes everything the upload owns: every multipart upload under its finished key, its finished object and
    /// completed record, and its working set (state object and tail segments, recorded or not).
    /// </summary>
    /// <param name="fileId">the TUS file identifier to delete</param>
    /// <param name="cancellationToken">
    /// token to cancel the operation until it deletes the first object; from then on it runs to its end
    /// </param>
    /// <remarks>
    /// Works for an incomplete, completing, or completed upload, and succeeds when nothing is stored under the id. The
    /// state object goes last: until it is deleted the upload still reads as present, so a termination that fails
    /// partway leaves an upload the client can terminate again rather than half an upload that reads as gone.
    /// <para>
    /// The completed record goes after the finished object. A process that stops between the two leaves a finished
    /// upload that still reads as present although its content is gone. Terminating it again removes the rest, and so
    /// does <see cref="RemoveExpiredUploadsAsync"/> once the upload's deadline passes. Without a deadline, nothing else
    /// removes it.
    /// </para>
    /// <para>
    /// A storage failure is logged and rethrown, so a tus <c>DELETE</c> never reports success while objects remain.
    /// </para>
    /// </remarks>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">Storage refused a listing, an abort, or a delete.</exception>
    public async Task DeleteFileAsync(string fileId, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var keys = _Keys();

        try
        {
            var workingSet = await _ListWorkingSetAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            // Every multipart upload on the key, not only the recorded one: a crashed or stale writer can leave one the
            // state never recorded, and it would otherwise hold its parts until the provider's abort rule.
            await _AbortMultipartUploadsOnFinishedKeyAsync(keys, fileId, cancellationToken).ConfigureAwait(false);
            await _DeleteUploadObjectsAsync(keys, fileId, workingSet).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogS3FileDeleteFailed(e, fileId);

            throw;
        }
        finally
        {
            _stateStore.Forget(keys, fileId);
        }

        _logger.LogS3FileDeleted(fileId);
    }

    /// <summary>The keys of every object under the upload's working set, its state object included.</summary>
    private async Task<List<string>> _ListWorkingSetAsync(
        TusS3Keys keys,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var objectKeys = new List<string>();
        var request = new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = keys.WorkingSet(fileId) };
        ListObjectsV2Response response;

        do
        {
            response = await _s3.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            objectKeys.AddRange((response.S3Objects ?? []).Select(o => o.Key));
            request.ContinuationToken = response.NextContinuationToken;
        } while (response.IsTruncated is true);

        return objectKeys;
    }

    private async Task _AbortMultipartUploadsOnFinishedKeyAsync(
        TusS3Keys keys,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var finishedKey = keys.FinishedObject(fileId);
        await foreach (
            var upload in TusS3Requests
                .ListMultipartUploadsAsync(_s3, _options.Bucket, finishedKey, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            // The prefix also matches longer keys, which belong to other uploads.
            if (string.Equals(upload.Key, finishedKey, StringComparison.Ordinal))
            {
                await _AbortMultipartUploadIfExistsAsync(keys, fileId, upload.UploadId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Aborts one multipart upload of the file, treating one that no longer exists as already aborted.</summary>
    private async Task _AbortMultipartUploadIfExistsAsync(
        TusS3Keys keys,
        string fileId,
        string uploadId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var request = new AbortMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = keys.FinishedObject(fileId),
                UploadId = uploadId,
            };

            await _s3.AbortMultipartUploadAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception e) when (e.HasErrorCode(TusS3ErrorCodes.NoSuchUpload))
        {
            // Completed, aborted by another request, or removed by the provider's abort rule: nothing is left to free.
        }
    }

    /// <summary>
    /// Deletes the upload's finished object, then its completed record together with its listed working set, then its
    /// state object last.
    /// </summary>
    /// <remarks>
    /// The finished object goes in a request of its own. Storage can refuse one key of a batch and delete the rest, and
    /// an object that outlives its record is never found again: the record and the state are what a repeated removal
    /// and the cleanup look for. It takes no token, because a caller that cancels between the two requests would leave
    /// a record whose content is gone.
    /// </remarks>
    private async Task _DeleteUploadObjectsAsync(TusS3Keys keys, string fileId, List<string> workingSet)
    {
        await _s3.DeleteObjectAsync(
                new DeleteObjectRequest { BucketName = _options.Bucket, Key = keys.FinishedObject(fileId) },
                CancellationToken.None
            )
            .ConfigureAwait(false);

        var infoKey = keys.Info(fileId);
        var hasInfo = false;
        List<string> objectKeys = [keys.CompletedRecord(fileId)];

        foreach (var key in workingSet)
        {
            if (string.Equals(key, infoKey, StringComparison.Ordinal))
            {
                hasInfo = true;
            }
            else
            {
                objectKeys.Add(key);
            }
        }

        // Only keep info last in a separate delete when other working-set objects depend on it for recovery.
        var deleteInfoSeparately = hasInfo && objectKeys.Count > 1;

        if (hasInfo && !deleteInfoSeparately)
        {
            objectKeys.Add(infoKey);
        }

        await _DeleteObjectKeysAsync(objectKeys).ConfigureAwait(false);

        if (deleteInfoSeparately)
        {
            await _s3.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = _options.Bucket, Key = infoKey },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>Deletes the keys in batches, failing if storage refused any of them.</summary>
    /// <exception cref="AmazonS3Exception">Storage refused the delete of at least one key.</exception>
    private Task _DeleteObjectKeysAsync(List<string> keys)
    {
        return TusS3Requests.DeleteKeysAsync(
            _s3,
            _options.Bucket,
            keys,
            message => new AmazonS3Exception(message),
            CancellationToken.None
        );
    }
}
