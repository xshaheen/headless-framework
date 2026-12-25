// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Headless.Checks;
using Headless.Tus.Internal;
using Headless.Tus.Models;

namespace Headless.Tus;

public sealed partial class TusAzureStore : ITusUploadLifecycleStore
{
    /// <summary>
    /// Records the instant after which <see cref="RemoveExpiredUploadsAsync"/> removes a finished upload, in the
    /// blob's <c>tus_finished_expiration</c> metadata key, or clears it.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="expiresAt">the removal deadline, or <see langword="null"/> to clear it</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>
    /// <see langword="false"/> when the blob does not exist or the upload is not finished, otherwise
    /// <see langword="true"/>
    /// </returns>
    /// <remarks>
    /// The write keeps the claim of the upload's consumer. It is conditional on the blob's ETag and replaces it, and
    /// the cleanup deletes a blob only while it still carries the ETag the pass listed. So a deadline cleared here is
    /// never lost to a pass that read the old one: whichever of the two reaches the blob first makes the other fail,
    /// and a write that lost reads the blob again.
    /// </remarks>
    /// <exception cref="RequestFailedException">
    /// thrown with status 412 when concurrent writers kept changing the blob through every retry
    /// </exception>
    public async Task<bool> SetRetentionDeadlineAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    )
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var blobClient = _GetBlobClient(fileId);

        for (var attempt = 1; ; attempt++)
        {
            // A rejected write drops what the request kept, so a retry reads the blob's current metadata.
            var azureFile = await _LoadFileAsync(blobClient, fileId, cancellationToken).ConfigureAwait(false);

            if (azureFile is null || _IsIncompleteUpload(azureFile.Metadata.UploadLength, azureFile.VerifiedLength))
            {
                return false;
            }

            azureFile.Metadata.FinishedExpiresAt = expiresAt;

            try
            {
                await _UpdateMetadataAsync(blobClient, azureFile, cancellationToken).ConfigureAwait(false);

                return true;
            }
            catch (RequestFailedException e)
                when (e.Status == 404 || (e.Status == 412 && attempt < _MaxExpirationWriteAttempts))
            {
                // Lost to another writer, or to the cleanup that deleted the blob; the next read tells which.
            }
        }
    }

    /// <summary>Returns the removal deadline of a finished upload.</summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>
    /// the deadline, or <see langword="null"/> when none is recorded, the upload is not finished, or the blob does
    /// not exist
    /// </returns>
    public async Task<DateTimeOffset?> GetRetentionDeadlineAsync(string fileId, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var azureFile = await _LoadFileAsync(fileId, cancellationToken).ConfigureAwait(false);

        return azureFile is null || _IsIncompleteUpload(azureFile.Metadata.UploadLength, azureFile.VerifiedLength)
            ? null
            : azureFile.Metadata.FinishedExpiresAt;
    }

    /// <summary>
    /// Deletes every expired incomplete upload and every finished upload whose removal deadline passed, in every
    /// tenant's location, handing each to <paramref name="beforeRemove"/> before its blob is deleted.
    /// </summary>
    /// <param name="beforeRemove">called before each delete; when it throws, the upload is kept</param>
    /// <param name="cancellationToken">token to cancel the listing, also given to <paramref name="beforeRemove"/></param>
    /// <returns>the number of uploads deleted in this call</returns>
    /// <remarks>
    /// A finished upload with a live claim is left to its consumer. Everything <see cref="RemoveExpiredFilesAsync"/>
    /// states about the pass holds here: it runs outside the per-file lock, each delete is conditional on the ETag the
    /// blob had when it was listed, and a failed delete is logged and does not stop the rest. A blob that changed
    /// between the listing and the delete (a resumed upload, or a finished upload the application kept or a consumer
    /// claimed in that instant) is therefore skipped after <paramref name="beforeRemove"/> already ran for it.
    /// </remarks>
    public Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(beforeRemove);

        return _RemoveExpiredUploadsAsync(beforeRemove, cancellationToken);
    }

    /// <summary>
    /// Puts the removal deadline the current endpoint asks for into <paramref name="metadata"/> when the write about
    /// to send it finishes the upload, and leaves none when the upload stays unfinished. A process that stops after
    /// the write then never leaves a finished upload without its deadline.
    /// </summary>
    /// <param name="metadata">
    /// the metadata of that write, with the upload length and the verified offset it is about to store
    /// </param>
    /// <param name="committedLength">the committed length of the blob after that write</param>
    /// <remarks>
    /// Call it right before every write that can finish an upload or undo its finish. The deadline counts as recorded
    /// before the write is sent, because a write that fails also fails the request, which then finishes nothing.
    /// </remarks>
    private void _DecideFinishedDeadline(TusAzureMetadata metadata, long committedLength)
    {
        var lifetime = _lifetimeScope?.Current;
        var isFinished = !_IsIncompleteUpload(metadata.UploadLength, metadata.GetVerifiedLength(committedLength));

        if (!isFinished)
        {
            metadata.FinishedExpiresAt = null;
        }
        else if (lifetime?.FinishedUploadRetention is { } retention)
        {
            metadata.FinishedExpiresAt = TusUploadLifetime.After(_timeProvider.GetUtcNow(), retention);
        }

        lifetime?.IsDeadlineRecorded = isFinished && lifetime.FinishedUploadRetention is not null;
    }
}
