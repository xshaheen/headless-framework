// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// An L2 remote cache whose read, write, refresh, and marker-bump operations can be toggled to fail,
/// simulating transient outages for auto-recovery and resilience tests. Counts attempts so tests can assert
/// barrier/retry/replay behavior. Supports either owning a private <see cref="InMemoryCache"/> or wrapping a
/// shared backend so multiple hybrid nodes can fault independently against one store.
/// </summary>
internal sealed class TogglableRemoteCache : OwnedRemoteCacheAdapter
{
    public TogglableRemoteCache(InMemoryCache backend, bool ownsCache = false)
        : base(backend, ownsCache) { }

    public TogglableRemoteCache(TimeProvider timeProvider)
        : base(timeProvider, new InMemoryCacheOptions { CloneValues = true }) { }

    /// <summary>When true, entry sets, scalar upserts, and removes throw.</summary>
    public bool FailWrites { get; set; }

    /// <summary>When true, read operations throw.</summary>
    public bool FailReads { get; set; }

    /// <summary>When true, the Family-2 marker bumps (RemoveByTagAsync / ClearAsync / FlushAsync) throw.</summary>
    public bool FailMarkerBumps { get; set; }

    /// <summary>When true, sliding-refresh re-arms throw, simulating an L2 outage during a value-free Refresh.</summary>
    public bool FailRefresh { get; set; }

    /// <summary>Runs just before an operation throws, for example to cancel its caller.</summary>
    public Action? BeforeFailure { get; set; }

    public int ReadAttempts { get; private set; }

    public int SetEntryAttempts { get; private set; }

    public int UpsertAttempts { get; private set; }

    public int RemoveAttempts { get; private set; }

    public override async ValueTask<CacheStoreEntry<T>> TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.TryGetEntryAsync<T>(key, readOptions, cancellationToken);
    }

    public override async ValueTask<CacheStoreEntry<T>[]> TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions = default,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken);
    }

    private ValueTask _WaitReadGateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadAttempts++;

        if (FailReads)
        {
            throw _CreateFailure("L2 read failed");
        }

        return ValueTask.CompletedTask;
    }

    private InvalidOperationException _CreateFailure(string message)
    {
        BeforeFailure?.Invoke();

        return new InvalidOperationException(message);
    }

    // Shared throw-or-delegate gates for the toggleable write / marker-bump failure families. The flag is
    // evaluated synchronously before the delegate runs, matching the per-method ternaries these replace.
    private ValueTask<TResult> _GuardWrite<TResult>(Func<ValueTask<TResult>> operation)
    {
        return FailWrites ? throw _CreateFailure("L2 write failed") : operation();
    }

    private ValueTask _GuardMarkerBump(Func<ValueTask> operation)
    {
        return FailMarkerBumps ? throw _CreateFailure("L2 marker bump failed") : operation();
    }

    public override ValueTask<bool> SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        SetEntryAttempts++;

        // Stays a ternary: the `in` entry parameter cannot be captured by the _GuardWrite lambda.
        return FailWrites
            ? throw _CreateFailure("L2 write failed")
            : base.SetEntryAsync(key, in entry, cancellationToken);
    }

    public override ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        UpsertAttempts++;

        return _GuardWrite(() => base.UpsertAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.UpsertAllAsync(value, expiration, cancellationToken));
    }

    public override ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.TryInsertAllAsync(value, expiration, cancellationToken));
    }

    public override ValueTask<bool> TryInsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        return _GuardWrite(() => base.TryInsertAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<bool> TryReplaceAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        return _GuardWrite(() => base.TryReplaceAsync(key, value, expiration, cancellationToken));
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
        return _GuardWrite(() => base.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken));
    }

    public override ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.IncrementAsync(key, amount, expiration, cancellationToken));
    }

    public override ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.IncrementAsync(key, amount, expiration, cancellationToken));
    }

    public override ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetIfHigherAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetIfHigherAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetIfLowerAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetIfLowerAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask<long> SetAddAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetAddAsync(key, value, expiration, cancellationToken));
    }

    public override async ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllAsync<T>(cacheKeys, cancellationToken);
    }

    public override async ValueTask<CacheValueWithExpiration<T>> GetWithExpirationAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetWithExpirationAsync<T>(key, cancellationToken);
    }

    public override async ValueTask<IDictionary<string, CacheValueWithExpiration<T>>> GetAllWithExpirationAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllWithExpirationAsync<T>(cacheKeys, cancellationToken);
    }

    public override async ValueTask<CacheValue<T>> GetAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAsync<T>(key, cancellationToken);
    }

    public override async ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.ExistsAsync(key, cancellationToken);
    }

    public override async ValueTask<TimeSpan?> GetExpirationAsync(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetExpirationAsync(key, cancellationToken);
    }

    public override async ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);
    }

    public override async ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        await _WaitReadGateAsync(cancellationToken);

        return await base.GetAllSetMembersAsync<T>(key, cancellationToken);
    }

    public override async ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        await _WaitReadGateAsync(cancellationToken);

        if (FailRefresh)
        {
            throw _CreateFailure("L2 refresh failed");
        }

        await base.RefreshAsync(key, cancellationToken);
    }

    public override ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        RemoveAttempts++;

        return _GuardWrite(() => base.RemoveAsync(key, cancellationToken));
    }

    public override ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        RemoveAttempts++;

        return _GuardWrite(() => base.ExpireAsync(key, cancellationToken));
    }

    public override ValueTask<bool> RemoveIfEqualAsync<T>(
        string key,
        T? expected,
        CancellationToken cancellationToken = default
    )
        where T : default
    {
        return _GuardWrite(() => base.RemoveIfEqualAsync(key, expected, cancellationToken));
    }

    public override ValueTask<int> RemoveAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.RemoveAllAsync(cacheKeys, cancellationToken));
    }

    public override ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        return _GuardWrite(() => base.RemoveByPrefixAsync(prefix, cancellationToken));
    }

    public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        return _GuardMarkerBump(() => base.RemoveByTagAsync(tag, cancellationToken));
    }

    public override ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        return _GuardMarkerBump(() => base.ClearAsync(cancellationToken));
    }

    public override ValueTask<long> SetRemoveAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardWrite(() => base.SetRemoveAsync(key, value, expiration, cancellationToken));
    }

    public override ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        return _GuardMarkerBump(() => base.FlushAsync(cancellationToken));
    }

    public override ValueTask WriteTagMarkerAsync(
        string tag,
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardMarkerBump(() => base.WriteTagMarkerAsync(tag, invalidatedAt, cancellationToken));
    }

    public override ValueTask WriteClearMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardMarkerBump(() => base.WriteClearMarkerAsync(invalidatedAt, cancellationToken));
    }

    public override ValueTask WriteRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _GuardMarkerBump(() => base.WriteRemoveMarkerAsync(invalidatedAt, cancellationToken));
    }
}
