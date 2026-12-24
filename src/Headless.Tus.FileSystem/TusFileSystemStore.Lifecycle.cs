// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tus.Internal;
using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore : ITusUploadLifecycleStore
{
    // Setting a deadline waits this long, in real time, for a cleanup pass that holds the upload's retention lock
    // for the few file operations it needs; a pass never holds it across an observer call.
    private static readonly TimeSpan _RetentionLockRetryDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>How many times setting a deadline tries the retention lock before it gives up.</summary>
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
    /// exist, is not finished, or a cleanup pass has already claimed it, so nothing was written.
    /// </returns>
    /// <remarks>
    /// The write and a pass's claim take the same short lock, so one of them decides first: a deadline cleared here
    /// is never lost to a pass, and once a pass claimed the upload its removal goes ahead.
    /// </remarks>
    /// <exception cref="TimeoutException">Thrown when a cleanup pass kept the upload's retention lock throughout.</exception>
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
            || !await _IsFinishedAsync(store, fileId, cancellationToken).ConfigureAwait(false)
        )
        {
            return false;
        }

        var retentionLock = await _AcquireRetentionLockAsync(fileId, cancellationToken).ConfigureAwait(false);

        try
        {
            // Checked again under the lock: a pass may have claimed and removed the upload while this call waited.
            if (
                File.Exists(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension))
                || !await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false)
                || !await _IsFinishedAsync(store, fileId, cancellationToken).ConfigureAwait(false)
            )
            {
                return false;
            }

            var path = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RetentionExtension);

            if (expiresAt is { } deadline)
            {
                await TusFileSystemPaths
                    .WriteAtomicallyAsync(path, deadline.ToString("O", CultureInfo.InvariantCulture), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                File.Delete(path);
            }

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
            || !await _IsFinishedAsync(store, fileId, cancellationToken).ConfigureAwait(false)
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
    /// An unfinished upload is checked again under the upload lock and skipped while a request holds it. A finished
    /// upload is claimed first, so <see cref="SetRetentionDeadlineAsync"/> can no longer keep it, and the observers
    /// run with no lock held, so they can still read it.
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
            _FinishInterruptedRemovals(folder);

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
        var store = _StoreFor(folder);

        if (await _IsFinishedAsync(store, fileId, cancellationToken).ConfigureAwait(false))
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
        var claim = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension);

        // An existing claim is a removal an earlier pass committed to: it crashed or an observer threw.
        if (
            !File.Exists(claim) && !await _TryClaimAsync(folder, fileId, claim, cancellationToken).ConfigureAwait(false)
        )
        {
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

    /// <summary>Claims a finished upload whose deadline passed, deciding against a concurrent deadline write.</summary>
    private async Task<bool> _TryClaimAsync(
        string folder,
        string fileId,
        string claim,
        CancellationToken cancellationToken
    )
    {
        var due = await _ReadDeadlineAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        if (due is null || due > _timeProvider.GetUtcNow())
        {
            return false;
        }

        var retentionLock = await _fileLockProvider.AquireLock(_RetentionLockKey(fileId)).ConfigureAwait(false);

        // Busy: an application is setting the deadline this instant. The next pass decides.
        if (!await retentionLock.Lock().ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            due = await _ReadDeadlineAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

            if (due is null || due > _timeProvider.GetUtcNow())
            {
                return false;
            }

            try
            {
                await using (
                    new FileStream(claim, FileMode.CreateNew, FileAccess.Write, FileShare.None).ConfigureAwait(false)
                )
                {
                    // The claim is its existence.
                }
            }
            catch (IOException) when (File.Exists(claim))
            {
                // Another pass claimed it first; the removal is committed either way.
            }

            return true;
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

    private async Task<ITusFileLock> _AcquireRetentionLockAsync(string fileId, CancellationToken cancellationToken)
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
                    $"The retention deadline of upload '{fileId}' could not be set: a cleanup pass kept its lock."
                );
            }

#pragma warning disable MA0166 // False positive: a lock retry waits real time, and the app clock may be one a test never advances.
            await Task.Delay(_RetentionLockRetryDelay, cancellationToken).ConfigureAwait(false);
#pragma warning restore MA0166
        }
    }

    /// <summary>
    /// Finishes the removals a pass committed to and could not complete: tusdotnet deletes an upload's data file
    /// first, so a delete that stopped after it leaves the claim and some sidecars that no data file leads to.
    /// </summary>
    private void _FinishInterruptedRemovals(string folder)
    {
        foreach (var claim in Directory.EnumerateFiles(folder, "*" + TusFileSystemPaths.RemovingExtension).ToList())
        {
            var fileId = Path.GetFileNameWithoutExtension(claim);

            if (File.Exists(Path.Combine(folder, fileId)))
            {
                // The upload is still whole; the claim's own pass, or the next one, removes it the usual way.
                continue;
            }

            try
            {
                foreach (var leftover in Directory.EnumerateFiles(folder, fileId + ".*"))
                {
                    if (!string.Equals(leftover, claim, StringComparison.Ordinal))
                    {
                        File.Delete(leftover);
                    }
                }

                File.Delete(claim);
                _RecordUploadRemoved(folder, fileId);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LogUploadNotRemoved(_logger, e, fileId);
            }
        }
    }

    private static string _RetentionLockKey(string fileId)
    {
        return "retention:" + fileId;
    }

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
