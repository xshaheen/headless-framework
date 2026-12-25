// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;
using Microsoft.Net.Http.Headers;

namespace Headless.Blobs;

/// <summary>
/// Adds <see cref="IPresignedUrlBlobStorage"/> to a store without native presign by minting URLs that point at the
/// signed-URL endpoint; every <see cref="IBlobStorage"/> call passes through to the wrapped store.
/// </summary>
/// <remarks>
/// It wraps the store rather than registering a separate service so that the documented capability check,
/// <c>storage is IPresignedUrlBlobStorage</c>, answers the same way for every provider.
/// </remarks>
internal class SignedUrlBlobStorage(IBlobStorage inner, string? store, BlobSignedUrlSigner signer)
    : IBlobStorage,
        IPresignedUrlBlobStorage,
        IStorageJsonOptionsSource
{
    private bool _disposed;

    public JsonSerializerOptions StorageJsonOptions => StorageJson.For(inner);

    public bool RequiresContainerProvisioning => inner.RequiresContainerProvisioning;

    public PresignedUploadConstraintKinds SupportedUploadConstraints =>
        PresignedUploadConstraintKinds.ContentType | PresignedUploadConstraintKinds.MaxLength;

    #region Presigned Urls

    public ValueTask<Uri> GetPresignedDownloadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(_CreateDownloadUrl(location, expiry, options, cancellationToken).Url);
    }

    public ValueTask<PresignedBlobUrl> GetPresignedDownloadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(_CreateDownloadUrl(location, expiry, options, cancellationToken));
    }

    public ValueTask<Uri> GetPresignedUploadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(_CreateUploadUrl(location, expiry, constraints, cancellationToken).Url);
    }

    public ValueTask<PresignedBlobUrl> GetPresignedUploadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(_CreateUploadUrl(location, expiry, constraints, cancellationToken));
    }

    private PresignedBlobUrl _CreateDownloadUrl(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(expiry);

        // The token is encrypted and authenticated, so the overrides travel inside it and the holder cannot alter them.
        return signer.CreateUrl(
            BlobSignedUrlAccess.Download,
            store,
            location,
            expiry,
            contentType: options?.ContentType,
            fileName: options?.FileName
        );
    }

    private PresignedBlobUrl _CreateUploadUrl(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(expiry);

        if (constraints?.MaxLength is { } maxLength)
        {
            Argument.IsPositive(maxLength, paramName: nameof(constraints));
        }

        // Parse with the same parser the endpoint compares with, and refuse wildcards: the endpoint matches one exact
        // type, so an 'image/*' URL could never accept an upload.
        if (
            constraints?.ContentType is { } contentType
            && (
                !MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
                || mediaType.MatchesAllTypes
                || mediaType.MatchesAllSubTypes
            )
        )
        {
            throw new ArgumentException(
                $"'{contentType}' is not a single media type such as 'application/pdf'.",
                nameof(constraints)
            );
        }

        return signer.CreateUrl(
            BlobSignedUrlAccess.Upload,
            store,
            location,
            expiry,
            constraints?.ContentType,
            constraints?.MaxLength
        );
    }

    #endregion

    #region Pass-through

    public ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        return inner.UploadAsync(location, content, contentType, metadata, cancellationToken);
    }

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    )
    {
        return inner.BulkUploadAsync(container, blobs, cancellationToken);
    }

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        return inner.DeleteAsync(location, cancellationToken);
    }

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        return inner.BulkDeleteAsync(container, paths, cancellationToken);
    }

    public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        return inner.DeleteAllAsync(query, cancellationToken);
    }

    public ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        return inner.MoveAsync(source, destination, cancellationToken);
    }

    public ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        return inner.CopyAsync(source, destination, cancellationToken);
    }

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        return inner.ExistsAsync(location, cancellationToken);
    }

    [MustDisposeResource]
    public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        return inner.OpenReadStreamAsync(location, cancellationToken);
    }

    public ValueTask<BlobInfo?> GetBlobInfoAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        return inner.GetBlobInfoAsync(location, cancellationToken);
    }

    public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        return inner.ListAsync(query, cancellationToken);
    }

    #endregion

    public ValueTask DisposeAsync()
    {
        // A named store is also resolved through its keyed IPresignedUrlBlobStorage forward, so the container tracks
        // this instance twice and disposes it twice. The wrapped store was built by the decorating factory, not the
        // container, so this instance owns releasing it exactly once.
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;

        return inner.DisposeAsync();
    }
}

internal sealed class SignedUrlPublicUrlBlobStorage(
    IBlobStorage inner,
    IPublicUrlBlobStorage publicUrlInner,
    string? store,
    BlobSignedUrlSigner signer
) : SignedUrlBlobStorage(inner, store, signer), IPublicUrlBlobStorage
{
    public Uri? GetPublicUrl(BlobLocation location)
    {
        return publicUrlInner.GetPublicUrl(location);
    }
}
