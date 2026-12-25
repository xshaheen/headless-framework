// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tus.Internal;
using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore : ITusUploadLifecycleStore
{
    // Setting a deadline or changing a claim waits this long, in real time, for whoever holds the upload's retention
    // lock for the few file operations it needs; a cleanup pass never holds it across an observer call.
    private static readonly TimeSpan _RetentionLockRetryDelay = TimeSpan.FromMilliseconds(20);

    // Starts a retention file that holds the endpoint's retention, not yet a deadline.
    private const string _PendingRetentionPrefix = "pending ";

    /// <summary>How many times setting a deadline or changing a claim tries the retention lock before it gives up.</summary>
    internal int RetentionLockAttempts { get; init; } = 50;

    /// <summary>
    /// Records the instant after which <see cref="RemoveExpiredUploadsAsync"/> removes a finished upload, in a
    /// <c>{id}.retention</c> file beside it, or clears it.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="expiresAt">The removal deadline, or <see langword="null"/> to clear it.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// <see langword="true"/> when the store holds the new value. <see langword="false"/> when the upload does not
    /// exist, is not finished, or its removal is already committed, so nothing was written.
    /// </returns>
    /// <remarks>
    /// The write and a pass's decision to remove the upload take the same short lock, so one of them decides first: a
    /// deadline cleared here is never lost to a pass, and once a pass decided, its removal goes ahead. A consumer's
    /// claim stays as it is.
    /// </remarks>
    /// <exception cref="TimeoutException">Thrown when another call kept the upload's retention lock throughout.</exception>
    public async Task<bool> SetRetentionDeadlineAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    )
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (
            !await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false)
            || !await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
        )
        {
            return false;
        }

        var retentionLock = await _AcquireRetentionLockAsync(fileId, "retention deadline", cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Checked again under the lock: a pass may have decided on and removed the upload while this call waited.
            if (
                File.Exists(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension))
                || !await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false)
                || !await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
            )
            {
                return false;
            }

            if (expiresAt is { } deadline)
            {
                return await TusFileSystemPaths
                    .TryWriteSidecarAsync(
                        folder,
                        fileId,
                        TusFileSystemPaths.RetentionExtension,
                        deadline.ToString("O", CultureInfo.InvariantCulture),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RetentionExtension));

            return true;
        }
        finally
        {
            await retentionLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    /// <summary>The removal deadline of a finished upload.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The deadline, or <see langword="null"/> when the upload has none, is not finished, or does not exist.
    /// </returns>
    public async Task<DateTimeOffset?> GetRetentionDeadlineAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (
            !await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false)
            || !await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
        )
        {
            return null;
        }

        return await _ReadDeadlineAsync(folder, fileId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes every unfinished upload that expired, every upload a crash left half-created past the orphan grace
    /// period, and every finished upload whose deadline passed, in the root and every tenant folder, calling
    /// <paramref name="beforeRemove"/> before each delete.
    /// </summary>
    /// <param name="beforeRemove">
    /// Called once per upload before anything is deleted. When it throws, the upload is kept and offered again on a
    /// later pass.
    /// </param>
    /// <param name="cancellationToken">Stops the search for uploads, and is given to <paramref name="beforeRemove"/>.</param>
    /// <returns>The number of uploads removed.</returns>
    /// <remarks>
    /// An unfinished upload is checked again under the upload lock and skipped while a request holds it. The removal of
    /// a finished upload is committed first, so <see cref="SetRetentionDeadlineAsync"/> can no longer keep it, and the
    /// observers run with no lock held, so they can still read it. An upload with a live claim is skipped. A removal a
    /// consumer committed and did not finish is finished here without calling <paramref name="beforeRemove"/>, and so is
    /// a delete that stopped part-way.
    /// </remarks>
    public async Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(beforeRemove);

        var removed = 0;

        foreach (var (folder, _) in TusFileSystemPaths.EnumerateFolders(_root).ToList())
        {
            _DeleteLeftovers(folder, cancellationToken);

            foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder).ToList())
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return removed;
                }

                try
                {
                    if (await _TryRemoveAsync(folder, fileId, beforeRemove, cancellationToken).ConfigureAwait(false))
                    {
                        removed++;
                    }
                }
                catch (Exception e)
                    when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // One upload's failure, an observer's included, must not keep the pass from the rest.
                    LogUploadNotRemoved(_logger, e, fileId);
                }
            }
        }

        _PruneMissingTrackedUploads();

        return removed;
    }

    private async Task<bool> _TryRemoveAsync(
        string folder,
        string fileId,
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        if (await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false))
        {
            return await _RemoveFinishedAsync(folder, fileId, beforeRemove, cancellationToken).ConfigureAwait(false);
        }

        return await _IsExpiredUnfinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
            && await _RemoveUnfinishedAsync(folder, fileId, beforeRemove, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> _RemoveFinishedAsync(
        string folder,
        string fileId,
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        var removing = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension);

        // An existing file is a removal that was committed and not finished: its owner crashed, or an observer threw.
        var committed = await TusFileSystemPaths.ReadOptionalAsync(removing, cancellationToken).ConfigureAwait(false)
            ?? await _TryCommitRemovalAsync(folder, fileId, removing, cancellationToken).ConfigureAwait(false);

        if (committed is null)
        {
            return false;
        }

        if (committed.Length > 0)
        {
            // The upload was consumed, it did not expire: no observer is told, and the pass does not count it.
            await _DeleteAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);

            return false;
        }

        var upload = new TusExpiredUpload
        {
            FileId = fileId,
            Metadata = await _StoreFor(folder).GetUploadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false),
            IsFinished = true,
        };

        await beforeRemove(upload, cancellationToken).ConfigureAwait(false);
        await _DeleteAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Commits the removal of a finished upload whose deadline passed and that no consumer holds, deciding against a
    /// concurrent deadline write or claim.
    /// </summary>
    /// <returns>
    /// What the <c>{id}.removing</c> file says, which names a consumer that committed the removal first, or
    /// <see langword="null"/> when the upload stays or is already gone.
    /// </returns>
    private async Task<string?> _TryCommitRemovalAsync(
        string folder,
        string fileId,
        string removing,
        CancellationToken cancellationToken
    )
    {
        var due = await _ReadDeadlineAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        if (due is null || due > _timeProvider.GetUtcNow())
        {
            return null;
        }

        var retentionLock = await _fileLockProvider.AquireLock(_RetentionLockKey(fileId)).ConfigureAwait(false);

        // Busy: an application is setting the deadline or changing a claim this instant. The next pass decides.
        if (!await retentionLock.Lock().ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            due = await _ReadDeadlineAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

            if (due is null || due > _timeProvider.GetUtcNow())
            {
                return null;
            }

            if (
                await _ReadClaimAsync(folder, fileId, cancellationToken).ConfigureAwait(false) is { } claim
                && claim.ExpiresAt > _timeProvider.GetUtcNow()
            )
            {
                return null;
            }

            try
            {
                await using (
                    new FileStream(removing, FileMode.CreateNew, FileAccess.Write, FileShare.None).ConfigureAwait(false)
                )
                {
                    // The commitment is its existence; its being empty says that no observer was told yet.
                }
            }
            catch (IOException) when (File.Exists(removing))
            {
                // Another pass or the upload's consumer committed it first; the removal goes ahead either way.
                return await TusFileSystemPaths.ReadOptionalAsync(removing, cancellationToken).ConfigureAwait(false);
            }

            // Deletes take no lock and remove the data file first. One that began since the deadline was read leaves
            // nobody to tell, and the next pass clears what is left, this file included.
            return File.Exists(Path.Combine(folder, fileId)) ? "" : null;
        }
        finally
        {
            await retentionLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes an unfinished upload under the upload lock, after checking again that it still exists, is still
    /// expired, and is still unfinished. A busy upload is skipped for a later pass.
    /// </summary>
    private async Task<bool> _RemoveUnfinishedAsync(
        string folder,
        string fileId,
        Func<TusExpiredUpload, CancellationToken, ValueTask>? beforeRemove,
        CancellationToken cancellationToken
    )
    {
        var fileLock = await _fileLockProvider.AquireLock(fileId).ConfigureAwait(false);

        if (!await fileLock.Lock().ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            if (!await _IsExpiredUnfinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            if (beforeRemove is not null)
            {
                var upload = new TusExpiredUpload
                {
                    FileId = fileId,
                    Metadata = await _StoreFor(folder)
                        .GetUploadMetadataAsync(fileId, cancellationToken)
                        .ConfigureAwait(false),
                };

                await beforeRemove(upload, cancellationToken).ConfigureAwait(false);
            }

            await _DeleteAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);

            return true;
        }
        finally
        {
            await fileLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    private async Task<ITusFileLock> _AcquireRetentionLockAsync(
        string fileId,
        string change,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var retentionLock = await _fileLockProvider.AquireLock(_RetentionLockKey(fileId)).ConfigureAwait(false);

            if (await retentionLock.Lock().ConfigureAwait(false))
            {
                return retentionLock;
            }

            if (attempt >= RetentionLockAttempts)
            {
                throw new TimeoutException(
                    $"The {change} of upload '{fileId}' could not be changed: another call kept its lock."
                );
            }

#pragma warning disable MA0166 // False positive: a lock retry waits real time, and the app clock may be one a test never advances.
            await Task.Delay(_RetentionLockRetryDelay, cancellationToken).ConfigureAwait(false);
#pragma warning restore MA0166
        }
    }

    /// <summary>
    /// Deletes the files that deleted uploads left. A delete removes the data file first, so one that stops part-way
    /// leaves sidecars nothing leads to, and so can a call that was still writing one.
    /// </summary>
    /// <remarks>
    /// An upload's data file is created before any of its sidecars, so a sidecar without one belongs to an upload that
    /// is gone. That upload was deleted and did not expire: no observer is told.
    /// </remarks>
    private void _DeleteLeftovers(string folder, CancellationToken cancellationToken)
    {
        foreach (var leftovers in TusFileSystemPaths.FindLeftovers(folder))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                if (!TusFileSystemPaths.IsDeleted(folder, leftovers.Key))
                {
                    continue;
                }

                foreach (var path in leftovers)
                {
                    File.Delete(path);
                }

                _RecordUploadRemoved(folder, leftovers.Key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogUploadNotRemoved(_logger, e, leftovers.Key);
            }
        }
    }

    private static string _RetentionLockKey(string fileId)
    {
        return "retention:" + fileId;
    }

    /// <summary>
    /// Makes the retention file of an unfinished upload say what the current request's endpoint asks for, before the
    /// request stores anything that could finish the upload. A process that stops between the last byte and the exact
    /// deadline then leaves an upload a cleanup pass still removes.
    /// </summary>
    /// <remarks>
    /// It needs no retention lock: the file is changed under that lock only for a finished upload, and the request holds
    /// the upload lock, so nothing finishes this one meanwhile. A file that already holds a deadline stays as it is.
    /// </remarks>
    private async Task _MarkRetentionPendingAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        if (_lifetimeScope?.Current is not { } lifetime)
        {
            return;
        }

        var path = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RetentionExtension);
        var stored = await TusFileSystemPaths.ReadOptionalAsync(path, cancellationToken).ConfigureAwait(false);
        var pending = lifetime.FinishedUploadRetention is { } retention
            ? _PendingRetentionPrefix + retention.ToString("c", CultureInfo.InvariantCulture)
            : null;

        if (
            string.Equals(stored, pending, StringComparison.Ordinal)
            || stored?.StartsWith(_PendingRetentionPrefix, StringComparison.Ordinal) is false
        )
        {
            return;
        }

        if (pending is null)
        {
            File.Delete(path);

            return;
        }

        await _WriteSidecarAsync(folder, fileId, TusFileSystemPaths.RetentionExtension, pending, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The removal deadline of an upload the caller knows is finished: the recorded one, or, when the process that
    /// finished it stopped before recording it, the data file's last write plus the pending retention.
    /// </summary>
    private static async Task<DateTimeOffset?> _ReadDeadlineAsync(
        string folder,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var text = await TusFileSystemPaths
            .ReadOptionalAsync(
                TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RetentionExtension),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (text?.StartsWith(_PendingRetentionPrefix, StringComparison.Ordinal) is true)
        {
            var data = new FileInfo(Path.Combine(folder, fileId));

            return
                data.Exists
                && TimeSpan.TryParseExact(
                    text[_PendingRetentionPrefix.Length..],
                    "c",
                    CultureInfo.InvariantCulture,
                    out var retention
                )
                ? TusUploadLifetime.After(new DateTimeOffset(data.LastWriteTimeUtc, TimeSpan.Zero), retention)
                : null;
        }

        return DateTimeOffset.TryParseExact(
            text,
            "O",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var deadline
        )
            ? deadline
            : null;
    }

    [LoggerMessage(
        EventId = 3330,
        Level = LogLevel.Warning,
        Message = "Expired upload {FileId} was not removed and is offered again on the next pass"
    )]
    private static partial void LogUploadNotRemoved(ILogger logger, Exception exception, string fileId);
}
