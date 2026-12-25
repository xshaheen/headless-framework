// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Blobs;
using Headless.Primitives;

namespace Tests;

/// <summary>
/// An in-memory blob store with the members the claim check uses: upload, read, exists, list by prefix in pages, and
/// bulk delete. Each blob records the creation and write times a test gives it, so a test controls its age.
/// </summary>
public sealed class InMemoryBlobStorage : IBlobStorage, IBlobContainerManager
{
    private readonly ConcurrentDictionary<(string Container, string Path), StoredBlob> _blobs = new();
    private readonly ConcurrentDictionary<string, bool> _containers = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _bulkDeleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _listCalls;

    /// <summary>Gets or sets the clock new blobs read their creation time from.</summary>
    public Func<DateTimeOffset> Now { get; set; } = static () => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Gets or sets a value indicating whether uploads succeed but keep nothing, as a body deleted early is.</summary>
    public bool DiscardUploads { get; set; }

    /// <summary>Fails the next listing with the exception it returns, given the listing's number from one.</summary>
    public Func<int, Exception?> ListFault { get; set; } = static _ => null;

    /// <summary>Fails a bulk delete's entry with the exception it returns, given the entry's path.</summary>
    public Func<string, Exception?> DeleteFault { get; set; } = static _ => null;

    /// <summary>Gets how many listings ran.</summary>
    public int ListCalls => Volatile.Read(ref _listCalls);

    /// <summary>Completes once the first bulk delete has removed its blobs.</summary>
    public Task WhenBulkDeletedAsync() => _bulkDeleted.Task;

    /// <summary>Gets every stored blob by container and path.</summary>
    public IReadOnlyCollection<(string Container, string Path)> Keys => [.. _blobs.Keys];

    public bool RequiresContainerProvisioning => true;

    /// <summary>Gets the content of a stored blob.</summary>
    public byte[] Content(string container, string path) => _blobs[(container, path)].Content;

    /// <summary>Stores a blob with the given times, as a store that reports them would.</summary>
    public void Seed(
        string container,
        string path,
        DateTimeOffset created,
        DateTimeOffset modified,
        byte[]? content = null
    )
    {
        _blobs[(container, path)] = new StoredBlob(content ?? [1], created, modified);
    }

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var now = Now();
        if (!DiscardUploads)
        {
            _blobs[(location.Container, location.Path)] = new StoredBlob(buffer.ToArray(), now, now);
        }
    }

    public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        return ValueTask.FromResult(
            _blobs.TryGetValue((location.Container, location.Path), out var blob)
                ? new BlobDownloadResult(
                    new MemoryStream(blob.Content, writable: false),
                    location.Path,
                    ContentLength: blob.Content.Length
                )
                : null
        );
    }

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_blobs.ContainsKey((location.Container, location.Path)));

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_blobs.TryRemove((location.Container, location.Path), out _));

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        IReadOnlyList<BlobBulkResult> results =
        [
            .. paths.Select(path =>
            {
                var location = new BlobLocation(container, path);

                if (DeleteFault(path) is { } fault)
                {
                    return BlobBulkResult.Failed(location, fault);
                }

                return _blobs.TryRemove((container, path), out _)
                    ? BlobBulkResult.Succeeded(location)
                    : BlobBulkResult.NotFound(location);
            }),
        ];

        _bulkDeleted.TrySetResult();
        return ValueTask.FromResult(results);
    }

    // Pages by a start-after key, as the file-system and cloud providers do, so deleting a listed blob never shifts the
    // next page.
    public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        if (ListFault(Interlocked.Increment(ref _listCalls)) is { } fault)
        {
            throw fault;
        }

        var page = _blobs
            .Where(pair =>
                string.Equals(pair.Key.Container, query.Container, StringComparison.Ordinal)
                && pair.Key.Path.StartsWith(query.Prefix ?? "", StringComparison.Ordinal)
                && (
                    query.ContinuationToken is null || string.CompareOrdinal(pair.Key.Path, query.ContinuationToken) > 0
                )
            )
            .OrderBy(static pair => pair.Key.Path, StringComparer.Ordinal)
            .Take(query.PageSize + 1)
            .ToList();

        var items = page.Take(query.PageSize)
            .Select(static pair => new BlobInfo
            {
                BlobKey = pair.Key.Path,
                Created = pair.Value.Created,
                Modified = pair.Value.Modified,
                Size = pair.Value.Content.Length,
            })
            .ToList();

        return ValueTask.FromResult(new BlobPage(items, page.Count > query.PageSize ? items[^1].BlobKey : null));
    }

    public ValueTask EnsureContainerAsync(string container, CancellationToken cancellationToken = default)
    {
        _containers[container] = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> ContainerExistsAsync(string container, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_containers.ContainsKey(container));

    public ValueTask<bool> DeleteContainerAsync(string container, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_containers.TryRemove(container, out _));

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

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

    public ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public override string ToString() =>
        string.Join(", ", _blobs.Keys.Select(static key => $"{key.Container}/{key.Path}"));

    private sealed record StoredBlob(byte[] Content, DateTimeOffset Created, DateTimeOffset Modified);
}

/// <summary>A tenant-scoped wrapper, so a test shows the claim check reaches past the scope.</summary>
public sealed class ScopedBlobStorage(IBlobStorage unscoped) : IScopedBlobStorage
{
    public IBlobStorage Unscoped => unscoped;

    public bool RequiresContainerProvisioning => unscoped.RequiresContainerProvisioning;

    public ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    ) => throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("The scoped store must not be used.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
