// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Blobs;
using Headless.Primitives;

namespace Tests;

/// <summary>Thread-safe in-memory <see cref="IBlobStorage" /> with optional presigned URLs and failure injection for tests.</summary>
public sealed class InMemoryTestBlobStorage : IBlobStorage, IPresignedUrlBlobStorage
{
    private readonly ConcurrentDictionary<(string Container, string Path), StoredBlob> _blobs = new();

    public bool FailDeletes { get; set; }

    public Func<BlobLocation, bool>? ShouldFailDelete { get; set; }

    public bool FailPresign { get; set; }

    public bool RequiresContainerProvisioning => false;

    public PresignedUploadConstraintKinds SupportedUploadConstraints =>
        PresignedUploadConstraintKinds.ContentType | PresignedUploadConstraintKinds.MaxLength;

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        if (content.CanSeek)
        {
            content.Position = 0;
        }

        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        var bytes = ms.ToArray();
        var meta = metadata is null ? null : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        _blobs[(location.Container, location.Path)] = new StoredBlob(bytes, contentType, meta);
    }

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        if (FailDeletes || ShouldFailDelete?.Invoke(location) == true)
        {
            throw new IOException("Simulated transient blob delete failure.");
        }

        return ValueTask.FromResult(_blobs.TryRemove((location.Container, location.Path), out _));
    }

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<BlobBulkResult>(paths.Count);
        foreach (var path in paths)
        {
            var location = new BlobLocation(container, path);
            if (FailDeletes || ShouldFailDelete?.Invoke(location) == true)
            {
                results.Add(
                    BlobBulkResult.Failed(location, new IOException("Simulated transient blob delete failure."))
                );
                continue;
            }

            var removed = _blobs.TryRemove((container, path), out _);
            results.Add(removed ? BlobBulkResult.Succeeded(location) : BlobBulkResult.NotFound(location));
        }

        return ValueTask.FromResult<IReadOnlyList<BlobBulkResult>>(results);
    }

    public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_blobs.ContainsKey((location.Container, location.Path)));

    public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        if (!_blobs.TryGetValue((location.Container, location.Path), out var blob))
        {
            return ValueTask.FromResult<BlobDownloadResult?>(null);
        }

        var stream = new MemoryStream(blob.Bytes, writable: false);
        return ValueTask.FromResult<BlobDownloadResult?>(
            new BlobDownloadResult(stream, location.Path, blob.Metadata, blob.Bytes.Length, blob.ContentType)
        );
    }

    public ValueTask<BlobInfo?> GetBlobInfoAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        if (!_blobs.TryGetValue((location.Container, location.Path), out var blob))
        {
            return ValueTask.FromResult<BlobInfo?>(null);
        }

        return ValueTask.FromResult<BlobInfo?>(
            new BlobInfo
            {
                BlobKey = location.Path,
                Created = DateTimeOffset.UnixEpoch,
                Modified = DateTimeOffset.UnixEpoch,
                Size = blob.Bytes.Length,
                Metadata = blob.Metadata,
            }
        );
    }

    public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<Uri> GetPresignedDownloadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        if (FailPresign)
        {
            throw new InvalidOperationException("Presign failed.");
        }

        return ValueTask.FromResult(
            new Uri($"https://blobs.test/{location.Container}/{location.Path}?expires={(int)expiry.TotalSeconds}")
        );
    }

    public async ValueTask<PresignedBlobUrl> GetPresignedDownloadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedDownloadOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        new(
            await GetPresignedDownloadUrlAsync(location, expiry, options, cancellationToken),
            DateTimeOffset.UnixEpoch.Add(expiry)
        );

    public ValueTask<Uri> GetPresignedUploadUrlAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    ) => ValueTask.FromResult(new Uri($"https://blobs.test/upload/{location.Container}/{location.Path}"));

    public async ValueTask<PresignedBlobUrl> GetPresignedUploadUrlWithExpiryAsync(
        BlobLocation location,
        TimeSpan expiry,
        PresignedUploadConstraints? constraints = null,
        CancellationToken cancellationToken = default
    ) =>
        new(
            await GetPresignedUploadUrlAsync(location, expiry, constraints, cancellationToken),
            DateTimeOffset.UnixEpoch.Add(expiry)
        );

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record StoredBlob(byte[] Bytes, string? ContentType, IReadOnlyDictionary<string, string>? Metadata);
}
