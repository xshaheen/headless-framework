// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// What an upload store adds so that one consumer at a time can hold a finished upload across every host, with a
/// claim that ends by itself when the consumer dies. <c>TusS3Store</c>, <c>TusAzureStore</c>, and
/// <c>TusFileSystemStore</c> implement it. A store that implements <see cref="ITusUploadLifecycleStore"/> must
/// implement it too for <see cref="ITusUploads"/><c>.TryConsumeAsync</c> to work.
/// </summary>
/// <remarks>
/// <para>
/// A claim is a token the caller chose and the instant the claim expires. The stored token alone decides who holds
/// the upload: a holder whose claim expired still holds it until another caller takes it, so the expiry only says
/// when another caller, or <see cref="ITusUploadLifecycleStore.RemoveExpiredUploadsAsync"/>, may step in. Judge the
/// expiry on the registered <see cref="TimeProvider"/>.
/// </para>
/// <para>
/// Each member checks the claim and writes in one step no other host can interleave with, such as a conditional
/// write or a write under a cross-process lock. A member reads the upload's current state from storage, because
/// renewals run beside the consumer that reads the upload.
/// </para>
/// <para>
/// While a claim is live, <see cref="ITusUploadLifecycleStore.RemoveExpiredUploadsAsync"/> leaves the upload alone,
/// and <see cref="ITusUploadLifecycleStore.SetRetentionDeadlineAsync"/> changes the deadline and keeps the claim. A
/// claim does not stop <c>DeleteFileAsync</c>, after which the holder's next call reports the claim as lost.
/// </para>
/// <para>
/// The interface grows only through new members with a default implementation or through a further capability
/// interface, so an existing store keeps compiling.
/// </para>
/// </remarks>
[PublicAPI]
public interface ITusUploadClaimStore
{
    /// <summary>Claims a finished upload for one consumer.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token that names the caller, new for each consumption.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// <see langword="true"/> when the caller holds the upload, also when it already did, so repeating a call whose
    /// answer was lost is safe. <see langword="false"/> when the upload does not exist, is not finished, is being
    /// removed, or has a live claim under another token.
    /// </returns>
    /// <remarks>An upload without a removal deadline can be claimed like any other.</remarks>
    Task<bool> TryClaimAsync(string fileId, Guid claimToken, TimeSpan duration, CancellationToken cancellationToken);

    /// <summary>Makes the caller's claim last <paramref name="duration"/> from now.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="duration">How long the claim lasts from now.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>
    /// <see langword="false"/> when the caller no longer holds the upload: another caller took it, or it is gone or
    /// being removed.
    /// </returns>
    Task<bool> TryRenewClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    );

    /// <summary>Ends the caller's claim, so another consumer can take the upload at once.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><inheritdoc cref="TryRenewClaimAsync" path="/returns"/></returns>
    /// <remarks>The upload's removal deadline stays as it is.</remarks>
    Task<bool> TryReleaseClaimAsync(string fileId, Guid claimToken, CancellationToken cancellationToken);

    /// <summary>Removes the upload and everything stored for it, while the caller holds its claim.</summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="claimToken">The token the upload was claimed with.</param>
    /// <param name="cancellationToken">Cancels the removal before the store commits to it.</param>
    /// <returns><inheritdoc cref="TryRenewClaimAsync" path="/returns"/></returns>
    /// <remarks>
    /// A removal that takes more than one step first records that it is committed. When it stops partway, a repeated
    /// call or a later <see cref="ITusUploadLifecycleStore.RemoveExpiredUploadsAsync"/> pass finishes it. That pass
    /// neither calls its <c>beforeRemove</c> for the upload nor counts it: the upload was consumed, it did not expire.
    /// </remarks>
    Task<bool> TryRemoveClaimedAsync(string fileId, Guid claimToken, CancellationToken cancellationToken);
}
