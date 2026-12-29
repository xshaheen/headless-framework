// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Caching;

/// <summary>
/// Two-tier hybrid cache combining a process-local L1 (<see cref="IInMemoryCache"/>) with a shared
/// distributed L2 (<see cref="IRemoteCache"/>), with cross-instance L1 invalidation via
/// <see cref="CacheInvalidationMessage"/> sent through the registered <see cref="IHybridCacheBackplane"/>.
/// </summary>
/// <remarks>
/// <para><b>Read path (GetOrAddAsync):</b></para>
/// <list type="number">
/// <item>L1 hit (fast, no network) → return.</item>
/// <item>L2 hit → populate L1 with the remaining L2 logical TTL capped at <see cref="HybridCacheOptions.DefaultLocalExpiration"/> → return.</item>
/// <item>Both miss → run factory (stampede-protected per-key), write L1 + L2, publish invalidation so peer L1s evict their stale copies.</item>
/// </list>
/// <para><b>Write/Invalidation path:</b></para>
/// <list type="number">
/// <item>Publish invalidation message first to narrow the stale-read window on peers.</item>
/// <item>Write or remove from L1 and L2.</item>
/// <item>Peers receive the message and drop their local copies.</item>
/// </list>
/// <para>
/// L2 faults degrade gracefully by default: reads fall back to L1 or a miss; factory-path L2 writes are
/// logged and dropped (or queued when <see cref="HybridCacheOptions.EnableAutoRecovery"/> is on).
/// Set <see cref="HybridCacheOptions.ReThrowDistributedCacheExceptions"/> to fail loud instead.
/// </para>
/// <para>
/// This class is <see cref="IAsyncDisposable"/>; dispose it to drain the auto-recovery queue and release
/// internal resources. DI-registered singletons are disposed automatically on host shutdown.
/// </para>
/// </remarks>
public sealed partial class HybridCache(
    IInMemoryCache l1Cache,
    IRemoteCache l2Cache,
    IHybridCacheBackplane backplane,
    HybridCacheOptions cacheOptions,
    ILogger<HybridCache>? logger = null,
    TimeProvider? timeProvider = null,
    ICacheFactoryLockProvider? factoryLockProvider = null,
    CacheInstrumentationConfig? instrumentation = null,
    CacheEventsConfig? eventsConfig = null
) : ICache, IFactoryCacheStore, ISnapshotSlidingCacheStore, IBufferCache, IAsyncDisposable
{
    private readonly ILogger _logger = logger ?? NullLogger<HybridCache>.Instance;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly string _instanceId = cacheOptions.InstanceId ?? Guid.NewGuid().ToString("N");

    // Framework-owned cross-node invalidation-routing identity (HybridCacheOptions.InvalidationRoutingName), set
    // by named-instance registration and null for the default instance. Distinct from the public CacheName below,
    // which only feeds telemetry and cannot affect routing (a user override in setupAction is applied before
    // registration stamps InvalidationRoutingName, so it never wins here).
    private readonly string? _invalidationRoutingName = cacheOptions.InvalidationRoutingName;

    // Non-null cache name for the headless.cache.name telemetry dimension (the nullable _invalidationRoutingName
    // above is used for invalidation routing and must stay null for the default instance).
    private readonly string _metricCacheName = string.IsNullOrEmpty(cacheOptions.CacheName)
        ? CachingDiagnostics.DefaultCacheName
        : cacheOptions.CacheName;

    private readonly IHybridTagHistory? _tagHistory = _ConfigureTagHistory(l1Cache, l2Cache);

    private readonly FactoryCacheCoordinator _coordinator = new(
        timeProvider ?? TimeProvider.System,
        logger,
        factoryLockProvider,
        string.IsNullOrEmpty(cacheOptions.CacheName) ? CachingDiagnostics.DefaultCacheName : cacheOptions.CacheName,
        CachingMetrics.TierHybrid,
        instrumentation?.IncludeKeyInTraces ?? false,
        eventsConfig
    )
    {
        TrackFactoryPublication = l1Cache is IHybridTagHistory history ? history.TrackPublication : null,
    };

    private static IHybridTagHistory? _ConfigureTagHistory(IInMemoryCache local, IRemoteCache distributed)
    {
        var history = local as IHybridTagHistory;
        history?.SetDurableMarkerReader(distributed as IDurableTagMarkerReader);
        return history;
    }

    private long _localCacheHits;
    private long _invalidateCacheCalls;
    private int _isDisposed;

    // Coordinates subscription-gap/peer-FlushAll L1 wipes with degraded L1-write + recovery admission so a flush
    // cannot observe an empty queue and wipe a degraded L1 write before it is enqueued for replay. Only allocated
    // when auto-recovery is enabled and never held across network I/O.
    private readonly SemaphoreSlim? _recoveryFlushGate = cacheOptions.EnableAutoRecovery ? new(1, 1) : null;

    /// <inheritdoc />
    public CacheEntryOptions? DefaultEntryOptions { get; } = cacheOptions.DefaultEntryOptions;

    /// <inheritdoc />
    public ICacheEvents Events => _coordinator.EventsHub;

    /// <summary>Gets the number of L1 cache hits.</summary>
    public long LocalCacheHits => Interlocked.Read(ref _localCacheHits);

    /// <summary>Gets the number of invalidation calls received from other instances.</summary>
    public long InvalidateCacheCalls => Interlocked.Read(ref _invalidateCacheCalls);

    /// <summary>Provides direct access to the L1 (in-memory) cache for advanced scenarios.</summary>
    public IInMemoryCache LocalCache { get; } = l1Cache;

    /// <summary>The auto-recovery queue, when <see cref="HybridCacheOptions.EnableAutoRecovery"/> is set.</summary>
    /// <remarks>
    /// The queue owns its own TimeProvider timer so it works for any HybridCache lifetime (default DI
    /// singleton, named keyed instances, or direct construction) and is torn down in DisposeAsync.
    /// </remarks>
    internal HybridCacheRecoveryQueue? RecoveryQueue { get; } =
        cacheOptions.EnableAutoRecovery
            ? new HybridCacheRecoveryQueue(
                cacheOptions,
                timeProvider ?? TimeProvider.System,
                logger ?? NullLogger<HybridCache>.Instance
            )
            : null;

    /// <summary>
    /// Drops this process's whole L1 each time the invalidation subscription is established. Delivery is at most once,
    /// so any entry cached while no subscription was live may have missed its invalidation; L2 stays the source of truth
    /// and refills L1.
    /// Nothing is published, since peers had no gap of their own.
    /// </summary>
    internal async ValueTask FlushLocalAfterSubscriptionGapAsync(long generation, CancellationToken ct)
    {
        await _FlushLocalPreservingPendingRecoveryAsync(isSubscriptionGap: true, flushBarrier: null, ct)
            .ConfigureAwait(false);
        _logger.LogFlushedLocalCacheAfterSubscriptionGap(generation);
    }

    /// <summary>
    /// Handles incoming cache invalidation message from other instances.
    /// Called by <see cref="HybridCacheInvalidationRouter"/> for each invalidation the backplane delivers.
    /// </summary>
    internal async ValueTask HandleInvalidationAsync(CacheInvalidationMessage message, CancellationToken ct)
    {
        // Skip self-originated messages
        if (string.Equals(message.InstanceId, _instanceId, StringComparison.Ordinal))
        {
            return;
        }

        // Conflict check before applying the invalidation: queued recovery items older than this message lost
        // the race to another node; replaying them would resurrect stale data.
        RecoveryQueue?.OnIncomingInvalidation(message);

        _logger.LogInvalidatingLocalCacheFromRemote(
            message.InstanceId,
            message.Keys?.Length ?? (message.Key is not null ? 1 : 0),
            message.Prefix is not null,
            message.FlushAll
        );

        Interlocked.Increment(ref _invalidateCacheCalls);

        if (message.FlushAll)
        {
            _logger.LogFlushedLocalCache();
            CachingMetrics.RecordInvalidation(
                _metricCacheName,
                CachingMetrics.InvalidationFlush,
                CachingMetrics.DirectionReceive
            );
            _coordinator.EventsHub.OnInvalidation(CacheInvalidationKind.Flush, CacheInvalidationDirection.Receive);
            await _ApplyFlushAsync(message.Timestamp ?? _timeProvider.GetUtcNow(), preservePendingRecovery: true)
                .ConfigureAwait(false);

            return;
        }

        if (message.Clear)
        {
            CachingMetrics.RecordInvalidation(
                _metricCacheName,
                CachingMetrics.InvalidationClear,
                CachingMetrics.DirectionReceive
            );
            _coordinator.EventsHub.OnInvalidation(CacheInvalidationKind.Clear, CacheInvalidationDirection.Receive);
            await _ApplyClearAsync(message.Timestamp ?? _timeProvider.GetUtcNow(), isPeerInvalidation: true)
                .ConfigureAwait(false);

            return;
        }

        if (!string.IsNullOrEmpty(message.Prefix))
        {
            if (RecoveryQueue is null or { IsEmpty: true })
            {
                await _L1ForAll().RemoveByPrefixAsync(message.Prefix, ct).ConfigureAwait(false);

                return;
            }

            // Queued writes are waiting for L2, so drop key by key and keep the ones newer than this message, as the
            // Keys branch below does: a failed sweep is published during the same outage that queues them.
            var l1 = _L1ForAll();
            var staleKeys = (await l1.GetAllKeysByPrefixAsync(message.Prefix, ct).ConfigureAwait(false))
                .Where(key => !_ShouldIgnoreInvalidationFor(key))
                .ToArray();

            if (staleKeys.Length > 0)
            {
                await l1.RemoveAllAsync(staleKeys, ct).ConfigureAwait(false);
            }

            return;
        }

        if (!string.IsNullOrEmpty(message.Tag))
        {
            CachingMetrics.RecordInvalidation(
                _metricCacheName,
                CachingMetrics.InvalidationTag,
                CachingMetrics.DirectionReceive
            );
            _coordinator.EventsHub.OnInvalidation(
                CacheInvalidationKind.Tag,
                CacheInvalidationDirection.Receive,
                message.Tag
            );

            // Family-2 logical invalidation is version-pinned by entry birth time, so a pending recovery write that
            // landed after this invalidation carries a newer CreatedAt and is naturally not invalidated by the older
            // marker.
            await _ApplyTagInvalidationAsync(message.Tag, message.Timestamp ?? _timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            return;
        }

        if (message.Keys is { Length: > 0 })
        {
            var keys = message.Keys;

            if (RecoveryQueue is not null)
            {
                // A key with a surviving recovery item has local intent at least as new as this message (the
                // conflict pass above dropped everything older): wiping its L1 entry would discard the newer
                // local write and make the stamp-verified replay drop itself as obsolete.
                keys = Array.FindAll(keys, key => !_ShouldIgnoreInvalidationFor(key));
            }

            if (keys.Length > 0)
            {
                if (message.Expire)
                {
                    // Logical expiration preserves each peer's fail-safe reserve: expire per key rather than
                    // removing, since there is no bulk logical-expire on the local store.
                    foreach (var key in keys)
                    {
                        await _L1For(key).ExpireAsync(key, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _L1ForAll().RemoveAllAsync(keys, ct).ConfigureAwait(false);
                }
            }

            return;
        }

        if (!string.IsNullOrEmpty(message.Key))
        {
            if (!_ShouldIgnoreInvalidationFor(message.Key))
            {
                if (message.Expire)
                {
                    await _L1For(message.Key).ExpireAsync(message.Key, ct).ConfigureAwait(false);
                }
                else
                {
                    await _L1For(message.Key).RemoveAsync(message.Key, ct).ConfigureAwait(false);
                }
            }

            return;
        }

        _logger.LogUnknownInvalidateCacheMessage();
    }

    #region Private Helpers

    /// <summary>
    /// Applies a tag invalidation to this node, for its own call and for a message from a peer: seeds the markers that
    /// L2 keeps in this process, then the L1 marker.
    /// </summary>
    /// <remarks>
    /// <para>
    /// L2 comes first. A read that runs between the two steps misses L1 and falls through to L2, and unless L2's local
    /// markers have the invalidation by then, it returns the old entry and puts it back into L1. A marker cannot hide an
    /// entry that is still valid, because it only invalidates entries born before <paramref name="invalidatedAt"/>.
    /// </para>
    /// <para>
    /// The seed also covers the originator whose L2 write fails, is skipped by an open circuit, or is cancelled. The old
    /// entries are then still valid in the shared store, and this node must not read back what it has invalidated.
    /// </para>
    /// <para>
    /// Both seeds take the ORIGINATOR's timestamp (raise-only), not this node's clock. Under clock skew, a receiver that
    /// lags the origin would stamp a marker older than the entries it should invalidate. Only an L1 that cannot be seeded
    /// falls back to its own clock.
    /// </para>
    /// <para>
    /// Neither step takes the caller's token. A cancel between them would leave an L1 that still serves the old entries.
    /// </para>
    /// </remarks>
    private async ValueTask _ApplyTagInvalidationAsync(string tag, DateTimeOffset invalidatedAt)
    {
        if (l2Cache is ISeedableTagMarkerCache l2Markers)
        {
            l2Markers.SeedTagMarker(tag, invalidatedAt);
        }

        if (LocalCache is ISeedableTagMarkerCache l1Markers)
        {
            l1Markers.SeedTagMarker(tag, invalidatedAt);
        }
        else
        {
            await _L1ForAll().RemoveByTagAsync(tag, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Applies a clear to this node, in the order <see cref="_ApplyTagInvalidationAsync"/> explains. Both tiers keep their
    /// fail-safe reserves, unlike a flush.
    /// </summary>
    private async ValueTask _ApplyClearAsync(DateTimeOffset invalidatedAt, bool isPeerInvalidation = false)
    {
        if (isPeerInvalidation)
        {
            _RecordPeerClearTimestamp(invalidatedAt);
        }

        if (l2Cache is ISeedableTagMarkerCache l2Markers)
        {
            l2Markers.SeedClearMarker(invalidatedAt);
        }

        if (LocalCache is ISeedableTagMarkerCache l1Markers)
        {
            // A local ClearAsync always postdates earlier local writes, so bump the clear/flush generation. A peer
            // Clear may arrive delayed with an older timestamp than newer pending recovery writes, so it is ordered
            // by timestamp via RecoveryQueue.OnIncomingInvalidation and the seeded L1/L2 clear markers instead.
            if (!isPeerInvalidation)
            {
                _BumpClearOrFlushGeneration();
            }

            // Bump the global L1 fill-ordering generation so an in-flight read from a non-IFactoryCacheStore L2
            // (which has no birth-time metadata) drops its pre-clear fill instead of re-seeding L1 post-clear.
            _ = _L1ForAll();
            l1Markers.SeedClearMarker(invalidatedAt);
        }
        else
        {
            _BumpClearOrFlushGeneration();
            await _L1ForAll().ClearAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Applies a flush to this node, in the order <see cref="_ApplyTagInvalidationAsync"/> explains. The order matters most
    /// here: the physical L1 wipe leaves no marker behind, so nothing would reject an old entry that a read puts back.
    /// </summary>
    private async ValueTask _ApplyFlushAsync(DateTimeOffset invalidatedAt, bool preservePendingRecovery = false)
    {
        // Providers whose flush is physical implement SeedRemoveMarker as a no-op.
        if (l2Cache is ISeedableTagMarkerCache l2Markers)
        {
            l2Markers.SeedRemoveMarker(invalidatedAt);
        }

        if (preservePendingRecovery)
        {
            await _FlushLocalPreservingPendingRecoveryAsync(
                    isSubscriptionGap: false,
                    flushBarrier: invalidatedAt,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            return;
        }

        _BumpClearOrFlushGeneration();
        await _L1ForAll().FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private ValueTask _FlushLocalEntriesAsync(DateTimeOffset? flushBarrier, CancellationToken ct)
    {
        var l1 = _L1ForAll();

        return l1 is IHybridTagHistory history ? history.FlushLocalEntriesAsync(flushBarrier, ct) : l1.FlushAsync(ct);
    }

    private async ValueTask _FlushLocalPreservingPendingRecoveryAsync(
        bool isSubscriptionGap,
        DateTimeOffset? flushBarrier,
        CancellationToken ct
    )
    {
        if (RecoveryQueue is null)
        {
            await _FlushLocalEntriesAsync(flushBarrier, ct).ConfigureAwait(false);
            return;
        }

        await _recoveryFlushGate!.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (isSubscriptionGap)
            {
                _BumpSubscriptionGapFlushGeneration();
            }

            if (RecoveryQueue.IsEmpty)
            {
                await _FlushLocalEntriesAsync(flushBarrier, ct).ConfigureAwait(false);
                return;
            }

            await RecoveryQueue
                .FlushPreservingPendingAsync(token => _FlushLocalEntriesAsync(flushBarrier, token), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _recoveryFlushGate.Release();
        }
    }

    private async ValueTask _PublishInvalidationAsync(
        CacheInvalidationMessage message,
        CancellationToken ct,
        bool queueOnFailure = false,
        long? writeGeneration = null
    )
    {
        // Stamp the publish time so receivers can run the auto-recovery conflict check against it. Replayed
        // invalidations arrive pre-stamped with the original write time so receivers still order them correctly
        // against operations that happened between the original write and its replay.
        if (message.Timestamp is null)
        {
            message = message with { Timestamp = _timeProvider.GetUtcNow() };
        }

        if (!string.Equals(message.CacheName, _invalidationRoutingName, StringComparison.Ordinal))
        {
            message = message with { CacheName = _invalidationRoutingName };
        }

        try
        {
            await backplane.PublishAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!FactoryCacheCoordinator.IsCallerCancellation(ex, ct))
        {
            // Publish failure is non-fatal: other instances may have stale L1 data
            // until their TTL expires. This is acceptable for eventual consistency.
            _logger.LogFailedToPublishCacheInvalidation(
                ex,
                message.Keys?.Length ?? (message.Key is not null ? 1 : 0),
                message.Prefix is not null,
                message.FlushAll
            );

            // Only single-key invalidations from the auto-recovery capture paths are queued for re-publish;
            // every other path keeps today's fire-and-forget behavior.
            if (queueOnFailure && RecoveryQueue is not null && message.Key is not null)
            {
                _QueuePublishRecovery(message, writeGeneration);
            }

            // Fail loud after the log + recovery queueing: self-healing still happens (the queued item replays),
            // but the caller is also informed of the backplane outage. On detached background publish paths this
            // re-throw is observed and logged by the fire-and-forget fault net rather than surfacing to a caller.
            if (cacheOptions.ReThrowBackplaneExceptions)
            {
                throw;
            }
        }
    }

    private bool _ShouldIgnoreInvalidationFor(string key)
    {
        // Only consulted after the OnIncomingInvalidation conflict pass dropped every queued item older than
        // the message, so a surviving item means our pending local operation is at least as new: applying the
        // older foreign invalidation would wipe the newer local state it is about to replay.
        if (RecoveryQueue?.Contains(key) != true)
        {
            return false;
        }

        _logger.LogIgnoredStaleRemoteInvalidation(key);
        return true;
    }

    /// <summary>
    /// Detaches the supplied background L2 work as fire-and-forget and attaches an observe-faulted continuation
    /// so a fault can never become an unobserved task exception (host-crash safe on .NET's escalation policy).
    /// The work itself is expected to handle its own L2/publish failures (recovery routing or best-effort log);
    /// this continuation is the last-resort net for anything that still escapes — mirrors the coordinator's
    /// <c>_ObserveFaultedTask</c> pattern. The lambda must capture every value it needs (key, value, message)
    /// BEFORE calling this so it never touches disposal-racing state after the caller returns.
    /// </summary>
    private void _RunDetached(Func<Task> work, string key)
    {
        Task task;

        try
        {
            task = work();
        }
        catch (Exception exception)
        {
            // A synchronous throw before the first await still must not surface to the (already-returned) caller.
            _logger.LogBackgroundDistributedCacheOperationFailed(exception, key, exception.GetType().Name);
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = task.ContinueWith(
            (faulted, state) =>
            {
                var (logger, faultedKey) = ((ILogger, string))state!;
                logger.LogBackgroundDistributedCacheOperationFailed(
                    faulted.Exception!,
                    faultedKey,
                    faulted.Exception!.GetType().Name
                );
            },
            (_logger, key),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default
        );
    }

    private void _ThrowIfDisposed()
    {
        Ensure.NotDisposed(Volatile.Read(ref _isDisposed) == 1, this);
    }

    private DateTime _GetUtcNow()
    {
        return _timeProvider.GetUtcNow().UtcDateTime;
    }

    private static DateTime _Min(DateTime left, DateTime right)
    {
        return left <= right ? left : right;
    }

    private TimeSpan? _GetLocalExpiration(TimeSpan? expiration)
    {
        if (!cacheOptions.DefaultLocalExpiration.HasValue)
        {
            return expiration;
        }

        return expiration < cacheOptions.DefaultLocalExpiration.Value
            ? expiration
            : cacheOptions.DefaultLocalExpiration;
    }

    #endregion

    #region IAsyncDisposable

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 1)
        {
            return;
        }

        _coordinator.Dispose();

        if (RecoveryQueue is not null)
        {
            // Stop the timer and await any in-flight recovery pass before disposing the queue's token source.
            await RecoveryQueue.DisposeAsync().ConfigureAwait(false);
        }

        _recoveryFlushGate?.Dispose();
    }

    #endregion
}
