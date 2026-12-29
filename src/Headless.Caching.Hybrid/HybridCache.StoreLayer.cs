// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Checks;

namespace Headless.Caching;

// Explicit IFactoryCacheStore implementation: the per-entry store primitives the FactoryCacheCoordinator drives.
// These fan the framed entry descriptor across both tiers (L2 then L1 — reversed when L1 is the compare-and-set
// guarded tier — with the local ceiling applied to L1) and broadcast peer invalidations for value-bearing writes,
// keeping the hybrid in sync with the coordinator's stamps.
public sealed partial class HybridCache
{
    // A ConcurrencyStamp is opaque and store-local: only the tier that minted it can compare it, and a read is
    // served by ONE tier. So the stamp handed to the coordinator is tagged with its tier of origin, and on the way
    // back in the compare-and-set is applied to that tier alone (the other tier is written unconditionally). The
    // tag is what makes the CAS possible at all: an L1 instance-number stamp handed to Redis — or a Redis
    // frame-header stamp handed to the in-memory store — matches nothing and would drop every factory write.
    private const string _L1StampPrefix = "1:";
    private const string _L2StampPrefix = "2:";

    private static string? _TagStamp(string tierPrefix, string? stamp)
    {
        return stamp is null ? null : tierPrefix + stamp;
    }

    // Splits a tier-tagged expected stamp back into the per-tier stamps to enforce. No stamp (a cold miss, or a
    // read that yielded no live entry) means an unconditional write on both tiers, which is what the coordinator
    // asks for when it had no snapshot to guard against.
    private static (string? L1, string? L2) _SplitStamp(string? stamp)
    {
        if (stamp is null)
        {
            return (null, null);
        }

        if (stamp.StartsWith(_L1StampPrefix, StringComparison.Ordinal))
        {
            return (stamp[_L1StampPrefix.Length..], null);
        }

        if (stamp.StartsWith(_L2StampPrefix, StringComparison.Ordinal))
        {
            return (null, stamp[_L2StampPrefix.Length..]);
        }

        return (null, null);
    }

    async ValueTask<CacheStoreEntry<T>> IFactoryCacheStore.TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _GetUtcNow();
        CacheStoreEntry<T>? l1StaleCandidate = null;
        var l1SlidingHit = false;

        // A coordinator re-check repeats this operation's first read, so it records no per-tier metric or event:
        // counting it would report two or three tier misses for one logical miss.
        var recordTierRead = !readOptions.IsRecheck;

        // Per-tier read control: SkipMemoryRead bypasses the L1 read entirely, so the read is served from (or
        // refreshed against) L2 — no L1 hit, no L1 stale reserve, no L1 miss log. A value still read from L2 is
        // promoted into L1 below (promotion is a write, governed by SkipMemoryCacheWrite, not by the read skip).
        if (!readOptions.SkipMemoryRead)
        {
            if (LocalCache is IFactoryCacheStore l1Store)
            {
                var l1Entry = await l1Store
                    .TryGetEntryAsync<T>(key, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                // Tag the stamp at its source so a factory write derived from this snapshot CAS-guards L1.
                l1Entry = l1Entry with { ConcurrencyStamp = _TagStamp(_L1StampPrefix, l1Entry.ConcurrencyStamp) };

                if (l1Entry.IsFresh(now))
                {
                    _logger.LogLocalCacheHit(key);
                    Interlocked.Increment(ref _localCacheHits);

                    if (recordTierRead)
                    {
                        CachingMetrics.RecordRequest(
                            _metricCacheName,
                            CachingMetrics.OperationGet,
                            CachingMetrics.OutcomeHit,
                            CachingMetrics.TierL1
                        );
                        _coordinator.EventsHub.MemoryHub?.OnHit(key);
                    }

                    if (!l1Entry.SlidingExpiration.HasValue)
                    {
                        return l1Entry;
                    }

                    // Sliding entries need the L2 physical cap for safe re-arm. A local entry may be physically
                    // capped by DefaultLocalExpiration, so use it only as a no-rearm fallback if L2 is unavailable.
                    l1SlidingHit = true;
                    l1StaleCandidate = l1Entry with { SlidingExpiration = null };
                }
                else if (l1Entry.IsPhysicallyPresent(now))
                {
                    l1StaleCandidate = l1Entry;
                }
            }
            else
            {
                var l1Value = await LocalCache.GetAsync<T>(key, cancellationToken).ConfigureAwait(false);

                if (l1Value.HasValue)
                {
                    _logger.LogLocalCacheHit(key);
                    Interlocked.Increment(ref _localCacheHits);

                    if (recordTierRead)
                    {
                        CachingMetrics.RecordRequest(
                            _metricCacheName,
                            CachingMetrics.OperationGet,
                            CachingMetrics.OutcomeHit,
                            CachingMetrics.TierL1
                        );
                        _coordinator.EventsHub.MemoryHub?.OnHit(key);
                    }

                    return new CacheStoreEntry<T>(
                        Found: true,
                        IsNull: l1Value.IsNull,
                        Value: l1Value.Value,
                        LogicalExpiresAt: null,
                        PhysicalExpiresAt: null,
                        SlidingExpiration: null
                    );
                }
            }

            if (!l1SlidingHit && recordTierRead)
            {
                _logger.LogLocalCacheMiss(key);
                CachingMetrics.RecordRequest(
                    _metricCacheName,
                    CachingMetrics.OperationGet,
                    CachingMetrics.OutcomeMiss,
                    CachingMetrics.TierL1
                );
                _coordinator.EventsHub.MemoryHub?.OnMiss(key);
            }
        }

        // Per-tier read control: SkipDistributedRead bypasses the L2 read, so the read is served from whatever L1
        // yielded (a fresh sliding value with no re-arm, a stale reserve, or a miss that falls through to the
        // factory). Both flags set therefore reads neither tier and returns a miss, matching SkipCacheRead.
        if (readOptions.SkipDistributedRead)
        {
            return l1StaleCandidate ?? CacheStoreEntry<T>.NotFound;
        }

        var timeoutKind = l1StaleCandidate is not null
            ? DistributedCacheTimeoutKind.Soft
            : DistributedCacheTimeoutKind.Hard;

        if (l2Cache is not IFactoryCacheStore l2Store)
        {
            var plainL1Generation = _CaptureL1Generation(key);

            var plainL2Read = await _ReadFromL2Async(
                    key,
                    ct => l2Cache.GetWithExpirationAsync<T>(key, ct),
                    _SelectDistributedReadTimeout(
                        hasLocalFallback: l1StaleCandidate is not null,
                        softCanDegradeToMiss: false
                    ),
                    timeoutKind,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!plainL2Read.IsSuccess)
            {
                if (plainL2Read.Exception is { } exception)
                {
                    _logger.LogFailedToReadFromL2Cache(exception, key);
                }

                if (recordTierRead)
                {
                    CachingMetrics.RecordRequest(
                        _metricCacheName,
                        CachingMetrics.OperationGet,
                        CachingMetrics.OutcomeMiss,
                        CachingMetrics.TierL2
                    );
                    _coordinator.EventsHub.DistributedHub?.OnMiss(key);
                }

                if (
                    l1StaleCandidate is { } fallback
                    && plainL2Read.Status
                        is DistributedCacheReadStatus.TimedOut
                            or DistributedCacheReadStatus.CircuitOpen
                )
                {
                    return fallback with { ServeStaleImmediately = true };
                }

                return l1StaleCandidate ?? CacheStoreEntry<T>.NotFound;
            }

            var plainValue = plainL2Read.Value.Value;

            if (recordTierRead)
            {
                CachingMetrics.RecordRequest(
                    _metricCacheName,
                    CachingMetrics.OperationGet,
                    plainValue.HasValue ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
                    CachingMetrics.TierL2
                );

                if (plainValue.HasValue)
                {
                    _coordinator.EventsHub.DistributedHub?.OnHit(key);
                }
                else
                {
                    _coordinator.EventsHub.DistributedHub?.OnMiss(key);
                }
            }

            if (!plainValue.HasValue)
            {
                return l1StaleCandidate ?? CacheStoreEntry<T>.NotFound;
            }

            if (!readOptions.SkipMemoryWrite)
            {
                var localExpiration = _GetLocalExpiration(plainL2Read.Value.Expiration);
                await _PromoteValueToLocalAsync(
                        key,
                        plainValue.Value,
                        localExpiration,
                        plainL1Generation,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            var expiresAt = plainL2Read.Value.Expiration is { } remaining ? now.SafeAdd(remaining) : (DateTime?)null;

            return new CacheStoreEntry<T>(
                Found: true,
                IsNull: plainValue.IsNull,
                Value: plainValue.Value,
                LogicalExpiresAt: expiresAt,
                PhysicalExpiresAt: expiresAt,
                SlidingExpiration: null
            );
        }

        using var tagPublication = _TrackTagPublication();
        var l1Generation = _CaptureL1Generation(key);

        var l2Read = await _ReadFromL2Async(
                key,
                ct => l2Store.TryGetEntryAsync<T>(key, cancellationToken: ct),
                _SelectDistributedReadTimeout(
                    hasLocalFallback: l1StaleCandidate is not null,
                    softCanDegradeToMiss: false
                ),
                timeoutKind,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!l2Read.IsSuccess)
        {
            if (l2Read.Exception is { } exception)
            {
                _logger.LogFailedToReadFromL2Cache(exception, key);
            }

            if (recordTierRead)
            {
                CachingMetrics.RecordRequest(
                    _metricCacheName,
                    CachingMetrics.OperationGet,
                    CachingMetrics.OutcomeMiss,
                    CachingMetrics.TierL2
                );
                _coordinator.EventsHub.DistributedHub?.OnMiss(key);
            }

            if (
                l1StaleCandidate is { } fallback
                && l2Read.Status is DistributedCacheReadStatus.TimedOut or DistributedCacheReadStatus.CircuitOpen
            )
            {
                return fallback with { ServeStaleImmediately = true };
            }

            return l1StaleCandidate ?? CacheStoreEntry<T>.NotFound;
        }

        // Tag the stamp at its source so a factory write derived from this snapshot CAS-guards L2 (see _SplitStamp).
        var l2Entry = l2Read.Value with
        {
            ConcurrencyStamp = _TagStamp(_L2StampPrefix, l2Read.Value.ConcurrencyStamp),
        };

        if (recordTierRead)
        {
            CachingMetrics.RecordRequest(
                _metricCacheName,
                CachingMetrics.OperationGet,
                l2Entry.Found ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
                CachingMetrics.TierL2
            );

            if (l2Entry.Found)
            {
                _coordinator.EventsHub.DistributedHub?.OnHit(key);
            }
            else
            {
                _coordinator.EventsHub.DistributedHub?.OnMiss(key);
            }
        }

        // Only promote a logically-fresh L2 entry into L1. Promoting a stale (logically-expired) reserve on
        // every fail-safe read amplifies L1 writes under stampede and can overwrite a newer L1 stale reserve.
        // The coordinator still receives the returned l2Entry as its stale candidate, so fail-safe serving of
        // an L2 reserve is unaffected — it simply is not re-cached into L1.
        if (
            !readOptions.SkipMemoryWrite
            && l2Entry.IsFresh(now)
            && LocalCache is IFactoryCacheStore l1StoreForPromotion
        )
        {
            await _PromoteReadToLocalAsync(l1StoreForPromotion, key, l2Entry, l1Generation, cancellationToken)
                .ConfigureAwait(false);
        }

        return l2Entry.Found ? l2Entry : l1StaleCandidate ?? CacheStoreEntry<T>.NotFound;
    }

    async ValueTask<CacheStoreEntry<T>[]> IFactoryCacheStore.TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        // This path is reached only when a HybridCache is nested as another HybridCache's L2 store — a rare
        // configuration. Composing the batch faithfully would need per-key timeout kinds (Hard when a key has no L1
        // fallback, Soft when it does), a per-index serve-stale decision, and a per-index promotion gate, none of
        // which collapse into one bulk L2 timeout boundary without diverging from the single-key contract. So we
        // resolve each key SEQUENTIALLY through the single-key primitive, which preserves that contract exactly.
        // Marker efficiency is still bounded, not O(N): each leaf tier's marker cache is process-local and shared,
        // so sequential reads warm it once instead of racing it concurrently (the concurrent race was the original
        // #554 storm). The common non-nested topology never reaches here — the outer HybridCache's L2 is a leaf
        // store (Redis/InMemory) whose own bulk primitive does the single-prefetch O(1) marker read.
        var self = (IFactoryCacheStore)this;
        var result = new CacheStoreEntry<T>[keys.Count];

        for (var i = 0; i < keys.Count; i++)
        {
            result[i] = await self.TryGetEntryAsync<T>(keys[i], readOptions, cancellationToken).ConfigureAwait(false);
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

        return _SetEntryCoreAsync(key, entry, cancellationToken);
    }

    private async ValueTask<bool> _SetEntryCoreAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
    {
        // The coordinator's expected stamp identifies a snapshot from exactly one tier; route it to that tier so
        // its compare-and-set actually runs (a late factory must not resurrect a concurrently removed key).
        var (expectedL1Stamp, expectedL2Stamp) = _SplitStamp(entry.ExpectedConcurrencyStamp);
        var clearOrFlushGeneration = _CaptureClearOrFlushGeneration();
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();
        var writeTimestamp = _timeProvider.GetUtcNow();

        // Background path: the GetOrAdd factory write-through is the highest-value detach target. An L2-origin
        // concurrency stamp must stay on the synchronous guarded-tier-first path below: committing L1 before the
        // L2 CAS would resurrect a value when a concurrent remove wins the CAS, and this instance ignores its own
        // invalidation message. For all other writes, write L1 synchronously (capturing the physical stamp the
        // recovery replay verifies against), then detach the L2 write + recovery bookkeeping + publish under
        // CancellationToken.None so a caller token going away cannot abandon the L2 mirror. The descriptor is
        // already captured by value (the SetEntryAsync forwarder copies the `in` parameter), so the lambda owns
        // immutable state.
        if (cacheOptions.AllowBackgroundDistributedCacheOperations && expectedL2Stamp is null)
        {
            var (
                localCommitted,
                localPhysicalStamp,
                localConcurrencyStamp,
                localGeneration,
                localSubscriptionGapFlushGeneration
            ) = await _WriteSetEntryToLocalAsync(key, entry, expectedL1Stamp, cancellationToken).ConfigureAwait(false);

            if (!localCommitted)
            {
                return false;
            }

            _RunDetached(
                () =>
                    _SetEntryL2TailAsync(
                        key,
                        entry,
                        localPhysicalStamp,
                        localConcurrencyStamp,
                        localGeneration,
                        clearOrFlushGeneration,
                        localSubscriptionGapFlushGeneration,
                        expectedL2Stamp,
                        writeGeneration,
                        writeTimestamp
                    ),
                key
            );

            return true;
        }

        // Write the compare-and-set-guarded tier FIRST so a lost CAS aborts before the other tier is touched — a
        // late factory that lost the race must land on neither tier. At most one tier is guarded (the stamp
        // identifies a single snapshot), so this is an either/or ordering, not a two-phase commit.
        var guardedTierIsL1 = expectedL1Stamp is not null;
        DateTime? physicalStamp = null;
        string? concurrencyStamp = null;
        (long Global, long Key) l1Generation = default;
        var subscriptionGapFlushGeneration = 0L;

        // The caller's token reaches the first tier that is written: once that one holds the value, a caller that
        // cancels must not keep it from the other tier and the peers. A restamp is the exception. It changes no value
        // and publishes nothing, and the background refresh ceiling must be able to stop one whose L2 write hangs.
        var l1TakesNewValue = guardedTierIsL1 && !entry.SkipMemoryCacheWrite && !entry.IsRestamp;
        var l2Token = l1TakesNewValue ? CancellationToken.None : cancellationToken;

        if (guardedTierIsL1 && !await _TryWriteLocalAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // Per-call tier control: skip the L2 (distributed) write entirely. No recovery replay is queued (the skip
        // is intentional, not a failure), and the peer-invalidation publish below is skipped together with it —
        // a value that never reached L2 has no shared copy for peers to invalidate against.
        var (skipL2, l2WriteSucceeded, l2WriteConditionFailed) = await _WriteL2EntryAsync(
                entry,
                key,
                expectedL2Stamp,
                l2Token
            )
            .ConfigureAwait(false);

        if (!skipL2 && l2WriteConditionFailed)
        {
            return false;
        }

        if (!guardedTierIsL1)
        {
            var serializeLocalAndRecovery =
                RecoveryQueue is not null && !entry.SkipDistributedCacheWrite && !l2WriteSucceeded;

            if (serializeLocalAndRecovery)
            {
                await _recoveryFlushGate!.WaitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    if (!await _TryWriteLocalAsync(CancellationToken.None).ConfigureAwait(false))
                    {
                        return false;
                    }

                    await _QueueFramedWriteRecoveryAsync(
                            key,
                            entry,
                            physicalStamp,
                            concurrencyStamp,
                            l1Generation,
                            clearOrFlushGeneration,
                            subscriptionGapFlushGeneration,
                            writeGeneration,
                            writeTimestamp
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    _recoveryFlushGate.Release();
                }

                if (!entry.IsRestamp)
                {
                    await _PublishInvalidationAsync(
                            new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                            CancellationToken.None,
                            queueOnFailure: true,
                            writeGeneration: writeGeneration
                        )
                        .ConfigureAwait(false);
                }

                return true;
            }

            if (!await _TryWriteLocalAsync(CancellationToken.None).ConfigureAwait(false))
            {
                return false;
            }
        }

        await _ApplyL2WriteRecoveryAndPublishAsync(
                key,
                entry,
                l2WriteSucceeded,
                physicalStamp,
                concurrencyStamp,
                l1Generation,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration,
                writeGeneration,
                writeTimestamp
            )
            .ConfigureAwait(false);

        return true;

        async ValueTask<bool> _TryWriteLocalAsync(CancellationToken ct)
        {
            var (committed, stamp, l1ConcurrencyStamp, generation, gapFlushGeneration) =
                await _WriteSetEntryToLocalAsync(key, entry, expectedL1Stamp, ct).ConfigureAwait(false);
            physicalStamp = stamp;
            concurrencyStamp = l1ConcurrencyStamp;
            l1Generation = generation;
            subscriptionGapFlushGeneration = gapFlushGeneration;

            return committed;
        }
    }

    /// <summary>
    /// Writes the framed entry into L1 (bounded by the local ceiling), returning the physical stamp actually
    /// written so the auto-recovery replay can detect that the L1 entry was later replaced. Shared by the
    /// synchronous and background <see cref="_SetEntryCoreAsync{T}"/> flows so both write L1 identically.
    /// <paramref name="expectedConcurrencyStamp"/> is non-<see langword="null"/> only when the coordinator's
    /// snapshot came from L1; the write is then a compare-and-set and an uncommitted result means the CAS lost.
    /// </summary>
    private async ValueTask<(
        bool Committed,
        DateTime? PhysicalStamp,
        string? ConcurrencyStamp,
        (long Global, long Key) L1Generation,
        long SubscriptionGapFlushGeneration
    )> _WriteSetEntryToLocalAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        string? expectedConcurrencyStamp,
        CancellationToken cancellationToken
    )
    {
        var subscriptionGapFlushGeneration = _CaptureSubscriptionGapFlushGeneration();

        // Bump the key's L1 generation before mutating (or even on L2-only writes) so any concurrent in-flight
        // stale L2 read drops its fill instead of overwriting this newer write.
        _ = _L1For(key, out var l1Generation);

        // Per-call tier control: skip the L1 (memory) write entirely. The L2 mirror and the peer invalidation
        // publish still run, so peers drop their stale L1 copy even though this node wrote nothing to L1.
        if (entry.SkipMemoryCacheWrite)
        {
            return (true, null, null, l1Generation, subscriptionGapFlushGeneration);
        }

        if (LocalCache is IFactoryCacheStore l1Store)
        {
            var l1Entry = new CacheStoreEntry<T>(
                Found: true,
                IsNull: entry.IsNull,
                Value: entry.IsNull ? default : entry.Value,
                LogicalExpiresAt: entry.LogicalExpiresAt,
                PhysicalExpiresAt: entry.PhysicalExpiresAt,
                SlidingExpiration: entry.SlidingExpiration
            )
            {
                EagerRefreshAt = entry.EagerRefreshAt,
                ETag = entry.ETag,
                LastModifiedAt = entry.LastModifiedAt,
                CreatedAt = entry.CreatedAt,
                TagTimestampResolutionTicks = entry.TagTimestampResolutionTicks,
                ThrottledUntil = entry.ThrottledUntil,
                Tags = entry.Tags,
            };

            var (localCommitted, physicalStamp, stampedConcurrencyStamp) = await _SetLocalEntryAsync(
                    l1Store,
                    key,
                    l1Entry,
                    expectedConcurrencyStamp,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // An unconditional L1 write that the store declined (an oversized entry under MaxEntrySize, say) stays
            // best-effort: L2 still holds the value, so the operation as a whole succeeded. Only a CAS we actually
            // asked for reports failure, which is what the coordinator logs as a lost write.
            if (expectedConcurrencyStamp is not null && !localCommitted)
            {
                return (false, null, null, l1Generation, subscriptionGapFlushGeneration);
            }

            if (!localCommitted)
            {
                return (true, null, null, l1Generation, subscriptionGapFlushGeneration);
            }

            var concurrencyStamp = stampedConcurrencyStamp;

            if (concurrencyStamp is null && RecoveryQueue is not null && !entry.SkipDistributedCacheWrite)
            {
                concurrencyStamp = await _TryReadL1ConcurrencyStampAsync<T>(l1Store, key).ConfigureAwait(false);
            }

            return (true, physicalStamp, concurrencyStamp, l1Generation, subscriptionGapFlushGeneration);
        }

        await LocalCache
            .UpsertAsync(
                key,
                entry.IsNull ? default : entry.Value,
                _GetLocalExpiration(_ComputePlainUpsertExpiration(in entry)),
                cancellationToken
            )
            .ConfigureAwait(false);

        return (true, null, null, l1Generation, subscriptionGapFlushGeneration);
    }

    private async Task _SetEntryL2TailAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        DateTime? l1PhysicalStamp,
        string? l1ConcurrencyStamp,
        (long Global, long Key) l1Generation,
        long clearOrFlushGeneration,
        long subscriptionGapFlushGeneration,
        string? expectedL2Stamp,
        long? writeGeneration,
        DateTimeOffset writeTimestamp
    )
    {
        // Per-call tier control: skip the L2 write (and its recovery bookkeeping) when requested; the publish
        // below is kept as-is so peers still drop their stale L1.
        // Runs under CancellationToken.None: the caller's token is gone (detached background path).
        var (skipL2, l2WriteSucceeded, l2WriteConditionFailed) = await _WriteL2EntryAsync(
                entry,
                key,
                expectedL2Stamp,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        if (!skipL2 && l2WriteConditionFailed)
        {
            // The conditional L2 write lost to a concurrent writer, but L1 on this node was already committed
            // with our value (synchronous path, before this detached tail ran). Publish so peers drop their
            // now-stale L1 — skip restamps, which do not change the value. The winning writer publishing too is
            // harmless (idempotent invalidation); a stale peer until TTL is not.
            if (!entry.IsRestamp)
            {
                await _PublishInvalidationAsync(
                        new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                        CancellationToken.None,
                        queueOnFailure: true,
                        writeGeneration: writeGeneration
                    )
                    .ConfigureAwait(false);
            }

            return;
        }

        await _ApplyL2WriteRecoveryAndPublishAsync(
                key,
                entry,
                l2WriteSucceeded,
                l1PhysicalStamp,
                l1ConcurrencyStamp,
                l1Generation,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration,
                writeGeneration,
                writeTimestamp
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Shared tail of the synchronous (<see cref="_SetEntryCoreAsync{T}"/>) and detached-background
    /// (<see cref="_SetEntryL2TailAsync{T}"/>) write paths once the L2 write outcome is known and L1 is committed:
    /// routes a failed L2 write to the recovery queue (or records success), then publishes the peer invalidation.
    /// The two callers differ only in the physical stamp source (their own L1 write); the divergent condition-failed
    /// handling stays in each caller. The publish runs <em>after</em> the recovery bookkeeping so a queued
    /// publish-recovery item cannot be cleared by this write's own L2 success.
    /// </summary>
    /// <remarks>
    /// Factory value-writes (cold-miss fresh write, soft-timeout background completion, eager refresh, conditional
    /// Modified) invalidate peers' L1 exactly like the explicit-upsert path. Metadata-only restamps (NotModified
    /// extension, fail-safe throttle, eager-refresh gate) are skipped: peers' cached bytes are identical, so
    /// invalidating them would only force pointless L2 re-reads. The publish does not depend on
    /// <see cref="CacheStoreEntryWrite{T}.SkipDistributedCacheWrite"/>: a fresh value means peers' copies are stale,
    /// so they must drop their L1 even when this node wrote only one tier.
    /// </remarks>
    private async ValueTask _ApplyL2WriteRecoveryAndPublishAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        bool l2WriteSucceeded,
        DateTime? l1PhysicalStamp,
        string? l1ConcurrencyStamp,
        (long Global, long Key) l1Generation,
        long clearOrFlushGeneration,
        long subscriptionGapFlushGeneration,
        long? writeGeneration,
        DateTimeOffset writeTimestamp
    )
    {
        // Only SkipDistributedCacheWrite suppresses auto-recovery: a write skipped because the L2 circuit breaker
        // is open must still queue for replay once L2 recovers.
        if (RecoveryQueue is not null && !entry.SkipDistributedCacheWrite)
        {
            if (l2WriteSucceeded)
            {
                RecoveryQueue.OnSuccessfulL2Operation(key, writeGeneration);
            }
            else
            {
                // Degraded mode: the caller already succeeded against L1; queue the L2 write for replay. The
                // expected stamp is dropped: it identifies a snapshot read before this write, so replaying it
                // against L2 minutes later would compare a stamp no leaf store can still match (and a Redis leaf
                // rejects the hybrid's tagged form outright). The queued item's L1 stamp guard is what keeps a
                // superseded replay from landing.
                await _recoveryFlushGate!.WaitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    await _QueueFramedWriteRecoveryAsync(
                            key,
                            entry,
                            l1PhysicalStamp,
                            l1ConcurrencyStamp,
                            l1Generation,
                            clearOrFlushGeneration,
                            subscriptionGapFlushGeneration,
                            writeGeneration,
                            writeTimestamp
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    _recoveryFlushGate.Release();
                }
            }
        }

        if (!entry.IsRestamp)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                    CancellationToken.None,
                    queueOnFailure: true,
                    writeGeneration: writeGeneration
                )
                .ConfigureAwait(false);
        }
    }

    ValueTask IFactoryCacheStore.TryRearmSlidingAsync(
        string key,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    ) => _RearmSlidingAsync(key, l2Stamp: null, slidingExpiration, physicalExpiresAt, now, cancellationToken);

    ValueTask ISnapshotSlidingCacheStore.TryRearmSlidingIfCurrentAsync(
        string key,
        string concurrencyStamp,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    ) =>
        _RearmSlidingAsync(
            key,
            _SplitStamp(concurrencyStamp).L2,
            slidingExpiration,
            physicalExpiresAt,
            now,
            cancellationToken
        );

    private async ValueTask _RearmSlidingAsync(
        string key,
        string? l2Stamp,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // Re-arm both tiers. L2 carries the authoritative physical cap; L1's own re-arm bounds the new
        // logical deadline by its locally-capped entry metadata, so passing the L2 cap is safe. L2 is best-effort
        // (a remote hiccup must not fail the read); L1 is in-process and effectively infallible.
        if (l2Cache is IFactoryCacheStore l2Store && _IsDistributedCacheCircuitClosed())
        {
            try
            {
                if (l2Stamp is not null && l2Store is ISnapshotSlidingCacheStore snapshotStore)
                {
                    await snapshotStore
                        .TryRearmSlidingIfCurrentAsync(
                            key,
                            l2Stamp,
                            slidingExpiration,
                            physicalExpiresAt,
                            now,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await l2Store
                        .TryRearmSlidingAsync(key, slidingExpiration, physicalExpiresAt, now, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);
            }
        }

        if (LocalCache is IFactoryCacheStore l1Store)
        {
            await l1Store
                .TryRearmSlidingAsync(key, slidingExpiration, physicalExpiresAt, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private ValueTask _RearmDirectSlidingHitAsync<T>(
        string key,
        CacheStoreEntry<T> entry,
        DateTime now,
        CancellationToken cancellationToken
    ) =>
        entry.SlidingExpiration is { } window && entry.PhysicalExpiresAt is { } cap
            ? _RearmSlidingAsync(key, entry.ConcurrencyStamp, window, cap, now, cancellationToken)
            : ValueTask.CompletedTask;

    /// <summary>
    /// Dispatches the L2 write for a framed entry: evaluates the circuit, routes to
    /// <see cref="IFactoryCacheStore"/> or <see cref="IRemoteCache"/>, trips the circuit on
    /// unhandled exceptions, and returns whether the write was skipped, succeeded, or failed
    /// with a condition mismatch.
    /// </summary>
    /// <remarks>
    /// Caller-specific concerns (recovery-queue routing, peer-invalidation publish, L1 write) are
    /// NOT handled here — each caller keeps those locally because they differ between
    /// <see cref="_SetEntryCoreAsync{T}"/> and <see cref="_SetEntryL2TailAsync{T}"/>.
    /// <para>
    /// The <paramref name="ct"/> must be <see cref="CancellationToken.None"/> when called from the
    /// detached background tail (<see cref="_SetEntryL2TailAsync{T}"/>), and on the synchronous path when
    /// L1 already holds a new value; pass the caller's real token otherwise.
    /// </para>
    /// </remarks>
    private async ValueTask<(bool SkipL2, bool Succeeded, bool ConditionFailed)> _WriteL2EntryAsync<T>(
        CacheStoreEntryWrite<T> entry,
        string key,
        string? expectedL2Stamp,
        CancellationToken ct
    )
    {
        var skipL2 = entry.SkipDistributedCacheWrite || !_IsDistributedCacheCircuitClosed();

        if (skipL2)
        {
            return (SkipL2: true, Succeeded: false, ConditionFailed: false);
        }

        // Replace the tier-tagged composite with the untagged L2 stamp (null when the coordinator's snapshot came
        // from L1, since an L1 stamp means nothing to L2): the leaf store must never see the hybrid's tag.
        var l2Entry = entry with { ExpectedConcurrencyStamp = expectedL2Stamp };

        if (l2Cache is IFactoryCacheStore l2Store)
        {
            try
            {
                var succeeded = await l2Store.SetEntryAsync(key, in l2Entry, ct).ConfigureAwait(false);
                return (SkipL2: false, Succeeded: succeeded, ConditionFailed: !succeeded);
            }
            catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, ct))
            {
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);

                if (cacheOptions.ReThrowDistributedCacheExceptions)
                {
                    throw;
                }

                return (SkipL2: false, Succeeded: false, ConditionFailed: false);
            }
        }

        var expiresIn = _ComputePlainUpsertExpiration(in entry);

        try
        {
            await l2Cache.UpsertAsync(key, entry.IsNull ? default : entry.Value, expiresIn, ct).ConfigureAwait(false);
            return (SkipL2: false, Succeeded: true, ConditionFailed: false);
        }
        catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, ct))
        {
            _OpenDistributedCacheCircuit(exception, key);
            _logger.LogFailedToWriteToL2Cache(exception, key);

            if (cacheOptions.ReThrowDistributedCacheExceptions)
            {
                throw;
            }

            return (SkipL2: false, Succeeded: false, ConditionFailed: false);
        }
    }

    /// <summary>
    /// Writes an entry into L1 bounded by the local ceiling. Returns whether the store committed the write and the
    /// physical expiration stamp actually written (auto-recovery uses it to detect that the L1 entry was replaced);
    /// the stamp is <see langword="null"/> when the write was skipped. Read-path promotions pass no
    /// <paramref name="expectedConcurrencyStamp"/> and ignore the committed flag; the factory write path passes the
    /// L1 stamp it read so the write becomes a compare-and-set.
    /// </summary>
    private async ValueTask<(bool Committed, DateTime? PhysicalStamp, string? ConcurrencyStamp)> _SetLocalEntryAsync<T>(
        IFactoryCacheStore l1Store,
        string key,
        CacheStoreEntry<T> entry,
        string? expectedConcurrencyStamp,
        CancellationToken cancellationToken
    )
    {
        if (!entry.Found)
        {
            return (false, null, null);
        }

        // Redis can confirm that a sliding entry is live without exposing its current idle deadline.
        // A local copy would need that deadline as well as the absolute cap to expire correctly.
        if (entry.SlidingExpiration.HasValue && (!entry.LogicalExpiresAt.HasValue || !entry.PhysicalExpiresAt.HasValue))
        {
            return (false, null, null);
        }

        var now = _GetUtcNow();
        var localCeiling = cacheOptions.DefaultLocalExpiration.HasValue
            ? now.SafeAdd(cacheOptions.DefaultLocalExpiration.Value)
            : (DateTime?)null;

        // Legacy/unframed L2 entries carry no expiration metadata. Promote them into L1 bounded by the local
        // ceiling so they cannot pin process memory indefinitely; without a configured ceiling there is no finite
        // bound to apply, so skip rather than cache a never-expiring entry locally.
        if (!entry.LogicalExpiresAt.HasValue || !entry.PhysicalExpiresAt.HasValue)
        {
            if (!localCeiling.HasValue)
            {
                return (false, null, null);
            }

            var ceiling = entry.PhysicalExpiresAt is { } physical
                ? _Min(localCeiling.Value, physical)
                : localCeiling.Value;
            var ceilingWrite = new CacheStoreEntryWrite<T>
            {
                Value = entry.Value,
                IsNull = entry.IsNull,
                LogicalExpiresAt = ceiling,
                PhysicalExpiresAt = ceiling,
                SlidingExpiration = null,
                EagerRefreshAt = entry.EagerRefreshAt,
                ETag = entry.ETag,
                LastModifiedAt = entry.LastModifiedAt,
                // Carry the birth time into L1 so Family-2 tag/clear markers version-pin the local copy correctly
                // (a null CreatedAt would bias the promoted entry to invalidated under any marker).
                CreatedAt = entry.CreatedAt,
                TagTimestampResolutionTicks = entry.TagTimestampResolutionTicks,
                // Carry the fail-safe throttle window too, so L1 holds back a failing factory on an invalidated
                // reserve exactly as L2 does.
                ThrottledUntil = entry.ThrottledUntil,
                Tags = entry.Tags,
                ExpectedConcurrencyStamp = expectedConcurrencyStamp,
            };

            if (l1Store is IStampedCacheStore stampedCeilingStore)
            {
                var (ceilingCommitted, ceilingStamp) = await stampedCeilingStore
                    .SetEntryWithStampAsync(key, in ceilingWrite, cancellationToken)
                    .ConfigureAwait(false);
                return (ceilingCommitted, ceilingWrite.PhysicalExpiresAt, ceilingStamp);
            }

            var legacyCeilingCommitted = await l1Store
                .SetEntryAsync(key, in ceilingWrite, cancellationToken)
                .ConfigureAwait(false);

            return (legacyCeilingCommitted, ceilingWrite.PhysicalExpiresAt, null);
        }

        var logicalExpiresAt = localCeiling.HasValue
            ? _Min(entry.LogicalExpiresAt.Value, localCeiling.Value)
            : entry.LogicalExpiresAt.Value;
        var physicalExpiresAt = localCeiling.HasValue
            ? _Min(entry.PhysicalExpiresAt.Value, localCeiling.Value)
            : entry.PhysicalExpiresAt.Value;

        var localWrite = new CacheStoreEntryWrite<T>
        {
            Value = entry.Value,
            IsNull = entry.IsNull,
            LogicalExpiresAt = logicalExpiresAt,
            PhysicalExpiresAt = physicalExpiresAt,
            SlidingExpiration = entry.SlidingExpiration,
            EagerRefreshAt = entry.EagerRefreshAt,
            ETag = entry.ETag,
            LastModifiedAt = entry.LastModifiedAt,
            // Carry the birth time into L1 so Family-2 tag/clear markers version-pin the local copy correctly
            // (a null CreatedAt would bias the promoted entry to invalidated under any marker).
            CreatedAt = entry.CreatedAt,
            TagTimestampResolutionTicks = entry.TagTimestampResolutionTicks,
            // Carry the fail-safe throttle window too, so L1 holds back a failing factory on an invalidated
            // reserve exactly as L2 does.
            ThrottledUntil = entry.ThrottledUntil,
            Tags = entry.Tags,
            ExpectedConcurrencyStamp = expectedConcurrencyStamp,
        };

        if (l1Store is IStampedCacheStore stampedStore)
        {
            var (stampedCommitted, concurrencyStamp) = await stampedStore
                .SetEntryWithStampAsync(key, in localWrite, cancellationToken)
                .ConfigureAwait(false);
            return (stampedCommitted, localWrite.PhysicalExpiresAt, concurrencyStamp);
        }

        var committed = await l1Store.SetEntryAsync(key, in localWrite, cancellationToken).ConfigureAwait(false);

        return (committed, localWrite.PhysicalExpiresAt, null);
    }

    /// <summary>
    /// Zero-intermediate-copy buffer read. Mirrors <see cref="GetAsync{T}"/>'s tier composition exactly: an L1 hit
    /// returns straight from L1 (zero-intermediate-copy when L1 implements <see cref="IBufferCache"/> — the stored
    /// bytes flow into <paramref name="destination"/> without a typed deserialize), and an L1 miss falls through to
    /// the same <see cref="_ReadFromL2Async{T}"/> wrapper (circuit breaker, soft timeout, degrade-to-miss) before
    /// seeding L1. Expiry, sliding re-arm, and Family-2 tag/clear invalidation are applied identically because the
    /// per-tier reads are the same primitives the generic path uses.
    /// </summary>
    /// <remarks>
    /// The cold L1-miss -> L2 path materializes the L2 payload as a <c>byte[]</c> so it can both seed L1 — which
    /// retains an owned array — and write to <paramref name="destination"/>. Two copies on this cold path are
    /// inherent to populating two tiers; the L1-hit hot path stays single-copy. When both tiers implement
    /// <see cref="IFactoryCacheStore"/> the read goes through the framed <c>TryGetEntryAsync&lt;byte[]&gt;</c>
    /// primitive — the same one the generic cold path uses — so the one round-trip yields the bytes plus expiration
    /// AND the Tags + CreatedAt the L1 seed needs to stay version-pinned for Family-2 tag/clear invalidation;
    /// otherwise it falls back to the typed <c>GetWithExpirationAsync&lt;byte[]&gt;</c> read (bytes + expiration
    /// only, the most a non-framed L2 exposes). Routing through L2's own
    /// <see cref="IBufferCache.TryGetToAsync"/> is deliberately avoided: it would write the buffer but leave nothing
    /// to seed L1 with.
    /// </remarks>
    public async ValueTask<bool> TryGetToAsync(
        string key,
        IBufferWriter<byte> destination,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        // L1 hit (hot path): when L1 supports the buffer contract, its TryGetToAsync applies the same expiry,
        // sliding re-arm, and tag/clear-invalidation checks the generic L1 read does, and writes the stored bytes
        // straight into destination — fully zero-intermediate-copy.
        if (LocalCache is IBufferCache l1Buffer)
        {
            if (await l1Buffer.TryGetToAsync(key, destination, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogLocalCacheHit(key);
                Interlocked.Increment(ref _localCacheHits);
                return true;
            }
        }
        else
        {
            // L1 lacks the buffer contract: mirror the generic L1 read and write the materialized bytes out.
            var l1Value = await LocalCache.GetAsync<byte[]>(key, cancellationToken).ConfigureAwait(false);

            if (l1Value is { HasValue: true, Value: { } l1Bytes })
            {
                _logger.LogLocalCacheHit(key);
                Interlocked.Increment(ref _localCacheHits);
                destination.Write(l1Bytes);
                return true;
            }
        }

        _logger.LogLocalCacheMiss(key);

        // L1 miss -> L2. When both tiers speak the framed-entry contract, route the cold read through the same
        // entry-returning primitive the generic cold path (IFactoryCacheStore.TryGetEntryAsync) uses: it yields the
        // bytes plus expiration AND the Tags + CreatedAt the L1 seed needs in ONE round-trip, so the seeded L1 entry
        // is version-pinned for Family-2 tag/clear invalidation. The legacy GetWithExpirationAsync<byte[]> read
        // returns no tag metadata, so it would seed a tagless L1 entry that EvictByTagAsync can never invalidate.
        if (l2Cache is IFactoryCacheStore l2Store && LocalCache is IFactoryCacheStore l1StoreForSeed)
        {
            return await _BufferColdReadFromFramedL2Async(key, destination, l2Store, l1StoreForSeed, cancellationToken)
                .ConfigureAwait(false);
        }

        // Fallback: L2 (or L1) lacks the framed-entry contract, so no tag-carrying single-read primitive is
        // available. The typed byte[] read yields the bytes plus expiration in one round-trip; seed L1 tagless
        // (the only metadata L2 exposes here) exactly as GetAsync<T> does, then write the same bytes out.
        var l1Generation = _CaptureL1Generation(key);

        var l2Read = await _ReadFromL2Async(
                key,
                ct => l2Cache.GetWithExpirationAsync<byte[]>(key, ct),
                _SelectDistributedReadTimeout(hasLocalFallback: false, softCanDegradeToMiss: true),
                DistributedCacheTimeoutKind.Soft,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!l2Read.IsSuccess)
        {
            if (l2Read.Exception is { } exception)
            {
                _logger.LogFailedToReadFromL2Cache(exception, key);
            }

            return false;
        }

        var cacheValue = l2Read.Value.Value;

        // Miss everywhere / null-sentinel / tag-invalidated (all surfaced as no value by the L2 read): false,
        // nothing written — parity with the byte[] fallback.
        if (!cacheValue.HasValue || cacheValue.Value is not { } l2Bytes)
        {
            return false;
        }

        // Seed L1 (bounded by the local ceiling) exactly as GetAsync<T> does, then write the same bytes out.
        var localExpiration = _GetLocalExpiration(l2Read.Value.Expiration);
        _logger.LogSettingLocalCacheKey(key, localExpiration);
        await _PromoteValueToLocalAsync(key, l2Bytes, localExpiration, l1Generation, cancellationToken)
            .ConfigureAwait(false);

        destination.Write(l2Bytes);
        return true;
    }

    /// <summary>
    /// Cold buffer-read tail when both tiers implement <see cref="IFactoryCacheStore"/>: reads the framed L2 entry
    /// (value + expiration + Tags + CreatedAt) in one round-trip, seeds L1 via <see cref="_SetLocalEntryAsync{T}"/>
    /// so the local copy carries the tag metadata Family-2 invalidation version-pins against (mirroring the generic
    /// <see cref="IFactoryCacheStore.TryGetEntryAsync{T}"/> cold path), then writes the bytes into the caller's
    /// destination. Seeds L1 only when the L2 entry is logically fresh, matching the generic path's promotion gate.
    /// </summary>
    private async ValueTask<bool> _BufferColdReadFromFramedL2Async(
        string key,
        IBufferWriter<byte> destination,
        IFactoryCacheStore l2Store,
        IFactoryCacheStore l1Store,
        CancellationToken cancellationToken
    )
    {
        using var tagPublication = _TrackTagPublication();
        var l1Generation = _CaptureL1Generation(key);

        var l2Read = await _ReadFromL2Async(
                key,
                ct => l2Store.TryGetEntryAsync<byte[]>(key, cancellationToken: ct),
                _SelectDistributedReadTimeout(hasLocalFallback: false, softCanDegradeToMiss: true),
                DistributedCacheTimeoutKind.Soft,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!l2Read.IsSuccess)
        {
            if (l2Read.Exception is { } exception)
            {
                _logger.LogFailedToReadFromL2Cache(exception, key);
            }

            return false;
        }

        var l2Entry = l2Read.Value;

        // A direct buffer read serves only a logically-fresh entry. The framed read returns a tag/clear-invalidated
        // (or otherwise logically-expired) reserve as Found-but-stale for the factory coordinator; for a direct read
        // that is a miss, matching the L1 buffer hot path (InMemoryCache.TryGetToAsync) and the GetWithExpirationAsync
        // fallback, which both surface a tag-invalidated entry as no value. Null-sentinel also reads as a miss.
        var now = _GetUtcNow();
        if (!l2Entry.IsFresh(now) || l2Entry.IsNull || l2Entry.Value is not { } l2Bytes)
        {
            return false;
        }

        // Promote the fresh L2 entry into L1, exactly like the generic IFactoryCacheStore.TryGetEntryAsync cold path:
        // _SetLocalEntryAsync preserves Tags + CreatedAt and applies the local-expiration ceiling, so the seeded L1
        // entry stays version-pinned for Family-2 tag/clear invalidation.
        await _PromoteReadToLocalAsync(l1Store, key, l2Entry, l1Generation, cancellationToken).ConfigureAwait(false);
        await _RearmDirectSlidingHitAsync(key, l2Entry, now, cancellationToken).ConfigureAwait(false);

        destination.Write(l2Bytes);
        return true;
    }

    /// <summary>
    /// Zero-intermediate-copy buffer write. Materializes the sequence into a stable owned <c>byte[]</c>
    /// synchronously before any await (the cache retains it, so a caller-pooled buffer must not be aliased),
    /// validates + stamps via <see cref="CacheEntryStamps"/> exactly as
    /// <c>FactoryCacheStoreExtensions.UpsertEntryAsync</c>, then routes the framed entry through the same
    /// <see cref="_SetEntryCoreAsync{T}"/> the generic upsert uses — so L2 mirror, L1 write (local ceiling),
    /// auto-recovery booking, circuit breaking, and the peer-invalidation publish (with InstanceId self-filtering)
    /// are all identical to <see cref="UpsertEntryAsync{T}"/> for a <c>byte[]</c> value.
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

        var now = _GetUtcNow();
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

        await _SetEntryCoreAsync(key, entry, cancellationToken).ConfigureAwait(false);
    }

    private TimeSpan? _ComputePlainUpsertExpiration<T>(in CacheStoreEntryWrite<T> entry)
    {
        var targetExpiry = entry.SlidingExpiration is null ? entry.PhysicalExpiresAt : entry.LogicalExpiresAt;

        if (targetExpiry == DateTime.MaxValue)
        {
            return null;
        }

        var remaining = targetExpiry.Subtract(_GetUtcNow());

        // The entry can already be expired here: a zero or negative duration stamps it at the write's own time, and a
        // very short one can pass before this line. UpsertAsync rejects a negative expiration; zero removes the key.
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }
}
