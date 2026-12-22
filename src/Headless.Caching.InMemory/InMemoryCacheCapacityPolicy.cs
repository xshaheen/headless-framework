// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

/// <summary>
/// What <see cref="InMemoryCache"/> does with a write that needs more room than <see cref="InMemoryCacheOptions.MaxItems"/>
/// or <see cref="InMemoryCacheOptions.MaxMemorySize"/> leaves.
/// </summary>
[PublicAPI]
public enum InMemoryCacheCapacityPolicy
{
    /// <summary>
    /// Accept the write, then evict approximately least-recently-used entries until the cache fits. The default, for
    /// entries the application can recompute.
    /// </summary>
    EvictLru = 0,

    /// <summary>
    /// Never evict a live entry. Free the entries no read would serve, and when that leaves no room, refuse the write
    /// with <see cref="CacheCapacityExceededException"/>. Existing keys can still be updated, incremented, replaced, and
    /// removed, as long as the update does not grow the cache past <see cref="InMemoryCacheOptions.MaxMemorySize"/>.
    /// </summary>
    RejectNewEntries = 1,
}
