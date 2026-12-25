// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tus.Internal;

namespace Headless.Tus;

public sealed partial class TusFileSystemStore : ITusUploadClaimStore
{
    /// <summary>Claims a finished upload for one consumer, in a <c>{id}.claim</c> file beside it.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token that names the caller, new for each consumption.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryClaimAsync" path="/returns"/></returns>
    /// <remarks>
    /// Every change of a claim takes the short lock a retention deadline and a cleanup pass's decision take, so on a
    /// shared volume a claim holds across hosts when they share a lock provider, as <c>UseDistributedLocks</c> gives
    /// them.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is not positive.</exception>
    /// <exception cref="TimeoutException">Thrown when another call kept the upload's retention lock throughout.</exception>
    public Task<bool> TryClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);

        return _ChangeClaimAsync(
            fileId,
            async folder =>
            {
                var held = await _ReadClaimAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

                if (held is not null && held.Token != claimToken && held.ExpiresAt > _timeProvider.GetUtcNow())
                {
                    return false;
                }

                return await _IsFinishedAsync(folder, fileId, cancellationToken).ConfigureAwait(false)
                    && await _TryWriteClaimAsync(folder, fileId, claimToken, duration, cancellationToken)
                        .ConfigureAwait(false);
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
    /// <exception cref="TimeoutException">Thrown when another call kept the upload's retention lock throughout.</exception>
    public Task<bool> TryRenewClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(duration);

        return _ChangeClaimAsync(
            fileId,
            async folder =>
                await _HoldsClaimAsync(folder, fileId, claimToken, cancellationToken).ConfigureAwait(false)
                && await _TryWriteClaimAsync(folder, fileId, claimToken, duration, cancellationToken)
                    .ConfigureAwait(false),
            cancellationToken
        );
    }

    /// <summary>Ends the caller's claim, so another consumer can take the upload at once.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryReleaseClaimAsync" path="/returns"/></returns>
    /// <exception cref="TimeoutException">Thrown when another call kept the upload's retention lock throughout.</exception>
    public Task<bool> TryReleaseClaimAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        return _ChangeClaimAsync(
            fileId,
            async folder =>
            {
                if (!await _HoldsClaimAsync(folder, fileId, claimToken, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                File.Delete(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.ClaimExtension));

                return true;
            },
            cancellationToken
        );
    }

    /// <summary>Removes the upload and every file stored for it, while the caller holds its claim.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the removal before the store commits to it.</param>
    /// <returns><inheritdoc cref="ITusUploadClaimStore.TryRemoveClaimedAsync" path="/returns"/></returns>
    /// <remarks>
    /// The <c>{id}.removing</c> file commits the removal and names the consumer, so a repeated call finishes it, and so
    /// does the next cleanup pass, which then tells no observer.
    /// </remarks>
    /// <exception cref="TimeoutException">Thrown when another call kept the upload's retention lock throughout.</exception>
    public async Task<bool> TryRemoveClaimedAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        var folder = _CurrentFolder(create: false);
        var removing = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension);
        var commitment = $"consumed {claimToken:N}";

        var committed = await _ChangeClaimAsync(
                fileId,
                async _ =>
                {
                    if (!await _HoldsClaimAsync(folder, fileId, claimToken, cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }

                    // The answer says whether the upload is still there, which decides nothing here: a cleanup pass may
                    // already have found this commitment and finished the removal, which is still this consumer's.
                    await TusFileSystemPaths
                        .TryWriteSidecarAsync(
                            folder,
                            fileId,
                            TusFileSystemPaths.RemovingExtension,
                            commitment,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (
            !committed
            // An earlier call with this token committed the removal and did not finish it.
            && !string.Equals(
                await TusFileSystemPaths.ReadOptionalAsync(removing, cancellationToken).ConfigureAwait(false),
                commitment,
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        await _DeleteAsync(folder, fileId, CancellationToken.None).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Whether a consumer committed the upload's removal, so that whoever finds the upload finishes it and tells no
    /// observer.
    /// </summary>
    private static async Task<bool> _IsConsumedAsync(string folder, string fileId, CancellationToken cancellationToken)
    {
        var removing = TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension);

        return File.Exists(removing)
            && await TusFileSystemPaths.ReadOptionalAsync(removing, cancellationToken).ConfigureAwait(false)
                is { Length: > 0 };
    }

    /// <summary>
    /// Runs <paramref name="change"/> under the upload's retention lock, unless the upload is gone or its removal is
    /// committed.
    /// </summary>
    private async Task<bool> _ChangeClaimAsync(
        string fileId,
        Func<string, Task<bool>> change,
        CancellationToken cancellationToken
    )
    {
        var folder = _CurrentFolder(create: false);

        // Asked first: it refuses an id tusdotnet could not have issued, before the id becomes part of a path.
        if (!await _StoreFor(folder).FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var retentionLock = await _AcquireRetentionLockAsync(fileId, "claim", cancellationToken).ConfigureAwait(false);

        try
        {
            return !File.Exists(TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.RemovingExtension))
                && await change(folder).ConfigureAwait(false);
        }
        finally
        {
            await retentionLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    private static async Task<bool> _HoldsClaimAsync(
        string folder,
        string fileId,
        Guid claimToken,
        CancellationToken cancellationToken
    )
    {
        var held = await _ReadClaimAsync(folder, fileId, cancellationToken).ConfigureAwait(false);

        return held is not null && held.Token == claimToken;
    }

    private Task<bool> _TryWriteClaimAsync(
        string folder,
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        var claim = new UploadClaim(claimToken, _timeProvider.GetUtcNow() + duration);

        return TusFileSystemPaths.TryWriteSidecarAsync(
            folder,
            fileId,
            TusFileSystemPaths.ClaimExtension,
            claim.ToString(),
            cancellationToken
        );
    }

    private static async Task<UploadClaim?> _ReadClaimAsync(
        string folder,
        string fileId,
        CancellationToken cancellationToken
    )
    {
        var text = await TusFileSystemPaths
            .ReadOptionalAsync(
                TusFileSystemPaths.Sidecar(folder, fileId, TusFileSystemPaths.ClaimExtension),
                cancellationToken
            )
            .ConfigureAwait(false);

        return UploadClaim.Parse(text);
    }

    /// <summary>Who holds an upload and until when, as one line of text.</summary>
    private sealed record UploadClaim(Guid Token, DateTimeOffset ExpiresAt)
    {
        public static UploadClaim? Parse(string? text)
        {
            return
                text?.Split(' ') is [var token, var expiresAt]
                && Guid.TryParseExact(token, "N", out var claimToken)
                && DateTimeOffset.TryParseExact(
                    expiresAt,
                    "O",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var claimExpiresAt
                )
                ? new UploadClaim(claimToken, claimExpiresAt)
                : null;
        }

        public override string ToString()
        {
            return $"{Token:N} {ExpiresAt.ToString("O", CultureInfo.InvariantCulture)}";
        }
    }
}
