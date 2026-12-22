// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Blobs;

/// <summary>
/// Optional capability for blob backends that can mint time-limited, pre-authenticated URLs granting direct
/// access to a private blob without proxying the bytes through the application.
/// </summary>
/// <remarks>
/// <para>
/// This is a capability interface, not part of <see cref="IBlobStorage"/>: backends with a native signing mechanism
/// implement it (S3 SigV4 for AWS and Cloudflare R2, SAS for Azure). Backends with no URL concept (file system, Redis,
/// SSH) gain it only when <c>Headless.Blobs.SignedUrlEndpoint</c> wraps them in a signed-URL endpoint that streams the bytes through
/// the application.
/// </para>
/// <para>
/// Consumers feature-detect the capability with an <see langword="is"/>-cast from the resolved <see cref="IBlobStorage"/>
/// instead of relying on a runtime failure:
/// <code>
/// if (storage is IPresignedUrlBlobStorage presigned)
/// {
///     var location = new BlobLocation("images", "avatars/user-42.png");
///     var url = await presigned.GetPresignedDownloadUrlAsync(location, TimeSpan.FromMinutes(15));
/// }
/// </code>
/// The <see langword="is"/>-cast stays honest here because both AWS and Cloudflare R2 (which reuses the AWS storage type)
/// support signing, unlike <see cref="IBlobContainerManager"/>, which must distinguish providers that share a
/// storage implementation and is therefore resolved from DI rather than cast from the storage instance.
/// </para>
/// <para>
/// Implementing the interface advertises that the backend <i>can</i> sign URLs; it does not guarantee every
/// configuration can. A backend whose client was wired without signing credentials may throw
/// <see cref="InvalidOperationException"/> at call time.
/// </para>
/// </remarks>
[PublicAPI]
public interface IPresignedUrlBlobStorage
{
    /// <summary>
    /// The <see cref="PresignedUploadConstraints"/> members this backend enforces on an upload URL. Constraints outside
    /// this set are accepted by <see cref="GetPresignedUploadUrlAsync"/> but not enforced.
    /// </summary>
    PresignedUploadConstraintKinds SupportedUploadConstraints { get; }

    /// <summary>
    /// Creates a pre-authenticated URL that allows downloading (HTTP GET) the specified blob until it expires.
    /// </summary>
    /// <param name="location">The blob the URL grants read access to.</param>
    /// <param name="expiry">How long the URL remains valid, measured from now.</param>
    /// <param name="options">
    /// The file name and content type the download response carries, or <see langword="null"/> to keep the backend's
    /// defaults. Both are signed into the URL, so its holder cannot change them. With <see langword="null"/>, or with
    /// both members <see langword="null"/>, the URL is the one the backend mints without options.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A signed, time-limited URL for downloading the blob.</returns>
    ValueTask<Uri> GetPresignedDownloadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates the same URL as <see cref="GetPresignedDownloadUrlAsync"/> and returns it with the deadline the backend
    /// signed into it.
    /// </summary>
    /// <remarks>
    /// Use it to tell a client when the URL expires. Adding <paramref name="expiry"/> to the application's clock can give
    /// a different instant, because the backend may sign with another clock and round the value.
    /// </remarks>
    /// <param name="location">The blob the URL grants read access to.</param>
    /// <param name="expiry">How long the URL remains valid, measured from now.</param>
    /// <param name="options">
    /// The file name and content type the download response carries, or <see langword="null"/> to keep the backend's
    /// defaults.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The signed URL and its deadline.</returns>
    ValueTask<PresignedBlobUrl> GetPresignedDownloadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a pre-authenticated URL that allows uploading (HTTP PUT) to the specified blob key until it expires.
    /// </summary>
    /// <param name="location">The blob the URL grants write access to.</param>
    /// <param name="expiry">How long the URL remains valid, measured from now.</param>
    /// <param name="constraints">
    /// Restrictions the upload request must satisfy, or <see langword="null"/> for none. Only the members in
    /// <see cref="SupportedUploadConstraints"/> are enforced; the rest are ignored. An enforced content type must be
    /// sent as the upload's <c>Content-Type</c> header.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A signed, time-limited URL for uploading the blob.</returns>
    ValueTask<Uri> GetPresignedUploadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates the same URL as <see cref="GetPresignedUploadUrlAsync"/> and returns it with the deadline the backend
    /// signed into it.
    /// </summary>
    /// <remarks>
    /// Use it to tell a client when the URL expires. Adding <paramref name="expiry"/> to the application's clock can give
    /// a different instant, because the backend may sign with another clock and round the value.
    /// </remarks>
    /// <param name="location">The blob the URL grants write access to.</param>
    /// <param name="expiry">How long the URL remains valid, measured from now.</param>
    /// <param name="constraints">
    /// Restrictions the upload request must satisfy, or <see langword="null"/> for none. Only the members in
    /// <see cref="SupportedUploadConstraints"/> are enforced; the rest are ignored.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The signed URL and its deadline.</returns>
    ValueTask<PresignedBlobUrl> GetPresignedUploadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    );
}
