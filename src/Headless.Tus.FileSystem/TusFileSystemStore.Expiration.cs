// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus.Internal;
using tusdotnet.Stores;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore
{
    /// <inheritdoc />
    public Task SetExpirationAsync(string fileId, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        return _Current().SetExpirationAsync(fileId, expires, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>A finished upload has no expiration: only its retention deadline removes it.</remarks>
    public async Task<DateTimeOffset?> GetExpirationAsync(string fileId, CancellationToken cancellationToken)
    {
        var store = _Current();

        if (await _IsFinishedAsync(store, fileId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await store.GetExpirationAsync(fileId, cancellationToken).ConfigureAwait(false);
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
    /// and one a request is writing is skipped.
    /// </remarks>
    public async Task<int> RemoveExpiredFilesAsync(CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var removed = 0;

        foreach (var fileId in TusFileSystemPaths.EnumerateFileIds(folder).ToList())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (
                await _IsExpiredUnfinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
                && await _RemoveUnfinishedAsync(folder, fileId, beforeRemove: null, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Every byte of the declared length is stored.</summary>
    private static async Task<bool> _IsFinishedAsync(
        TusDiskStore store,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        return await store.GetUploadLengthAsync(fileId, cancellationToken).ConfigureAwait(false) is { } length
            && length == await store.GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false);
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

        if (long.TryParse(length, CultureInfo.InvariantCulture, out var declared) && declared == data.Length)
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
        return new DateTimeOffset(data.LastWriteTimeUtc, TimeSpan.Zero) + _options.OrphanGracePeriod < now;
    }
}
