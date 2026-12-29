// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

public sealed partial class HybridCache
{
    private readonly record struct ScalarUpsertSnapshot(
        DateTimeOffset WrittenAt,
        (long Global, long Key) Generation,
        long WriteGeneration,
        string? ConcurrencyStamp,
        DateTime? PhysicalExpiresAt,
        bool StoredInL1,
        long ClearOrFlushGeneration,
        long SubscriptionGapFlushGeneration
    );

    private sealed class L1StampBox(string? concurrencyStamp, DateTime? physicalExpiresAt)
    {
        private string? _concurrencyStamp = concurrencyStamp;
        private long _physicalExpiresAtTicks = physicalExpiresAt?.Ticks ?? -1;

        public string? ConcurrencyStamp => Volatile.Read(ref _concurrencyStamp);

        public DateTime? PhysicalExpiresAt
        {
            get
            {
                var ticks = Volatile.Read(ref _physicalExpiresAtTicks);
                return ticks < 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        public void Update(string? concurrencyStamp, DateTime? physicalExpiresAt)
        {
            Volatile.Write(ref _concurrencyStamp, concurrencyStamp);
            Volatile.Write(ref _physicalExpiresAtTicks, physicalExpiresAt?.Ticks ?? -1);
        }
    }

    private async ValueTask<string?> _TryReadL1ConcurrencyStampAsync<T>(IFactoryCacheStore l1Store, string key)
    {
        try
        {
            var current = await l1Store
                .TryGetEntryAsync<T>(key, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            return current.Found ? current.ConcurrencyStamp : null;
        }
        catch (Exception exception)
        {
            _logger.LogCacheStoreReadFailed(exception, key);
            return null;
        }
    }

    private async ValueTask<ScalarUpsertSnapshot?> _WriteLocalScalarAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken,
        long? writeGeneration = null
    )
    {
        if (RecoveryQueue is null)
        {
            await _L1For(key).UpsertAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var clearOrFlushGeneration = _CaptureClearOrFlushGeneration();
        var subscriptionGapFlushGeneration = _CaptureSubscriptionGapFlushGeneration();
        var resolvedWriteGeneration = writeGeneration ?? RecoveryQueue.NextWriteGeneration();
        var writtenAt = _timeProvider.GetUtcNow();

        if (LocalCache is IStampedCacheStore stampedStore)
        {
            _ = _L1For(key, out var stampedGeneration);
            var (stampedCommitted, stampedConcurrencyStamp, stampedPhysicalExpiresAt, stampedCreatedAt) =
                await stampedStore
                    .UpsertWithStampAsync(key, value, expiration, cancellationToken)
                    .ConfigureAwait(false);

            if (!stampedCommitted)
            {
                return new ScalarUpsertSnapshot(
                    writtenAt,
                    stampedGeneration,
                    resolvedWriteGeneration,
                    ConcurrencyStamp: null,
                    PhysicalExpiresAt: null,
                    StoredInL1: false,
                    clearOrFlushGeneration,
                    subscriptionGapFlushGeneration
                );
            }

            if (stampedCreatedAt is { } createdAtFromStore)
            {
                writtenAt = new DateTimeOffset(createdAtFromStore, TimeSpan.Zero);
            }

            return new ScalarUpsertSnapshot(
                writtenAt,
                stampedGeneration,
                resolvedWriteGeneration,
                stampedConcurrencyStamp,
                stampedPhysicalExpiresAt,
                StoredInL1: true,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration
            );
        }

        var committed = await _L1For(key, out var generation)
            .UpsertAsync(key, value, expiration, cancellationToken)
            .ConfigureAwait(false);

        if (!committed)
        {
            // L1 declined the write (for example MaxEntrySize exceeded): keep the snapshot with StoredInL1 = false
            // so auto-recovery still queues the L2 write instead of silently dropping it.
            return new ScalarUpsertSnapshot(
                writtenAt,
                generation,
                resolvedWriteGeneration,
                ConcurrencyStamp: null,
                PhysicalExpiresAt: null,
                StoredInL1: false,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration
            );
        }

        if (LocalCache is not IFactoryCacheStore l1Store)
        {
            return new ScalarUpsertSnapshot(
                writtenAt,
                generation,
                resolvedWriteGeneration,
                ConcurrencyStamp: null,
                PhysicalExpiresAt: null,
                StoredInL1: true,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration
            );
        }

        // Capture the store-owned stamp even when an unrelated global or same-stripe mutation moved the coarse
        // generation counters. Verify that L1 still holds this write before queueing when the generation moved.
        CacheStoreEntry<T> current;
        try
        {
            current = await l1Store
                .TryGetEntryAsync<T>(key, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogCacheStoreReadFailed(exception, key);
            return new ScalarUpsertSnapshot(
                writtenAt,
                generation,
                resolvedWriteGeneration,
                ConcurrencyStamp: null,
                PhysicalExpiresAt: null,
                StoredInL1: false,
                clearOrFlushGeneration,
                subscriptionGapFlushGeneration
            );
        }

        if (!current.Found)
        {
            return _L1GenerationHolds(key, generation)
                ? new ScalarUpsertSnapshot(
                    writtenAt,
                    generation,
                    resolvedWriteGeneration,
                    ConcurrencyStamp: null,
                    PhysicalExpiresAt: null,
                    StoredInL1: false,
                    clearOrFlushGeneration,
                    subscriptionGapFlushGeneration
                )
                : null;
        }

        if (
            !_L1GenerationHolds(key, generation)
            && (current.IsNull != (value is null) || (value is not null && !_ValuesEqual(current.Value, value)))
        )
        {
            return null;
        }

        if (current.CreatedAt is { } createdAt)
        {
            writtenAt = new DateTimeOffset(createdAt, TimeSpan.Zero);
        }

        return new ScalarUpsertSnapshot(
            writtenAt,
            generation,
            resolvedWriteGeneration,
            current.ConcurrencyStamp,
            current.PhysicalExpiresAt,
            StoredInL1: true,
            clearOrFlushGeneration,
            subscriptionGapFlushGeneration
        );
    }

    /// <summary>
    /// Checks that the L1 entry still corresponds to the operation queued for recovery. When L1 exposes no stamp,
    /// presence is the only fallback available here.
    /// </summary>
    /// <param name="key">The key the queued write targets.</param>
    /// <param name="stampBox">The mutable L1 stamp box refreshed if a subscription-gap flush re-seeds L1.</param>
    /// <param name="requireLogicallyLive">
    /// Also require that the L1 entry has not been logically invalidated since (a tag or clear marker, local or from a
    /// peer). A scalar upsert replays with its original birth time when L2 exposes <see cref="IFactoryCacheStore"/>,
    /// so the L2 markers outrank it there too; against any other L2 it falls back to a plain write born at replay
    /// time, where only this guard keeps an invalidation this node has seen from losing to the replay.
    /// </param>
    /// <param name="clearOrFlushGeneration">Clear/flush generation captured when the write landed.</param>
    private Func<CancellationToken, ValueTask<bool>> _BuildL1StampGuard<T>(
        string key,
        L1StampBox stampBox,
        bool requireLogicallyLive = false,
        long? clearOrFlushGeneration = null
    )
    {
        return async ct =>
        {
            if (clearOrFlushGeneration.HasValue && _CaptureClearOrFlushGeneration() != clearOrFlushGeneration.Value)
            {
                return false;
            }

            var concurrencyStamp = stampBox.ConcurrencyStamp;
            var l1PhysicalStamp = stampBox.PhysicalExpiresAt;

            if (LocalCache is IFactoryCacheStore l1Store && (concurrencyStamp is not null || l1PhysicalStamp.HasValue))
            {
                var current = await l1Store.TryGetEntryAsync<T>(key, cancellationToken: ct).ConfigureAwait(false);

                var stampMatches = concurrencyStamp is not null
                    ? string.Equals(current.ConcurrencyStamp, concurrencyStamp, StringComparison.Ordinal)
                    : current.PhysicalExpiresAt == l1PhysicalStamp;
                if (!current.Found || !stampMatches)
                {
                    return false;
                }

                // A tag/clear-invalidated entry reads back with its logical expiry clamped to the read instant.
                return !requireLogicallyLive || current.LogicalExpiresAt is not { } logical || logical > _GetUtcNow();
            }

            var fallback = await LocalCache.GetAsync<T>(key, ct).ConfigureAwait(false);

            return fallback.HasValue;
        };
    }

    /// <summary>
    /// Guard for queued writes that did not land in L1 (for example <see cref="CacheEntryOptions.SkipMemoryCacheWrite"/>
    /// or an L1 size/capacity decline): allows replay unless a clear/flush landed since the write or a newer entry now
    /// occupies the key in L1.
    /// </summary>
    private Func<CancellationToken, ValueTask<bool>> _BuildNonL1PresenceGuard(
        string key,
        DateTimeOffset writtenAt,
        long clearOrFlushGeneration
    )
    {
        return async ct =>
        {
            if (_CaptureClearOrFlushGeneration() != clearOrFlushGeneration || _IsBeforePeerClear(writtenAt))
            {
                return false;
            }

            if (LocalCache is IFactoryCacheStore l1Store)
            {
                var current = await l1Store.TryGetEntryAsync<object>(key, cancellationToken: ct).ConfigureAwait(false);

                return !current.Found || (current.CreatedAt is { } createdAt && createdAt <= writtenAt.UtcDateTime);
            }

            return true;
        };
    }

    /// <summary>
    /// Builds the L1-staleness guard shared by <see cref="_QueueRemoveRecovery"/> and
    /// <see cref="_QueueExpireRecovery"/>: a queued remove/expire becomes obsolete once L1 holds an entry newer than
    /// <paramref name="baseline"/> (a write landed during the outage), because replaying it would clobber that newer
    /// write. For <see cref="ExpireAsync"/>, L1 retains the entry's fail-safe reserve with
    /// <c>CreatedAt &lt;= baseline</c> and logically expired, so <paramref name="allowLogicallyExpiredReserve"/> lets
    /// that retained reserve replay rather than aborting as obsolete. Returns <see langword="true"/> when the queued
    /// operation should still replay.
    /// </summary>
    private Func<CancellationToken, ValueTask<bool>> _BuildL1PresenceGuard(
        string key,
        DateTimeOffset baseline,
        bool allowLogicallyExpiredReserve
    )
    {
        return async ct =>
        {
            if (LocalCache is IFactoryCacheStore l1Store)
            {
                var current = await l1Store.TryGetEntryAsync<object>(key, cancellationToken: ct).ConfigureAwait(false);

                if (!current.Found)
                {
                    return true;
                }

                if (allowLogicallyExpiredReserve)
                {
                    if (current.CreatedAt is { } createdAt)
                    {
                        return createdAt < baseline.UtcDateTime
                            || (createdAt == baseline.UtcDateTime && !current.IsFresh(_GetUtcNow()));
                    }

                    return !current.IsFresh(_GetUtcNow());
                }

                return current.CreatedAt is { } removeCreatedAt && removeCreatedAt < baseline.UtcDateTime;
            }

            var fallback = await LocalCache.GetAsync<object>(key, ct).ConfigureAwait(false);

            return !fallback.HasValue;
        };
    }

    private async ValueTask _QueueScalarUpsertRecoveryAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        ScalarUpsertSnapshot? snapshot,
        bool holdsFlushGate = false
    )
    {
        if (RecoveryQueue is not { } queue || snapshot is not { } write)
        {
            return;
        }

        var deadline = expiration.HasValue
            ? write.WrittenAt.SafeAdd(expiration.Value)
            : _timeProvider.GetUtcNow().SafeAdd(queue.DefaultRetention);

        L1StampBox? stampBox = write.StoredInL1
            ? new L1StampBox(write.ConcurrencyStamp, write.PhysicalExpiresAt)
            : null;
        var isCurrent = write.StoredInL1
            ? _BuildL1StampGuard<T>(key, stampBox!, requireLogicallyLive: true, write.ClearOrFlushGeneration)
            : _BuildNonL1PresenceGuard(key, write.WrittenAt, write.ClearOrFlushGeneration);

        Func<CancellationToken, ValueTask>? restoreToL1 = write.StoredInL1
            ? async ct =>
            {
                var now = _timeProvider.GetUtcNow();
                TimeSpan? remaining = null;

                if (expiration.HasValue)
                {
                    var left = deadline - now;

                    if (left <= TimeSpan.Zero)
                    {
                        return;
                    }

                    remaining = left;
                }

                var localExpiration = _GetLocalExpiration(remaining);

                if (LocalCache is IFactoryCacheStore l1Store)
                {
                    var expiresAt = remaining.HasValue ? deadline.UtcDateTime : DateTime.MaxValue;
                    var restoredCreatedAt =
                        LocalCache is IHybridTagHistory || write.WrittenAt.UtcDateTime >= now.UtcDateTime
                            ? write.WrittenAt.UtcDateTime
                            : now.UtcDateTime;
                    var l1Entry = new CacheStoreEntry<T>(
                        Found: true,
                        IsNull: value is null,
                        Value: value,
                        LogicalExpiresAt: expiresAt,
                        PhysicalExpiresAt: expiresAt,
                        SlidingExpiration: null
                    )
                    {
                        CreatedAt = restoredCreatedAt,
                    };

                    var (committed, physicalStamp, restoredStamp) = await _SetLocalEntryAsync(
                            l1Store,
                            key,
                            l1Entry,
                            expectedConcurrencyStamp: null,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (committed)
                    {
                        var refreshedStamp = restoredStamp
                            ?? await _TryReadL1ConcurrencyStampAsync<T>(l1Store, key).ConfigureAwait(false);
                        stampBox!.Update(refreshedStamp, physicalStamp);
                    }
                }
                else
                {
                    await LocalCache.UpsertAsync(key, value, localExpiration, ct).ConfigureAwait(false);
                }
            }
            : null;

        if (!holdsFlushGate)
        {
            await _recoveryFlushGate!.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            if (
                write.StoredInL1
                && !_L1GenerationHolds(key, write.Generation)
                && !await isCurrent(CancellationToken.None).ConfigureAwait(false)
            )
            {
                // A subscription-gap flush may have wiped L1 while a background L2 write was in flight: if nothing
                // locally mutated this key or cleared/flushed the cache and L1 is now empty, restore L1 and enqueue.
                var wipedOnlyBySubscriptionGap =
                    _L1KeyGenerationHolds(key, write.Generation.Key)
                    && _CaptureClearOrFlushGeneration() == write.ClearOrFlushGeneration
                    && !_IsBeforePeerClear(write.WrittenAt)
                    && _CaptureSubscriptionGapFlushGeneration() != write.SubscriptionGapFlushGeneration
                    && !await _HasL1EntryAsync<T>(key).ConfigureAwait(false);

                if (!wipedOnlyBySubscriptionGap)
                {
                    return;
                }

                await restoreToL1!(CancellationToken.None).ConfigureAwait(false);
            }

            queue.Enqueue(
                key,
                HybridCacheRecoveryKind.SetEntry,
                deadline,
                async ct =>
                {
                    var now = _timeProvider.GetUtcNow();
                    if (expiration.HasValue && deadline <= now)
                    {
                        return HybridCacheRecoveryReplayOutcome.Obsolete;
                    }

                    if (l2Cache is IFactoryCacheStore l2Store)
                    {
                        // Replay the write as it was made: its original birth time and absolute expiry. A plain upsert
                        // would stamp the entry with the replay time, so a tag or clear invalidation issued on another
                        // node between the write and this replay would read as older than the entry and lose to it.
                        var expiresAt = expiration.HasValue ? deadline.UtcDateTime : DateTime.MaxValue;
                        var entry = new CacheStoreEntryWrite<T>
                        {
                            Value = value,
                            IsNull = value is null,
                            LogicalExpiresAt = expiresAt,
                            PhysicalExpiresAt = expiresAt,
                            CreatedAt = write.WrittenAt.UtcDateTime,
                        };

                        await l2Store.SetEntryAsync(key, entry, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        TimeSpan? remaining = expiration.HasValue ? deadline - now : null;
                        await l2Cache.UpsertAsync(key, value, remaining, ct).ConfigureAwait(false);
                    }

                    await _PublishReplayedInvalidationAsync(
                            key,
                            write.WrittenAt,
                            ct,
                            writeGeneration: write.WriteGeneration
                        )
                        .ConfigureAwait(false);
                    return HybridCacheRecoveryReplayOutcome.Replayed;
                },
                enqueuedAt: write.WrittenAt,
                writeGeneration: write.WriteGeneration,
                isCurrent: isCurrent,
                restoreToL1: restoreToL1
            );
        }
        finally
        {
            if (!holdsFlushGate)
            {
                _recoveryFlushGate!.Release();
            }
        }
    }

    private async ValueTask<bool> _HasL1EntryAsync<T>(string key)
    {
        if (LocalCache is IFactoryCacheStore l1Store)
        {
            return (
                await l1Store.TryGetEntryAsync<T>(key, cancellationToken: CancellationToken.None).ConfigureAwait(false)
            ).Found;
        }

        return (await LocalCache.GetAsync<T>(key, CancellationToken.None).ConfigureAwait(false)).HasValue;
    }

    private async ValueTask _QueueFramedWriteRecoveryAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        DateTime? l1PhysicalStamp,
        string? l1ConcurrencyStamp,
        (long Global, long Key) l1Generation,
        long clearOrFlushGeneration,
        long subscriptionGapFlushGeneration,
        long? writeGeneration,
        DateTimeOffset writeTimestamp
    )
    {
        // A non-positive Duration stamps expiry at or before writeTimestamp and evicts the key across every provider.
        // Queue it as a Remove recovery item rather than an already-expired SetEntry that the queue would drop.
        var effectiveExpiry = entry.SlidingExpiration is null ? entry.PhysicalExpiresAt : entry.LogicalExpiresAt;
        if (!entry.IsRestamp && effectiveExpiry <= writeTimestamp.UtcDateTime)
        {
            _QueueRemoveRecovery(key, writeGeneration, writeTimestamp);
            return;
        }

        await _QueueSetEntryRecoveryAsync(
                key,
                entry with
                {
                    ExpectedConcurrencyStamp = null,
                },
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

    private async ValueTask _QueueSetEntryRecoveryAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        DateTime? l1PhysicalStamp,
        string? l1ConcurrencyStamp,
        (long Global, long Key) l1Generation,
        long clearOrFlushGeneration,
        long subscriptionGapFlushGeneration,
        long? writeGeneration,
        DateTimeOffset writeTimestamp
    )
    {
        var queue = RecoveryQueue!;
        var storedInL1 =
            !entry.SkipMemoryCacheWrite && (LocalCache is not IFactoryCacheStore || l1PhysicalStamp.HasValue);

        L1StampBox? stampBox = storedInL1 ? new L1StampBox(l1ConcurrencyStamp, l1PhysicalStamp) : null;
        var isCurrent = storedInL1
            ? _BuildL1StampGuard<T>(key, stampBox!, requireLogicallyLive: true, clearOrFlushGeneration)
            : _BuildNonL1PresenceGuard(key, writeTimestamp, clearOrFlushGeneration);

        Func<CancellationToken, ValueTask>? restoreToL1 = storedInL1
            ? async ct =>
            {
                if (LocalCache is IFactoryCacheStore l1Store)
                {
                    var nowUtc = _GetUtcNow();
                    var restoredCreatedAt =
                        LocalCache is IHybridTagHistory ? entry.CreatedAt
                        : entry.CreatedAt is { } original && original >= nowUtc ? original
                        : nowUtc;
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
                        CreatedAt = restoredCreatedAt,
                        TagTimestampResolutionTicks = entry.TagTimestampResolutionTicks,
                        ThrottledUntil = entry.ThrottledUntil,
                        Tags = entry.Tags,
                    };

                    var (committed, physicalStamp, restoredStamp) = await _SetLocalEntryAsync(
                            l1Store,
                            key,
                            l1Entry,
                            expectedConcurrencyStamp: null,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (committed)
                    {
                        var refreshedStamp = restoredStamp
                            ?? await _TryReadL1ConcurrencyStampAsync<T>(l1Store, key).ConfigureAwait(false);
                        stampBox!.Update(refreshedStamp, physicalStamp);
                    }
                }
                else
                {
                    await LocalCache
                        .UpsertAsync(
                            key,
                            entry.IsNull ? default : entry.Value,
                            _GetLocalExpiration(_ComputePlainUpsertExpiration(in entry)),
                            ct
                        )
                        .ConfigureAwait(false);
                }
            }
            : null;

        if (
            storedInL1
            && !_L1GenerationHolds(key, l1Generation)
            && !await isCurrent(CancellationToken.None).ConfigureAwait(false)
        )
        {
            // A subscription-gap flush may have wiped L1 while a background or L1-guarded L2 write was in flight: if
            // nothing locally mutated this key or cleared/flushed the cache and L1 is now empty, restore L1 before
            // enqueueing so the replay's L1 stamp guard stays satisfied.
            var wipedOnlyBySubscriptionGap =
                _L1KeyGenerationHolds(key, l1Generation.Key)
                && _CaptureClearOrFlushGeneration() == clearOrFlushGeneration
                && !_IsBeforePeerClear(writeTimestamp)
                && _CaptureSubscriptionGapFlushGeneration() != subscriptionGapFlushGeneration
                && !await _HasL1EntryAsync<T>(key).ConfigureAwait(false);

            if (!wipedOnlyBySubscriptionGap)
            {
                return;
            }

            await restoreToL1!(CancellationToken.None).ConfigureAwait(false);
        }

        queue.Enqueue(
            key,
            HybridCacheRecoveryKind.SetEntry,
            new DateTimeOffset(DateTime.SpecifyKind(entry.PhysicalExpiresAt, DateTimeKind.Utc)),
            async ct =>
            {
                if (l2Cache is IFactoryCacheStore l2Store)
                {
                    // The descriptor carries absolute UTC stamps, so it replays unchanged.
                    await l2Store.SetEntryAsync(key, entry, ct).ConfigureAwait(false);
                }
                else
                {
                    var targetExpiry = entry.SlidingExpiration is null
                        ? entry.PhysicalExpiresAt
                        : entry.LogicalExpiresAt;
                    TimeSpan? expiresIn;

                    if (targetExpiry == DateTime.MaxValue)
                    {
                        expiresIn = null;
                    }
                    else
                    {
                        var remaining = targetExpiry.Subtract(_GetUtcNow());

                        if (remaining <= TimeSpan.Zero)
                        {
                            return HybridCacheRecoveryReplayOutcome.Obsolete;
                        }

                        expiresIn = remaining;
                    }

                    await l2Cache
                        .UpsertAsync(key, entry.IsNull ? default : entry.Value, expiresIn, ct)
                        .ConfigureAwait(false);
                }

                // Mirror the live SetEntry path, restamp gating included: peers' cached bytes are identical
                // for a metadata-only restamp, so only value-bearing replays broadcast.
                if (!entry.IsRestamp)
                {
                    await _PublishReplayedInvalidationAsync(key, writeTimestamp, ct, writeGeneration: writeGeneration)
                        .ConfigureAwait(false);
                }

                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            enqueuedAt: writeTimestamp,
            writeGeneration: writeGeneration,
            isCurrent: isCurrent,
            restoreToL1: restoreToL1
        );
    }

    private void _QueueRemoveRecovery(string key, long? writeGeneration, DateTimeOffset? timestamp = null)
    {
        var queue = RecoveryQueue!;
        var removeTimestamp = timestamp ?? _timeProvider.GetUtcNow();
        var l1Guard = _BuildL1PresenceGuard(key, removeTimestamp, allowLogicallyExpiredReserve: false);

        queue.Enqueue(
            key,
            HybridCacheRecoveryKind.Remove,
            removeTimestamp.SafeAdd(queue.DefaultRetention),
            async ct =>
            {
                // Guard against replaying a remove that would delete a value written during the outage: if L1 now
                // holds an entry newer than this remove, a newer write landed and replaying would clobber it.
                if (!await l1Guard(ct).ConfigureAwait(false))
                {
                    return HybridCacheRecoveryReplayOutcome.Obsolete;
                }

                await l2Cache.RemoveAsync(key, ct).ConfigureAwait(false);
                await _PublishReplayedInvalidationAsync(key, removeTimestamp, ct, writeGeneration: writeGeneration)
                    .ConfigureAwait(false);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            enqueuedAt: removeTimestamp,
            writeGeneration: writeGeneration
        );
    }

    private void _QueueExpireRecovery(string key, long? writeGeneration, DateTimeOffset? timestamp = null)
    {
        var queue = RecoveryQueue!;
        var expireTimestamp = timestamp ?? _timeProvider.GetUtcNow();
        var l1Guard = _BuildL1PresenceGuard(key, expireTimestamp, allowLogicallyExpiredReserve: true);

        queue.Enqueue(
            key,
            HybridCacheRecoveryKind.Expire,
            expireTimestamp.SafeAdd(queue.DefaultRetention),
            async ct =>
            {
                // Guard: if L1 now holds an entry newer than this expire, a write landed during the outage and
                // replaying the expire would evict it on L2 — preserve the newer write.
                if (!await l1Guard(ct).ConfigureAwait(false))
                {
                    return HybridCacheRecoveryReplayOutcome.Obsolete;
                }

                await l2Cache.ExpireAsync(key, ct).ConfigureAwait(false);
                await _PublishReplayedInvalidationAsync(
                        key,
                        expireTimestamp,
                        ct,
                        expire: true,
                        writeGeneration: writeGeneration
                    )
                    .ConfigureAwait(false);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            enqueuedAt: expireTimestamp,
            writeGeneration: writeGeneration
        );
    }

    private void _QueuePublishRecovery(CacheInvalidationMessage message, long? writeGeneration = null)
    {
        var queue = RecoveryQueue!;

        queue.Enqueue(
            message.Key!,
            HybridCacheRecoveryKind.PublishInvalidation,
            _timeProvider.GetUtcNow().SafeAdd(queue.DefaultRetention),
            async ct =>
            {
                // Re-publish the captured message unchanged (original timestamp) so receivers can still order
                // it correctly against operations that happened after the original publish attempt.
                await backplane.PublishAsync(message, ct).ConfigureAwait(false);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            // The item's intent timestamp is the original publish time, not now: a foreign write that raced in
            // between must still win the incoming-invalidation conflict check against this pending publish.
            enqueuedAt: message.Timestamp,
            writeGeneration: writeGeneration
        );
    }

    /// <summary>
    /// Queues a Family-2 marker bump (tag/clear/remove) for auto-recovery after a failed/circuit-skipped L2 write.
    /// Replay re-asserts the marker at its ORIGINAL timestamp via the raise-only durable write (so a write that
    /// landed during the outage is not resurrected) and re-broadcasts the original message (closing the failed-
    /// publish half of the gap). Stored under a synthetic key so per-tag bumps coalesce and clear/remove are
    /// singletons; <see cref="HybridCacheRecoveryKind.MarkerBump"/> is exempt from the incoming-invalidation
    /// conflict drop because raise-only markers are idempotent. <paramref name="writeMarker"/> captures the original
    /// <c>invalidatedAt</c>, so replay writes that instant — not the recovery time.
    /// </summary>
    private void _QueueMarkerRecovery(
        ISeedableTagMarkerCache writer,
        Func<ISeedableTagMarkerCache, CancellationToken, ValueTask> writeMarker,
        string recoveryKey,
        CacheInvalidationMessage message
    )
    {
        var queue = RecoveryQueue!;

        queue.Enqueue(
            recoveryKey,
            HybridCacheRecoveryKind.MarkerBump,
            _timeProvider.GetUtcNow().SafeAdd(queue.DefaultRetention),
            async ct =>
            {
                await writeMarker(writer, ct).ConfigureAwait(false);
                // Re-broadcast best-effort, exactly like the live path: the durable marker has already landed
                // (raise-only), so a publish failure must NOT fail the replay (which would re-run the idempotent
                // durable write every retry and ultimately drop the item). _PublishInvalidationAsync logs and
                // honours ReThrowBackplaneExceptions; peers also converge via their L2 marker refresh window.
                await _PublishInvalidationAsync(message, ct).ConfigureAwait(false);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            // Intent timestamp = the original invalidation instant, so a value op written later (newer EnqueuedAt)
            // is replayed after this marker and survives it.
            enqueuedAt: message.Timestamp
        );
    }

    /// <summary>
    /// Publishes the key invalidation for a successfully replayed value op, mirroring the live path (a landed
    /// set/remove subsumes its invalidation). Stamped with the ORIGINAL write time so receivers order it
    /// correctly: a peer whose own pending write for the key is newer ignores it instead of wiping its L1. A
    /// publish failure queues a residual PublishInvalidation — the value already landed in L2, so a pending
    /// publish is the correct remaining intent; it replaces the value op being replayed and inherits the normal
    /// retry cap, so the failure path cannot loop unboundedly.
    /// </summary>
    private async ValueTask _PublishReplayedInvalidationAsync(
        string key,
        DateTimeOffset writeTimestamp,
        CancellationToken ct,
        bool expire = false,
        long? writeGeneration = null
    )
    {
        await _PublishInvalidationAsync(
                new CacheInvalidationMessage
                {
                    InstanceId = _instanceId,
                    Key = key,
                    Expire = expire,
                    Timestamp = writeTimestamp,
                },
                ct,
                queueOnFailure: true,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);
    }
}
