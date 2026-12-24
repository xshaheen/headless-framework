// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Blobs;

/// <summary>
/// Optional capability for blob backends configured with public base URLs (such as a custom domain or CDN origin)
/// that can build direct, unauthenticated read URLs for blobs in mapped containers.
/// </summary>
/// <remarks>
/// <para>
/// This is a capability interface, not part of <see cref="IBlobStorage"/>: a backend implements it only when at least
/// one container has a configured public base URL, so consumers can feature-detect support with an
/// <see langword="is"/>-cast on the resolved <see cref="IBlobStorage"/>:
/// <code>
/// if (storage is IPublicUrlBlobStorage publicStorage &amp;&amp; publicStorage.GetPublicUrl(location) is { } url)
/// {
///     // Serve directly from the mapped public base URL.
/// }
/// </code>
/// </para>
/// <para>
/// URL construction is synchronous and local with no network I/O. Containers without a configured public base URL
/// return <see langword="null"/> rather than throwing, so private and public containers can coexist in the same store.
/// </para>
/// </remarks>
[PublicAPI]
public interface IPublicUrlBlobStorage
{
    /// <summary>
    /// Builds the public URL for <paramref name="location"/> when its container has a configured public base URL,
    /// or returns <see langword="null"/> when the container is not mapped for public access.
    /// </summary>
    /// <param name="location">The blob location to address.</param>
    /// <returns>
    /// The absolute public <see cref="Uri"/> for the blob, or <see langword="null"/> if its container has no
    /// configured public base URL.
    /// </returns>
    Uri? GetPublicUrl(BlobLocation location);
}
