// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 remote cache whose TryGetEntryAsync always returns a found entry with null
/// LogicalExpiresAt and PhysicalExpiresAt, simulating a legacy/unframed L2 value that
/// carries no expiration metadata (e.g., written by an older version of the cache layer).
/// </summary>
internal sealed class NullTimestampL2Adapter<TValue>(TValue value)
    : OwnedRemoteCacheAdapter(TimeProvider.System, new InMemoryCacheOptions())
{
    public override ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        // Return a found entry with null timestamps regardless of type requested.
        // The test uses int, so cast works; for other types this returns default.
        var typedValue = value is T typed ? typed : default;
        var entry = new CacheStoreEntry<T>(
            Found: true,
            IsNull: false,
            Value: typedValue,
            LogicalExpiresAt: null,
            PhysicalExpiresAt: null,
            SlidingExpiration: null
        );
        return new ValueTask<CacheStoreEntry<T>>(entry);
    }

    public override ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        // Position-aligned: every key resolves to the same found-with-null-timestamps entry the single-key path
        // returns, modelling a legacy/unframed L2 that carries no expiration metadata.
        var typedValue = value is T typed ? typed : default;
        var result = new CacheStoreEntry<T>[keys.Count];

        for (var i = 0; i < keys.Count; i++)
        {
            result[i] = new CacheStoreEntry<T>(
                Found: true,
                IsNull: false,
                Value: typedValue,
                LogicalExpiresAt: null,
                PhysicalExpiresAt: null,
                SlidingExpiration: null
            );
        }

        return new ValueTask<CacheStoreEntry<T>[]>(result);
    }
}
