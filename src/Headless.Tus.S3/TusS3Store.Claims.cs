// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Amazon.S3;
using Headless.Checks;
using Headless.Tus.Internal;
using tusdotnet.Models;

namespace Headless.Tus;

public sealed partial class TusS3Store : ITusUploadClaimStore
{
    // Long enough for the removal to finish by itself, short enough that one a crash stopped is soon finished.
    private static readonly TimeSpan _ConsumedRemovalRecovery = TimeSpan.FromMinutes(5);

    /// <summary>Claims a finished upload for one consumer, in the upload's completed record.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token that names the caller, new for each consumption.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryClaimAsync" path="/returns"/></returns>
    /// <remarks>
    /// Every change of a claim writes the record with <c>If-Match</c> on the ETag it was read with, as a retention
    /// deadline and a cleanup pass's decision do, so of two hosts that read the same record one is refused. An upload
    /// whose completion stopped before it was committed is refused until its client repeats the request that finished
    /// it, because that request writes the record again.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not positive.</exception>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a read or a write, or concurrent writers kept changing the record through every retry.
    /// </exception>
    public async Task<bool> TryClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        // Read before the record: once no completion is open, none opens again, so the record read next is final.
        var working = await _stateStore.ReadIncompleteAsync(_Keys(), fileId, cancellationToken).ConfigureAwait(false);

        if (working is { State.Status: not TusS3UploadStatus.Committed })
        {
            return false;
        }

        return await _TryChangeRecordAsync(
                fileId,
                record =>
                {
                    var now = _timeProvider.GetUtcNow();

                    if (
                        record.RemovalClaimedAt is not null
                        || (record.ClaimToken != claimToken && _IsClaimed(record, now))
                    )
                    {
                        return false;
                    }

                    record.ClaimToken = claimToken;
                    record.ClaimExpiresAt = now + duration;

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Makes the caller's claim last <paramref name="duration"/> from now.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryRenewClaimAsync" path="/returns"/></returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not positive.</exception>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a read or a write, or concurrent writers kept changing the record through every retry.
    /// </exception>
    public async Task<bool> TryRenewClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        return await _TryChangeRecordAsync(
                fileId,
                record =>
                {
                    if (!_HoldsClaim(record, claimToken))
                    {
                        return false;
                    }

                    record.ClaimExpiresAt = _timeProvider.GetUtcNow() + duration;

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Ends the caller's claim, so another consumer can take the upload at once.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryReleaseClaimAsync" path="/returns"/></returns>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a read or a write, or concurrent writers kept changing the record through every retry.
    /// </exception>
    public async Task<bool> TryReleaseClaimAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        DateTimeOffset? heldUntil = null;
        var wasReleased = false;

        var released = await _TryChangeRecordAsync(
                fileId,
                record =>
                {
                    if (!_HoldsClaim(record, claimToken))
                    {
                        // The write that found the claim held was refused, and the claim is gone. Nobody else could
                        // end a claim that has not expired yet, so the client retried a write that had landed and
                        // whose answer was lost.
                        wasReleased =
                            record is { ClaimToken: null, RemovalClaimedAt: null }
                            && heldUntil > _timeProvider.GetUtcNow();

                        return false;
                    }

                    heldUntil = record.ClaimExpiresAt;
                    record.ClaimToken = null;
                    record.ClaimExpiresAt = null;

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return released || wasReleased;
    }

    /// <summary>Removes the upload and every object stored for it, while the caller holds its claim.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the removal before the store commits to it.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryRemoveClaimedAsync" path="/returns"/></returns>
    /// <remarks>
    /// One conditional write of the completed record commits the removal, because Cloudflare R2 has no conditional
    /// delete to fence the deletes that follow. The record then names a deadline at most five minutes ahead, with a
    /// marker written before it, so a cleanup pass finishes a removal that stopped partway, however far ahead the
    /// upload's own deadline was, and tells no observer.
    /// </remarks>
    /// <exception cref="TusStoreException">The id is invalid.</exception>
    /// <exception cref="AmazonS3Exception">
    /// Storage refused a request, or concurrent writers kept changing the record through every retry.
    /// </exception>
    public async Task<bool> TryRemoveClaimedAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var keys = _Keys();
        DateTimeOffset? heldUntil = null;
        TusS3CompletedRecord record;

        for (var attempt = 1; ; attempt++)
        {
            var read = await _stateStore.ReadCompletedAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            if (read is null)
            {
                if (heldUntil > _timeProvider.GetUtcNow())
                {
                    // The write that committed this consumer's removal landed before its reply was lost, and a
                    // concurrent cleanup pass finished deleting the upload while this consumer's claim still held.
                    _stateStore.Forget(keys, fileId);

                    return true;
                }

                return false;
            }

            if (read.Value.Record.ClaimToken != claimToken)
            {
                return false;
            }

            var (current, etag) = read.Value;
            record = current;
            heldUntil = record.ClaimExpiresAt;

            if (record.RemovalClaimedAt is not null)
            {
                if (!record.IsConsumed)
                {
                    // A cleanup pass took the upload after the claim had expired.
                    return false;
                }

                // An earlier call with this token committed the removal and did not finish it.
                break;
            }

            var now = _timeProvider.GetUtcNow();
            record.RemovalClaimedAt = now;
            record.IsConsumed = true;

            // A sooner deadline already has its marker. A new one must not be due yet, or a pass could read it before
            // the record names it, and delete it as a leftover.
            if (record.ExpiresAt is not { } deadline || deadline > now + _ConsumedRemovalRecovery)
            {
                record.ReplacedExpiresAt = record.ExpiresAt;
                record.ExpiresAt = now + _ConsumedRemovalRecovery;
                await _stateStore
                    .PutMarkerAsync(keys.ExpiringMarker(fileId, record.ExpiresAt.Value), cancellationToken)
                    .ConfigureAwait(false);
            }

            try
            {
                await _stateStore
                    .WriteCompletedRecordAsync(keys, fileId, record, etag, cancellationToken)
                    .ConfigureAwait(false);

                break;
            }
            catch (AmazonS3Exception e) when (TusS3StateStore.IsStaleWrite(e) && attempt < _MaxRecordWriteAttempts)
            {
                // Lost to another writer; the next read tells which.
            }
        }

        try
        {
            // A claimed upload has no segments left, so nothing is listed; still include keys.Info(fileId) in the
            // batch delete so any leftover Committed state object cannot keep the deleted upload readable.
            await _DeleteUploadObjectsAsync(keys, fileId, workingSet: [keys.Info(fileId)]).ConfigureAwait(false);
            await _DeleteMarkersAsync(keys, fileId, record).ConfigureAwait(false);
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

        return true;
    }

    /// <summary>
    /// Reads the completed record, lets <paramref name="change"/> decide on it, and writes it back only if nobody
    /// changed it meanwhile, deciding again when somebody did.
    /// </summary>
    /// <remarks>
    /// The record is read and written past the request memo, which is not safe for a renewal that runs beside the
    /// request.
    /// </remarks>
    /// <returns><see langword="false"/> when there is no record or <paramref name="change"/> refused it.</returns>
    private async Task<bool> _TryChangeRecordAsync(
        string fileId,
        Func<TusS3CompletedRecord, bool> change,
        CancellationToken cancellationToken
    )
    {
        var keys = _Keys();

        for (var attempt = 1; ; attempt++)
        {
            var read = await _stateStore.ReadCompletedAsync(keys, fileId, cancellationToken).ConfigureAwait(false);

            if (read is not var (record, etag) || !change(record))
            {
                return false;
            }

            try
            {
                await _stateStore
                    .WriteCompletedRecordAsync(keys, fileId, record, etag, cancellationToken)
                    .ConfigureAwait(false);

                return true;
            }
            catch (AmazonS3Exception e) when (TusS3StateStore.IsStaleWrite(e) && attempt < _MaxRecordWriteAttempts)
            {
                // Lost to another writer; the next read tells which.
            }
        }
    }

    /// <summary>Whether a consumer's claim keeps every other consumer and the cleanup away from the upload.</summary>
    private static bool _IsClaimed(TusS3CompletedRecord record, DateTimeOffset now)
    {
        return record.ClaimToken is not null && record.ClaimExpiresAt > now;
    }

    private static bool _HoldsClaim(TusS3CompletedRecord record, Guid claimToken)
    {
        return record.ClaimToken == claimToken && record.RemovalClaimedAt is null;
    }

    /// <summary>Deletes every marker the record of a removed upload names.</summary>
    private async Task _DeleteMarkersAsync(TusS3Keys keys, string fileId, TusS3CompletedRecord record)
    {
        DateTimeOffset?[] deadlines = [record.ReplacedExpiresAt, record.ExpiresAt];

        foreach (var deadline in deadlines)
        {
            if (deadline is { } instant)
            {
                await _stateStore
                    .DeleteKeyAsync(keys.ExpiringMarker(fileId, instant), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }
}
