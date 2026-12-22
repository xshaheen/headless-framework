// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Blobs;

/// <summary>
/// A presigned blob URL with the deadline its backend signed into it, returned by
/// <see cref="IPresignedUrlBlobStorage.GetPresignedDownloadUrlWithExpiryAsync"/> and
/// <see cref="IPresignedUrlBlobStorage.GetPresignedUploadUrlWithExpiryAsync"/>.
/// </summary>
/// <param name="Url">The signed URL. Whoever holds it can use it, so treat it as a secret and keep it out of logs.</param>
/// <param name="ExpiresAt">
/// The signed deadline, with the backend's own clock and rounding applied. The URL can stop working earlier, because
/// the credentials that signed it can expire or be revoked first.
/// </param>
[PublicAPI]
public sealed record PresignedBlobUrl(Uri Url, DateTimeOffset ExpiresAt)
{
    /// <summary>Returns the deadline with the URL redacted, so logging the value does not leak a working link.</summary>
    /// <returns>The text form of this value without its URL.</returns>
    public override string ToString()
    {
        return $"{nameof(PresignedBlobUrl)} {{ Url = [redacted], ExpiresAt = {ExpiresAt:O} }}";
    }
}
