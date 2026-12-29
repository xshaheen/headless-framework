// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore
{
    /// <inheritdoc />
    public async Task SetExpirationAsync(string fileId, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        if (!await _fileIdProvider.ValidateId(fileId).ConfigureAwait(false))
        {
            throw new tusdotnet.Models.TusStoreException($"Invalid TUS file id: '{fileId}'.");
        }

        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (!await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await store.SetExpirationAsync(fileId, expires, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>A finished upload has no expiration: only its retention deadline removes it.</remarks>
    public async Task<DateTimeOffset?> GetExpirationAsync(string fileId, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var store = _StoreFor(folder);

        if (
            !await store.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false)
            || await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
        )
        {
            return null;
        }

        try
        {
            return await store.GetExpirationAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            // Tenant folders appear on the first write. A lookup before then has no expiration to return.
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Covers the current call's folder. Expiry is judged on the store's clock, and a finished upload is never
    /// reported.
    /// </remarks>
    public async Task<IEnumerable<string>> GetExpiredFilesAsync(CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var expired = new List<string>();

        foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (await _IsExpiredUnfinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false))
            {
                expired.Add(fileId);
            }
        }

        return expired;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Covers the current call's folder. Each upload is checked again under the upload lock before it is deleted,
    /// and one a request is writing is skipped. A delete or a consumer's removal that stopped part-way is finished too,
    /// and not counted.
    /// </remarks>
    public async Task<int> RemoveExpiredFilesAsync(CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var removed = 0;

        _DeleteLeftovers(folder, cancellationToken);

        foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder).ToList())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (await _IsConsumedAsync(folder, fileId, cancellationToken).ConfigureAwait(false))
                {
                    await _DeleteAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);
                }
                else if (
                    await _IsExpiredUnfinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
                    && await _RemoveUnfinishedAsync(folder, fileId, beforeRemove: null, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    removed++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One upload's failure must not keep the pass from removing the remaining expired uploads.
                LogUploadNotRemoved(_logger, e, fileId);
            }
        }

        return removed;
    }

    /// <summary>Every byte of the declared length is received, and none of them still awaits its checksum.</summary>
    private async Task<bool> _IsFinishedAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        if (await _GetUploadLengthAsync(folder, fileId, cancellationToken).ConfigureAwait(false) is not { } length)
        {
            return false;
        }

        long stored;

        try
        {
            stored = await _StoreFor(folder).GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException) when (_IsUncreatedTenantFolder(folder))
        {
            return false;
        }

        return length == await _ReadOffsetAsync(folder, fileId, stored, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An unfinished upload whose expiration passed on the store's clock, or one a crash left half-created (no
    /// metadata or no expiration) whose last write is older than the orphan grace period.
    /// </summary>
    private async Task<bool> _IsExpiredUnfinishedAsync(
        string folder,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var data = new FileInfo(Path.Combine(folder, fileId));

        if (!data.Exists)
        {
            return false;
        }

        var length = await TusFileSystemPaths
            .ReadOptionalAsync(
                TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.UploadLengthExtension),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (
            long.TryParse(length, CultureInfo.InvariantCulture, out var declared)
            && declared == await _ReadOffsetAsync(folder, fileId, data.Length, cancellationToken).ConfigureAwait(false)
        )
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();

        var expiration = await TusFileSystemPaths
            .ReadOptionalAsync(
                TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.ExpirationExtension),
                cancellationToken
            )
            .ConfigureAwait(false);

        var hasMetadata = File.Exists(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.MetadataExtension));

        if (
            hasMetadata
            && DateTimeOffset.TryParseExact(
                expiration,
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var expiresAt
            )
        )
        {
            return expiresAt < now;
        }

        // Half-created: tusdotnet writes the data file, then the length, the metadata, and the expiration, so a
        // crash in between leaves an upload no request can resume and no expiration removes.
        return now - new DateTimeOffset(data.LastWriteTimeUtc, TimeSpan.Zero) > _options.OrphanGracePeriod;
    }
}
