// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

/// <summary>
/// Strongly-typed projection of <see cref="ICache"/> that pins the value type to <typeparamref name="T"/>,
/// eliminating the generic type argument on every call site. The semantics are identical to the corresponding
/// <see cref="ICache"/> members; see that interface for behavioral details.
/// </summary>
/// <typeparam name="T">The type of every value stored in and retrieved from this cache projection.</typeparam>
[PublicAPI]
public interface ICache<T>
{
    /// <summary>
    /// Gets the default <see cref="CacheEntryOptions"/> configured for this cache instance at registration.
    /// Used by the option-less <c>GetOrAddAsync</c> extension overloads; when <see langword="null"/>,
    /// those overloads throw <see cref="InvalidOperationException"/>: defaults are explicit-at-registration,
    /// never magic.
    /// </summary>
    CacheEntryOptions? DefaultEntryOptions { get; }

    /// <summary>
    /// Gets the typed, in-process event surface for the underlying cache instance. The default implementation
    /// returns the shared <see cref="CacheEvents.NoOp"/> hub.
    /// </summary>
    ICacheEvents Events => CacheEvents.NoOp;

    /// <summary>
    /// Gets a value indicating whether every read is a network round trip: the underlying cache is an
    /// <see cref="IRemoteCache"/> with no in-process tier in front of it. Batch keys you may not need only when this is
    /// <see langword="true"/>: a cache with an in-process tier serves a warm key for free, and asks the remote tier
    /// again on each read for a key nobody ever fills. The default implementation returns <see langword="false"/>.
    /// </summary>
    bool IsRemote => false;

    /// <summary>
    /// Gets a value from cache, or creates it using the factory if not found.
    /// Uses keyed locking to prevent cache stampedes (multiple concurrent factory executions for the same key).
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">The factory function to create the value if not found in cache. Receives the cancellation token.</param>
    /// <param name="options">Cache entry options for the cached value.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The cached or newly created value wrapped in <see cref="CacheValue{T}"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="CacheEntryOptions.Duration"/> is not positive, or when fail-safe is enabled and
    /// <see cref="CacheEntryOptions.FailSafeMaxDuration"/> or
    /// <see cref="CacheEntryOptions.FailSafeThrottleDuration"/> is not positive.
    /// </exception>
    ValueTask<CacheValue<T>> GetOrAddAsync(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Gets a value from cache, or refreshes it using a conditional factory (the HTTP-304 pattern).
    /// The factory receives a <see cref="CacheFactoryContext{T}"/> carrying the last-known cached value and its
    /// validators and returns <see cref="CacheFactoryContext{T}.NotModified"/> to extend the existing entry as
    /// fresh, or <see cref="CacheFactoryContext{T}.Modified(T, string?, DateTime?)"/> to replace it. The factory
    /// may also replace <see cref="CacheFactoryContext{T}.Options"/> before returning (adaptive caching).
    /// See <see cref="ICache"/> for the full behavioral contract of these operations.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">The conditional factory invoked on a miss or refresh. Receives the per-execution context and the cancellation token.</param>
    /// <param name="options">Cache entry options for the cached value; the factory may replace them via the context.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The cached, extended, or newly created value wrapped in <see cref="CacheValue{T}"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the entry options (including an adaptive replacement set by the factory) are invalid, for
    /// example a non-positive <see cref="CacheEntryOptions.Duration"/>.
    /// </exception>
    ValueTask<CacheValue<T>> GetOrAddAsync(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    );

    #region Update

    /// <summary>Sets the value for <paramref name="cacheKey"/> with the given <paramref name="expiration"/>. Returns <see langword="true"/> when the write was issued.</summary>
    ValueTask<bool> UpsertAsync(
        string cacheKey,
        T? cacheValue,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Sets a value as a direct write honoring the full <see cref="CacheEntryOptions"/> semantics, including
    /// <see cref="CacheEntryOptions.Tags"/> for later <see cref="RemoveByTagAsync"/> invalidation.
    /// See <see cref="ICache"/> for the full behavioral contract.
    /// </summary>
    ValueTask<bool> UpsertEntryAsync(
        string cacheKey,
        T? cacheValue,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Writes all entries in <paramref name="value"/>. Returns the number of keys successfully written.</summary>
    ValueTask<int> UpsertAllAsync(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Inserts <paramref name="cacheValue"/> only when <paramref name="cacheKey"/> does not already exist. Returns <see langword="true"/> when inserted; <see langword="false"/> when the key already existed.</summary>
    ValueTask<bool> TryInsertAsync(
        string cacheKey,
        T? cacheValue,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Inserts each entry in <paramref name="value"/> only when its key does not already exist. Returns the number of keys that were absent and inserted.</summary>
    ValueTask<int> TryInsertAllAsync(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Replaces the value only when <paramref name="key"/> already exists. Returns <see langword="true"/> when updated; <see langword="false"/> when the key was absent.</summary>
    ValueTask<bool> TryReplaceAsync(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Atomically replaces the value only when the current stored value equals <paramref name="expected"/> (compare-and-swap). Returns <see langword="true"/> when swapped; <see langword="false"/> otherwise.</summary>
    ValueTask<bool> TryReplaceIfEqualAsync(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Adds members to the set stored at <paramref name="key"/>, creating it if absent. Returns the number of members added (duplicates excluded).</summary>
    ValueTask<long> SetAddAsync(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    #endregion

    #region Get

    /// <summary>Reads many keys in one call. Returns a result per key including misses.</summary>
    ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads all fresh entries whose key starts with <paramref name="prefix"/>. Returns only hits.</summary>
    ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets the value for <paramref name="cacheKey"/>. Returns <see cref="CacheValue{T}.NoValue"/> on a miss, logical expiry, or tag invalidation.</summary>
    ValueTask<CacheValue<T>> GetAsync(string cacheKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of members from the set stored at <paramref name="key"/>, at most <paramref name="pageSize"/>
    /// members. Returns <see cref="CacheValue{T}.NoValue"/> (<c>Value</c> is <see langword="null"/>) whenever the
    /// requested page has no members: absent key, empty set, all members expired, or page past the last live member;
    /// <see cref="CacheValue{T}.HasValue"/> reflects whether the requested page has members, not whether the key
    /// exists. <paramref name="pageIndex"/> is 1-based. To read every member, call
    /// <see cref="GetAllSetMembersAsync"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> or <paramref name="pageSize"/> is less than 1.
    /// </exception>
    ValueTask<CacheValue<ICollection<T>>> GetSetAsync(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads every live member of the set stored at <paramref name="key"/> in one call, with no page bound. Returns
    /// <see cref="CacheValue{T}.NoValue"/> when the key is absent, the set is empty, or its live members are all
    /// expired. The cost grows with the set: prefer <see cref="GetSetAsync"/> for a set whose size callers or
    /// request input control.
    /// </summary>
    ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync(
        string key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Re-arms a sliding cache entry's idle window without materializing its value. A no-op when the key is
    /// absent, the entry is not sliding, or the entry is already past its absolute physical cap.
    /// </summary>
    /// <param name="cacheKey">The cache key.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    ValueTask RefreshAsync(string cacheKey, CancellationToken cancellationToken = default);

    #endregion

    #region Remove

    /// <summary>Removes <paramref name="cacheKey"/> from the cache. Returns <see langword="true"/> when the key was present; <see langword="false"/> when already absent.</summary>
    ValueTask<bool> RemoveAsync(string cacheKey, CancellationToken cancellationToken = default);

    /// <summary>Logically expires the entry, preserving its fail-safe reserve. See <see cref="ICache.ExpireAsync(string, CancellationToken)"/>.</summary>
    ValueTask<bool> ExpireAsync(string cacheKey, CancellationToken cancellationToken = default);

    /// <summary>Removes <paramref name="cacheKey"/> only when the current stored value equals <paramref name="expected"/> (compare-and-delete).</summary>
    ValueTask<bool> RemoveIfEqualAsync(string cacheKey, T? expected, CancellationToken cancellationToken = default);

    /// <summary>Removes all keys whose name starts with <paramref name="prefix"/>. Returns the number of keys removed.</summary>
    ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>Logically invalidates entries carrying <paramref name="tag"/> in O(1). See <see cref="ICache.RemoveByTagAsync(string, CancellationToken)"/>.</summary>
    ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default);

    /// <summary>Logically clears the cache in O(1), preserving fail-safe reserves. See <see cref="ICache.ClearAsync(CancellationToken)"/>.</summary>
    ValueTask ClearAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes the specified members from the set stored at <paramref name="key"/>. Returns the number of members removed.</summary>
    ValueTask<long> SetRemoveAsync(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes all cached items for the specified cache keys. Returns the number removed.</summary>
    /// <remarks>
    /// A provider that cannot remove some of the keys still tries the others, then throws the first failure, so a
    /// returned count always means every key is gone.
    /// </remarks>
    ValueTask<int> RemoveAllAsync(IEnumerable<string> cacheKeys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Flushes the whole cache, dropping every entry including its fail-safe reserve (the reserve-dropping
    /// counterpart of <see cref="ClearAsync"/>). See <see cref="ICache.FlushAsync(CancellationToken)"/> for the
    /// tier-specific removal mechanism.
    /// </summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);

    #endregion

    #region Management

    /// <summary>Atomically adds <paramref name="amount"/> to the numeric value at <paramref name="key"/>, creating the key if absent. Returns the new value.</summary>
    ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Atomically adds <paramref name="amount"/> to the numeric value at <paramref name="key"/>, creating the key if absent. Returns the new value.</summary>
    ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Stores <paramref name="value"/> only when it is greater than the current stored value. Returns the difference <c>(new - old)</c> when updated, or <c>0</c> otherwise.</summary>
    ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Stores <paramref name="value"/> only when it is greater than the current stored value. Returns the difference <c>(new - old)</c> when updated, or <c>0</c> otherwise.</summary>
    ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Stores <paramref name="value"/> only when it is less than the current stored value. Returns the difference <c>(old - new)</c> when updated, or <c>0</c> otherwise.</summary>
    ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Stores <paramref name="value"/> only when it is less than the current stored value. Returns the difference <c>(old - new)</c> when updated, or <c>0</c> otherwise.</summary>
    ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets all keys by prefix, including expired ones.</summary>
    ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets the count of cached items, optionally filtered by key prefix. Approximate on distributed stores.</summary>
    ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default);

    /// <summary>Checks if the key exists in the cache and is not logically expired or tag-invalidated.</summary>
    ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Gets the remaining logical expiration of the specified cache key, or <see langword="null"/> when absent, expired, or written without one.</summary>
    ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default);

    #endregion
}

/// <summary>
/// Concrete strongly-typed cache wrapper that adapts an <see cref="ICache"/> instance to
/// <see cref="ICache{T}"/> by forwarding every call to the underlying cache with the type parameter
/// fixed to <typeparamref name="T"/>. Registered by the setup infrastructure as the default
/// <c>ICache&lt;T&gt;</c> singleton so consumers can inject a typed cache without declaring the
/// type at the call site.
/// </summary>
/// <typeparam name="T">The type of every value stored and retrieved through this wrapper.</typeparam>
/// <param name="cache">The underlying untyped cache to delegate all operations to.</param>
[PublicAPI]
public sealed class Cache<T>(ICache cache) : ICache<T>
{
    /// <inheritdoc />
    public CacheEntryOptions? DefaultEntryOptions => cache.DefaultEntryOptions;

    public ICacheEvents Events => cache.Events;

    /// <inheritdoc />
    public bool IsRemote => cache is IRemoteCache;

    public ValueTask<CacheValue<T>> GetOrAddAsync(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetOrAddAsync(key, factory, options, cancellationToken);
    }

    public ValueTask<CacheValue<T>> GetOrAddAsync(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetOrAddAsync(key, factory, options, cancellationToken);
    }

    public ValueTask<bool> UpsertAsync(
        string cacheKey,
        T? cacheValue,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.UpsertAsync(cacheKey, cacheValue, expiration, cancellationToken);
    }

    public ValueTask<bool> UpsertEntryAsync(
        string cacheKey,
        T? cacheValue,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return cache.UpsertEntryAsync(cacheKey, cacheValue, options, cancellationToken);
    }

    public ValueTask<int> UpsertAllAsync(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.UpsertAllAsync(value, expiration, cancellationToken);
    }

    public ValueTask<bool> TryInsertAsync(
        string cacheKey,
        T? cacheValue,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.TryInsertAsync(cacheKey, cacheValue, expiration, cancellationToken);
    }

    public ValueTask<int> TryInsertAllAsync(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.TryInsertAllAsync(value, expiration, cancellationToken);
    }

    public ValueTask<bool> TryReplaceAsync(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.TryReplaceAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<bool> TryReplaceIfEqualAsync(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);
    }

    public ValueTask<long> SetAddAsync(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetAddAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetAllAsync<T>(cacheKeys, cancellationToken);
    }

    public ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetByPrefixAsync<T>(prefix, cancellationToken);
    }

    public ValueTask<CacheValue<T>> GetAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        return cache.GetAsync<T>(cacheKey, cancellationToken);
    }

    public ValueTask<CacheValue<ICollection<T>>> GetSetAsync(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);
    }

    public ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetAllSetMembersAsync<T>(key, cancellationToken);
    }

    public ValueTask RefreshAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        return cache.RefreshAsync(cacheKey, cancellationToken);
    }

    public ValueTask<bool> RemoveAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        return cache.RemoveAsync(cacheKey, cancellationToken);
    }

    public ValueTask<bool> ExpireAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        return cache.ExpireAsync(cacheKey, cancellationToken);
    }

    public ValueTask<bool> RemoveIfEqualAsync(
        string cacheKey,
        T? expected,
        CancellationToken cancellationToken = default
    )
    {
        return cache.RemoveIfEqualAsync(cacheKey, expected, cancellationToken);
    }

    public ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        return cache.RemoveByPrefixAsync(prefix, cancellationToken);
    }

    public ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        return cache.RemoveByTagAsync(tag, cancellationToken);
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        return cache.ClearAsync(cancellationToken);
    }

    public ValueTask<long> SetRemoveAsync(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetRemoveAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<int> RemoveAllAsync(IEnumerable<string> cacheKeys, CancellationToken cancellationToken = default)
    {
        return cache.RemoveAllAsync(cacheKeys, cancellationToken);
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        return cache.FlushAsync(cancellationToken);
    }

    public ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.IncrementAsync(key, amount, expiration, cancellationToken);
    }

    public ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.IncrementAsync(key, amount, expiration, cancellationToken);
    }

    public ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetIfHigherAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetIfHigherAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetIfLowerAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return cache.SetIfLowerAsync(key, value, expiration, cancellationToken);
    }

    public ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        return cache.GetAllKeysByPrefixAsync(prefix, cancellationToken);
    }

    public ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        return cache.GetCountAsync(prefix, cancellationToken);
    }

    public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        return cache.ExistsAsync(key, cancellationToken);
    }

    public ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default)
    {
        return cache.GetExpirationAsync(key, cancellationToken);
    }
}
