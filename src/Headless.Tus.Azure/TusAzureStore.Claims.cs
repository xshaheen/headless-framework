// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Headless.Checks;
using Headless.Tus.Models;

namespace Headless.Tus;

public sealed partial class TusAzureStore : ITusUploadClaimStore
{
    /// <summary>
    /// Claims a finished upload for one consumer, in the blob's <c>tus_claim_token</c> and
    /// <c>tus_claim_expiration</c> metadata keys.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token that names the caller, new for each consumption.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryClaimAsync" path="/returns"/></returns>
    /// <remarks>
    /// Every change of a claim is one metadata write conditional on the ETag the blob was read with, as a retention
    /// deadline is, so of two hosts that read the same blob one is refused. The cleanup deletes a blob only while it
    /// has the ETag the pass listed, so a claim taken after the listing keeps the upload.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not positive.</exception>
    /// <exception cref="RequestFailedException">
    /// Storage refused a read or a write, or concurrent writers kept changing the blob through every retry.
    /// </exception>
    public Task<bool> TryClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);

        return _TryChangeClaimAsync(
            fileId,
            metadata =>
            {
                var now = _timeProvider.GetUtcNow();

                if (metadata.ClaimToken != claimToken && metadata.IsClaimed(now))
                {
                    return false;
                }

                metadata.ClaimToken = claimToken;
                metadata.ClaimExpiresAt = now + duration;

                return true;
            },
            cancellationToken
        );
    }

    /// <summary>Makes the caller's claim last <paramref name="duration"/> from now.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryRenewClaimAsync" path="/returns"/></returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not positive.</exception>
    /// <exception cref="RequestFailedException">
    /// Storage refused a read or a write, or concurrent writers kept changing the blob through every retry.
    /// </exception>
    public Task<bool> TryRenewClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);

        return _TryChangeClaimAsync(
            fileId,
            metadata =>
            {
                if (metadata.ClaimToken != claimToken)
                {
                    return false;
                }

                metadata.ClaimExpiresAt = _timeProvider.GetUtcNow() + duration;

                return true;
            },
            cancellationToken
        );
    }

    /// <summary>Ends the caller's claim, so another consumer can take the upload at once.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryReleaseClaimAsync" path="/returns"/></returns>
    /// <exception cref="RequestFailedException">
    /// Storage refused a read or a write, or concurrent writers kept changing the blob through every retry.
    /// </exception>
    public async Task<bool> TryReleaseClaimAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        DateTimeOffset? heldUntil = null;
        var wasReleased = false;

        var released = await _TryChangeClaimAsync(
                fileId,
                metadata =>
                {
                    if (metadata.ClaimToken != claimToken)
                    {
                        // The write that found the claim held was refused, and the claim is gone. Nobody else could
                        // end a claim that has not expired yet, so the client retried a write that had landed and
                        // whose answer was lost.
                        wasReleased = metadata.ClaimToken is null && heldUntil > _timeProvider.GetUtcNow();

                        return false;
                    }

                    heldUntil = metadata.ClaimExpiresAt;
                    metadata.ClaimToken = null;
                    metadata.ClaimExpiresAt = null;

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return released || wasReleased;
    }

    /// <summary>Deletes the upload's blob, while the caller holds its claim.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryRemoveClaimedAsync" path="/returns"/></returns>
    /// <remarks>
    /// The upload goes in one delete conditional on the ETag the claim was read with, so it cannot stop partway. The
    /// partial uploads a final upload still has to delete go before it.
    /// </remarks>
    /// <exception cref="RequestFailedException">
    /// Storage refused a read or the delete, or concurrent writers kept changing the blob through every retry.
    /// </exception>
    public async Task<bool> TryRemoveClaimedAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var blobClient = _GetBlobClient(fileId);
        DateTimeOffset? heldUntil = null;

        for (var attempt = 1; ; attempt++)
        {
            var file = await _ReadFileAsync(blobClient, fileId, cancellationToken).ConfigureAwait(false);

            if (file is null)
            {
                return isOwnRemoval();
            }

            if (file.Metadata.ClaimToken != claimToken)
            {
                return false;
            }

            heldUntil = file.Metadata.ClaimExpiresAt;

            if (file.Metadata.DeletesPartials)
            {
                await _DeletePartialsAsync(file.Metadata, _tenantScope?.GetSegment()).ConfigureAwait(false);
            }

            try
            {
                return await _DeleteBlobAsync(blobClient, fileId, _IfUnchanged(file), cancellationToken)
                        .ConfigureAwait(false) || isOwnRemoval();
            }
            catch (RequestFailedException e) when (e.Status == 412 && attempt < _MaxExpirationWriteAttempts)
            {
                // Lost to another writer; the next read tells which.
            }
        }

        // The blob was there when this call read it, and is gone. No other consumer or pass can take an upload whose
        // claim has not expired yet, so the client retried a delete that had landed and whose answer was lost, or the
        // application deleted the upload outright, which leaves the holder nothing to do either.
        bool isOwnRemoval() => heldUntil > _timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Reads a finished upload's metadata, lets <paramref name="change"/> decide on it, and writes it back only if
    /// nobody changed the blob meanwhile, deciding again when somebody did.
    /// </summary>
    /// <remarks>
    /// The blob is read and written past the request memo, which is not safe for a renewal that runs beside the
    /// request. A write the request makes later from what it remembers is refused for its old ETag, and tried again.
    /// </remarks>
    /// <returns>
    /// <see langword="false"/> when there is no finished upload or <paramref name="change"/> refused it.
    /// </returns>
    private async Task<bool> _TryChangeClaimAsync(
        string fileId,
        Func<TusAzureMetadata, bool> change,
        CancellationToken cancellationToken
    )
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);
        var blobClient = _GetBlobClient(fileId);

        for (var attempt = 1; ; attempt++)
        {
            var file = await _ReadFileAsync(blobClient, fileId, cancellationToken).ConfigureAwait(false);

            if (
                file is null
                || _IsIncompleteUpload(file.Metadata.UploadLength, file.VerifiedLength)
                || !change(file.Metadata)
            )
            {
                return false;
            }

            try
            {
                await blobClient
                    .SetMetadataAsync(file.Metadata.ToAzure(), _IfUnchanged(file), cancellationToken)
                    .ConfigureAwait(false);

                return true;
            }
            catch (RequestFailedException e) when (e.Status == 404)
            {
                return false;
            }
            catch (RequestFailedException e) when (e.Status == 412 && attempt < _MaxExpirationWriteAttempts)
            {
                // Lost to another writer; the next read tells which.
            }
        }
    }
}
