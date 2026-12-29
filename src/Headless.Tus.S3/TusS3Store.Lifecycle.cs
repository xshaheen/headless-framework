// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Amazon.S3.Model;
using Headless.Checks;
using Headless.Tus.Internal;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store
{
    private const int _MaxRecordWriteAttempts = 3;

    /// <summary>
    /// Records the instant after which <see cref="RemoveExpiredUploadsAsync"/> removes a finished upload, or clears
    /// it.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="expiresAt">the removal deadline, or <see langword="null"/> to clear it</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>
    /// <see langword="false"/> when the upload does not exist, is not finished, or its removal is already committed,
    /// otherwise <see langword="true"/>
    /// </returns>
    /// <remarks>
    /// <para>
    /// The deadline lives in the upload's completed record, written with <c>If-Match</c> on the ETag it was read
    /// with. A cleanup pass commits an upload's removal through the same conditional write before it deletes anything,
    /// so a deadline cleared here is never lost to a pass that read the old one: whichever write reaches the record
    /// first makes the other fail. A write that loses to a renewal of the consumer's claim is tried again, and keeps
    /// the claim.
    /// </para>
    /// <para>
    /// A deadline also gets an empty marker object under <c>.tus-expiring/</c>, which is how a pass finds the
    /// uploads that are due without reading every finished upload. The marker is written before the record and a
    /// replaced one is deleted after it, so a failure in between leaves at most a marker the record does not match,
    /// which the next pass deletes.
    /// </para>
    /// </remarks>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a read or a write, or concurrent writers kept changing the record through every retry.
    /// </exception>
    public async Task<bool> SetRetentionDeadlineAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    )
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var keys = _Keys();

        // Read before the record: once no completion is open, none opens again, so the record read next is final.
        var working = await _stateStore.ReadIncompleteAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

        if (working is { State.Status: not TusS3UploadStatus.Committed })
        {
            return false;
        }

        for (var attempt = 1; ; attempt++)
        {
            var read = await _stateStore.ReadCompletedAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            if (read is not var (record, etag) || record.RemovalClaimedAt is not null)
            {
                return false;
            }

            var previous = record.ExpiresAt;

            if (expiresAt is { } deadline)
            {
                await _stateStore
                    .PutMarkerAsync(keys.ExpiringMarker(fileId, deadline), cancellationToken)
                    .ConfigureAwait(false);
            }

            record.ExpiresAt = expiresAt;

            try
            {
                await _stateStore
                    .UpdateCompletedRecordAsync(keys, fileId, record, etag, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AmazonS3Exception e) when (TusS3StateStore.IsStaleWrite(e) && attempt < _MaxRecordWriteAttempts)
            {
                // Lost to another writer, or to a pass that is removing the upload; the next read tells which.
                continue;
            }

            // A marker whose rounded-down second is already due could have been deleted as a leftover by a
            // concurrent sweep before the record write landed; re-put it now that the record names it.
            if (
                expiresAt is { } dueDeadline
                && dueDeadline.ToUnixTimeSeconds() <= _timeProvider.GetUtcNow().ToUnixTimeSeconds()
            )
            {
                await _stateStore
                    .PutMarkerAsync(keys.ExpiringMarker(fileId, dueDeadline), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (
                previous is { } replaced
                && (
                    expiresAt is not { } current
                    || !string.Equals(
                        TusS3Keys.MarkerTime(replaced),
                        TusS3Keys.MarkerTime(current),
                        StringComparison.Ordinal
                    )
                )
            )
            {
                await _stateStore
                    .DeleteKeyAsync(keys.ExpiringMarker(fileId, replaced), cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }
    }

    /// <summary>Returns the removal deadline of a finished upload.</summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>
    /// the deadline, or <see langword="null"/> when none is recorded, the upload is not finished, or it does not
    /// exist
    /// </returns>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">Storage refused the read.</exception>
    public async Task<DateTimeOffset?> GetRetentionDeadlineAsync(string fileId, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var keys = _Keys();
        var upload = await _stateStore.LoadAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

        // A completion that stopped before it deleted its committed state still published the record.
        if (upload?.State is { Status: TusS3UploadStatus.Committed })
        {
            var read = await _stateStore.ReadCompletedAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            return read?.Record.ExpiresAt;
        }

        return upload?.Completed?.ExpiresAt;
    }

    /// <summary>
    /// Removes every abandoned incomplete upload and every finished upload whose removal deadline passed, in every
    /// tenant's location, handing each to <paramref name="beforeRemove"/> before its objects are deleted.
    /// </summary>
    /// <param name="beforeRemove">called before each removal; when it throws, the upload is kept</param>
    /// <param name="cancellationToken">token to cancel the listings, also given to <paramref name="beforeRemove"/></param>
    /// <returns>the number of uploads removed in this pass</returns>
    /// <remarks>
    /// <para>
    /// Incomplete uploads are handled as <see cref="RemoveExpiredFilesAsync"/> states. <paramref name="beforeRemove"/>
    /// runs after the pass claimed the upload as gone, so it is never called for an upload a request then resumes;
    /// an upload it keeps stays claimed, reads as missing to its client, and is offered again on the next pass.
    /// </para>
    /// <para>
    /// Finished uploads cost one listing per 1,000 uploads that have a deadline, and nothing for the ones that have
    /// none. The pass reads the state and the record of each upload whose deadline passed, leaves one alone that is
    /// still being finished or whose consumer holds a live claim, commits its removal with a conditional write that neither
    /// <see cref="SetRetentionDeadlineAsync"/> nor <see cref="TryClaimAsync"/> can overtake, calls
    /// <paramref name="beforeRemove"/>, then deletes the finished object, the record, and the marker. A removal a
    /// consumer committed and did not finish is finished without calling <paramref name="beforeRemove"/> and is not
    /// counted. A marker whose upload is gone, or whose record
    /// names another deadline or none, is a leftover and is deleted.
    /// </para>
    /// </remarks>
    /// <exception cref="AmazonS3Exception">Storage refused a listing or a read.</exception>
    public async Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(beforeRemove);

        var removed = await _RemoveAbandonedUploadsAsync(beforeRemove, cancellationToken).ConfigureAwait(false);

        removed += await _RemoveRetainedUploadsAsync(beforeRemove, cancellationToken).ConfigureAwait(false);

        _logger.LogS3ExpiredUploadsRemoved(removed);

        return removed;
    }

    /// <summary>
    /// Hands an upload the pass is about to destroy to <paramref name="beforeRemove"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the callback threw, so the upload is kept</returns>
    private async Task<bool> _OfferForRemovalAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        string fileId,
        string? metadata,
        bool isFinished,
        CancellationToken cancellationToken
    )
    {
        var upload = new TusExpiredUpload
        {
            FileId = fileId,
            Metadata = metadata,
            IsFinished = isFinished,
        };

        try
        {
            await beforeRemove(upload, cancellationToken).ConfigureAwait(false);

            return true;
        }
#pragma warning disable CA1031 // Whatever the callback threw, the contract is the same: keep the upload, go on.
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _logger.LogS3ExpiredUploadKeptByCallback(e, fileId);

            return false;
        }
    }

    /// <summary>Removes the finished uploads whose removal deadline passed, in every tenant's location.</summary>
    private async Task<int> _RemoveRetainedUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow();
        var root = _unscopedKeys.ExpiringRoot;
        var request = new ListObjectsV2Request { BucketName = _options.Bucket, Prefix = root };
        var removed = 0;

        ListObjectsV2Response response;

        do
        {
            try
            {
                response = await _s3.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The cleanup job is shutting down; the next pass handles the rest.
                break;
            }
            catch (Exception e)
            {
                _logger.LogS3ExpiredUploadsScanFailed(e);

                throw;
            }

            foreach (var marker in response.S3Objects ?? [])
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return removed;
                }

                // A key the store could not have built is another writer's object, and stays. So does a marker
                // that is not due, unread: a deadline is written marker first, and a marker judged against a
                // record that does not name it yet would be deleted as a leftover.
                if (
                    TusS3Keys.TryParseExpiringMarker(
                        root,
                        marker.Key,
                        out var markerTime,
                        out var expiresAt,
                        out var tenant,
                        out var fileId
                    )
                    && expiresAt <= now
                    && await _RemoveRetainedUploadAsync(
                            marker.Key,
                            markerTime,
                            tenant is null ? _unscopedKeys : _unscopedKeys.ForTenant(tenant),
                            fileId,
                            now,
                            beforeRemove,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    removed++;
                }
            }

            request.ContinuationToken = response.NextContinuationToken;
        } while (response.IsTruncated is true);

        return removed;
    }

    /// <summary>Commits the removal of one finished upload whose marker is due, then destroys its objects.</summary>
    /// <returns><see langword="true"/> when the upload expired and was removed</returns>
    private async Task<bool> _RemoveRetainedUploadAsync(
        string markerKey,
        string markerTime,
        TusS3Keys keys,
        string fileId,
        DateTimeOffset now,
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // The state goes first. While a completion is still recording the upload, or stopped before it was done,
            // the record may be missing or about to be written again, so the upload and its marker stay for the
            // request that finishes it, or for the pass that finds it abandoned. A completion that lands between
            // the two reads has then published the record this pass reads next. Read the other way round, its record
            // would look missing here and its only marker would be deleted as a leftover.
            var unfinished = await _stateStore
                .ReadIncompleteAsync(keys, fileId, CancellationToken.None)
                .ConfigureAwait(false);

            if (unfinished is { State.Status: not TusS3UploadStatus.Committed })
            {
                return false;
            }

            var read = await _stateStore.ReadCompletedAsync(keys, fileId, CancellationToken.None).ConfigureAwait(false);

            // The record decides, never the marker: the upload was deleted, kept, or given another deadline since.
            if (
                read is not var (record, etag)
                || record.ExpiresAt is not { } expiresAt
                || !string.Equals(TusS3Keys.MarkerTime(expiresAt), markerTime, StringComparison.Ordinal)
            )
            {
                await _stateStore.DeleteKeyAsync(markerKey, CancellationToken.None).ConfigureAwait(false);
                _logger.LogS3LeftoverExpiringMarkerRemoved(fileId);

                return false;
            }

            // The marker names the deadline to the second, rounded down.
            if (expiresAt > now)
            {
                return false;
            }

            if (record.RemovalClaimedAt is null)
            {
                // Its consumer decides, and the marker stays for a pass that finds the claim released or expired.
                if (_IsClaimed(record, now))
                {
                    return false;
                }

                record.RemovalClaimedAt = now;

                try
                {
                    await _stateStore
                        .UpdateCompletedRecordAsync(keys, fileId, record, etag, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (AmazonS3Exception e) when (TusS3StateStore.IsStaleWrite(e))
                {
                    _logger.LogS3ExpiredUploadChangedBeforeRemoval(fileId);

                    return false;
                }
            }

            // Committed: the deadline can no longer be cleared, so the objects can go once the caller has been told. An
            // upload its consumer was removing did not expire, so there is nobody to tell.
            if (
                !record.IsConsumed
                && !await _OfferForRemovalAsync(
                        beforeRemove,
                        fileId,
                        record.Metadata,
                        isFinished: true,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                return false;
            }

            // A committed state left behind would keep the removed upload readable at the offset from before its final
            // PATCH, so a client that re-sends that PATCH would get a success for content that is gone.
            List<string> workingSet = unfinished is null ? [] : [keys.Info(fileId)];
            await _DeleteUploadObjectsAsync(keys, fileId, workingSet).ConfigureAwait(false);
            await _DeleteMarkersAsync(keys, fileId, record).ConfigureAwait(false);

            return !record.IsConsumed;
        }
#pragma warning disable CA1031 // One upload's failure must not stop the pass; it is logged and retried next pass.
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _logger.LogS3ExpiredUploadRemoveFailed(e, fileId);

            return false;
        }
    }
}
