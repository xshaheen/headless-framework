// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Storage.Blobs.Models;
using Headless.Tus.Internal;
using Headless.Tus.Models;
using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Headless.Tus;

public sealed partial class TusAzureStore : ITusExpirationStore
{
    /// <summary>
    /// Stores the expiration timestamp for the given upload in the blob's metadata.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="expires">the UTC instant after which the upload is considered expired</param>
    /// <param name="cancellationToken">unused; see remarks</param>
    /// <remarks>
    /// If the blob does not exist, the call is silently ignored and a warning is logged. The
    /// expiration value is persisted in the <c>tus_expiration</c> blob metadata key and evaluated
    /// during <c>GetExpiredFilesAsync</c> and <c>RemoveExpiredFilesAsync</c>.
    /// <para>
    /// <paramref name="cancellationToken"/> is deliberately ignored (mirroring
    /// <c>TusDiskStore</c>, whose store operations are non-cancellable): tusdotnet refreshes the
    /// sliding expiration <em>after</em> a PATCH using the request's token, which is already
    /// cancelled when the client paused or disconnected mid-request — exactly when the just
    /// -committed partial data still needs its expiration window extended so the client can resume.
    /// </para>
    /// </remarks>
    /// <exception cref="Azure.RequestFailedException">
    /// thrown with status 412 when concurrent writers kept changing the blob through every retry of
    /// the expiration write
    /// </exception>
    public async Task SetExpirationAsync(string fileId, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var blobClient = _GetBlobClient(fileId);

        try
        {
            // The expiration is merged into whatever metadata the blob holds now; it carries no view of
            // the upload's content. So when the fenced write loses to a concurrent writer, re-reading and
            // re-applying is safe, whereas failing would turn a PATCH whose data already committed into
            // an error response.
            for (var attempt = 1; ; attempt++)
            {
                // A rejected write drops what the request kept, so a retry reads the blob's current metadata.
                var azureFile = await _LoadFileAsync(blobClient, fileId, CancellationToken.None).ConfigureAwait(false);

                if (azureFile == null)
                {
                    _logger.CannotSetExpirationForMissingFile(fileId);

                    return;
                }

                azureFile.Metadata.ExpiresAt = expires;

                try
                {
                    await _UpdateMetadataAsync(blobClient, azureFile, CancellationToken.None).ConfigureAwait(false);

                    break;
                }
                catch (RequestFailedException e) when (e.Status == 404)
                {
                    // The blob was deleted concurrently between the read and this metadata write.
                    _logger.CannotSetExpirationForMissingFile(fileId);

                    return;
                }
                catch (RequestFailedException e) when (e.Status == 412 && attempt < _MaxExpirationWriteAttempts)
                {
                    // Lost the race to another writer; retry against the blob's current metadata.
                }
            }

            _logger.ExpirationSet(fileId, expires);
        }
        catch (Exception e)
        {
            _logger.ExpirationSetFailed(e, fileId);

            throw;
        }
    }

    /// <summary>
    /// Returns the expiration timestamp stored for the given upload, or <see langword="null"/>
    /// if the file does not exist, no expiration has been set, or the upload is complete.
    /// </summary>
    /// <param name="fileId">the TUS file identifier</param>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>the expiration instant, or <see langword="null"/></returns>
    /// <remarks>
    /// Completed uploads report no expiration — a deliberate divergence from
    /// <c>TusDiskStore</c>, which keeps returning the stored timestamp. The TUS Expiration
    /// extension covers <em>unfinished</em> uploads, but tusdotnet refreshes the sliding
    /// expiration on the PATCH that completes an upload and its <c>FileHasNotExpired</c>
    /// requirement 404s any upload whose expiration has passed — so reporting the stale
    /// timestamp would make completed uploads unreachable through tus (no HEAD, and no
    /// DELETE/termination) once the window elapses, even though this store never reaps them.
    /// </remarks>
    public async Task<DateTimeOffset?> GetExpirationAsync(string fileId, CancellationToken cancellationToken)
    {
        await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

        var azureFile = await _LoadFileAsync(fileId, cancellationToken).ConfigureAwait(false);

        if (azureFile is null)
        {
            return null;
        }

        // Completed uploads report no expiration (see remarks); reuse the shared incompleteness predicate
        // so the HEAD-expiration report and the reaper cannot disagree on whether an upload is reapable.
        if (!_IsIncompleteUpload(azureFile.Metadata.UploadLength, azureFile.VerifiedLength))
        {
            return null;
        }

        return azureFile.Metadata.ExpiresAt;
    }

    /// <summary>
    /// Enumerates the <em>incomplete</em> uploads in the configured container whose expiration
    /// timestamp is in the past.
    /// </summary>
    /// <param name="cancellationToken">token to cancel the enumeration</param>
    /// <returns>
    /// a collection of file identifiers for unfinished uploads whose <c>tus_expiration</c>
    /// metadata value is at or before the current UTC time
    /// </returns>
    /// <remarks>
    /// The TUS Expiration extension covers <em>unfinished</em> uploads only, and tusdotnet keeps
    /// refreshing the (sliding) expiration on the PATCH that completes an upload — so completed
    /// uploads routinely carry a past expiration. They are excluded here (matching
    /// <c>TusDiskStore</c>) so cleanup can never destroy data the application has not consumed
    /// yet. An upload with no declared length (Creation-Defer-Length in progress) counts as
    /// incomplete. A cancelled <paramref name="cancellationToken"/> returns the files found so
    /// far instead of throwing (<c>TusDiskStore</c> parity: the caller is typically a cleanup job
    /// shutting down, and the next pass picks up the remainder).
    /// <para>
    /// The listing covers the uploads kept outside any tenant and every tenant's uploads, whatever tenant is
    /// ambient, so the identifiers of different tenants come back in one sequence.
    /// </para>
    /// </remarks>
    public async Task<IEnumerable<string>> GetExpiredFilesAsync(CancellationToken cancellationToken)
    {
        var uploads = await _ListUploadsToCleanAsync(includeFinished: false, cancellationToken).ConfigureAwait(false);

        return [.. uploads.Where(static upload => upload.IsDue).Select(static upload => upload.FileId)];
    }

    /// <summary>
    /// Enumerates the expired incomplete uploads, and with <paramref name="includeFinished"/> the finished uploads
    /// whose removal deadline passed, together with the tenant each blob sits under and the ETag it had when it
    /// was judged, so the reaper can delete only blobs that are still in that state. Final uploads that stay but
    /// still have partial uploads to delete come with them, not marked as due.
    /// </summary>
    /// <remarks>
    /// One flat listing of the prefix returns the blobs kept outside any tenant and every tenant's, so the pass
    /// never reads the ambient tenant: it takes each upload's tenant from the blob's own name.
    /// </remarks>
    private async Task<List<ListedBlob>> _ListUploadsToCleanAsync(
        bool includeFinished,
        CancellationToken cancellationToken
    )
    {
        var uploads = new List<ListedBlob>();
        var now = _timeProvider.GetUtcNow();
        var prefix = TusBlobName.NormalizePrefix(_options.BlobPrefix);

        try
        {
            await foreach (
                var blobItem in _containerClient.GetBlobsAsync(
                    traits: BlobTraits.Metadata,
                    states: BlobStates.None,
                    // Normalized like TusBlobName, so "uploads" does not also list "uploads-other/".
                    prefix: prefix.Length == 0 ? null : prefix,
                    cancellationToken: cancellationToken
                )
            )
            {
                var metadata = TusAzureMetadata.FromAzure(blobItem.Metadata);

                // The same offset GetUploadOffsetAsync reports to resuming clients: the committed length
                // (staged checksum-header blocks are excluded), capped while a checksum-trailer chunk waits
                // for verification.
                var verifiedLength = metadata.GetVerifiedLength(blobItem.Properties.ContentLength ?? 0);
                var isIncomplete = _IsIncompleteUpload(metadata.UploadLength, verifiedLength);

                // A finished upload still carries the expiration its last write refreshed, which never removes it;
                // only the deadline recorded for it once it finished does, unless a consumer holds it.
                var isDue = isIncomplete
                    ? metadata.ExpiresAt <= now
                    : includeFinished && metadata.FinishedExpiresAt <= now && !metadata.IsClaimed(now);

                if (!isDue && !metadata.DeletesPartials)
                {
                    continue;
                }

                // A name the store could not have built is another writer's blob, whatever its metadata says.
                if (
                    TusBlobName.TrySplit(_options.BlobPrefix, blobItem.Name, out var tenant, out var fileId)
                    && blobItem.Properties.ETag is { } etag
                )
                {
                    uploads.Add(new ListedBlob(tenant, fileId, etag, metadata, !isIncomplete, isDue));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cleanup-job shutdown: return what was found so far rather than throwing.
        }
        catch (Exception e)
        {
            _logger.GetExpiredFilesFailed(e);

            throw;
        }

        return uploads;
    }

    /// <summary>
    /// Deletes all expired <em>incomplete</em> uploads discovered by <c>GetExpiredFilesAsync</c>
    /// and returns the number of blobs successfully removed. Completed uploads are never removed,
    /// even when their expiration timestamp has passed.
    /// </summary>
    /// <param name="cancellationToken">token to cancel the operation</param>
    /// <returns>the number of expired files deleted in this call</returns>
    /// <remarks>
    /// Individual deletion failures are logged at <c>Error</c> level and do not abort the
    /// remaining deletions. The method always returns the count of files that were actually
    /// removed rather than throwing on partial failure. Deletions run on
    /// <c>CancellationToken.None</c> (<c>TusDiskStore</c> parity, and the store's mutations-are-
    /// must-complete policy): once a file is enumerated as expired, its delete finishes even when
    /// the caller's token cancels mid-pass — otherwise a shutdown would abandon the remainder
    /// with spurious per-file errors. The token still bounds the enumeration itself.
    /// <para>
    /// This reaper runs <em>outside</em> tusdotnet's middleware and does <strong>not</strong> hold
    /// the per-file <c>ITusFileLock</c> that serializes request-path mutations — it is the one blob
    /// mutator not synchronized with in-flight writes. Each delete is therefore conditional on the
    /// ETag the blob had when it was enumerated as expired: a resume that committed data or
    /// refreshed the sliding expiration in between changes the ETag, so the delete is skipped (not
    /// counted, not an error) and the upload is re-evaluated on the next pass. The remaining window is
    /// a resume that has begun but not yet written anything: it can still be deleted, and its
    /// commit then fails against the missing blob. Deployments that must eliminate that window should
    /// gate uploads and cleanup with <c>Headless.Tus.DistributedLocks</c>.
    /// </para>
    /// <para>
    /// The pass never reads the ambient tenant. It removes the expired uploads kept outside any tenant and
    /// those of every tenant, each through the tenant its blob sits under, so the cleanup job covers them all
    /// from outside any tenant.
    /// </para>
    /// <para>
    /// The pass also deletes the partial uploads that a concatenation with
    /// <see cref="TusAzureStoreOptions.DeletePartialFilesOnConcat"/> was asked to delete and did not, which it finds
    /// in the same listing. They are not counted.
    /// </para>
    /// </remarks>
    public Task<int> RemoveExpiredFilesAsync(CancellationToken cancellationToken)
    {
        return _RemoveExpiredUploadsAsync(beforeRemove: null, cancellationToken);
    }

    /// <summary>
    /// Deletes the expired incomplete uploads, and with <paramref name="beforeRemove"/> also the finished uploads
    /// whose removal deadline passed, handing each to <paramref name="beforeRemove"/> first.
    /// </summary>
    private async Task<int> _RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask>? beforeRemove,
        CancellationToken cancellationToken
    )
    {
        var uploads = await _ListUploadsToCleanAsync(includeFinished: beforeRemove is not null, cancellationToken)
            .ConfigureAwait(false);
        var removedCount = 0;

        foreach (var (tenant, fileId, etag, metadata, isFinished, isDue) in uploads)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var blobClient = _containerClient.GetBlobClient(TusBlobName.Build(_options.BlobPrefix, fileId, tenant));

            if (!isDue)
            {
                await _FinishDeletingPartialsAsync(blobClient, fileId, metadata, etag, tenant).ConfigureAwait(false);

                continue;
            }

            try
            {
                await _EnsureValidFileIdAsync(fileId).ConfigureAwait(false);

                // Before the callback, which may keep the upload: its partials were to go either way.
                if (metadata.DeletesPartials)
                {
                    await _DeletePartialsAsync(metadata, tenant).ConfigureAwait(false);
                }

                if (beforeRemove is not null)
                {
                    var upload = new TusExpiredUpload
                    {
                        FileId = fileId,
                        Metadata = metadata.RawMetadata,
                        IsFinished = isFinished,
                    };

                    try
                    {
                        await beforeRemove(upload, cancellationToken).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // Whatever the callback threw, the contract is the same: keep the upload, go on.
                    catch (Exception e)
                        when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                        _logger.ExpiredFileKeptByCallback(e, fileId);

                        continue;
                    }
                }

                var conditions = new BlobRequestConditions { IfMatch = etag };

                if (
                    await _DeleteBlobAsync(blobClient, fileId, conditions, CancellationToken.None).ConfigureAwait(false)
                )
                {
                    removedCount++;
                }
            }
            catch (RequestFailedException e) when (e.Status == 412)
            {
                _logger.ExpiredFileChangedBeforeRemoval(fileId);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.RemoveExpiredFileFailed(e, fileId);
            }
        }

        _logger.ExpiredFilesRemoved(removedCount);

        return removedCount;
    }

    // Single source of truth for "is this upload still incomplete?". Used by GetExpirationAsync (which
    // reports no expiration for completed uploads) and GetExpiredFilesAsync / RemoveExpiredFilesAsync
    // (which reap only incomplete uploads). A null upload length (Creation-Defer-Length in progress)
    // counts as incomplete. Keeping one predicate stops the two paths from drifting via a hand-rolled
    // De Morgan inverse and disagreeing on whether an upload is reapable.
    private static bool _IsIncompleteUpload(long? uploadLength, long verifiedLength)
    {
        return uploadLength is null || verifiedLength < uploadLength.Value;
    }

    private const int _MaxExpirationWriteAttempts = 3;

    /// <summary>A blob the cleanup has work on, as the listing showed it.</summary>
    /// <param name="Tenant">The tenant segment the blob sits under, or <see langword="null"/> outside any tenant.</param>
    /// <param name="FileId">The upload's file id.</param>
    /// <param name="ETag">The ETag the blob was judged at.</param>
    /// <param name="Metadata">The blob's metadata.</param>
    /// <param name="IsFinished">Whether every byte of the upload is stored.</param>
    /// <param name="IsDue">
    /// Whether the upload itself is to be removed; otherwise only its partial uploads are.
    /// </param>
    private readonly record struct ListedBlob(
        string? Tenant,
        string FileId,
        ETag ETag,
        TusAzureMetadata Metadata,
        bool IsFinished,
        bool IsDue
    );
}

internal static partial class TusAzureStoreExpirationLog
{
    [LoggerMessage(
        EventId = 3206,
        Level = LogLevel.Warning,
        Message = "Cannot set expiration for non-existent file {FileId}"
    )]
    internal static partial void CannotSetExpirationForMissingFile(this ILogger logger, string fileId);

    [LoggerMessage(
        EventId = 3207,
        Level = LogLevel.Debug,
        Message = "Set expiration for file {FileId} to {ExpirationDate}"
    )]
    internal static partial void ExpirationSet(this ILogger logger, string fileId, DateTimeOffset expirationDate);

    [LoggerMessage(EventId = 3208, Level = LogLevel.Error, Message = "Failed to set expiration for file {FileId}")]
    internal static partial void ExpirationSetFailed(this ILogger logger, Exception e, string fileId);

    [LoggerMessage(EventId = 3209, Level = LogLevel.Error, Message = "Failed to get expired files")]
    internal static partial void GetExpiredFilesFailed(this ILogger logger, Exception e);

    [LoggerMessage(EventId = 3210, Level = LogLevel.Error, Message = "Failed to remove expired file {FileId}")]
    internal static partial void RemoveExpiredFileFailed(this ILogger logger, Exception e, string fileId);

    [LoggerMessage(EventId = 3211, Level = LogLevel.Information, Message = "Removed {RemovedCount} expired files")]
    internal static partial void ExpiredFilesRemoved(this ILogger logger, int removedCount);

    [LoggerMessage(
        EventId = 3312,
        Level = LogLevel.Information,
        Message = "Kept expired file {FileId}: the callback that runs before its removal failed"
    )]
    internal static partial void ExpiredFileKeptByCallback(this ILogger logger, Exception e, string fileId);

    [LoggerMessage(
        EventId = 3252,
        Level = LogLevel.Information,
        Message = "Skipped removing expired file {FileId}: it changed after it was found expired"
    )]
    internal static partial void ExpiredFileChangedBeforeRemoval(this ILogger logger, string fileId);
}
