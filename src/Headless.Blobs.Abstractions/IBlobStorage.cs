// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Blobs;

/// <summary>
/// Provider-agnostic contract for blob storage operations: upload, download, delete, move, copy, list, and existence
/// checks.
/// </summary>
/// <remarks>
/// <para>
/// Every operation identifies a blob by a single validated <see cref="BlobLocation"/> (top-level container plus a
/// container-relative object key). The location constructor validates path security (traversal sequences, control characters,
/// absolute paths, and any segment ending in the reserved sidecar suffix), so operations do not repeat that check.
/// Provider-specific naming rules are applied by the provider resolve step through the registered
/// <see cref="IBlobNamingNormalizer"/>.
/// </para>
/// <para>
/// Container lifecycle (create, check existence, and delete) is not part of this data-plane contract. It lives on the opt-in
/// <see cref="IBlobContainerManager"/> capability. <see cref="UploadAsync"/> does not create a missing top-level
/// container. File-system providers still create the intermediate path directories required to
/// write a blob.
/// </para>
/// </remarks>
[PublicAPI]
public interface IBlobStorage : IAsyncDisposable
{
    #region Capabilities

    /// <summary>
    /// Indicates whether a top-level container must be provisioned before data-plane writes can target it.
    /// </summary>
    /// <remarks>
    /// <see langword="true"/> when a missing top-level container causes errors for data-plane writes (see the
    /// <see cref="UploadAsync"/> remarks; the data plane never auto-creates it) and the container must be provisioned
    /// first, via <see cref="IBlobContainerManager.EnsureContainerAsync"/> or out-of-band (portal, CLI, or IaC).
    /// <see langword="false"/> when the backend creates containers lazily on first write, so writes never require
    /// a provisioning step (such as Redis, whose backing hash is created implicitly by the first write).
    /// </remarks>
    bool RequiresContainerProvisioning { get; }

    #endregion

    #region Upload

    /// <summary>Uploads <paramref name="content"/> as the blob identified by <paramref name="location"/>.</summary>
    /// <param name="location">The blob to write.</param>
    /// <param name="content">
    /// The content to upload. Seekable streams are rewound to position 0 before upload. Handling of non-seekable
    /// streams is provider-specific (some buffer to memory, some stream through) and is not uniform across providers.
    /// </param>
    /// <param name="contentType">
    /// The media type to record for the blob, or <see langword="null"/> to derive it from the extension of
    /// <see cref="BlobLocation.Path"/>. Providers that serve blobs over HTTP (S3, Azure) set it as the object's
    /// <c>Content-Type</c>; providers with no HTTP surface (FileSystem, Redis, SFTP) ignore it.
    /// </param>
    /// <param name="metadata">Optional key and value metadata to store alongside the blob.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <remarks>
    /// The top-level container must already exist; a missing container is not auto-created. Use
    /// <see cref="IBlobContainerManager.EnsureContainerAsync"/> (or out-of-band provisioning) first. Exception: Redis
    /// has no physical container to provision; the backing hash is created implicitly on first write, so an upload
    /// against a never-ensured container succeeds there.
    /// </remarks>
    ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Uploads multiple blobs to <paramref name="container"/>, returning one identity-carrying result per entry.</summary>
    /// <param name="container">The top-level container the blobs are written to.</param>
    /// <param name="blobs">The blobs to upload. The <see cref="BlobUploadRequest.Path"/> of each is the container-relative key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// One <see cref="BlobBulkResult"/> per input blob, each carrying the raw container and path identity and an
    /// <see cref="BlobBulkResult.Outcome"/>: <see cref="BlobBulkOutcome.Succeeded"/>, or
    /// <see cref="BlobBulkOutcome.Failed"/> with the upload exception. Invalid per-entry paths keep their raw identity
    /// with a <see langword="null"/> <see cref="BlobBulkResult.Location"/>. A per-entry failure does not abort the batch.
    /// Correlate results by identity, not position.
    /// </returns>
    ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    );

    #endregion

    #region Delete

    /// <summary>Deletes the blob identified by <paramref name="location"/>.</summary>
    /// <param name="location">The blob to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the blob existed and was deleted; <see langword="false"/> if it was not found.</returns>
    ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default);

    /// <summary>Deletes multiple blobs from <paramref name="container"/>, returning one identity-carrying result per entry.</summary>
    /// <param name="container">The top-level container the blobs live in.</param>
    /// <param name="paths">Container-relative object keys to delete. An empty collection returns an empty list immediately.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// One <see cref="BlobBulkResult"/> per input key, each carrying the raw container and path identity and an
    /// <see cref="BlobBulkResult.Outcome"/>: <see cref="BlobBulkOutcome.Succeeded"/> when deleted,
    /// <see cref="BlobBulkOutcome.NotFound"/>, or <see cref="BlobBulkOutcome.Failed"/> with the per-blob exception.
    /// Invalid per-entry paths keep their raw identity with a <see langword="null"/>
    /// <see cref="BlobBulkResult.Location"/>. A per-entry failure does not abort the batch. Correlate by identity, not
    /// position.
    /// </returns>
    ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes every blob matched by <paramref name="query"/>'s validated prefix and returns how many were deleted.</summary>
    /// <param name="query">The container plus optional server-pushed prefix selecting the blobs to delete.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The number of blobs deleted when the whole prefix delete succeeds.</returns>
    /// <remarks>
    /// Deletion is by validated prefix only (the prefix is path-security checked at <see cref="BlobQuery"/>
    /// construction, so a <c>../</c> prefix cannot reach enumeration). Glob-pattern deletion is a client-side
    /// concern: list with a glob filter, then bulk-delete. On per-entry failures providers keep attempting every
    /// matched entry, then surface the collected per-entry failures as a single <see cref="AggregateException"/>.
    /// A partial delete always throws instead of silently under-counting.
    /// </remarks>
    ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default);

    #endregion

    #region Move / Copy

    /// <summary>Moves a blob from <paramref name="source"/> to <paramref name="destination"/>, optionally across containers.</summary>
    /// <param name="source">The blob to move.</param>
    /// <param name="destination">The target location.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// <see langword="true"/> if the blob was moved; <see langword="false"/> if <paramref name="source"/> was not
    /// found or <paramref name="destination"/> is already occupied.
    /// </returns>
    /// <remarks>
    /// Move rejects an occupied destination: when <paramref name="destination"/> already exists the move returns
    /// <see langword="false"/> without modifying either blob (delete-then-move, or <see cref="CopyAsync"/> for
    /// overwrite semantics). This pre-check is non-atomic on every provider except Redis (whose move is a single
    /// atomic script): a destination created concurrently between the check and the copy may still be overwritten, so a
    /// caller needing a hard no-overwrite guarantee must serialize moves to a key. Move is otherwise a non-atomic
    /// copy-then-delete; if deleting the source fails after a successful copy, the implementation makes a best-effort
    /// attempt to roll back by deleting the destination copy so the original is preserved. A resolved self-move (source
    /// and destination resolving to the same backend address) is a no-op returning <see langword="true"/>. On
    /// file-system providers the metadata sidecar moves with the blob.
    /// </remarks>
    ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    );

    /// <summary>Copies a blob from <paramref name="source"/> to <paramref name="destination"/>, leaving the source intact.</summary>
    /// <param name="source">The blob to copy.</param>
    /// <param name="destination">The target location.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the blob was copied; <see langword="false"/> if <paramref name="source"/> was not found.</returns>
    ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    );

    #endregion

    #region Exists

    /// <summary>Determines whether the blob identified by <paramref name="location"/> exists.</summary>
    /// <param name="location">The blob to check.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the blob exists; otherwise, <see langword="false"/>.</returns>
    ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default);

    #endregion

    #region Download / Info

    /// <summary>Opens a readable stream for the blob identified by <paramref name="location"/>, or returns <see langword="null"/> when it does not exist.</summary>
    /// <param name="location">The blob to open.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="BlobDownloadResult"/> with the content stream and metadata, or <see langword="null"/> when the blob
    /// is not found. The caller owns the result and must dispose it promptly. Open streams may hold network
    /// connections or SFTP pool slots depending on the provider.
    /// </returns>
    /// <remarks>Dispose the returned result with <c>await using</c> or in a <see langword="finally"/> block.</remarks>
    [MustDisposeResource]
    ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    );

    /// <summary>Retrieves metadata and size information for <paramref name="location"/> without downloading its content.</summary>
    /// <param name="location">The blob to inspect.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A <see cref="BlobInfo"/> record, or <see langword="null"/> if the blob does not exist.</returns>
    ValueTask<BlobInfo?> GetBlobInfoAsync(BlobLocation location, CancellationToken cancellationToken = default);

    #endregion

    #region List

    /// <summary>Returns one page of blobs matching <paramref name="query"/>, plus an opaque continuation token.</summary>
    /// <param name="query">The container, optional prefix, page size, and continuation token describing the page to fetch.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// A <see cref="BlobPage"/> carrying the page's blobs and a continuation token. A <see langword="null"/> token marks
    /// the last page; otherwise round-trip the token into a new <see cref="BlobQuery"/> to fetch the next page. The
    /// token is opaque and provider-specific, and callers must not parse it. Prefer the <c>GetBlobsAsync</c> streaming
    /// extension over manual paging for full enumeration. Item ordering is provider-specific: AWS, Azure, FileSystem,
    /// and SSH return keys in lexicographic order, while Redis's scan-based listing is unordered and may surface a key
    /// twice across pages during a concurrent rehash; do not rely on ordering in provider-agnostic code.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The <see cref="BlobQuery.ContinuationToken"/> is malformed: not an opaque token produced by a provider's
    /// <see cref="ListAsync"/>. Every provider wraps its native cursor in a shared envelope, so a forged or corrupted
    /// token (a common risk when the token round-trips through a web pagination boundary) fails uniformly with this
    /// catchable contract error rather than leaking a backend SDK exception. Residual limitation: a syntactically valid
    /// token produced by a different provider or store is indistinguishable from a real one, so the result is
    /// backend-defined (typically an empty page or a backend error).
    /// </exception>
    ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default);

    #endregion
}
