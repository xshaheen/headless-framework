// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 stand-in for tests: one node's connection to a shared store, which an <see cref="InMemoryCache"/> holds.
/// </summary>
/// <remarks>
/// As on a real L2, a <c>Write*Marker</c> call changes the store for every node, while a <c>Seed*Marker</c> call changes
/// only what this node reads: the framed reads, which the hybrid cache uses, report an entry older than a seeded marker
/// as expired, or as absent when the marker is a flush. The scalar reads skip the seeded markers, so a test that calls
/// them sees what the other nodes read.
/// </remarks>
public class InMemoryRemoteCacheAdapter : IRemoteCache, IFactoryCacheStore, ISeedableTagMarkerCache
{
    private readonly InMemoryCache? _cache;

    public InMemoryRemoteCacheAdapter(InMemoryCache cache)
    {
        _cache = cache;
    }

    protected InMemoryRemoteCacheAdapter() { }

    protected virtual InMemoryCache Inner => _cache!;

    /// <summary>The tag markers the hybrid cache seeded, for its own invalidations and for those of its peers.</summary>
    public ConcurrentBag<(string Tag, DateTimeOffset At)> SeededTagMarkers { get; } = [];

    /// <summary>The clear markers the hybrid cache seeded, for its own invalidations and for those of its peers.</summary>
    public ConcurrentBag<DateTimeOffset> SeededClearMarkers { get; } = [];

    /// <summary>
    /// The remove (logical flush) markers the hybrid cache seeded, for its own invalidations and for those of its peers.
    /// </summary>
    public ConcurrentBag<DateTimeOffset> SeededRemoveMarkers { get; } = [];

    public virtual void SeedTagMarker(string tag, DateTimeOffset invalidatedAt)
    {
        SeededTagMarkers.Add((tag, invalidatedAt));
    }

    public virtual void SeedClearMarker(DateTimeOffset invalidatedAt)
    {
        SeededClearMarkers.Add(invalidatedAt);
    }

    public virtual void SeedRemoveMarker(DateTimeOffset invalidatedAt)
    {
        SeededRemoveMarkers.Add(invalidatedAt);
    }

    // Durable marker writes delegate to the inner Inner (its marker dictionaries are this adapter's durable store).
    public virtual ValueTask WriteTagMarkerAsync(
        string tag,
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.WriteTagMarkerAsync(tag, invalidatedAt, cancellationToken);
    }

    public virtual ValueTask WriteClearMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.WriteClearMarkerAsync(invalidatedAt, cancellationToken);
    }

    // The inner InMemoryCache has no logical remove-generation marker (its FlushAsync wipes physically), so model
    // a durable remove on this InMemory-backed L2 stand-in as a physical flush of the inner Inner.
    public virtual ValueTask WriteRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.FlushAsync(cancellationToken);
    }

    public virtual CacheEntryOptions? DefaultEntryOptions => Inner.DefaultEntryOptions;

    /// <summary>Counts per-key framed reads issued against this L2 stand-in (proves the O(1) bulk-read fix).</summary>
    public int TryGetEntryCalls { get; private set; }

    /// <summary>Counts bulk framed reads issued against this L2 stand-in (proves the O(1) bulk-read fix).</summary>
    public int TryGetAllEntriesCalls { get; private set; }

    public virtual async ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        TryGetEntryCalls++;
        var entry = await ((IFactoryCacheStore)Inner)
            .TryGetEntryAsync<T>(key, readOptions, cancellationToken)
            .ConfigureAwait(false);

        return _ApplySeededMarkers(entry);
    }

    // Delegates to the inner Inner's bulk primitive (not this adapter's single-key path), so a bulk cold read
    // registers exactly one TryGetAllEntriesCalls and zero TryGetEntryCalls at the L2 boundary.
    public virtual async ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        TryGetAllEntriesCalls++;
        var entries = await ((IFactoryCacheStore)Inner)
            .TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken)
            .ConfigureAwait(false);

        return Array.ConvertAll(entries, _ApplySeededMarkers);
    }

    private CacheStoreEntry<T> _ApplySeededMarkers<T>(CacheStoreEntry<T> entry)
    {
        if (!entry.Found || isOlderThanAny(SeededRemoveMarkers))
        {
            return CacheStoreEntry<T>.NotFound;
        }

        var tagMarkers = SeededTagMarkers
            .Where(marker => entry.Tags?.Contains(marker.Tag) is true)
            .Select(marker => marker.At);

        return isOlderThanAny(SeededClearMarkers.Concat(tagMarkers))
            ? entry with
            {
                LogicalExpiresAt = DateTime.UnixEpoch,
                SlidingExpiration = null,
            }
            : entry;

        bool isOlderThanAny(IEnumerable<DateTimeOffset> markers)
        {
            return markers.Any(at => CacheTagInvalidation.IsInvalidated(entry.CreatedAt, at.UtcDateTime));
        }
    }

    public virtual ValueTask<bool> SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        return ((IFactoryCacheStore)Inner).SetEntryAsync(key, in entry, cancellationToken);
    }

    public virtual ValueTask TryRearmSlidingAsync(
        string key,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        return ((IFactoryCacheStore)Inner).TryRearmSlidingAsync(
            key,
            slidingExpiration,
            physicalExpiresAt,
            now,
            cancellationToken
        );
    }

    public virtual ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetOrAddAsync(key, factory, options, cancellationToken);
    }

    public virtual ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetOrAddAsync(key, factory, options, cancellationToken);
    }

    public virtual ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.UpsertAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<bool> UpsertEntryAsync<T>(
        string key,
        T? value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.UpsertEntryAsync(key, value, options, cancellationToken);
    }

    public virtual ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.UpsertAllAsync(value, expiration, cancellationToken);
    }

    public virtual ValueTask<bool> TryInsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.TryInsertAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.TryInsertAllAsync(value, expiration, cancellationToken);
    }

    public virtual ValueTask<bool> TryReplaceAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.TryReplaceAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);
    }

    public virtual ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.IncrementAsync(key, amount, expiration, cancellationToken);
    }

    public virtual ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.IncrementAsync(key, amount, expiration, cancellationToken);
    }

    public virtual ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetIfHigherAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetIfHigherAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetIfLowerAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetIfLowerAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<long> SetAddAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetAddAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetAllAsync<T>(cacheKeys, cancellationToken);
    }

    public virtual async ValueTask<CacheValueWithExpiration<T>> GetWithExpirationAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        var value = await Inner.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);

        if (!value.HasValue)
        {
            return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, null);
        }

        var expiration = await Inner.GetExpirationAsync(key, cancellationToken).ConfigureAwait(false);
        return new CacheValueWithExpiration<T>(value, expiration);
    }

    public virtual async ValueTask<IDictionary<string, CacheValueWithExpiration<T>>> GetAllWithExpirationAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        var values = await Inner.GetAllAsync<T>(cacheKeys, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, CacheValueWithExpiration<T>>(values.Count, StringComparer.Ordinal);

        foreach (var (key, value) in values)
        {
            if (!value.HasValue)
            {
                continue;
            }

            var expiration = await Inner.GetExpirationAsync(key, cancellationToken).ConfigureAwait(false);
            result[key] = new CacheValueWithExpiration<T>(value, expiration);
        }

        return result;
    }

    public virtual ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetByPrefixAsync<T>(prefix, cancellationToken);
    }

    public virtual ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetAllKeysByPrefixAsync(prefix, cancellationToken);
    }

    public virtual ValueTask<CacheValue<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        return Inner.GetAsync<T>(key, cancellationToken);
    }

    public virtual ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        return Inner.GetCountAsync(prefix, cancellationToken);
    }

    public virtual ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        return Inner.ExistsAsync(key, cancellationToken);
    }

    public virtual ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default)
    {
        return Inner.GetExpirationAsync(key, cancellationToken);
    }

    public virtual ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);
    }

    public virtual ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.GetAllSetMembersAsync<T>(key, cancellationToken);
    }

    public virtual ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        return Inner.RefreshAsync(key, cancellationToken);
    }

    public virtual ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        return Inner.RemoveAsync(key, cancellationToken);
    }

    public virtual ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        return Inner.ExpireAsync(key, cancellationToken);
    }

    public virtual ValueTask<bool> RemoveIfEqualAsync<T>(
        string key,
        T? expected,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.RemoveIfEqualAsync(key, expected, cancellationToken);
    }

    public virtual ValueTask<int> RemoveAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.RemoveAllAsync(cacheKeys, cancellationToken);
    }

    public virtual ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        return Inner.RemoveByPrefixAsync(prefix, cancellationToken);
    }

    public virtual ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        return Inner.RemoveByTagAsync(tag, cancellationToken);
    }

    public virtual ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        return Inner.ClearAsync(cancellationToken);
    }

    public virtual ValueTask<long> SetRemoveAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return Inner.SetRemoveAsync(key, value, expiration, cancellationToken);
    }

    public virtual ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        return Inner.FlushAsync(cancellationToken);
    }
}
