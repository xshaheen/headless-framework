// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 remote cache whose framed read (TryGetEntryAsync) and prefix/count reads (GetByPrefixAsync,
/// GetAllKeysByPrefixAsync, GetCountAsync) always throw to simulate a down store. Write operations are no-ops so
/// the factory-success path still works if needed.
/// </summary>
internal sealed class ThrowingReadRemoteCache(TimeProvider timeProvider)
    : OwnedRemoteCacheAdapter(timeProvider, new InMemoryCacheOptions())
{
    public override ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<bool> SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        // No-op: writes are silently dropped (non-fatal in HybridCache.SetEntryAsync)
        return new(true);
    }

    public override ValueTask TryRearmSlidingAsync(
        string key,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        // No-op: best-effort re-arm on a down store is silently dropped.
        return ValueTask.CompletedTask;
    }

    public override ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }

    public override ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("L2 store is unavailable");
    }
}
