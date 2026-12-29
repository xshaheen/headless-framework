// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using Headless.Checks;
using Headless.Primitives.Internal;
using Headless.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nito.AsyncEx;

namespace Headless.Caching;

#pragma warning disable MA0106 // ConcurrentDictionary delegates intentionally capture mutation result state.

/// <summary>
/// Process-local in-memory cache implementing <see cref="IInMemoryCache"/> (the L1 tier), with capacity-capped
/// LRU eviction, background expiry maintenance, Family-2 logical tag/clear-generation invalidation, fail-safe
/// stale serving, and zero-copy buffer reads/writes via <see cref="IBufferCache"/>.
/// </summary>
/// <remarks>
/// Entry lifecycle: <see cref="ICache.ClearAsync"/> bumps a logical clear-generation marker in O(1) while
/// keeping physical bytes resident so a failing factory can still serve the stale value; <see cref="ICache.FlushAsync"/>
/// physically wipes every entry including fail-safe reserves. Background maintenance fires at
/// <see cref="InMemoryCacheOptions.MaintenanceInterval"/> to reap expired entries and enforce
/// <see cref="InMemoryCacheOptions.MaxItems"/> / <see cref="InMemoryCacheOptions.MaxMemorySize"/> via
/// approximate LRU eviction sampling. Under <see cref="InMemoryCacheCapacityPolicy.RejectNewEntries"/> it evicts nothing
/// live and refuses the write that finds no room instead. This class is <see cref="IDisposable"/>; dispose it (or rely on DI
/// disposal) to stop background maintenance.
/// </remarks>
public sealed class InMemoryCache
    : IInMemoryCache,
        IFactoryCacheStore,
        IStampedCacheStore,
        ISeedableTagMarkerCache,
        IHybridTagHistory,
        IBufferCache,
        IDisposable
{
    private CacheState _state = new();

    private CacheState CurrentState => Volatile.Read(ref _state);

    private readonly AsyncLock _lock = new();
    private readonly Lock _tagHistoryGate = new();
    private readonly Lock _lifecycleLock = new();
    private int _tagHistoryUsers;
    private IDurableTagMarkerReader? _durableTagMarkerReader;
    private bool _durableTagMarkerReaderConfigured;
    private readonly FactoryCacheCoordinator _coordinator;
    private readonly CacheEventsHub _events;
    private readonly string _cacheName;
    private readonly CancellationTokenSource _disposedCts = new();
    private readonly CancellationToken _disposedToken;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly string _keyPrefix;
    private readonly int? _maxItems;
    private readonly bool _shouldClone;
    private readonly long? _maxMemorySize;
    private readonly long? _maxEntrySize;
    private readonly Func<object?, long>? _sizeCalculator;
    private readonly bool _shouldThrowOnMaxEntrySizeExceeded;
    private readonly bool _shouldThrowOnSerializationError;
    private readonly long _maintenanceIntervalTicks;
    private readonly int _maxEvictionsPerCompaction;
    private readonly int _evictionSampleSize;

    // RejectNewEntries: refuse a write that needs room the cache does not have instead of evicting a live entry.
    private readonly bool _rejectsAtCapacity;

    // Last-access stamps are read only to pick a capacity-eviction victim, which happens only when a cap is set and
    // the policy evicts.
    private readonly bool _tracksAccess;
    private long _lastMaintenanceTicks;
    private int _maintenanceRunning;
    private TaskCompletionSource? _activeMaintenanceTcs;
    private int _isDisposed;
    private int _ctsDisposed;

    /// <summary>Gets the current memory size in bytes used by the cache.</summary>
    public long CurrentMemorySize => Interlocked.Read(ref CurrentState.CurrentMemorySize);

    /// <inheritdoc />
    public CacheEntryOptions? DefaultEntryOptions { get; }

    /// <inheritdoc />
    public ICacheEvents Events => _events;

    public InMemoryCache(
        TimeProvider timeProvider,
        InMemoryCacheOptions options,
        ILogger<InMemoryCache>? logger = null,
        ICacheFactoryLockProvider? factoryLockProvider = null,
        CacheInstrumentationConfig? instrumentation = null,
        CacheEventsConfig? eventsConfig = null
    )
    {
        _logger = logger ?? NullLogger<InMemoryCache>.Instance;
        _cacheName = string.IsNullOrEmpty(options.CacheName) ? CachingDiagnostics.DefaultCacheName : options.CacheName;
        _coordinator = new FactoryCacheCoordinator(
            timeProvider,
            _logger,
            factoryLockProvider,
            _cacheName,
            CachingMetrics.TierL1,
            instrumentation?.IncludeKeyInTraces ?? false,
            eventsConfig
        )
        {
            TrackFactoryPublication = _TrackTagHistoryUse,
        };
        _events = _coordinator.EventsHub;
        _disposedToken = _disposedCts.Token;
        _timeProvider = timeProvider;
        DefaultEntryOptions = options.DefaultEntryOptions;
        _keyPrefix = options.KeyPrefix ?? "";
        Argument.IsFalse(
            _keyPrefix.Contains('\0', StringComparison.Ordinal),
            "Cache key prefixes must not contain NUL ('\\0') bytes.",
            nameof(options)
        );
        _maxItems = options.MaxItems;
        _shouldClone = options.CloneValues;
        _maxMemorySize = options.MaxMemorySize;
        _maxEntrySize = options.MaxEntrySize;
        _sizeCalculator = options.SizeCalculator;
        _shouldThrowOnMaxEntrySizeExceeded = options.ShouldThrowOnMaxEntrySizeExceeded;
        _shouldThrowOnSerializationError = options.ShouldThrowOnSerializationError;
        _maintenanceIntervalTicks = options.MaintenanceInterval.Ticks;
        _maxEvictionsPerCompaction = options.MaxEvictionsPerCompaction;
        _evictionSampleSize = options.EvictionSampleSize;
        _rejectsAtCapacity = options.CapacityPolicy is InMemoryCacheCapacityPolicy.RejectNewEntries;
        _tracksAccess = !_rejectsAtCapacity && (_maxItems.HasValue || _maxMemorySize.HasValue);

        Argument.IsTrue(
            (!_maxMemorySize.HasValue && !_maxEntrySize.HasValue) || _sizeCalculator is not null,
            "SizeCalculator is required when MaxMemorySize or MaxEntrySize is set.",
            nameof(options)
        );
    }

    /// <inheritdoc />
    public async ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(factory);

        cancellationToken.ThrowIfCancellationRequested();

        return await _coordinator.GetOrAddAsync(this, key, factory, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(factory);

        cancellationToken.ThrowIfCancellationRequested();

        return await _coordinator.GetOrAddAsync(this, key, factory, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        // Only re-arm an entry a value-returning read would actually serve: skip entries that are expired,
        // logically expired, or tag/clear-invalidated. Read the clock once so expiry checks and re-arming agree.
        if (state.Entries.TryGetValue(key, out var existingEntry))
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            if (_IsServableAt(state, existingEntry, now))
            {
                _TryRearmSlidingEntry(state, key, existingEntry, now);
            }
        }

        return ValueTask.CompletedTask;
    }

    #region Update

    public ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var callerKey = key;
        key = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(CurrentState, key);
            return new ValueTask<bool>(result: false);
        }

        var state = CurrentState;
        // Single clock read reused for the expiry, the entry's last-access stamp, and maintenance scheduling —
        // the hot write path previously fetched the clock three times.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var expiresAt = expiration.HasValue
            ? _ExpiresAt(new DateTime(nowTicks, DateTimeKind.Utc), expiration.Value)
            : (DateTime?)null;
        var entrySize = _CalculateEntrySize(value);

        if (!_ValidateEntrySize(entrySize))
        {
            return new ValueTask<bool>(result: false);
        }

        var entry = new CacheEntry(
            value,
            expiresAt,
            _timeProvider,
            _shouldClone,
            _shouldThrowOnSerializationError,
            entrySize,
            createdAt: _DirectWriteCreatedAt(state, nowTicks),
            nowTicksOverride: nowTicks
        );

        // Invoke the write first (its synchronous portion commits the entry), then fire Set only when the write
        // actually committed. The zero/negative expiration path returns above without reaching this metric.
        var writeTask = _SetInternalAsync(key, entry, nowTicks: nowTicks);

        if (writeTask.IsCompletedSuccessfully)
        {
            if (writeTask.Result)
            {
                CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationUpsert, CachingMetrics.TierL1);
                _events.OnSet(callerKey);
            }

            return writeTask;
        }

        if (writeTask.IsFaulted)
        {
            return writeTask;
        }

        return _CompleteUpsertAsync(writeTask, callerKey);
    }

    private async ValueTask<bool> _CompleteUpsertAsync(ValueTask<bool> writeTask, string callerKey)
    {
        var committed = await writeTask.ConfigureAwait(false);

        if (committed)
        {
            CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationUpsert, CachingMetrics.TierL1);
            _events.OnSet(callerKey);
        }

        return committed;
    }

    private static DateTime _DirectWriteCreatedAt(CacheState state, long nowTicks)
    {
        var markerFloor = Math.Max(
            Volatile.Read(ref state.ClearGenerationTicks),
            Volatile.Read(ref state.FlushGenerationTicks)
        );

        return new DateTime(Math.Max(nowTicks, markerFloor), DateTimeKind.Utc);
    }

    /// <inheritdoc />
    public async ValueTask<bool> UpsertEntryAsync<T>(
        string key,
        T? value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var persisted = await this.UpsertEntryAsync(key, value, options, _timeProvider, cancellationToken)
            .ConfigureAwait(false);

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationUpsert, CachingMetrics.TierL1);

        // Set is reported only when an entry was actually retained — not an immediate-expiry eviction
        // (non-positive Duration) nor an oversized-entry rejection (MaxEntrySize with throw-on-exceed off).
        if (persisted && options.Duration > TimeSpan.Zero)
        {
            _events.OnSet(key);
        }

        return true;
    }

    public async ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        if (value.Count is 0)
        {
            return 0;
        }

        foreach (var k in value.Keys)
        {
            Argument.IsNotNullOrEmpty(k);
            _ = _GetKey(k);
        }

        if (expiration is { Ticks: <= 0 })
        {
            foreach (var k in value.Keys)
            {
                _RemoveExpiredKey(state, _GetKey(k));
            }

            return 0;
        }

        // Batch all inserts: read the clock once and schedule maintenance a single time after the loop, instead of N
        // clock reads and N maintenance checks.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var expiresAt = expiration.HasValue
            ? _ExpiresAt(new DateTime(nowTicks, DateTimeKind.Utc), expiration.Value)
            : (DateTime?)null;

        var count = 0;

        foreach (var (k, v) in value)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var prefixedKey = _GetKey(k);
            var entrySize = _CalculateEntrySize(v);

            if (!_ValidateEntrySize(entrySize))
            {
                continue;
            }

            var entry = new CacheEntry(
                v,
                expiresAt,
                _timeProvider,
                _shouldClone,
                _shouldThrowOnSerializationError,
                entrySize,
                createdAt: _DirectWriteCreatedAt(state, nowTicks),
                nowTicksOverride: nowTicks
            );

            if (entry.IsExpired)
            {
                _RemoveExpiredKey(state, prefixedKey);
                continue;
            }

            long sizeDelta = 0;
            var inserted = false;

            using (_EnterWriteGate(state))
            {
                state.Entries.AddOrUpdate(
                    prefixedKey,
                    _ =>
                    {
                        sizeDelta = entrySize;
                        inserted = true;
                        _EnsureCapacity(state, replacing: null, sizeDelta, nowTicks);
                        return entry;
                    },
                    (existingKey, existingEntry) =>
                    {
                        sizeDelta = entrySize - existingEntry.Size;
                        inserted = false;
                        _EnsureCapacity(state, replacing: existingKey, sizeDelta, nowTicks);
                        return entry;
                    }
                );

                // Accounted per item rather than after the loop, so a cancellation or a capacity refusal mid-batch
                // cannot drop the size or count of entries that were already committed.
                _AccountWrite(state, sizeDelta, inserted);
                _TrackUpdate(state, entry);
            }

            count++;
            _events.OnSet(k);
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);

        return count;
    }

    public ValueTask<bool> TryInsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        key = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(CurrentState, key);
            return new ValueTask<bool>(result: false);
        }

        var state = CurrentState;
        // Single clock read reused for the expiry, the entry's birth/last-access stamp, and maintenance
        // scheduling — mirrors UpsertAsync so the add-only write path fetches the clock once, not three times.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var expiresAt = expiration.HasValue
            ? _ExpiresAt(new DateTime(nowTicks, DateTimeKind.Utc), expiration.Value)
            : (DateTime?)null;
        var entrySize = _CalculateEntrySize(value);

        if (!_ValidateEntrySize(entrySize))
        {
            return new ValueTask<bool>(result: false);
        }

        var entry = new CacheEntry(
            value,
            expiresAt,
            _timeProvider,
            _shouldClone,
            _shouldThrowOnSerializationError,
            entrySize,
            createdAt: _DirectWriteCreatedAt(state, nowTicks),
            nowTicksOverride: nowTicks
        );

        return _SetInternalAsync(key, entry, addOnly: true, nowTicks: nowTicks);
    }

    public async ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        if (value.Count is 0)
        {
            return 0;
        }

        foreach (var k in value.Keys)
        {
            Argument.IsNotNullOrEmpty(k);
            _ = _GetKey(k);
        }

        // Batch all inserts: read the clock once and schedule maintenance once after the loop.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var now = new DateTime(nowTicks, DateTimeKind.Utc);
        var expiresAt = expiration.HasValue ? _ExpiresAt(now, expiration.Value) : (DateTime?)null;

        var count = 0;

        foreach (var (k, v) in value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Argument.IsNotNullOrEmpty(k);

            var prefixedKey = _GetKey(k);
            var entrySize = _CalculateEntrySize(v);

            if (!_ValidateEntrySize(entrySize))
            {
                continue;
            }

            var entry = new CacheEntry(
                v,
                expiresAt,
                _timeProvider,
                _shouldClone,
                _shouldThrowOnSerializationError,
                entrySize,
                createdAt: _DirectWriteCreatedAt(state, nowTicks),
                nowTicksOverride: nowTicks
            );

            if (entry.IsExpired)
            {
                _RemoveExpiredKey(state, prefixedKey);
                continue;
            }

            long sizeDelta = 0;
            var inserted = false;
            var wasUpdated = false;

            // AddOrUpdate retries by switching between the add and update factories when another writer wins the
            // race, so each factory resets every captured outcome.
            using (_EnterWriteGate(state))
            {
                state.Entries.AddOrUpdate(
                    prefixedKey,
                    _ =>
                    {
                        sizeDelta = entrySize;
                        inserted = true;
                        wasUpdated = true;
                        _EnsureCapacity(state, replacing: null, sizeDelta, nowTicks);
                        return entry;
                    },
                    (existingKey, existingEntry) =>
                    {
                        sizeDelta = 0;
                        inserted = false;
                        wasUpdated = false;

                        // Insert-if-absent agrees with reads: an entry that is logically expired or invalidated by a
                        // clear or tag marker is absent to every read, so it is overwritten rather than blocking the
                        // insert until its physical reserve ends.
                        if (!_IsServableAt(state, existingEntry, now))
                        {
                            sizeDelta = entrySize - existingEntry.Size;
                            wasUpdated = true;
                            _EnsureCapacity(state, replacing: existingKey, sizeDelta, nowTicks);
                            return entry;
                        }

                        return existingEntry;
                    }
                );

                _AccountWrite(state, sizeDelta, inserted);

                if (wasUpdated)
                {
                    _ObserveEntryLifetime(state, entry);
                    _TrackUpdate(state, entry);
                }
            }

            if (wasUpdated)
            {
                count++;
            }
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);

        return count;
    }

    public async ValueTask<bool> TryReplaceAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        var prefixedKey = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(state, prefixedKey);
            return false;
        }

        // Single clock read: createdAt (nowTicks) and expiresAt derive from the same instant so a direct write's
        // birth time can never land after its own expiry under an advancing clock.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var now = new DateTime(nowTicks, DateTimeKind.Utc);
        var expiresAt = expiration.HasValue ? _ExpiresAt(now, expiration.Value) : (DateTime?)null;
        var entrySize = _CalculateEntrySize(value);

        if (!_ValidateEntrySize(entrySize))
        {
            return false;
        }

        var wasReplaced = false;
        long sizeDelta = 0;
        CacheEntry? replacement = null;

        using (_EnterWriteGate(state))
        {
            // Use atomic TryUpdate to avoid TOCTOU race condition
            var committed = state.Entries.TryUpdate(prefixedKey, (existingKey, existingEntry) =>
            {
                wasReplaced = false;
                sizeDelta = 0;

                // An entry no read would serve (logically expired, or invalidated by a clear or tag marker) is
                // absent to the caller, so replacing it would revive a value every read already reports gone.
                if (!_IsServableAt(state, existingEntry, now))
                {
                    return existingEntry;
                }

                sizeDelta = entrySize - existingEntry.Size;
                wasReplaced = true;
                _EnsureCapacity(state, replacing: existingKey, sizeDelta, nowTicks);

                return replacement = new CacheEntry(
                    value,
                    logicalExpiresAt: expiresAt,
                    physicalExpiresAt: expiresAt,
                    slidingExpiration: null,
                    _timeProvider,
                    _shouldClone,
                    _shouldThrowOnSerializationError,
                    entrySize,
                    // Direct write stamps a fresh birth time floored to clear/flush markers so clock-ahead peer
                    // invalidations do not immediately hide this newer write.
                    createdAt: _DirectWriteCreatedAt(state, nowTicks),
                    nowTicksOverride: nowTicks
                );
            });

            // The factory also runs for an attempt that then loses the entry to a concurrent removal; nothing was
            // replaced then, so nothing is accounted.
            wasReplaced &= committed;

            if (wasReplaced)
            {
                _AccountWrite(state, sizeDelta, inserted: false);
                _TrackUpdate(state, replacement!);
            }
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);

        return wasReplaced;
    }

    public async ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(state, key);
            return false;
        }

        // Single clock read: createdAt (nowTicks) and expiresAt derive from the same instant so a direct write's
        // birth time can never land after its own expiry under an advancing clock.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var now = new DateTime(nowTicks, DateTimeKind.Utc);
        var expiresAt = expiration.HasValue ? _ExpiresAt(now, expiration.Value) : (DateTime?)null;
        var newSize = _CalculateEntrySize(value);

        if (!_ValidateEntrySize(newSize))
        {
            return false;
        }

        var wasExpectedValue = false;
        long sizeDelta = 0;
        CacheEntry? replacement = null;

        using (_EnterWriteGate(state))
        {
            var committed = state.Entries.TryUpdate(key, (existingKey, existingEntry) =>
            {
                wasExpectedValue = false;
                sizeDelta = 0;

                // No read sees the expected value on an entry that is logically expired or invalidated by a clear
                // or tag marker, so it must not match.
                if (!_IsServableAt(state, existingEntry, now))
                {
                    return existingEntry;
                }

                if (!_TryGetTypedValue<T>(existingEntry, out var currentValue))
                {
                    return existingEntry;
                }

                if (!_EqualsExpected(currentValue, expected))
                {
                    return existingEntry;
                }

                sizeDelta = newSize - existingEntry.Size;
                wasExpectedValue = true;
                _EnsureCapacity(state, replacing: existingKey, sizeDelta, nowTicks);

                return replacement = new CacheEntry(
                    value,
                    logicalExpiresAt: expiresAt,
                    physicalExpiresAt: expiresAt,
                    slidingExpiration: null,
                    _timeProvider,
                    _shouldClone,
                    _shouldThrowOnSerializationError,
                    newSize,
                    // Direct write stamps a fresh birth time floored to clear/flush markers so clock-ahead peer
                    // invalidations do not immediately hide this newer write.
                    createdAt: _DirectWriteCreatedAt(state, nowTicks),
                    nowTicksOverride: nowTicks
                );
            });

            // See TryReplaceAsync: an attempt that lost the entry to a concurrent removal replaced nothing.
            wasExpectedValue &= committed;

            if (wasExpectedValue)
            {
                _AccountWrite(state, sizeDelta, inserted: false);
                _TrackUpdate(state, replacement!);
            }
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);

        return wasExpectedValue;
    }

    public ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(amount), "The increment amount must be a finite number.", nameof(amount));

        return _RunNumericOpAsync(
            key,
            amount,
            expiration,
            static (current, input) =>
            {
                var total = current.HasValue ? current.Value + input : input;
                return new NumericOpResult<double>(Replace: true, NewValue: total, Result: total);
            },
            keepsExpirationWhenUnset: true,
            cancellationToken
        );
    }

    public ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _RunNumericOpAsync(
            key,
            amount,
            expiration,
            static (current, input) =>
            {
                var total = current.HasValue ? current.Value + input : input;
                return new NumericOpResult<long>(Replace: true, NewValue: total, Result: total);
            },
            keepsExpirationWhenUnset: true,
            cancellationToken
        );
    }

    public ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));

        return _RunNumericOpAsync(
            key,
            value,
            expiration,
            static (current, input) =>
                !current.HasValue ? new NumericOpResult<double>(Replace: true, NewValue: input, Result: input)
                : current.Value < input
                    ? new NumericOpResult<double>(Replace: true, NewValue: input, Result: input - current.Value)
                : new NumericOpResult<double>(Replace: false, NewValue: 0, Result: 0),
            keepsExpirationWhenUnset: false,
            cancellationToken
        );
    }

    public ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _RunNumericOpAsync(
            key,
            value,
            expiration,
            static (current, input) =>
                !current.HasValue ? new NumericOpResult<long>(Replace: true, NewValue: input, Result: input)
                : current.Value < input
                    ? new NumericOpResult<long>(Replace: true, NewValue: input, Result: input - current.Value)
                : new NumericOpResult<long>(Replace: false, NewValue: 0, Result: 0),
            keepsExpirationWhenUnset: false,
            cancellationToken
        );
    }

    public ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));

        return _RunNumericOpAsync(
            key,
            value,
            expiration,
            static (current, input) =>
                !current.HasValue ? new NumericOpResult<double>(Replace: true, NewValue: input, Result: input)
                : current.Value > input
                    ? new NumericOpResult<double>(Replace: true, NewValue: input, Result: current.Value - input)
                : new NumericOpResult<double>(Replace: false, NewValue: 0, Result: 0),
            keepsExpirationWhenUnset: false,
            cancellationToken
        );
    }

    public ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        return _RunNumericOpAsync(
            key,
            value,
            expiration,
            static (current, input) =>
                !current.HasValue ? new NumericOpResult<long>(Replace: true, NewValue: input, Result: input)
                : current.Value > input
                    ? new NumericOpResult<long>(Replace: true, NewValue: input, Result: current.Value - input)
                : new NumericOpResult<long>(Replace: false, NewValue: 0, Result: 0),
            keepsExpirationWhenUnset: false,
            cancellationToken
        );
    }

    // Shared numeric mutation pipeline for the double/long Increment / SetIfHigher / SetIfLower overloads: it owns
    // validation, zero-expiration eviction, the AddOrUpdate, size/expiry bookkeeping, and maintenance scheduling.
    // Each overload supplies only the `apply` delegate describing, against the current value, whether to replace,
    // the value to store, and the value to return (the new total for Increment, the delta for SetIfHigher/Lower).
    // keepsExpirationWhenUnset mirrors the Redis command each op maps to: INCRBY keeps the key's TTL, so a null
    // expiration leaves a live counter's expiry as it was; the SetIfHigher/Lower scripts write with a plain SET, which
    // clears the TTL, so a null expiration stores the replacement without one.
    private async ValueTask<TNumeric> _RunNumericOpAsync<TNumeric>(
        string key,
        TNumeric inputValue,
        TimeSpan? expiration,
        Func<TNumeric?, TNumeric, NumericOpResult<TNumeric>> apply,
        bool keepsExpirationWhenUnset,
        CancellationToken cancellationToken
    )
        where TNumeric : struct
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(state, key);
            return default;
        }

        // Single clock read reused for the expiry, the stale-baseline check below, and the new entry's
        // birth/last-access stamp — mirrors the other write paths, which fetch the clock once per call.
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var now = new DateTime(nowTicks, DateTimeKind.Utc);
        var expiresAt = expiration.HasValue ? _ExpiresAt(now, expiration.Value) : (DateTime?)null;

        TNumeric result = default;

        using (_EnterWriteGate(state))
        {
            while (true)
            {
                if (!state.Entries.TryGetValue(key, out var existingEntry))
                {
                    var size = _CalculateEntrySize(inputValue);

                    if (!_ValidateEntrySize(size))
                    {
                        return default;
                    }

                    _EnsureCapacity(state, replacing: null, size, nowTicks);
                    var fresh = _CreateCounterOrSetEntry(state, source: null, inputValue, expiresAt, size, nowTicks);

                    if (state.Entries.TryAdd(key, fresh))
                    {
                        _AccountWrite(state, size, inserted: true);
                        _TrackUpdate(state, fresh);
                        result = inputValue;
                        break;
                    }

                    continue;
                }

                // An entry no read would serve is a MISS, not a baseline: it is expired, or a clear or tag marker
                // invalidated it. It stays resident, because eviction here is lazy (a value read, or a maintenance
                // sweep that only runs off cache activity) and a marker deletes nothing, so reading it would revive
                // the old count and a rate-limit window would never reset. Redis, the cross-provider reference,
                // also restarts a counter from absent once it expired or was cleared.
                if (!_IsServableAt(state, existingEntry, now))
                {
                    var size = _CalculateEntrySize(inputValue);

                    if (!_ValidateEntrySize(size))
                    {
                        return default;
                    }

                    var delta = size - existingEntry.Size;
                    _EnsureCapacity(state, replacing: key, delta, nowTicks);
                    var fresh = _CreateCounterOrSetEntry(state, source: null, inputValue, expiresAt, size, nowTicks);

                    if (state.Entries.TryUpdate(key, fresh, existingEntry))
                    {
                        _AccountWrite(state, delta, inserted: false);
                        _TrackUpdate(state, fresh);
                        result = inputValue;
                        break;
                    }

                    continue;
                }

                TNumeric? currentValue = null;

                try
                {
                    currentValue = existingEntry.GetValue<TNumeric?>(_tracksAccess);
                }
                catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
                {
                    // Type conversion failed - treat as if no current value
                }

                var op = apply(currentValue, inputValue);

                if (!op.Replace)
                {
                    // No-op (e.g. SetIfHigher/Lower when the value is not higher/lower): leave the entry — including
                    // its TTL — untouched, matching Redis, which issues no pexpire on the no-replace path.
                    result = op.Result;
                    break;
                }

                var computedSize = _CalculateEntrySize(op.NewValue);

                if (!_ValidateEntrySize(computedSize))
                {
                    return default;
                }

                var sizeDelta = computedSize - existingEntry.Size;
                _EnsureCapacity(state, replacing: key, sizeDelta, nowTicks);

                var updated = _CreateCounterOrSetEntry(
                    state,
                    existingEntry,
                    op.NewValue,
                    expiration is null && keepsExpirationWhenUnset ? existingEntry.PhysicalExpiresAt : expiresAt,
                    computedSize,
                    nowTicks
                );

                if (state.Entries.TryUpdate(key, updated, existingEntry))
                {
                    _AccountWrite(state, sizeDelta, inserted: false);
                    _TrackUpdate(state, updated);
                    result = op.Result;
                    break;
                }
            }
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);

        return result;
    }

    // The entry a counter or set mutation stores. One that changes a live entry (source) keeps the birth time of that
    // entry because it still holds its data: a clear that lands while the mutation runs hides the result too, and a
    // mutation that read its clock before a clear does not hide an entry written after that clear. One that starts from
    // nothing is born no earlier than the newest clear, whose timestamp can be ahead of this mutation's clock. An older
    // birth would hide the new value, and every later mutation would start over again.
    private CacheEntry _CreateCounterOrSetEntry(
        CacheState state,
        CacheEntry? source,
        object value,
        DateTime? expiresAt,
        long size,
        long nowTicks,
        bool isSet = false
    )
    {
        var createdAt = source is null ? _DirectWriteCreatedAt(state, nowTicks) : source.CreatedAt;

        return new CacheEntry(
            value,
            logicalExpiresAt: expiresAt,
            physicalExpiresAt: expiresAt,
            slidingExpiration: null,
            _timeProvider,
            shouldClone: !isSet && _shouldClone,
            _shouldThrowOnSerializationError,
            size,
            createdAt: createdAt,
            nowTicksOverride: nowTicks
        );
    }

    // Outcome of a numeric mutation: whether to replace the stored value, the value to store when replacing, and
    // the value the public overload returns.
    private readonly record struct NumericOpResult<TNumeric>(bool Replace, TNumeric NewValue, TNumeric Result)
        where TNumeric : struct;

    public async ValueTask<long> SetAddAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await SetRemoveAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        key = _GetKey(key);

        var state = CurrentState;
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var expiresAt = expiration.HasValue ? _ExpiresAt(utcNow, expiration.Value) : (DateTime?)null;

        long result;

        if (typeof(T) == typeof(string))
        {
            var newItems = new Dictionary<string, DateTime?>(StringComparer.Ordinal);

            foreach (var v in value)
            {
                if (v is not null)
                {
                    newItems[(string)(object)v] = expiresAt;
                }
            }

            result = _SetAddItems(state, key, newItems, expiresAt, StringComparer.Ordinal, utcNow);
        }
        else
        {
            var cloneMembers = _shouldClone && CacheEntry.TypeRequiresCloning(typeof(T));
            var newItems = new Dictionary<object, DateTime?>();

            foreach (var v in value)
            {
                if (v is null)
                {
                    continue;
                }

                var storedMember = cloneMembers ? CacheEntry.DeepClone(v, _shouldThrowOnSerializationError) : v;

                if (storedMember is not null)
                {
                    newItems[storedMember] = expiresAt;
                }
            }

            result = _SetAddItems(state, key, newItems, expiresAt, comparer: null, utcNow);
        }

        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(utcNow.Ticks);

        return result;
    }

    // Shared set-add path for both the string (ordinal) and object (default-comparer) member dictionaries.
    // The caller picks TKey + comparer at the typeof(T) dispatch; everything below — merge, expiry recomputation,
    // size bookkeeping, expiry tracking — is identical across both backings.
    private long _SetAddItems<TKey>(
        CacheState state,
        string key,
        Dictionary<TKey, DateTime?> newItems,
        DateTime? expiresAt,
        IEqualityComparer<TKey>? comparer,
        DateTime utcNow
    )
        where TKey : notnull
    {
        if (newItems.Count is 0)
        {
            return 0;
        }

        var entrySize = _CalculateEntrySize(newItems);

        using (_EnterWriteGate(state))
        {
            while (true)
            {
                if (!state.Entries.TryGetValue(key, out var existingEntry))
                {
                    if (!_ValidateEntrySize(entrySize))
                    {
                        return 0;
                    }

                    _EnsureCapacity(state, replacing: null, entrySize, utcNow.Ticks);
                    var fresh = _CreateCounterOrSetEntry(
                        state,
                        source: null,
                        newItems,
                        expiresAt,
                        entrySize,
                        utcNow.Ticks,
                        isSet: true
                    );

                    if (state.Entries.TryAdd(key, fresh))
                    {
                        _AccountWrite(state, entrySize, inserted: true);
                        _TrackUpdate(state, fresh);
                        return newItems.Count;
                    }

                    continue;
                }

                // An entry no read would serve (expired, or invalidated by a clear or tag marker) is a MISS:
                // replace it outright instead of merging into it, which would bring its members back, or
                // type-checking it, which would throw when the old value was not a set at all. Redis also starts a
                // fresh set once the old one expired or was cleared.
                if (!_IsServableAt(state, existingEntry, utcNow))
                {
                    if (!_ValidateEntrySize(entrySize))
                    {
                        return 0;
                    }

                    var delta = entrySize - existingEntry.Size;
                    _EnsureCapacity(state, replacing: key, delta, utcNow.Ticks);
                    var fresh = _CreateCounterOrSetEntry(
                        state,
                        source: null,
                        newItems,
                        expiresAt,
                        entrySize,
                        utcNow.Ticks,
                        isSet: true
                    );

                    if (state.Entries.TryUpdate(key, fresh, existingEntry))
                    {
                        _AccountWrite(state, delta, inserted: false);
                        _TrackUpdate(state, fresh);
                        return newItems.Count;
                    }

                    continue;
                }

                if (existingEntry.PeekValue() is not IDictionary<TKey, DateTime?> dictionary)
                {
                    throw new InvalidOperationException(
                        $"Unable to add value for key: {key}. Cache value does not contain a set"
                    );
                }

                var updatedDict = new Dictionary<TKey, DateTime?>(dictionary, comparer);
                _PruneExpiredSetMembers(updatedDict, utcNow);

                long addedCount = 0;

                foreach (var kvp in newItems)
                {
                    // A member already live in the (post-expiry-prune) set is not newly added; an absent or
                    // expired-and-pruned member is. Mirrors Redis ZADD new-member counting.
                    if (!updatedDict.ContainsKey(kvp.Key))
                    {
                        addedCount++;
                    }

                    updatedDict[kvp.Key] = kvp.Value;
                }

                // Recompute the outer entry expiry from the post-update dictionary so shortening an existing member's
                // TTL (including replacing an infinite TTL with a finite one) shortens the outer entry too.
                var newExpiresAt = _GetMaxSetExpiration(updatedDict);
                var newSize = _CalculateEntrySize(updatedDict);

                if (!_ValidateEntrySize(newSize))
                {
                    return 0;
                }

                var sizeDelta = newSize - existingEntry.Size;
                _EnsureCapacity(state, replacing: key, sizeDelta, utcNow.Ticks);

                var updated = _CreateCounterOrSetEntry(
                    state,
                    existingEntry,
                    updatedDict,
                    newExpiresAt,
                    newSize,
                    utcNow.Ticks,
                    isSet: true
                );

                if (state.Entries.TryUpdate(key, updated, existingEntry))
                {
                    _AccountWrite(state, sizeDelta, inserted: false);
                    _TrackUpdate(state, updated);
                    return addedCount;
                }
            }
        }
    }

    #endregion

    #region Get

    public ValueTask<CacheValue<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var result = _GetCore<T>(key);

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGet,
            result.HasValue ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL1
        );

        if (result.HasValue)
        {
            _events.OnHit(key, isStale: false);
        }
        else
        {
            _events.OnMiss(key);
        }

        return new ValueTask<CacheValue<T>>(result);
    }

    public ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var distinctKeys = new List<string>();

        foreach (var key in cacheKeys.Distinct(StringComparer.Ordinal))
        {
            Argument.IsNotNullOrEmpty(key);
            _ = _GetKey(key);
            distinctKeys.Add(key);
        }

        var map = new Dictionary<string, CacheValue<T>>(distinctKeys.Count, StringComparer.Ordinal);
        long hits = 0;
        long misses = 0;

        foreach (var key in distinctKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var value = _GetCore<T>(key, rearmSliding: false);
            map[key] = value;

            if (value.HasValue)
            {
                hits++;
                _events.OnHit(key, isStale: false);
            }
            else
            {
                misses++;
                _events.OnMiss(key);
            }
        }

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGetAll,
            CachingMetrics.OutcomeHit,
            CachingMetrics.TierL1,
            hits
        );

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGetAll,
            CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL1,
            misses
        );

        return new ValueTask<IDictionary<string, CacheValue<T>>>(map);
    }

    // Shared, uninstrumented read core for direct reads (expiry, logical expiry, Family-2 tag/clear
    // invalidation, and optional single-key sliding re-arm). Single-key GetAsync re-arms sliding expiration;
    // bulk reads (GetAllAsync, GetByPrefixAsync) pass rearmSliding: false to stay O(1) read-only across providers.
    private CacheValue<T> _GetCore<T>(string key, bool rearmSliding = true)
    {
        var state = CurrentState;

        key = _GetKey(key);

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            return CacheValue<T>.NoValue;
        }

        // Fetch the clock once for the whole hit path (expiry, logical expiry, sliding re-arm) instead of three
        // virtual TimeProvider dispatches. Misses above never reach here, so a miss still pays zero clock reads.
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (existingEntry.IsExpiredAt(now))
        {
            _TryRemoveExpiredEntry(state, key, existingEntry);
            return CacheValue<T>.NoValue;
        }

        if (existingEntry.IsLogicallyExpiredAt(now))
        {
            if (existingEntry.SlidingExpiration.HasValue)
            {
                _TryRemoveExpiredEntry(state, key, existingEntry);
            }

            return CacheValue<T>.NoValue;
        }

        // Logical tag/clear invalidation: a direct read of a tag-invalidated entry is a miss. The physically
        // present reserve is left in place so the coordinator's TryGetEntryAsync can still serve it stale.
        if (_IsTagInvalidated(state, existingEntry))
        {
            return CacheValue<T>.NoValue;
        }

        try
        {
            var value = existingEntry.GetValue<T>(_tracksAccess);

            if (rearmSliding)
            {
                _TryRearmSlidingEntry(state, key, existingEntry, now);
            }

            return new CacheValue<T>(value, hasValue: true);
        }
        catch (Exception ex) when (!_shouldThrowOnSerializationError)
        {
            _logger.LogDeserializationError(ex, string.GetHashCode(key, StringComparison.Ordinal));
            return CacheValue<T>.NoValue;
        }
    }

    public ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var keys = _GetKeys(prefix);
        var map = new Dictionary<string, CacheValue<T>>(StringComparer.Ordinal);
        long hits = 0;

        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var value = _GetCore<T>(key, rearmSliding: false);

            if (value.HasValue)
            {
                map[key] = value;
                hits++;
                _events.OnHit(key, isStale: false);
            }
        }

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGetAll,
            CachingMetrics.OutcomeHit,
            CachingMetrics.TierL1,
            hits
        );

        return new ValueTask<IDictionary<string, CacheValue<T>>>(map);
    }

    public ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<IReadOnlyList<string>>(_GetKeys(prefix));
    }

    public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        var callerKey = key;
        key = _GetKey(key);
        bool exists;

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            exists = false;
        }
        else
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            exists =
                !existingEntry.IsExpiredAt(now)
                && !existingEntry.IsLogicallyExpiredAt(now)
                && !_IsTagInvalidated(state, existingEntry);
        }

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationExists,
            exists ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL1
        );

        if (exists)
        {
            _events.OnHit(callerKey, isStale: false);
        }
        else
        {
            _events.OnMiss(callerKey);
        }

        return new ValueTask<bool>(exists);
    }

    /// <summary>
    /// Returns the count of physically-live entries (those not yet physically evicted) whose keys begin with
    /// <paramref name="prefix"/>; pass an empty string to count all entries. Mirroring
    /// <see cref="GetAllKeysByPrefixAsync"/>, this counts entries that are logically expired or tag-invalidated but
    /// still physically retained (for example fail-safe reserves); value reads (<see cref="GetAsync{T}"/>) treat
    /// those as misses. The result is therefore an upper bound on the logically-valid entry count.
    /// </summary>
    /// <remarks>
    /// When <paramref name="prefix"/> is non-empty this method performs an O(N) full scan of all live entries
    /// (N = current item count). Do not call it on hot request paths; reserve it for admin, monitoring, or
    /// diagnostic use.
    /// </remarks>
    public ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        if (string.IsNullOrEmpty(prefix))
        {
            return new ValueTask<long>(state.Entries.LongCount(i => !i.Value.IsExpired));
        }

        prefix = _GetKey(prefix);
        var count = state.Entries.LongCount(x =>
            x.Key.StartsWith(prefix, StringComparison.Ordinal) && !x.Value.IsExpired
        );

        return new ValueTask<long>(count);
    }

    public ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            return new ValueTask<TimeSpan?>((TimeSpan?)null);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (
            existingEntry.IsExpiredAt(now)
            || existingEntry.IsLogicallyExpiredAt(now)
            || _IsTagInvalidated(state, existingEntry)
        )
        {
            return new ValueTask<TimeSpan?>((TimeSpan?)null);
        }

        if (!existingEntry.LogicalExpiresAt.HasValue || existingEntry.LogicalExpiresAt.Value == DateTime.MaxValue)
        {
            return new ValueTask<TimeSpan?>((TimeSpan?)null);
        }

        return new ValueTask<TimeSpan?>(existingEntry.LogicalExpiresAt.Value.Subtract(now));
    }

    public ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(pageIndex);
        Argument.IsPositive(pageSize);
        cancellationToken.ThrowIfCancellationRequested();

        return _GetSetMembersAsync<T>(key, skip: (pageIndex - 1L) * pageSize, take: pageSize, cancellationToken);
    }

    public ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        return _GetSetMembersAsync<T>(key, skip: 0, take: int.MaxValue, cancellationToken);
    }

    private async ValueTask<CacheValue<ICollection<T>>> _GetSetMembersAsync<T>(
        string key,
        long skip,
        int take,
        CancellationToken cancellationToken
    )
    {
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        if (typeof(T) == typeof(string))
        {
            var dictionaryCacheValue = await GetAsync<IDictionary<string, DateTime?>>(key, cancellationToken)
                .ConfigureAwait(false);

            return _GetSetItems<string, T>(dictionaryCacheValue, skip, take, utcNow);
        }

        {
            var dictionaryCacheValue = await GetAsync<IDictionary<object, DateTime?>>(key, cancellationToken)
                .ConfigureAwait(false);

            return _GetSetItems<object, T>(dictionaryCacheValue, skip, take, utcNow);
        }
    }

    // Shared set-read projection for both the string- and object-keyed member dictionaries (the cast
    // (T)(object)kvp.Key handles both backings). A live member is one whose expiry is null or strictly after now
    // (Redis Exclude.Start parity: a member expiring exactly at now is excluded). It streams one pass, skipping the
    // first `skip` live members and taking up to `take`, instead of materializing the full set and then paging it.
    // Any empty result reads as CacheValue.NoValue (Value:null): an absent key, a set whose live members are all
    // expired, and a page past the last live member all read as a miss, matching Redis. HasValue reflects whether
    // the requested page has members, not whether the key exists.
    private CacheValue<ICollection<T>> _GetSetItems<TKey, T>(
        CacheValue<IDictionary<TKey, DateTime?>> dictionaryCacheValue,
        long skip,
        int take,
        DateTime utcNow
    )
        where TKey : notnull
    {
        if (!dictionaryCacheValue.HasValue)
        {
            return CacheValue<ICollection<T>>.NoValue;
        }

        var dictionary = dictionaryCacheValue.Value!;
        var cloneMembers = _shouldClone && CacheEntry.TypeRequiresCloning(typeof(T));
        var skipped = 0L;
        // The full read passes int.MaxValue, so size the buffer from the set rather than from the page bound.
        var page = new List<T>(Math.Min(take, dictionary.Count));

        foreach (var kvp in dictionary)
        {
            if (kvp.Value is not null && kvp.Value <= utcNow)
            {
                continue;
            }

            if (skipped < skip)
            {
                skipped++;
                continue;
            }

            var member = cloneMembers
                ? (T)CacheEntry.DeepClone(kvp.Key, _shouldThrowOnSerializationError)!
                : (T)(object)kvp.Key;
            page.Add(member);

            if (page.Count >= take)
            {
                break;
            }
        }

        return page.Count is 0
            ? CacheValue<ICollection<T>>.NoValue
            : new CacheValue<ICollection<T>>(page, hasValue: true);
    }

    /// <summary>
    /// Zero-intermediate-copy buffer read. Mirrors <see cref="GetAsync{T}"/> exactly (expiry, sliding logical
    /// expiry, Family-2 tag/clear invalidation, single-key sliding re-arm), but writes the stored payload bytes
    /// straight into <paramref name="destination"/> instead of deserializing them — so the generic path's
    /// intermediate <c>byte[]</c> conversion is skipped. The output-cache named instance stores values as
    /// <c>byte[]</c> (raw-bytes serializer), so the stored array's bytes are written directly; for a pure
    /// in-memory cache the floor is one copy (stored array -> caller buffer).
    /// </summary>
    public ValueTask<bool> TryGetToAsync(
        string key,
        IBufferWriter<byte> destination,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            return new ValueTask<bool>(result: false);
        }

        // Single clock read for the whole hit path; misses above pay none. Mirrors GetAsync.
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (existingEntry.IsExpiredAt(now))
        {
            _TryRemoveExpiredEntry(state, key, existingEntry);
            return new ValueTask<bool>(result: false);
        }

        if (existingEntry.IsLogicallyExpiredAt(now))
        {
            if (existingEntry.SlidingExpiration.HasValue)
            {
                _TryRemoveExpiredEntry(state, key, existingEntry);
            }

            return new ValueTask<bool>(result: false);
        }

        // Logical tag/clear invalidation: a direct read of a tag-invalidated entry is a miss. The physically
        // present reserve is left in place so the coordinator's TryGetEntryAsync can still serve it stale.
        if (_IsTagInvalidated(state, existingEntry))
        {
            return new ValueTask<bool>(result: false);
        }

        try
        {
            var value = existingEntry.GetValue<byte[]>(_tracksAccess);
            _TryRearmSlidingEntry(state, key, existingEntry, now);

            // Parity with the byte[] fallback (CacheValue<byte[]>.Value is null -> false): a null-sentinel hit
            // reads as a miss for the buffer path. Nothing is written.
            if (value is null)
            {
                return new ValueTask<bool>(result: false);
            }

            // The single copy: stored array -> caller-provided buffer.
            destination.Write(value);
            return new ValueTask<bool>(result: true);
        }
        catch (Exception ex) when (!_shouldThrowOnSerializationError)
        {
            _logger.LogDeserializationError(ex, string.GetHashCode(key, StringComparison.Ordinal));
            return new ValueTask<bool>(result: false);
        }
    }

    /// <summary>
    /// Zero-intermediate-copy buffer write. Mirrors <see cref="UpsertEntryAsync{T}"/> + the stamping in
    /// <c>FactoryCacheStoreExtensions.UpsertEntryAsync</c>: validates options, computes the fresh-write stamps once
    /// via <see cref="CacheEntryStamps.Compute"/>, then stores the payload bytes with identical stamping
    /// (CreatedAt, expiry, tags, sliding) to the generic upsert so Family-2 tag invalidation and fail-safe still
    /// work. The sequence is materialized into a stable owned <c>byte[]</c> synchronously before any await — the
    /// cache retains it — so callers may hand in pooled buffers valid only for the duration of the call.
    /// </summary>
    public async ValueTask UpsertRawAsync(
        string key,
        ReadOnlySequence<byte> value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // Materialize a stable owned copy synchronously, before any stamping/await: the cache retains this array,
        // so it must not alias a caller-pooled buffer that is recycled after the call returns.
        var bytes = value.ToArray();

        // Validate then stamp, matching the UpsertEntryAsync extension exactly: Compute does the stamp math but
        // does NOT validate, so ValidateOptions (which also validates Tags) runs first at this single choke point.
        CacheEntryStamps.ValidateOptions(options);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var stamps = CacheEntryStamps.Compute(options, now);

        var entry = new CacheStoreEntryWrite<byte[]>
        {
            Value = bytes,
            IsNull = false,
            LogicalExpiresAt = stamps.LogicalExpiresAt,
            PhysicalExpiresAt = stamps.PhysicalExpiresAt,
            SlidingExpiration = options.SlidingExpiration,
            EagerRefreshAt = stamps.EagerRefreshAt,
            // Stamp the birth time so a prior tag/clear marker does not logically invalidate this fresh write
            // (Family-2 version-pinning compares CreatedAt against the newest applicable marker).
            CreatedAt = stamps.CreatedAt,
            Tags = options.Tags,
            SkipMemoryCacheWrite = options.SkipMemoryCacheWrite,
            SkipDistributedCacheWrite = options.SkipDistributedCacheWrite,
        };

        await _SetEntryCoreWithResultAsync(key, entry).ConfigureAwait(false);
    }

    #endregion

    #region Remove

    public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        var callerKey = key;
        key = _GetKey(key);

        if (!_TryRemoveEntry(state, key, out var entry))
        {
            return new ValueTask<bool>(result: false);
        }

        if (entry.ShouldRemoveAt(_timeProvider.GetUtcNow().UtcDateTime.Ticks))
        {
            _OnExpiredEntryRemoved(key);
            return new ValueTask<bool>(result: false);
        }

        CachingMetrics.RecordEviction(_cacheName, CachingMetrics.EvictRemoved, CachingMetrics.TierL1);
        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemove, CachingMetrics.TierL1);
        _events.OnEviction(callerKey, CacheEvictionReason.Removed);
        _events.OnRemove(callerKey);
        return new ValueTask<bool>(result: true);
    }

    public ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            return new ValueTask<bool>(result: false);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (existingEntry.ShouldRemoveAt(now.Ticks))
        {
            _TryRemoveExpiredEntry(state, key, existingEntry);
            return new ValueTask<bool>(result: false);
        }

        // An entry already logically expired or invalidated by a tag/clear marker is not live: report false and
        // leave its fail-safe reserve and active ThrottledUntil untouched, matching RedisCache.
        if (existingEntry.IsLogicallyExpiredAt(now) || _IsTagInvalidated(state, existingEntry))
        {
            return new ValueTask<bool>(result: false);
        }

        // Reserve-preservation fork. Physical > Logical is overloaded: it is produced both by a fail-safe write
        // (FailSafeMaxDuration extends physical) and by a sliding entry whose absolute Duration cap exceeds its
        // idle window. Only the former is a fail-safe parachute worth keeping — sliding × fail-safe is mutually
        // exclusive, so a sliding entry's surplus physical span is just its cap, not a reserve, and must collapse.
        var hasFailSafeReserve =
            existingEntry.SlidingExpiration is null && existingEntry.PhysicalExpiresAt > existingEntry.LogicalExpiresAt;

        if (hasFailSafeReserve)
        {
            // Logically expire in place: normal reads miss, but the physical reserve survives so a later
            // GetOrAddAsync whose factory fails (fail-safe) can still serve the stale value. Optimistic single
            // swap, matching _TryRearmSlidingEntry's fire-and-forget posture: a lost race means a concurrent
            // writer already produced a newer state, which satisfies the caller's intent to expire what they saw.
            var expiredEntry = existingEntry.WithLogicalExpiration(now);

            if (state.Entries.TryUpdate(key, expiredEntry, existingEntry))
            {
                _TrackUpdate(state, expiredEntry);
            }

            return new ValueTask<bool>(result: true);
        }

        // No reserve to preserve: removing avoids manufacturing a phantom reserve that headless's per-call
        // fail-safe model could later resurrect. Mirror RemoveAsync's size bookkeeping.
        _TryRemoveEntry(state, key, existingEntry);

        return new ValueTask<bool>(result: true);
    }

    public async ValueTask<bool> RemoveIfEqualAsync<T>(
        string key,
        T? expected,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        var callerKey = key;
        key = _GetKey(key);
        var wasRemoved = false;
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        while (state.Entries.TryGetValue(key, out var existingEntry))
        {
            // A physically-expired entry that has not been reaped yet is a MISS: reap it and report no removal.
            // Comparing against the stale value would let the CAS succeed on a value no read would serve, whereas
            // Redis (the cross-provider reference) evaluates its CAS script on a key it has already dropped.
            if (existingEntry.IsExpiredAt(now))
            {
                _TryRemoveExpiredEntry(state, key, existingEntry);
                break;
            }

            // A logically expired or clear/tag-invalidated entry reads as absent; its fail-safe reserve stays.
            if (!_IsServableAt(state, existingEntry, now))
            {
                break;
            }

            if (!_TryGetTypedValue<T>(existingEntry, out var currentValue) || !_EqualsExpected(currentValue, expected))
            {
                break;
            }

            if (_TryRemoveEntry(state, key, existingEntry))
            {
                wasRemoved = true;
                break;
            }
        }

        await _StartMaintenanceAsync().ConfigureAwait(false);

        if (wasRemoved)
        {
            _events.OnRemove(callerKey);
        }

        return wasRemoved;
    }

    public ValueTask<int> RemoveAllAsync(IEnumerable<string> cacheKeys, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var prefixedKeys = new List<string>();

        foreach (var key in cacheKeys.Distinct(StringComparer.Ordinal))
        {
            Argument.IsNotNullOrEmpty(key);
            prefixedKeys.Add(_GetKey(key));
        }

        var state = CurrentState;
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var removed = 0;

        foreach (var prefixedKey in prefixedKeys)
        {
            if (_TryRemoveEntry(state, prefixedKey, out var entry))
            {
                if (entry.ShouldRemoveAt(nowTicks))
                {
                    _OnExpiredEntryRemoved(prefixedKey);
                }
                else
                {
                    removed++;
                }
            }
        }

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemove, CachingMetrics.TierL1, removed);
        _events.OnRemoveAll(removed);

        return new ValueTask<int>(removed);
    }

    public ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var callerPrefix = prefix;
        prefix = _GetKey(prefix);
        var removed = 0;

        foreach (var (key, _) in state.Entries)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (_TryRemoveEntry(state, key, out var entry))
                {
                    if (entry.ShouldRemoveAt(nowTicks))
                    {
                        _OnExpiredEntryRemoved(key);
                    }
                    else
                    {
                        removed++;
                    }
                }
            }
        }

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemoveByPrefix, CachingMetrics.TierL1, removed);
        _events.OnRemoveByPrefix(callerPrefix, removed);

        return new ValueTask<int>(removed);
    }

    /// <inheritdoc />
    public ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(tag);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var retainMarker = true;

        lock (_tagHistoryGate)
        {
            var state = CurrentState;
            if (!state.HasSeededTagHistory && _tagHistoryUsers == 0 && state.MaxObservedEntryLifetimeTicks == 0)
            {
                // No tagged entry has been published and no producer can publish an older snapshot.
                // Remember only the timestamp needed to reject backdated manual writes.
                _DiscardIdleTagHistory(state);
                state.DiscardedTagHistoryBeforeTicks = Math.Max(state.DiscardedTagHistoryBeforeTicks, now.Ticks);
                retainMarker = false;
            }
            else
            {
                _RaiseTagMarker(state, tag, now);
            }
        }

        if (retainMarker)
        {
            _ScheduleMaintenance(now.Ticks);
        }

        // Member count is not cheaply known (no enumeration by design), so record a single logical remove-by-tag
        // write rather than trying to count affected entries.
        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemoveByTag, CachingMetrics.TierL1);
        _events.OnRemoveByTag(tag);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        // O(1) logical clear: bump the global clear-generation marker. Entries born before it read as misses and
        // demote to fail-safe reserves; physical reserves are preserved (unlike FlushAsync's physical wipe).
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;

        // Monotone bump only (never move the generation backwards under a racing clock or concurrent caller).
        long current;
        do
        {
            current = Interlocked.Read(ref state.ClearGenerationTicks);
            if (nowTicks <= current)
            {
                break;
            }
        } while (Interlocked.CompareExchange(ref state.ClearGenerationTicks, nowTicks, current) != current);

        _InvalidateServableHint(state);

        _events.OnClear();

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void SeedTagMarker(string tag, DateTimeOffset invalidatedAt)
    {
        Argument.IsNotNullOrEmpty(tag);

        // Raise-only seed from a backplane notification: apply the originator's timestamp, NOT this node's local
        // clock, so a receiver whose clock lags the origin still records a marker newer than the invalidated
        // entries' CreatedAt (the cross-node clock-skew trap). Never lower a marker we already know to be newer.
        lock (_tagHistoryGate)
        {
            // A peer can still promote an older frame until L2 durably observes this tag. Each seed
            // is pinned separately, so a pending marker cannot prevent unrelated history from pruning.
            var state = CurrentState;
            state.HasSeededTagHistory = true;
            _RaiseTagMarker(state, tag, invalidatedAt.UtcDateTime, awaitingDurability: true);
        }

        _ScheduleMaintenance(_timeProvider.GetUtcNow().UtcDateTime.Ticks);
    }

    /// <inheritdoc />
    public void SeedClearMarker(DateTimeOffset invalidatedAt)
    {
        var state = CurrentState;

        // Raise-only CAS using the originator's timestamp (see SeedTagMarker). Never move the generation backwards.
        var ticks = invalidatedAt.UtcDateTime.Ticks;

        long current;
        do
        {
            current = Interlocked.Read(ref state.ClearGenerationTicks);
            if (ticks <= current)
            {
                break;
            }
        } while (Interlocked.CompareExchange(ref state.ClearGenerationTicks, ticks, current) != current);

        _InvalidateServableHint(state);
    }

    /// <inheritdoc />
    public void SeedRemoveMarker(DateTimeOffset invalidatedAt)
    {
        // No-op by design: the remove-generation marker is a distributed-tier (logical FlushAsync) concept. This
        // in-process cache's FlushAsync wipes physically and a FlushAll backplane broadcast wipes the receiver's L1
        // the same way, so there is no local logical remove marker to seed.
    }

    // The in-process cache has no separate durable store: its marker dictionaries ARE the store, so the durable
    // Write* writes collapse to the raise-only local Seed* bumps. WriteRemoveMarkerAsync stays a no-op (FlushAsync
    // wipes physically). These exist for ISeedableTagMarkerCache compliance; in a hybrid this cache is L1, not L2.

    /// <inheritdoc />
    public ValueTask WriteTagMarkerAsync(
        string tag,
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        SeedTagMarker(tag, invalidatedAt);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask WriteClearMarkerAsync(DateTimeOffset invalidatedAt, CancellationToken cancellationToken = default)
    {
        SeedClearMarker(invalidatedAt);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask WriteRemoveMarkerAsync(DateTimeOffset invalidatedAt, CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }

    private static void _RaiseTagMarker(CacheState state, string tag, DateTime at, bool awaitingDurability = false)
    {
        if (state.TagMarkers.TryGetValue(tag, out var existing) && existing.InvalidatedAt >= at)
        {
            return;
        }

        state.TagMarkers[tag] = new TagMarker(at, awaitingDurability || existing.AwaitingDurability);
        state.NewestTagMarkerTicks = Math.Max(state.NewestTagMarkerTicks, at.Ticks);
        _InvalidateServableHint(state);
    }

    private static DateTime? _NewestMarkerFor(CacheState state, CacheEntry entry)
    {
        var newestTicks = CacheTagInvalidation.FloorMarkerTicks(
            Volatile.Read(ref state.ClearGenerationTicks),
            entry.TagTimestampResolutionTicks
        );

        if (entry.Tags is { Count: > 0 } tags)
        {
            foreach (var tag in tags)
            {
                if (state.TagMarkers.TryGetValue(tag, out var marker))
                {
                    var markerTicks = CacheTagInvalidation.FloorMarkerTicks(
                        marker.InvalidatedAt.Ticks,
                        entry.TagTimestampResolutionTicks
                    );
                    newestTicks = Math.Max(newestTicks, markerTicks);
                }
            }
        }

        return newestTicks == 0 ? null : new DateTime(newestTicks, DateTimeKind.Utc);
    }

    private static bool _IsFlushed(CacheState state, DateTime? createdAt, long tagTimestampResolutionTicks)
    {
        var flushTicks = CacheTagInvalidation.FloorMarkerTicks(
            Volatile.Read(ref state.FlushGenerationTicks),
            tagTimestampResolutionTicks
        );

        return flushTicks != 0
            && CacheTagInvalidation.IsInvalidated(createdAt, new DateTime(flushTicks, DateTimeKind.Utc));
    }

    private static bool _IsFlushed(CacheState state, CacheEntry entry) =>
        _IsFlushed(state, entry.CreatedAt, entry.TagTimestampResolutionTicks);

    /// <summary>Returns whether <paramref name="entry"/> is logically invalidated by a tag or clear marker.</summary>
    private static bool _IsTagInvalidated(CacheState state, CacheEntry entry)
    {
        return CacheTagInvalidation.IsInvalidated(entry.CreatedAt, _NewestMarkerFor(state, entry));
    }

    /// <summary>
    /// Returns whether a value read at <paramref name="now"/> would serve <paramref name="entry"/>: physically and
    /// logically live and not invalidated by a tag or clear marker. Conditional writes and counter and set mutations
    /// decide presence with it so they agree with reads.
    /// </summary>
    private static bool _IsServableAt(CacheState state, CacheEntry entry, DateTime now)
    {
        return !entry.IsExpiredAt(now) && !entry.IsLogicallyExpiredAt(now) && !_IsTagInvalidated(state, entry);
    }

    public ValueTask<long> SetRemoveAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        // Zero is allowed (not just positive) so SetAddAsync's expire-immediately branch can delegate here; the
        // expiration is not applied by removal.
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        key = _GetKey(key);
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        if (typeof(T) == typeof(string))
        {
            var stringsToRemove = value.Where(v => v is not null).Select(v => (string)(object)v!).ToList();
            return new ValueTask<long>(_SetRemoveItems(key, stringsToRemove, StringComparer.Ordinal, utcNow));
        }

        var valuesToRemove = value.Where(v => v is not null).Cast<object>().ToList();
        return new ValueTask<long>(_SetRemoveItems(key, valuesToRemove, comparer: null, utcNow));
    }

    // Shared set-remove path for both the string (ordinal, case-sensitive) and object (default-comparer) member
    // dictionaries. The caller picks TKey + comparer at the typeof(T) dispatch; the copy-remove-recompute body is
    // identical across both backings.
    private long _SetRemoveItems<TKey>(
        string key,
        List<TKey> valuesToRemove,
        IEqualityComparer<TKey>? comparer,
        DateTime utcNow
    )
        where TKey : notnull
    {
        var state = CurrentState;

        if (valuesToRemove.Count is 0)
        {
            return 0L;
        }

        long removed = 0;
        long sizeDelta = 0;
        CacheEntry? replacement = null;

        // No capacity check: removing members only shrinks the entry.
        using (_EnterWriteGate(state))
        {
            var committed = state.Entries.TryUpdate(key, (_, existingEntry) =>
            {
                // The factory runs again when another writer changed the entry meanwhile, so drop what the discarded
                // attempt captured.
                replacement = null;
                removed = 0;
                sizeDelta = 0;

                // An entry no read would serve (expired, or invalidated by a clear or tag marker) is a MISS: nothing is
                // removed and the reported count stays 0, as on Redis. Storing its other members again would bring
                // them back.
                if (!_IsServableAt(state, existingEntry, utcNow))
                {
                    return existingEntry;
                }

                if (existingEntry.PeekValue() is not IDictionary<TKey, DateTime?> { Count: > 0 } dictionary)
                {
                    return existingEntry;
                }

                var updatedDict = new Dictionary<TKey, DateTime?>(dictionary, comparer);

                // Prune expired members before removing requested members so removing an already-expired member
                // reports 0 (matching Redis ZREMRANGEBYSCORE-then-ZREM).
                _PruneExpiredSetMembers(updatedDict, utcNow);

                foreach (var v in valuesToRemove)
                {
                    if (updatedDict.Remove(v))
                    {
                        removed++;
                    }
                }

                var newExpiresAt = _GetMaxSetExpiration(updatedDict);
                var newSize = _CalculateEntrySize(updatedDict);
                sizeDelta = newSize - existingEntry.Size;

                return replacement = _CreateCounterOrSetEntry(
                    state,
                    existingEntry,
                    updatedDict,
                    newExpiresAt,
                    newSize,
                    utcNow.Ticks,
                    isSet: true
                );
            });

            // The factory also runs for an attempt that then loses the entry to a concurrent removal, which removed the
            // members itself.
            if (!committed)
            {
                return 0L;
            }

            _AccountWrite(state, sizeDelta, inserted: false);

            // Dropping the longest-lived member can bring the entry's expiry forward.
            if (replacement is not null)
            {
                _TrackUpdate(state, replacement);
            }
        }

        return removed;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Carry a monotone flush barrier onto the new state so an in-flight factory started before the flush cannot
        // commit stale pre-flush data into the fresh cache. Preserve any newer clear generation as well.
        return _FlushCore(_timeProvider.GetUtcNow().UtcDateTime.Ticks);
    }

    private ValueTask _FlushCore(long? flushBarrierTicks)
    {
        CacheState state;

        while (true)
        {
            var previous = Volatile.Read(ref _state);
            var previousFlush = Volatile.Read(ref previous.FlushGenerationTicks);
            var previousClear = Volatile.Read(ref previous.ClearGenerationTicks);
            var flushTicks = flushBarrierTicks.HasValue
                ? Math.Max(previousFlush, flushBarrierTicks.Value)
                : previousFlush;
            var clearTicks = Math.Max(previousClear, flushTicks);
            var next = new CacheState(flushTicks, clearTicks);

            if (Interlocked.CompareExchange(ref _state, next, previous) == previous)
            {
                state = previous;
                break;
            }
        }

        // Count the wiped entries only when a metrics listener is attached (Count is O(n)).
        if (CachingMetrics.EvictionsEnabled)
        {
            CachingMetrics.RecordEviction(
                _cacheName,
                CachingMetrics.EvictFlushed,
                CachingMetrics.TierL1,
                state.Entries.Count
            );
        }

        // Per-key eviction events are opt-in: enumerate the keyspace only when Eviction has a subscriber, so the
        // common flush stays O(1) (gate on the specific event, not the hub). OnFlush always fires below.
        if (_events.HasEvictionSubscribers)
        {
            foreach (var kvp in state.Entries)
            {
                _events.OnEviction(_CallerKey(kvp.Key), CacheEvictionReason.Flushed);
            }
        }

        _events.OnFlush();

        return ValueTask.CompletedTask;
    }

    #endregion

    #region Helpers

    public void Dispose()
    {
        TaskCompletionSource? activeMaintenance;

        lock (_lifecycleLock)
        {
            if (_isDisposed != 0)
            {
                return;
            }

            _isDisposed = 1;
            activeMaintenance = _activeMaintenanceTcs;
        }

        Interlocked.Exchange(ref _state, new CacheState());
        _coordinator.Dispose();

        try
        {
            _disposedCts.Cancel();
        }
        finally
        {
            if (activeMaintenance is null || activeMaintenance.Task.IsCompleted)
            {
                _DisposeCtsOnce();
            }
            else
            {
                _ = activeMaintenance.Task.ContinueWith(
                    static (_, state) => ((InMemoryCache)state!)._DisposeCtsOnce(),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
        }
    }

    private void _DisposeCtsOnce()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            _disposedCts.Dispose();
        }
    }

    // Single-tier (L1 only): the per-tier readOptions have no meaning here and are ignored.
    ValueTask<CacheStoreEntry<T>> IFactoryCacheStore.TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        if (!state.Entries.TryGetValue(key, out var existingEntry))
        {
            return new ValueTask<CacheStoreEntry<T>>(CacheStoreEntry<T>.NotFound);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (existingEntry.ShouldRemoveAt(now.Ticks))
        {
            _TryRemoveExpiredEntry(state, key, existingEntry);
            return new ValueTask<CacheStoreEntry<T>>(CacheStoreEntry<T>.NotFound);
        }

        T? value;

        try
        {
            value = existingEntry.GetValue<T>(_tracksAccess);
        }
        catch (Exception ex) when (!_shouldThrowOnSerializationError)
        {
            _logger.LogDeserializationError(ex, string.GetHashCode(key, StringComparison.Ordinal));
            return new ValueTask<CacheStoreEntry<T>>(CacheStoreEntry<T>.NotFound);
        }

        // Logical tag/clear invalidation: demote the entry to logically-expired-but-physically-present so the
        // coordinator re-runs the factory but can still serve this reserve stale when the factory fails. Clamp
        // LogicalExpiresAt to now (and drop sliding so it is not re-armed/treated fresh) while keeping the
        // physical reserve intact. ThrottledUntil is returned as stored: the coordinator, not this read, decides
        // whether an open fail-safe throttle window holds back the factory, so direct readers of this primitive
        // (the hybrid cache's L2 read) still see the entry as expired.
        var logicalExpiresAt = existingEntry.LogicalExpiresAt;
        var slidingExpiration = existingEntry.SlidingExpiration;

        if (_IsTagInvalidated(state, existingEntry))
        {
            logicalExpiresAt = logicalExpiresAt < now ? logicalExpiresAt : now;
            slidingExpiration = null;
        }

        return new ValueTask<CacheStoreEntry<T>>(
            new CacheStoreEntry<T>(
                Found: true,
                IsNull: value is null,
                Value: value,
                LogicalExpiresAt: logicalExpiresAt,
                PhysicalExpiresAt: existingEntry.PhysicalExpiresAt,
                SlidingExpiration: slidingExpiration
            )
            {
                EagerRefreshAt = existingEntry.EagerRefreshAt,
                ETag = existingEntry.ETag,
                LastModifiedAt = existingEntry.LastModifiedAt,
                CreatedAt = existingEntry.CreatedAt,
                TagTimestampResolutionTicks = existingEntry.TagTimestampResolutionTicks,
                ThrottledUntil = existingEntry.ThrottledUntil,
                Tags = existingEntry.Tags,
                ConcurrencyStamp = existingEntry.ConcurrencyStamp,
            }
        );
    }

    // Single-tier (L1 only): the per-tier readOptions have no meaning here and are ignored.
    async ValueTask<CacheStoreEntry<T>[]> IFactoryCacheStore.TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        // In-memory resolution is a per-key dictionary lookup against process-local marker dictionaries — there are
        // no network round-trips to batch, so per-key resolution already satisfies the O(1)-marker contract (the
        // markers ARE the in-process dictionaries). Position-aligned with the input keys, one entry per key; the
        // single-key path completes synchronously so each await returns without a real suspension.
        var self = (IFactoryCacheStore)this;
        var result = new CacheStoreEntry<T>[keys.Count];

        for (var i = 0; i < keys.Count; i++)
        {
            result[i] = await self.TryGetEntryAsync<T>(keys[i], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }

    // Non-async forwarder: `in` parameters are not allowed on async methods, so copy the descriptor by value.
    ValueTask<bool> IFactoryCacheStore.SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
        where T : default
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        return _SetEntryCoreWithResultAsync(key, entry);
    }

    ValueTask<(bool Committed, string? ConcurrencyStamp)> IStampedCacheStore.SetEntryWithStampAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
        where T : default
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        return _SetEntryCoreWithStampAsync(key, entry);
    }

    async ValueTask<(
        bool Committed,
        string? ConcurrencyStamp,
        DateTime? PhysicalExpiresAt,
        DateTime? CreatedAt
    )> IStampedCacheStore.UpsertWithStampAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken
    )
        where T : default
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var callerKey = key;
        key = _GetKey(key);

        if (expiration is { Ticks: <= 0 })
        {
            _RemoveExpiredKey(CurrentState, key);
            return (false, null, null, null);
        }

        var state = CurrentState;
        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var expiresAt = expiration.HasValue
            ? _ExpiresAt(new DateTime(nowTicks, DateTimeKind.Utc), expiration.Value)
            : (DateTime?)null;
        var entrySize = _CalculateEntrySize(value);

        if (!_ValidateEntrySize(entrySize))
        {
            return (false, null, null, null);
        }

        var entry = new CacheEntry(
            value,
            expiresAt,
            _timeProvider,
            _shouldClone,
            _shouldThrowOnSerializationError,
            entrySize,
            createdAt: _DirectWriteCreatedAt(state, nowTicks),
            nowTicksOverride: nowTicks
        );

        var committed = await _SetInternalAsync(key, entry, nowTicks: nowTicks).ConfigureAwait(false);

        if (!committed)
        {
            return (false, null, null, null);
        }

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationUpsert, CachingMetrics.TierL1);
        _events.OnSet(callerKey);

        return (true, entry.ConcurrencyStamp, entry.PhysicalExpiresAt, entry.CreatedAt);
    }

    ValueTask<bool> IStampedCacheStore.RemoveIfStampMatchesAsync(
        string key,
        string expectedConcurrencyStamp,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNullOrEmpty(expectedConcurrencyStamp);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;
        key = _GetKey(key);

        return new ValueTask<bool>(
            state.Entries.TryGetValue(key, out var existingEntry)
                && string.Equals(existingEntry.ConcurrencyStamp, expectedConcurrencyStamp, StringComparison.Ordinal)
                && _TryRemoveEntry(state, key, existingEntry)
        );
    }

    private async ValueTask<bool> _SetEntryCoreWithResultAsync<T>(string key, CacheStoreEntryWrite<T> entry)
    {
        var (committed, _) = await _SetEntryCoreWithStampAsync(key, entry).ConfigureAwait(false);
        return committed;
    }

    private async ValueTask<(bool Committed, string? ConcurrencyStamp)> _SetEntryCoreWithStampAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry
    )
    {
        var tagged = entry.Tags is { Count: > 0 };
        if (tagged && !_TryBeginTaggedWrite(entry))
        {
            return (false, null);
        }

        try
        {
            key = _GetKey(key);

            // Already expired on write (e.g. a non-positive Duration from a past BCL absolute expiration): evict
            // immediately and report success, mirroring RedisCache._SetEntryCoreAsync — honoring the CAS guard when
            // an expected stamp is supplied so a stale-stamp write does not delete a newer entry.
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var expiresIn = (entry.SlidingExpiration is null ? entry.PhysicalExpiresAt : entry.LogicalExpiresAt) - now;

            if (expiresIn <= TimeSpan.Zero)
            {
                var state = CurrentState;

                if (_IsFlushed(state, entry.CreatedAt, entry.TagTimestampResolutionTicks))
                {
                    return (false, null);
                }

                if (entry.ExpectedConcurrencyStamp is not { } expiredExpectedStamp)
                {
                    _RemoveExpiredKey(state, key);
                    return (true, null);
                }

                var evicted =
                    state.Entries.TryGetValue(key, out var existingEntry)
                    && string.Equals(existingEntry.ConcurrencyStamp, expiredExpectedStamp, StringComparison.Ordinal)
                    && _TryRemoveExpiredEntry(state, key, existingEntry);

                return (evicted, null);
            }

            var entrySize = _CalculateEntrySize(entry.Value);

            if (!_ValidateEntrySize(entrySize))
            {
                return (false, null);
            }

            var cacheEntry = new CacheEntry(
                entry.IsNull ? default : entry.Value,
                entry.LogicalExpiresAt,
                entry.PhysicalExpiresAt,
                entry.SlidingExpiration,
                _timeProvider,
                _shouldClone,
                _shouldThrowOnSerializationError,
                entrySize,
                tags: entry.Tags,
                eagerRefreshAt: entry.EagerRefreshAt,
                etag: entry.ETag,
                lastModifiedAt: entry.LastModifiedAt,
                createdAt: entry.CreatedAt,
                throttledUntil: entry.ThrottledUntil,
                tagTimestampResolutionTicks: entry.TagTimestampResolutionTicks
            );

            var committed = entry.ExpectedConcurrencyStamp is { } expectedStamp
                ? await _SetInternalIfStampMatchesAsync(key, cacheEntry, expectedStamp, now.Ticks).ConfigureAwait(false)
                : await _SetInternalAsync(key, cacheEntry).ConfigureAwait(false);

            return committed ? (true, cacheEntry.ConcurrencyStamp) : (false, null);
        }
        finally
        {
            if (tagged)
            {
                _TrackTagHistoryUse(starting: false);
            }
        }
    }

    private bool _TryBeginTaggedWrite<T>(CacheStoreEntryWrite<T> entry)
    {
        lock (_tagHistoryGate)
        {
            var state = CurrentState;
            if (
                !state.HasSeededTagHistory
                && !entry.IsFactoryWrite
                && (entry.CreatedAt?.Ticks ?? 0) < state.DiscardedTagHistoryBeforeTicks
            )
            {
                return false;
            }

            _tagHistoryUsers++;
            return true;
        }
    }

    private void _TrackTagHistoryUse(bool starting)
    {
        lock (_tagHistoryGate)
        {
            _tagHistoryUsers += starting ? 1 : -1;

            if (!starting && _tagHistoryUsers == 0)
            {
                var state = CurrentState;
                if (!state.HasSeededTagHistory && state.MaxObservedEntryLifetimeTicks == 0)
                {
                    _DiscardIdleTagHistory(state);
                }
            }
        }
    }

    void IHybridTagHistory.TrackPublication(bool starting) => _TrackTagHistoryUse(starting);

    ValueTask IHybridTagHistory.FlushLocalEntriesAsync(
        DateTimeOffset? flushBarrier,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        return _FlushCore(flushBarrier?.UtcTicks);
    }

    void IHybridTagHistory.SetDurableMarkerReader(IDurableTagMarkerReader? reader)
    {
        lock (_tagHistoryGate)
        {
            // Proof from one L2 says nothing about older entries on a different L2 sharing this L1.
            if (!_durableTagMarkerReaderConfigured)
            {
                _durableTagMarkerReader = reader;
                _durableTagMarkerReaderConfigured = true;
            }
            else if (!ReferenceEquals(_durableTagMarkerReader, reader))
            {
                _durableTagMarkerReader = null;
            }
        }
    }

    ValueTask IFactoryCacheStore.TryRearmSlidingAsync(
        string key,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var state = CurrentState;

        key = _GetKey(key);

        // The live entry carries the authoritative sliding/physical/logical metadata, so re-arm against it
        // directly. _TryRearmSlidingEntry applies the same throttle + value-equality TryUpdate the direct
        // GetAsync path uses; the slidingExpiration/physicalExpiresAt parameters are needed only by stores
        // (Redis) whose metadata is not co-located with the value.
        if (state.Entries.TryGetValue(key, out var existingEntry))
        {
            _TryRearmSlidingEntry(state, key, existingEntry, now);
        }

        return ValueTask.CompletedTask;
    }

    private void _ThrowIfDisposed()
    {
        Ensure.NotDisposed(Volatile.Read(ref _isDisposed) != 0, this);
    }

    // Lower the soonest-expiry hints if this write expires before any currently-tracked entry. Lock-free CAS on
    // the hot write path; no key is recorded because LRU access ticks already live on the entry
    // (CacheEntry.LastAccessTicks) and eviction samples the live dictionary directly.
    private void _TrackUpdate(CacheState state, CacheEntry entry)
    {
        _LowerHint(ref state.NextExpiryTicks, entry.TrackedExpiresAt);

        if (!_rejectsAtCapacity)
        {
            return;
        }

        // A write that started before a clear or tag marker commits an entry that is dead on arrival. A scan may have
        // consumed the marker's own signal by now, so raise it again or the entry holds its slot until it expires.
        if (_IsTagInvalidated(state, entry))
        {
            _InvalidateServableHint(state);
            return;
        }

        _LowerHint(ref state.NextUnservableTicks, entry.LogicalExpiresAt);
        _LowerHint(ref state.NextUnservableTicks, entry.PhysicalExpiresAt);
    }

    // Call after publishing a tag or clear marker: any entry may have just stopped being servable, so the next write
    // that needs room must scan. Published first, so a scan already running either sees the marker or leaves this hint.
    private static void _InvalidateServableHint(CacheState state)
    {
        Interlocked.Exchange(ref state.NextUnservableTicks, 0);
    }

    private static void _LowerHint(ref long hint, DateTime? expiresAt)
    {
        if (!expiresAt.HasValue)
        {
            return;
        }

        var ticks = expiresAt.Value.Ticks;
        long current;

        while ((current = Volatile.Read(ref hint)) > ticks)
        {
            if (Interlocked.CompareExchange(ref hint, ticks, current) == current)
            {
                break;
            }
        }
    }

    private static void _ObserveEntryLifetime(CacheState state, CacheEntry entry)
    {
        if (entry.Tags is not { Count: > 0 })
        {
            return;
        }

        // Marker pruning uses this upper bound. Zero is reserved for an empty tag store, and an entry with an
        // unknown birth or physical deadline must keep any markers it could still depend on.
        var lifetimeTicks =
            entry.PhysicalExpiresAt is { } physicalExpiresAt && entry.CreatedAt is { } createdAt
                ? Math.Max(1, physicalExpiresAt.Ticks - createdAt.Ticks)
                : long.MaxValue;
        state.MaxObservedEntryLifetimeTicks.InterlockedRaiseTo(lifetimeTicks);
    }

    // Bound the authoritative Family-2 tag-marker store (#546). SAFETY INVARIANT: dropping a marker (T,M) makes tag
    // T read as "never invalidated", which is safe ONLY once every entry M could invalidate is physically gone. A
    // tagged-T entry affected by (T,M) was born before M (CacheTagInvalidation requires marker > CreatedAt) and
    // cannot outlive the observed lifetime bound, so it is guaranteed gone once now >= M + maxObservedEntryLifetime,
    // i.e. M <= now - maxObservedEntryLifetime. Active publications may still introduce a longer lifetime,
    // so recheck the bound under the same lock as tagged-write admission before each removal.
    private async ValueTask _PruneStaleTagMarkersAsync(CacheState state, long nowTicks)
    {
        IDurableTagMarkerReader? reader;
        lock (_tagHistoryGate)
        {
            if (_tagHistoryUsers != 0)
            {
                return;
            }

            if (!state.HasSeededTagHistory && state.MaxObservedEntryLifetimeTicks == 0)
            {
                _DiscardIdleTagHistory(state);
                return;
            }

            reader = _durableTagMarkerReader;
        }

        List<KeyValuePair<string, TagMarker>>? pending = null;
        foreach (var pair in state.TagMarkers)
        {
            lock (_tagHistoryGate)
            {
                if (_tagHistoryUsers != 0)
                {
                    return;
                }

                if (!_CanPruneMarker(state, pair.Value, nowTicks))
                {
                    continue;
                }

                if (!pair.Value.AwaitingDurability)
                {
                    _PruneMarker(state, pair);
                }
                else if (reader is not null)
                {
                    (pending ??= []).Add(pair);
                }
            }
        }

        if (reader is null || pending is null)
        {
            return;
        }

        var durableMarkers = await reader
            .ReadDurableTagMarkersAsync(pending.ConvertAll(static pair => pair.Key), _disposedToken)
            .ConfigureAwait(false);

        lock (_tagHistoryGate)
        {
            if (_tagHistoryUsers != 0 || !ReferenceEquals(_durableTagMarkerReader, reader))
            {
                return;
            }

            foreach (var pair in pending)
            {
                if (
                    durableMarkers.TryGetValue(pair.Key, out var durableMarker)
                    // The precise marker still covers resident local values until their retention elapses.
                    // Once that is true, L2 only needs to cover what its own frame timestamps can distinguish.
                    && durableMarker.Ticks
                        >= CacheTagInvalidation.FloorMarkerTicks(
                            pair.Value.InvalidatedAt.Ticks,
                            reader.TagTimestampResolutionTicks
                        )
                    && _CanPruneMarker(state, pair.Value, nowTicks)
                )
                {
                    _PruneMarker(state, pair);
                }
            }
        }
    }

    private static bool _CanPruneMarker(CacheState state, TagMarker marker, long nowTicks) =>
        marker.InvalidatedAt.Ticks <= nowTicks - state.MaxObservedEntryLifetimeTicks;

    private static void _PruneMarker(CacheState state, KeyValuePair<string, TagMarker> pair)
    {
        if (state.TagMarkers.TryRemove(pair) && !state.HasSeededTagHistory)
        {
            state.DiscardedTagHistoryBeforeTicks = Math.Max(
                state.DiscardedTagHistoryBeforeTicks,
                pair.Value.InvalidatedAt.Ticks
            );
        }
    }

    private static void _DiscardIdleTagHistory(CacheState state)
    {
        if (!state.TagMarkers.IsEmpty)
        {
            state.TagMarkers = new ConcurrentDictionary<string, TagMarker>(StringComparer.Ordinal);
            state.DiscardedTagHistoryBeforeTicks = Math.Max(
                state.DiscardedTagHistoryBeforeTicks,
                state.NewestTagMarkerTicks
            );
        }
    }

    private string _GetKey(string key)
    {
        // Reject NUL bytes to keep keys portable across providers (Redis reserves leading-NUL keys for markers).
        Argument.IsFalse(
            key.Contains('\0', StringComparison.Ordinal),
            "Cache keys must not contain NUL ('\\0') bytes."
        );

        return string.IsNullOrEmpty(_keyPrefix) ? key : string.Concat(_keyPrefix, key);
    }

    private List<string> _GetKeys(string prefix)
    {
        var prefixedPrefix = _GetKey(prefix);
        var stripLength = _keyPrefix.Length;

        // Manual foreach avoids the LINQ Where+Select iterator-wrapper allocations on every prefix scan.
        var result = new List<string>();

        foreach (var kvp in CurrentState.Entries)
        {
            if (kvp.Value.IsExpired)
            {
                continue;
            }

            if (!kvp.Key.StartsWith(prefixedPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(stripLength == 0 ? kvp.Key : kvp.Key[stripLength..]);
        }

        return result;
    }

    // Strips the instance key prefix so an eviction event carries the caller-facing key. Only call this
    // inside a HasEvictionSubscribers guard: it allocates a substring when _keyPrefix is non-empty (and is a no-op
    // identity when the prefix is empty).
    private string _CallerKey(string storedKey)
    {
        return _keyPrefix.Length == 0 ? storedKey : storedKey[_keyPrefix.Length..];
    }

    private void _RemoveExpiredKey(CacheState state, string key)
    {
        if (_TryRemoveEntry(state, key, out _))
        {
            _OnExpiredEntryRemoved(key);
        }
    }

    private bool _TryRemoveExpiredEntry(CacheState state, string key, CacheEntry entry)
    {
        if (!_TryRemoveEntry(state, key, entry))
        {
            return false;
        }

        _OnExpiredEntryRemoved(key);
        return true;
    }

    private void _OnExpiredEntryRemoved(string key)
    {
        // Lazy reaps omit the eviction metric. Gate the per-key event so the prefix is stripped only when observed.
        if (_events.HasEvictionSubscribers)
        {
            _events.OnEviction(_CallerKey(key), CacheEvictionReason.Expired);
        }
    }

    private void _TryRearmSlidingEntry(CacheState state, string key, CacheEntry entry, DateTime now)
    {
        if (
            entry.SlidingExpiration is not { } slidingExpiration
            || entry.LogicalExpiresAt is not { } logicalExpiresAt
            || entry.PhysicalExpiresAt is not { } physicalExpiresAt
        )
        {
            return;
        }

        if (physicalExpiresAt <= now || logicalExpiresAt <= now)
        {
            return;
        }

        var rearmedLogicalExpiresAt = _Min(now.SafeAdd(slidingExpiration), physicalExpiresAt);

        // Throttle: skip a move within the tolerance so a hot key does not swap its entry on every read, while
        // an idle entry still keeps at least its window minus the tolerance after its last read.
        if (!CacheEntryStamps.ShouldRearmSliding(logicalExpiresAt, rearmedLogicalExpiresAt, slidingExpiration))
        {
            return;
        }

        var rearmedEntry = entry.WithLogicalExpiration(rearmedLogicalExpiresAt);

        if (state.Entries.TryUpdate(key, rearmedEntry, entry))
        {
            _TrackUpdate(state, rearmedEntry);
            _ = _StartMaintenanceAsync();
        }
    }

    private async ValueTask<bool> _SetInternalAsync(
        string key,
        CacheEntry entry,
        bool addOnly = false,
        long nowTicks = -1
    )
    {
        var state = CurrentState;

        if (_IsFlushed(state, entry))
        {
            return false;
        }

        if (entry.IsExpired)
        {
            _RemoveExpiredKey(state, key);
            return false;
        }

        var writtenAtTicks = nowTicks >= 0 ? nowTicks : _timeProvider.GetUtcNow().UtcDateTime.Ticks;
        var wasUpdated = true;
        long sizeDelta = 0;
        var inserted = false;

        using (_EnterWriteGate(state))
        {
            if (addOnly)
            {
                var now = new DateTime(writtenAtTicks, DateTimeKind.Utc);

                // AddOrUpdate retries by switching between the add and update factories when another writer wins the
                // race, so each factory must reset every captured outcome: a stale value from the abandoned attempt
                // would otherwise leak into the size accounting or the returned flag.
                state.Entries.AddOrUpdate(
                    key,
                    _ =>
                    {
                        sizeDelta = entry.Size;
                        inserted = true;
                        wasUpdated = true;
                        _EnsureCapacity(state, replacing: null, sizeDelta, writtenAtTicks);
                        return entry;
                    },
                    (existingKey, existingEntry) =>
                    {
                        sizeDelta = 0;
                        wasUpdated = false;
                        inserted = false;

                        // Insert-if-absent agrees with reads: an entry that is logically expired or invalidated by a
                        // clear or tag marker is absent to every read, so it is overwritten rather than blocking the
                        // insert until its physical reserve ends.
                        if (!_IsServableAt(state, existingEntry, now))
                        {
                            sizeDelta = entry.Size - existingEntry.Size;
                            wasUpdated = true;
                            _EnsureCapacity(state, replacing: existingKey, sizeDelta, writtenAtTicks);
                            return entry;
                        }

                        return existingEntry;
                    }
                );
            }
            else
            {
                state.Entries.AddOrUpdate(
                    key,
                    _ =>
                    {
                        sizeDelta = entry.Size;
                        inserted = true;
                        _EnsureCapacity(state, replacing: null, sizeDelta, writtenAtTicks);
                        return entry;
                    },
                    (existingKey, existingEntry) =>
                    {
                        sizeDelta = entry.Size - existingEntry.Size;
                        inserted = false;
                        _EnsureCapacity(state, replacing: existingKey, sizeDelta, writtenAtTicks);
                        return entry;
                    }
                );
            }

            _AccountWrite(state, sizeDelta, inserted);

            if (wasUpdated)
            {
                _ObserveEntryLifetime(state, entry);
                _TrackUpdate(state, entry);
            }
        }

        // Compaction is the only async work; await it only under memory/count pressure. Otherwise dispatch the
        // background sweep synchronously so the common write completes without an async suspension.
        if (_ShouldCompact(state, exactCount: false))
        {
            await _CompactAsync(state).ConfigureAwait(false);
        }

        _ScheduleMaintenance(writtenAtTicks);

        return wasUpdated;
    }

    private async ValueTask<bool> _SetInternalIfStampMatchesAsync(
        string key,
        CacheEntry entry,
        string expectedStamp,
        long nowTicks
    )
    {
        var state = CurrentState;

        if (entry.IsExpired || _IsFlushed(state, entry))
        {
            return false;
        }

        // The lookup sits inside the gate so a write that already lost the entry is not refused for lack of room.
        using (_EnterWriteGate(state))
        {
            if (!state.Entries.TryGetValue(key, out var existingEntry) || existingEntry.IsExpired)
            {
                if (existingEntry is not null)
                {
                    _TryRemoveExpiredEntry(state, key, existingEntry);
                }

                return false;
            }

            if (!string.Equals(existingEntry.ConcurrencyStamp, expectedStamp, StringComparison.Ordinal))
            {
                return false;
            }

            var sizeDelta = entry.Size - existingEntry.Size;
            _EnsureCapacity(state, replacing: key, sizeDelta, nowTicks);

            if (!state.Entries.TryUpdate(key, entry, existingEntry))
            {
                return false;
            }

            _AccountWrite(state, sizeDelta, inserted: false);
            _ObserveEntryLifetime(state, entry);
            _TrackUpdate(state, entry);
        }

        await _StartMaintenanceAsync(_ShouldCompact(state, exactCount: false)).ConfigureAwait(false);

        return true;
    }

    // Write-path trigger: reads the approximate item counter instead of locking every bucket per write.
    private bool _ShouldCompact(CacheState state, bool exactCount) =>
        !_rejectsAtCapacity
        && !_disposedToken.IsCancellationRequested
        && (
            (_maxItems.HasValue && (exactCount ? state.Entries.Count : Volatile.Read(ref state.ItemCount)) > _maxItems)
            || (_maxMemorySize.HasValue && Interlocked.Read(ref state.CurrentMemorySize) > _maxMemorySize)
        );

    // Resync limits drift from mutations that overlap an earlier recount. Count takes every dictionary lock,
    // so keep it off the hot path.
    private void _ResyncItemCount(CacheState state)
    {
        // Under RejectNewEntries the counter decides admission and the write gate keeps it from drifting low; a recount
        // that overlaps a write would be the one thing that makes it wrong.
        if (_maxItems.HasValue && !_rejectsAtCapacity)
        {
            Interlocked.Exchange(ref state.ItemCount, state.Entries.Count);
        }
    }

    // Single bookkeeping point for a committed write. Call it inside the write gate that admitted the write.
    private static void _AccountWrite(CacheState state, long sizeDelta, bool inserted)
    {
        if (sizeDelta != 0)
        {
            Interlocked.Add(ref state.CurrentMemorySize, sizeDelta);
        }

        if (inserted)
        {
            Interlocked.Increment(ref state.ItemCount);
        }
    }

    // RejectNewEntries admits a write against the counters and only then commits and accounts it, so those three steps
    // must not interleave with another writer's, or concurrent inserts would all pass the same check and overshoot the
    // cap. EvictLru enforces its caps after the fact and stays lock-free: disposing a default scope does nothing.
    // Removals take it too: between leaving the dictionary and leaving the counters, a removed entry would make a write
    // that fits look refused. Same-size re-stamps need no gate.
    private Lock.Scope _EnterWriteGate(CacheState state) => _rejectsAtCapacity ? state.WriteGate.EnterScope() : default;

    /// <summary>
    /// Under <see cref="InMemoryCacheCapacityPolicy.RejectNewEntries"/>, throws unless the cache has room for a write.
    /// Call it from the dictionary factory that is about to return the new entry: a throw there leaves the dictionary
    /// unchanged.
    /// </summary>
    /// <param name="state">The state the write targets.</param>
    /// <param name="replacing">The stored key whose entry the write replaces, or <see langword="null"/> for an insert.</param>
    /// <param name="sizeDelta">How much the write grows the cache.</param>
    /// <param name="nowTicks">The instant the write runs at.</param>
    /// <exception cref="CacheCapacityExceededException">Live entries leave no room for the write.</exception>
    private void _EnsureCapacity(CacheState state, string? replacing, long sizeDelta, long nowTicks)
    {
        if (!_rejectsAtCapacity || _HasRoom(state, inserting: replacing is null, sizeDelta))
        {
            return;
        }

        // The hint keeps a flood of refused writes from scanning the whole cache once per write.
        if (Volatile.Read(ref state.NextUnservableTicks) <= nowTicks)
        {
            _ReapUnservableEntries(state, replacing, nowTicks);

            if (_HasRoom(state, inserting: replacing is null, sizeDelta))
            {
                return;
            }
        }

        // Callers log exceptions, and a key can carry personal data, so the message names only the limits.
        throw new CacheCapacityExceededException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Cache '{_cacheName}' is at capacity with live entries and its policy rejects writes that need more room (MaxItems: {_maxItems}, MaxMemorySize: {_maxMemorySize})."
            )
        );
    }

    private bool _HasRoom(CacheState state, bool inserting, long sizeDelta)
    {
        if (inserting && Volatile.Read(ref state.ItemCount) >= _maxItems)
        {
            return false;
        }

        // A write that does not grow the cache always fits, so an entry at the ceiling can still be updated.
        return _maxMemorySize is not { } maxMemorySize
            || sizeDelta <= 0
            || sizeDelta <= maxMemorySize - Interlocked.Read(ref state.CurrentMemorySize);
    }

    // Frees everything no read would serve, fail-safe reserves and tag- or clear-invalidated entries included: a stale
    // reserve must not make the cache refuse a live entry. Runs inside the write gate. Expiry changes and markers do
    // not take the gate, so the hint is raised before the scan and only lowered after it: whatever they publish during
    // the scan survives. The entry the write replaces stays: removing it would lose the replacement, and its size is
    // already part of the write's size delta.
    private void _ReapUnservableEntries(CacheState state, string? replacing, long nowTicks)
    {
        Interlocked.Exchange(ref state.NextUnservableTicks, long.MaxValue);

        var now = new DateTime(nowTicks, DateTimeKind.Utc);
        var removalCount = 0;

        foreach (var (key, entry) in state.Entries)
        {
            if (_IsServableAt(state, entry, now))
            {
                _LowerHint(ref state.NextUnservableTicks, entry.LogicalExpiresAt);
                _LowerHint(ref state.NextUnservableTicks, entry.PhysicalExpiresAt);
            }
            else if (string.Equals(key, replacing, StringComparison.Ordinal))
            {
                // It is reapable again if this write is refused.
                _InvalidateServableHint(state);
            }
            else if (_TryRemoveExpiredEntry(state, key, entry))
            {
                removalCount++;
            }
        }

        CachingMetrics.RecordEviction(_cacheName, CachingMetrics.EvictExpired, CachingMetrics.TierL1, removalCount);
    }

    // Single removal point, so the dictionary and the size and item counters cannot diverge by omission.
    private bool _TryRemoveEntry(CacheState state, string key, [NotNullWhen(true)] out CacheEntry? entry)
    {
        using (_EnterWriteGate(state))
        {
            if (!state.Entries.TryRemove(key, out entry))
            {
                return false;
            }

            _AccountRemoval(state, entry);
            return true;
        }
    }

    // Removes the key only while it still holds the entry the caller judged.
    private bool _TryRemoveEntry(CacheState state, string key, CacheEntry entry)
    {
        using (_EnterWriteGate(state))
        {
            if (!state.Entries.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry)))
            {
                return false;
            }

            _AccountRemoval(state, entry);
            return true;
        }
    }

    private static void _AccountRemoval(CacheState state, CacheEntry entry)
    {
        Interlocked.Add(ref state.CurrentMemorySize, -entry.Size);
        Interlocked.Decrement(ref state.ItemCount);
    }

    private async Task _StartMaintenanceAsync(bool compactImmediately = false)
    {
        if (_disposedToken.IsCancellationRequested)
        {
            return;
        }

        var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;

        if (compactImmediately)
        {
            await _CompactAsync(CurrentState).ConfigureAwait(false);
        }

        _ScheduleMaintenance(nowTicks);
    }

    // Synchronous, allocation-free maintenance dispatch: claim the throttle slot via CAS and spawn the
    // background sweep. Takes a pre-fetched timestamp so the hot write path neither re-reads the clock nor
    // awaits an async wrapper when no compaction is needed.
    private void _ScheduleMaintenance(long nowTicks)
    {
        if (_disposedToken.IsCancellationRequested || Volatile.Read(ref _maintenanceRunning) != 0)
        {
            return;
        }

        var lastTicks = Volatile.Read(ref _lastMaintenanceTicks);

        if (nowTicks - lastTicks <= _maintenanceIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastMaintenanceTicks, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _maintenanceRunning, 1, 0) == 0)
        {
            TaskCompletionSource completion;

            lock (_lifecycleLock)
            {
                if (_isDisposed != 0)
                {
                    Volatile.Write(ref _maintenanceRunning, 0);
                    return;
                }

                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeMaintenanceTcs = completion;
            }

            // Omit _disposedToken from Task.Run so a racing Dispose cannot cancel the task before _RunMaintenanceAsync
            // signals completion and releases _maintenanceRunning; _DoMaintenanceAsync observes _disposedToken directly.
            _ = Task.Run(() => _RunMaintenanceAsync(completion));
        }
    }

    private async Task _RunMaintenanceAsync(TaskCompletionSource completion)
    {
        try
        {
            await _DoMaintenanceAsync().ConfigureAwait(false);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task _CompactAsync(CacheState state)
    {
        _ResyncItemCount(state);

        if (!_ShouldCompact(state, exactCount: false))
        {
            return;
        }

        try
        {
            using (await _lock.LockAsync(_disposedToken).ConfigureAwait(false))
            {
                // Reap expired entries before evicting live ones: the LRU/size sample ignores expiry, so a cache full
                // of expired entries would otherwise lose live keys while the expired ones stay resident until the
                // next maintenance tick.
                var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;

                if (Volatile.Read(ref state.NextExpiryTicks) <= nowTicks)
                {
                    _SweepExpiredEntries(state, nowTicks);
                }

                var removalCount = 0;

                // Compaction is rare, so the eviction loop pays for the exact count and stops at the real limit.
                while (_ShouldCompact(state, exactCount: true) && removalCount < _maxEvictionsPerCompaction)
                {
                    var keyToRemove = _FindLeastRecentlyUsedOrLargest(state);

                    if (keyToRemove is null)
                    {
                        break;
                    }

                    if (_TryRemoveEntry(state, keyToRemove, out var removedEntry))
                    {
                        removalCount++;

                        if (_events.HasEvictionSubscribers)
                        {
                            _events.OnEviction(_CallerKey(keyToRemove), CacheEvictionReason.Capacity);
                        }
                    }
                    else
                    {
                        break;
                    }
                }

                CachingMetrics.RecordEviction(
                    _cacheName,
                    CachingMetrics.EvictCapacity,
                    CachingMetrics.TierL1,
                    removalCount
                );
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal triggered cancellation; safe to ignore
        }
    }

    private string? _FindLeastRecentlyUsedOrLargest(CacheState state)
    {
        // Sample up to K live entries straight from the source-of-truth dictionary (Redis-style approximate
        // LRU/size eviction). The entry carries its own LastAccessTicks/Size, so no access-ordered side queue is
        // needed; O(K) per call, repeated by the compaction loop until the cache is back under its limit.
        var isMemoryConstrained =
            _maxMemorySize.HasValue && Interlocked.Read(ref state.CurrentMemorySize) > _maxMemorySize;
        (string? Key, long LastAccessTicks, long InstanceNumber, long Size) best = (null, long.MaxValue, 0, 0);

        var sampled = 0;

        foreach (var (key, entry) in state.Entries)
        {
            var isBetter = isMemoryConstrained
                // When memory constrained: prefer larger items, breaking ties by LRU then instance age.
                ? entry.Size > best.Size
                    || (entry.Size == best.Size && entry.LastAccessTicks < best.LastAccessTicks)
                    || (
                        entry.Size == best.Size
                        && entry.LastAccessTicks == best.LastAccessTicks
                        && entry.InstanceNumber < best.InstanceNumber
                    )
                // Standard LRU, breaking ties by instance age.
                : entry.LastAccessTicks < best.LastAccessTicks
                    || (entry.LastAccessTicks == best.LastAccessTicks && entry.InstanceNumber < best.InstanceNumber);

            if (isBetter)
            {
                best = (key, entry.LastAccessTicks, entry.InstanceNumber, entry.Size);
            }

            if (++sampled >= _evictionSampleSize)
            {
                break;
            }
        }

        return best.Key;
    }

    private async Task _DoMaintenanceAsync()
    {
        var state = CurrentState;

        try
        {
            var nowTicks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;

            try
            {
                // Skip the O(live-N) scan unless an entry is actually due. The hint is a lower bound, so a sweep
                // runs only once the soonest tracked expiry has passed — keeping maintenance proportional to
                // expiry events, not to cache size or write volume.
                if (Volatile.Read(ref state.NextExpiryTicks) <= nowTicks)
                {
                    _SweepExpiredEntries(state, nowTicks);
                }

                // Prune the tag-marker store on every maintenance pass, independently of entry expiry or memory
                // pressure) so distinct-tag growth is bounded even when the live-entry set itself stays small — the
                // realistic #546 case where _CompactAsync would never fire.
                await _PruneStaleTagMarkersAsync(state, nowTicks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _logger.LogMaintenanceTaskFailed(e);
            }

            // A counter that drifted low hides an over-capacity cache from the write-path trigger, so the periodic
            // sweep resyncs it before deciding whether to compact.
            _ResyncItemCount(state);

            if (_ShouldCompact(state, exactCount: false))
            {
                await _CompactAsync(state).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _maintenanceRunning, 0);
        }
    }

    // Single pass over the live entries: evict every physically/sliding-expired entry and recompute the soonest
    // surviving expiry to re-arm the hint. Gated by its callers so it only runs when something is due. The pass is
    // uncapped: it already visits every entry, a removal costs only the dictionary delete (tag invalidation keeps no
    // per-entry index to unlink), and a cap would bound reaping by the maintenance cadence while short-lived keys keep
    // arriving faster than that.
    private void _SweepExpiredEntries(CacheState state, long nowTicks)
    {
        var soonest = long.MaxValue;
        var removalCount = 0;

        foreach (var (key, entry) in state.Entries)
        {
            if (entry.ShouldRemoveAt(nowTicks))
            {
                if (_TryRemoveEntry(state, key, entry))
                {
                    removalCount++;

                    if (_events.HasEvictionSubscribers)
                    {
                        _events.OnEviction(_CallerKey(key), CacheEvictionReason.Expired);
                    }
                }

                continue;
            }

            if (entry.TrackedExpiresAt is { } tracked && tracked.Ticks < soonest)
            {
                soonest = tracked.Ticks;
            }
        }

        CachingMetrics.RecordEviction(_cacheName, CachingMetrics.EvictExpired, CachingMetrics.TierL1, removalCount);

        // Re-arm the hint to the soonest survivor. A hint still <= now is the stale pre-sweep value of an entry we
        // just removed: raise it so the next sweep is scheduled correctly. A hint already > now was lowered by a
        // writer to a live entry added during the scan: keep the smaller of the two so that entry is never starved of
        // a sweep. The CAS retries if a writer moves the hint mid-update; writers only ever lower, so convergence is
        // monotone.
        long current;
        long target;

        do
        {
            current = Volatile.Read(ref state.NextExpiryTicks);
            target = current <= nowTicks ? soonest : Math.Min(current, soonest);

            if (target == current)
            {
                break;
            }
        } while (Interlocked.CompareExchange(ref state.NextExpiryTicks, target, current) != current);
    }

    /// <summary>
    /// The CAS equality: byte arrays and arrays of byte arrays compare by content, everything else by
    /// <see cref="object.Equals(object?)" />. Redis, the cross-provider reference, compares CAS operands as raw
    /// bytes, so a caller that read an entry and hands the copy back must win the swap — which reference equality
    /// of a cloned byte array would refuse.
    /// </summary>
    private bool _TryGetTypedValue<T>(CacheEntry entry, out T? value)
    {
        if (entry.PeekValue() is null && typeof(T).IsValueType && Nullable.GetUnderlyingType(typeof(T)) is null)
        {
            value = default;
            return false;
        }

        try
        {
            value = entry.GetValue<T>(_tracksAccess);
            return true;
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            value = default;
            return false;
        }
    }

    private static bool _EqualsExpected<T>(T? current, T? expected)
    {
        return current is byte[] currentBytes
            ? expected is byte[] expectedBytes && currentBytes.AsSpan().SequenceEqual(expectedBytes)
            : Equals(current, expected);
    }

    private long _CalculateEntrySize(object? value)
    {
        if (_sizeCalculator is null)
        {
            return 0;
        }

        var size = _sizeCalculator(value);
        return size < 0 ? 0 : size;
    }

    private bool _ValidateEntrySize(long entrySize)
    {
        if (!_maxEntrySize.HasValue || entrySize <= _maxEntrySize.Value)
        {
            return true;
        }

        if (_shouldThrowOnMaxEntrySizeExceeded)
        {
            throw new MaxEntrySizeExceededException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Entry size {entrySize} exceeds maximum allowed size of {_maxEntrySize.Value} bytes."
                )
            );
        }

        // Skip entry - it's too large
        return false;
    }

    #endregion

    private readonly record struct TagMarker(DateTime InvalidatedAt, bool AwaitingDurability);

    private sealed class CacheState(long flushGenerationTicks = 0, long clearGenerationTicks = 0)
    {
        private long _maxObservedEntryLifetimeTicks;
        private long _flushGenerationTicks = flushGenerationTicks;
        private long _clearGenerationTicks = clearGenerationTicks;
        private long _currentMemorySize;
        private long _itemCount;
        private long _nextExpiryTicks = long.MaxValue;
        private long _nextUnservableTicks = long.MaxValue;

        public ConcurrentDictionary<string, CacheEntry> Entries { get; } = new(StringComparer.Ordinal);

        // Family-2 logical tag-version invalidation: tag -> last-invalidation UTC marker. RemoveByTagAsync bumps the
        // marker (O(1), no member enumeration); reads treat an entry as invalidated when its CreatedAt predates the
        // newest applicable marker (CacheTagInvalidation.IsInvalidated). The maintenance sweep prunes markers old
        // enough that every entry they could invalidate is guaranteed physically gone.
        // bounding growth without ever resurrecting still-live pre-marker data (#546).
        public ConcurrentDictionary<string, TagMarker> TagMarkers { get; set; } = new(StringComparer.Ordinal);
        public long NewestTagMarkerTicks { get; set; }
        public long DiscardedTagHistoryBeforeTicks { get; set; }
        public bool HasSeededTagHistory { get; set; }

        // Largest physical lifetime (PhysicalExpiresAt - CreatedAt, in ticks) of any tagged entry in this generation.
        // A per-tag marker (T,M) can invalidate only tagged-T entries born before M, and such an entry is
        // physically gone once now >= M + maxObservedEntryLifetime — so the marker is safe to prune only then. Tracked
        // tagged-only so a routine untagged no-expiry entry cannot poison the bound. 0 means no tagged entry has
        // landed, and long.MaxValue means a tagged entry with no physical expiry was written.
        // Monotonically non-decreasing on the write path; reset only by the physical wipe in FlushAsync.
        public ref long MaxObservedEntryLifetimeTicks => ref _maxObservedEntryLifetimeTicks;

        // Monotone flush-generation barrier (UTC ticks; 0 = never flushed). Carried forward across FlushAsync swaps so
        // an in-flight factory started before the flush cannot commit stale pre-flush data into the fresh state.
        public ref long FlushGenerationTicks => ref _flushGenerationTicks;

        // Global logical clear-generation marker (UTC ticks; 0 = never cleared). ClearAsync bumps it; every read
        // compares the entry's CreatedAt against it. Stored as ticks so it can be read/written atomically via
        // Interlocked without tearing a DateTime.
        public ref long ClearGenerationTicks => ref _clearGenerationTicks;

        public ref long CurrentMemorySize => ref _currentMemorySize;

        // Live item count for the write-path compaction trigger, so a write does not pay ConcurrentDictionary.Count,
        // which takes every bucket lock. Approximate: a maintenance resync can race in-flight writers,
        // so compaction and maintenance resync it from the dictionary. Never exposed; GetCountAsync scans exactly.
        public ref long ItemCount => ref _itemCount;

        // Soonest known physical/sliding expiry tick across all live entries — a monotone lower bound, not exact.
        // Writers lower it via CAS on the hot path (lock-free, no allocation); the maintenance sweep recomputes the
        // true minimum of survivors. long.MaxValue means "no expiring entry tracked". This lets _DoMaintenanceAsync
        // skip the O(live-N) scan entirely until something is actually due, so steady-state memory is bounded by
        // live entries (not write volume) and background work is proportional to expiry events.
        public ref long NextExpiryTicks => ref _nextExpiryTicks;

        // RejectNewEntries only. Serializes the writes that can grow the cache; see _EnterWriteGate.
        public Lock WriteGate { get; } = new();

        // RejectNewEntries only. Soonest instant at which some entry may stop being servable: a lower bound like
        // NextExpiryTicks, but on logical expiry, and zeroed by tag and clear markers.
        public ref long NextUnservableTicks => ref _nextUnservableTicks;
    }

    #region CacheEntry

    /// <summary>
    /// Immutable snapshot of a cached value. Every field except <c>_lastAccessTicks</c> (LRU bookkeeping)
    /// is assigned at construction and never mutated afterwards.
    /// </summary>
    /// <remarks>
    /// <para>Why immutable replacement is preferred over in-place mutation:</para>
    /// <list type="number">
    /// <item>
    /// <b>Consistency for concurrent readers.</b> A reader that loads a <see cref="CacheEntry"/> reference
    /// from the entry dictionary sees a stable snapshot of <see cref="PeekValue"/>, expiration metadata,
    /// and <see cref="Size"/>. With mutable setters a reader could observe a new <c>Value</c> together with
    /// the old expiration metadata (or vice versa) — a torn read even under <c>Volatile</c>/<c>Interlocked</c>.
    /// </item>
    /// <item>
    /// <b>Safe composition with <see cref="ConcurrentDictionary{TKey, TValue}.AddOrUpdate(TKey, Func{TKey, TValue}, Func{TKey, TValue, TValue})"/>.</b>
    /// The add- and update-factories may be invoked multiple times under contention (by design — only
    /// the CAS-winning result is committed). If factories mutate the existing entry they corrupt state
    /// visible to other threads before the CAS resolves. Constructing a new entry is side-effect-free,
    /// so repeated factory calls are harmless: only the winning instance is published.
    /// </item>
    /// <item>
    /// <b>No structural size drift.</b> <see cref="Size"/> is fixed at construction, so every write path
    /// must compute it exactly once against the final value. This eliminates a whole class of bugs where
    /// <c>CurrentMemorySize</c> diverges from the sum of live entry sizes.
    /// </item>
    /// <item>
    /// <b>Single mutation surface.</b> The only field that still mutates is <c>_lastAccessTicks</c>, which
    /// is advisory LRU data — benign to race, written with an atomic store and read with <see cref="Interlocked"/>.
    /// </item>
    /// </list>
    /// <para>Callers update the dictionary via replace-on-write: construct a new <see cref="CacheEntry"/>
    /// (or call <see cref="WithExpiration"/> when only the TTL changes) and hand it to
    /// <c>AddOrUpdate</c>/<c>TryUpdate</c>.</para>
    /// </remarks>
    private sealed class CacheEntry
    {
        private static long _instanceCount;
        private readonly bool _shouldClone;
        private readonly bool _shouldThrowOnSerializationError;
        private readonly TimeProvider _timeProvider;
        private readonly object? _cacheValue;
        private long _lastAccessTicks;

        public CacheEntry(
            object? value,
            DateTime? expiresAt,
            TimeProvider timeProvider,
            bool shouldClone,
            bool shouldThrowOnSerializationError = true,
            long size = 0,
            DateTime? createdAt = null,
            long nowTicksOverride = -1
        )
            : this(
                value,
                logicalExpiresAt: expiresAt,
                physicalExpiresAt: expiresAt,
                slidingExpiration: null,
                timeProvider,
                shouldClone,
                shouldThrowOnSerializationError,
                size,
                // Direct-write paths (Upsert/TryInsert/UpsertAll/TryInsertAll) flow through this constructor:
                // stamp a birth time so a prior tag/clear/flush marker does not invalidate the new value.
                createdAt: createdAt
                    ?? new DateTime(
                        nowTicksOverride >= 0 ? nowTicksOverride : timeProvider.GetUtcNow().UtcDateTime.Ticks,
                        DateTimeKind.Utc
                    ),
                nowTicksOverride: nowTicksOverride
            ) { }

        internal CacheEntry(
            object? value,
            DateTime? logicalExpiresAt,
            DateTime? physicalExpiresAt,
            TimeSpan? slidingExpiration,
            TimeProvider timeProvider,
            bool shouldClone,
            bool shouldThrowOnSerializationError = true,
            long size = 0,
            IReadOnlyCollection<string>? tags = null,
            DateTime? eagerRefreshAt = null,
            string? etag = null,
            DateTime? lastModifiedAt = null,
            DateTime? createdAt = null,
            DateTime? throttledUntil = null,
            long nowTicksOverride = -1,
            long tagTimestampResolutionTicks = 0
        )
        {
            _timeProvider = timeProvider;
            _shouldClone = shouldClone && _TypeRequiresCloning(value?.GetType());
            _shouldThrowOnSerializationError = shouldThrowOnSerializationError;
            _cacheValue = _shouldClone ? _DeepClone(value) : value;

            // Reuse the caller's already-fetched timestamp when supplied (hot write path), else read the clock.
            _lastAccessTicks = nowTicksOverride >= 0 ? nowTicksOverride : _timeProvider.GetUtcNow().Ticks;
            LogicalExpiresAt = logicalExpiresAt;
            PhysicalExpiresAt = physicalExpiresAt;
            SlidingExpiration = slidingExpiration;
            // Tags are only ever enumerated (_NewestMarkerFor) and Count-checked — never looked up by value —
            // so a FrozenSet's lookup-optimized build is wasted work on every tagged write. A defensive array
            // copy keeps the same immutability guarantee (no aliasing of the caller's collection) far cheaper to
            // construct and faster to iterate. Duplicates, if any, are harmless: _NewestMarkerFor just re-reads
            // the same marker, and the contract type is IReadOnlyCollection (no uniqueness guarantee).
            Tags = tags is { Count: > 0 } ? tags.ToArray() : null;
            EagerRefreshAt = eagerRefreshAt;
            ETag = etag;
            LastModifiedAt = lastModifiedAt;
            CreatedAt = createdAt;
            TagTimestampResolutionTicks = tagTimestampResolutionTicks;
            ThrottledUntil = throttledUntil;
            Size = size;
            InstanceNumber = Interlocked.Increment(ref _instanceCount);
        }

        /// <summary>Private constructor used by <see cref="WithExpiration"/> to share the already-cloned
        /// value without re-cloning.</summary>
        private CacheEntry(
            CacheEntry prototype,
            DateTime? logicalExpiresAt,
            DateTime? physicalExpiresAt,
            TimeSpan? slidingExpiration
        )
        {
            _timeProvider = prototype._timeProvider;
            _shouldClone = prototype._shouldClone;
            _shouldThrowOnSerializationError = prototype._shouldThrowOnSerializationError;
            _cacheValue = prototype._cacheValue;
            _lastAccessTicks = _timeProvider.GetUtcNow().Ticks;
            LogicalExpiresAt = logicalExpiresAt;
            PhysicalExpiresAt = physicalExpiresAt;
            SlidingExpiration = slidingExpiration;
            Tags = prototype.Tags;
            EagerRefreshAt = prototype.EagerRefreshAt;
            ETag = prototype.ETag;
            LastModifiedAt = prototype.LastModifiedAt;
            // A WithExpiration/WithLogicalExpiration copy is a re-stamp (TTL/logical move only), so the entry's
            // original birth time is preserved rather than reset. The fail-safe throttle window is not carried:
            // the only callers are a sliding re-arm (sliding entries are never throttled) and a logical expire,
            // which must send the next factory read to the factory.
            CreatedAt = prototype.CreatedAt;
            TagTimestampResolutionTicks = prototype.TagTimestampResolutionTicks;
            Size = prototype.Size;
            InstanceNumber = Interlocked.Increment(ref _instanceCount);
        }

        internal long InstanceNumber { get; }

        /// <summary>Immutable concurrency stamp (<see cref="InstanceNumber"/> formatted invariantly), computed
        /// lazily on first access and cached. Most entries are never CAS-compared or surfaced through the factory
        /// store, so deferring the format keeps the allocation off the common write path (#23). The race between
        /// concurrent first-readers is benign — every racer formats the same <see cref="InstanceNumber"/>.</summary>
        internal string ConcurrencyStamp => field ??= InstanceNumber.ToString(CultureInfo.InvariantCulture);

        internal DateTime? LogicalExpiresAt { get; }

        internal DateTime? PhysicalExpiresAt { get; }

        internal TimeSpan? SlidingExpiration { get; }

        internal DateTime? TrackedExpiresAt => SlidingExpiration.HasValue ? LogicalExpiresAt : PhysicalExpiresAt;

        internal IReadOnlyCollection<string>? Tags { get; }

        internal DateTime? EagerRefreshAt { get; }

        internal string? ETag { get; }

        internal DateTime? LastModifiedAt { get; }

        internal DateTime? CreatedAt { get; }

        internal long TagTimestampResolutionTicks { get; }

        internal DateTime? ThrottledUntil { get; }

        // Expired at the exact tick (expiresAt <= now): align with the Core (IsFresh/IsPhysicallyPresent),
        // Redis (_IsExpired), and the eviction maintenance loop conventions so every provider and the
        // coordinator agree on the boundary instant.
        internal bool IsExpired => IsExpiredAt(_timeProvider.GetUtcNow().UtcDateTime);

        /// <summary>Physical-expiry check against a caller-supplied <paramref name="now"/>, so a hot read path can
        /// fetch the clock once and reuse it across the expiry/logical-expiry/sliding-rearm checks.</summary>
        internal bool IsExpiredAt(DateTime now)
        {
            return PhysicalExpiresAt <= now;
        }

        internal bool IsLogicallyExpired => IsLogicallyExpiredAt(_timeProvider.GetUtcNow().UtcDateTime);

        /// <summary>Logical-expiry check against a caller-supplied <paramref name="now"/> (see <see cref="IsExpiredAt"/>).</summary>
        internal bool IsLogicallyExpiredAt(DateTime now)
        {
            return LogicalExpiresAt <= now;
        }

        internal bool ShouldRemoveAt(long expiresAtTicks)
        {
            if (PhysicalExpiresAt.HasValue && PhysicalExpiresAt.Value.Ticks <= expiresAtTicks)
            {
                return true;
            }

            return SlidingExpiration.HasValue
                && LogicalExpiresAt.HasValue
                && LogicalExpiresAt.Value.Ticks <= expiresAtTicks;
        }

        internal long LastAccessTicks => Interlocked.Read(ref _lastAccessTicks);

        internal long Size { get; }

        /// <summary>Returns the stored value, touching LRU when <paramref name="trackAccess"/> is set and
        /// cloning when required.</summary>
        /// <param name="trackAccess">Whether the owning cache evicts by capacity; the stamp has no other reader,
        /// so a cache without caps skips the clock read and the shared-cache-line write on every hit.</param>
        internal object? ReadValue(bool trackAccess)
        {
            if (trackAccess)
            {
                // A plain atomic store is enough: nothing consumes the previous value, and the stamp is an LRU hint
                // that tolerates a racing writer winning.
                Volatile.Write(ref _lastAccessTicks, _timeProvider.GetUtcNow().Ticks);
            }

            return _shouldClone ? _DeepClone(_cacheValue) : _cacheValue;
        }

        /// <summary>Returns the raw stored reference without touching LRU or cloning. Intended for
        /// use inside <c>AddOrUpdate</c>/<c>TryUpdate</c> factories where the caller is inspecting
        /// the existing entry to decide the next entry — a context in which LRU touches and clones
        /// are both incorrect and wasteful.</summary>
        internal object? PeekValue()
        {
            return _cacheValue;
        }

        /// <summary>Converts the raw stored value to <typeparamref name="T"/> without touching LRU or
        /// cloning. Used for metadata reads where a clone/LRU touch would be incorrect or wasteful.</summary>
        internal T? PeekValue<T>()
        {
            return _ConvertValue<T>(_cacheValue);
        }

        /// <summary>Returns a new entry that shares this entry's value but has a different
        /// expiration. Used by writers that only need to refresh the TTL.</summary>
        internal CacheEntry WithExpiration(DateTime? expiresAt)
        {
            return new(this, logicalExpiresAt: expiresAt, physicalExpiresAt: expiresAt, slidingExpiration: null);
        }

        /// <summary>Returns a new entry that shares this entry's value but only moves logical expiration.</summary>
        internal CacheEntry WithLogicalExpiration(DateTime logicalExpiresAt)
        {
            return new(this, logicalExpiresAt, PhysicalExpiresAt, SlidingExpiration);
        }

        public T? GetValue<T>(bool trackAccess)
        {
            return _ConvertValue<T>(ReadValue(trackAccess));
        }

        private static T? _ConvertValue<T>(object? val)
        {
            // Fast path: a same-type read (the dominant case — cache an int/string/POCO and read it back as the
            // same type) returns directly, skipping Convert.ChangeType's IConvertible boxing + provider machinery.
            // Only genuine cross-type reads (e.g. Increment stores a double, read back as long) fall through. A
            // null val never matches `is T`, so the existing null handling below is preserved.
            if (val is T typed)
            {
                return typed;
            }

            var t = typeof(T);

            if (
                t == typeof(bool)
                || t == typeof(string)
                || t == typeof(char)
                || t == typeof(DateTime)
                || t == typeof(object)
                || _IsNumeric(t)
            )
            {
                return (T?)InvariantConvert.ChangeType(val, t);
            }

            if (t == typeof(bool?) || t == typeof(char?) || t == typeof(DateTime?) || _IsNullableNumeric(t))
            {
                return val is null ? default : (T?)InvariantConvert.ChangeType(val, Nullable.GetUnderlyingType(t)!);
            }

            return (T?)val;
        }

        private static bool _TypeRequiresCloning(Type? t)
        {
            if (t is null)
            {
                return true;
            }

            if (
                t == typeof(bool)
                || t == typeof(bool?)
                || t == typeof(string)
                || t == typeof(char)
                || t == typeof(char?)
                || _IsNumeric(t)
                || _IsNullableNumeric(t)
            )
            {
                return false;
            }

            return !t.GetTypeInfo().IsValueType;
        }

        private static bool _IsNumeric(Type t)
        {
            return t == typeof(byte)
                || t == typeof(sbyte)
                || t == typeof(short)
                || t == typeof(ushort)
                || t == typeof(int)
                || t == typeof(uint)
                || t == typeof(long)
                || t == typeof(ulong)
                || t == typeof(float)
                || t == typeof(double)
                || t == typeof(decimal);
        }

        private static bool _IsNullableNumeric(Type t)
        {
            var underlying = Nullable.GetUnderlyingType(t);
            return underlying is not null && _IsNumeric(underlying);
        }

        internal static bool TypeRequiresCloning(Type? t) => _TypeRequiresCloning(t);

        internal static object? DeepClone(object? value, bool shouldThrowOnSerializationError)
        {
            if (value is null)
            {
                return null;
            }

            try
            {
                // Use System.Text.Json for deep cloning (UTF-8 bytes, skipping the intermediate UTF-16 string).
                var bytes = JsonSerializer.SerializeToUtf8Bytes(value, value.GetType());
                return JsonSerializer.Deserialize(bytes, value.GetType());
            }
            catch (Exception) when (!shouldThrowOnSerializationError)
            {
                // Cloning failed - return original value (no logging available in CacheEntry).
                // This is less critical than deserialization failure since caller still gets data.
                return value;
            }
        }

        private object? _DeepClone(object? value) => DeepClone(value, _shouldThrowOnSerializationError);
    }

    private static void _PruneExpiredSetMembers<T>(IDictionary<T, DateTime?> dictionary, DateTime utcNow)
        where T : notnull
    {
        // Collect keys to remove to avoid "Collection was modified" exception during iteration.
        List<T>? keysToRemove = null;

        foreach (var kvp in dictionary)
        {
            // Exclude.Start parity with Redis: a member whose expiry is exactly now counts as expired.
            if (kvp.Value.HasValue && kvp.Value.Value <= utcNow)
            {
                keysToRemove ??= [];
                keysToRemove.Add(kvp.Key);
            }
        }

        if (keysToRemove is not null)
        {
            foreach (var key in keysToRemove)
            {
                dictionary.Remove(key);
            }
        }
    }

    private static DateTime? _GetMaxSetExpiration<T>(IDictionary<T, DateTime?> dictionary)
        where T : notnull
    {
        if (dictionary.Count == 0)
        {
            return DateTime.MinValue;
        }

        var max = DateTime.MinValue;

        foreach (var kvp in dictionary)
        {
            if (!kvp.Value.HasValue)
            {
                return null;
            }

            if (kvp.Value.Value > max)
            {
                max = kvp.Value.Value;
            }
        }

        return max;
    }

    private static DateTime _Min(DateTime left, DateTime right)
    {
        return left <= right ? left : right;
    }

    #endregion

    /// <summary>
    /// The instant an entry written at <paramref name="now"/> expires, or <see langword="null"/> when the sum passes
    /// <see cref="DateTime.MaxValue"/>: an expiration that long means no expiry, as the Redis provider treats it, rather
    /// than the <see cref="ArgumentOutOfRangeException"/> <see cref="DateTime.Add(TimeSpan)"/> throws.
    /// </summary>
    private static DateTime? _ExpiresAt(DateTime now, TimeSpan expiration)
    {
        var expiresAt = now.SafeAdd(expiration);

        return expiresAt == DateTime.MaxValue ? null : expiresAt;
    }
}

internal static partial class InMemoryCacheLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "DeserializationError",
        Level = LogLevel.Warning,
        Message = "Deserialization error for cache key (hash: {KeyHash})"
    )]
    internal static partial void LogDeserializationError(this ILogger logger, Exception exception, int keyHash);

    [LoggerMessage(
        EventId = 2,
        EventName = "MaintenanceTaskFailed",
        Level = LogLevel.Warning,
        Message = "Cache maintenance task failed"
    )]
    internal static partial void LogMaintenanceTaskFailed(this ILogger logger, Exception exception);
}

file static class ConcurrentDictionaryExtensions
{
    /// <summary>Replaces an existing value, retrying the factory while other writers win the race.</summary>
    /// <returns>
    /// <see langword="false"/> when the key is absent, including when it was removed after the factory ran for it.
    /// </returns>
    public static bool TryUpdate<TKey, TValue>(
        this ConcurrentDictionary<TKey, TValue> dictionary,
        TKey key,
        Func<TKey, TValue, TValue> updateValueFactory
    )
        where TKey : notnull
    {
        while (dictionary.TryGetValue(key, out var existingValue))
        {
            var newValue = updateValueFactory(key, existingValue);

            if (dictionary.TryUpdate(key, newValue, existingValue))
            {
                return true;
            }
        }

        return false;
    }
}

#pragma warning restore MA0106
