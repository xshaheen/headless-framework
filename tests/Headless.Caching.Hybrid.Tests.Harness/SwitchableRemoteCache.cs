// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 stand-in that keeps its entries while <see cref="IsDown"/> makes every bulk or compare-and-swap call fail, as
/// an unreachable Redis does. <see cref="HybridCache"/> turns its failed reads into misses and lets its failed writes
/// surface.
/// </summary>
public sealed class SwitchableRemoteCache(InMemoryCache cache) : InMemoryRemoteCacheAdapter(cache)
{
    public bool IsDown { get; set; }

    public override ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDown();
        return base.TryGetEntryAsync<T>(key, readOptions, cancellationToken);
    }

    public override ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDown();
        return base.TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken);
    }

    public override ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDown();
        return base.TryInsertAllAsync(value, expiration, cancellationToken);
    }

    public override ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        _ThrowIfDown();
        return base.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);
    }

    public override ValueTask<int> RemoveAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDown();
        return base.RemoveAllAsync(cacheKeys, cancellationToken);
    }

    private void _ThrowIfDown()
    {
        if (IsDown)
        {
            throw new InvalidOperationException("L2 is down");
        }
    }
}
