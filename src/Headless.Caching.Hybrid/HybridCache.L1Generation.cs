// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

public sealed partial class HybridCache
{
    private TagPublicationScope _TrackTagPublication()
    {
        _tagHistory?.TrackPublication(starting: true);
        return new TagPublicationScope(_tagHistory);
    }

    private readonly record struct TagPublicationScope(IHybridTagHistory? History) : IDisposable
    {
        public void Dispose() => History?.TrackPublication(starting: false);
    }

    // A read that misses L1 fetches from L2 and then fills L1. A write or an invalidation that lands between the fetch
    // and the fill must win, or the fill puts the older L2 value back and this node serves it until the local entry
    // expires. Every L1 mutation therefore bumps a generation first, and a fill commits only while the generation it
    // captured before its L2 fetch still holds. The counters are a fixed array of stripes indexed by key hash, so the
    // guard uses bounded memory; two keys sharing a stripe only cost a skipped fill, never a stale one.
    private const int _L1GenerationStripes = 4096;

    private readonly long[] _l1KeyGenerations = new long[_L1GenerationStripes];
    private long _l1GlobalGeneration;
    private long _l1ClearOrFlushGeneration;
    private long _l1SubscriptionGapFlushGeneration;
    private long _newestPeerClearTicks;

    private void _RecordPeerClearTimestamp(DateTimeOffset invalidatedAt)
    {
        var ticks = invalidatedAt.UtcTicks;

        long current;
        do
        {
            current = Interlocked.Read(ref _newestPeerClearTicks);
            if (ticks <= current)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref _newestPeerClearTicks, ticks, current) != current);
    }

    private bool _IsBeforePeerClear(DateTimeOffset timestamp)
    {
        var clearTicks = Interlocked.Read(ref _newestPeerClearTicks);
        return clearTicks != 0 && timestamp.UtcTicks < clearTicks;
    }

    private long _CaptureClearOrFlushGeneration()
    {
        return Volatile.Read(ref _l1ClearOrFlushGeneration);
    }

    private void _BumpClearOrFlushGeneration()
    {
        Interlocked.Increment(ref _l1ClearOrFlushGeneration);
    }

    private long _CaptureSubscriptionGapFlushGeneration()
    {
        return Volatile.Read(ref _l1SubscriptionGapFlushGeneration);
    }

    private void _BumpSubscriptionGapFlushGeneration()
    {
        Interlocked.Increment(ref _l1SubscriptionGapFlushGeneration);
    }

    private bool _L1KeyGenerationHolds(string key, long keyGeneration)
    {
        return Volatile.Read(ref _l1KeyGenerations[_L1Stripe(key)]) == keyGeneration;
    }

    /// <summary>Reads the generation a later fill of <paramref name="key"/> must still match.</summary>
    private (long Global, long Key) _CaptureL1Generation(string key)
    {
        return (Volatile.Read(ref _l1GlobalGeneration), Volatile.Read(ref _l1KeyGenerations[_L1Stripe(key)]));
    }

    private bool _L1GenerationHolds(string key, (long Global, long Key) captured)
    {
        return Volatile.Read(ref _l1GlobalGeneration) == captured.Global
            && Volatile.Read(ref _l1KeyGenerations[_L1Stripe(key)]) == captured.Key;
    }

    /// <summary>Marks <paramref name="key"/> changed and returns the local cache to mutate it in.</summary>
    private IInMemoryCache _L1For(string key)
    {
        Interlocked.Increment(ref _l1KeyGenerations[_L1Stripe(key)]);

        return LocalCache;
    }

    private IInMemoryCache _L1For(string key, out (long Global, long Key) generation)
    {
        var global = Volatile.Read(ref _l1GlobalGeneration);
        generation = (global, Interlocked.Increment(ref _l1KeyGenerations[_L1Stripe(key)]));
        return LocalCache;
    }

    /// <summary>Marks every key changed (a multi-key, prefix, tag, clear, or flush mutation) and returns the local cache.</summary>
    private IInMemoryCache _L1ForAll()
    {
        Interlocked.Increment(ref _l1GlobalGeneration);

        return LocalCache;
    }

    private static int _L1Stripe(string key)
    {
        return (int)((uint)StringComparer.Ordinal.GetHashCode(key) % _L1GenerationStripes);
    }

    /// <summary>
    /// Fills L1 with an entry read from L2 unless a mutation of <paramref name="key"/> happened since
    /// <paramref name="captured"/>. A mutation that lands during the fill itself is caught by the second check, which
    /// drops the just-written entry so the next read refills from L2.
    /// </summary>
    private async ValueTask _PromoteReadToLocalAsync<T>(
        IFactoryCacheStore l1Store,
        string key,
        CacheStoreEntry<T> entry,
        (long Global, long Key) captured,
        CancellationToken cancellationToken
    )
    {
        if (!_L1GenerationHolds(key, captured))
        {
            return;
        }

        var (committed, writtenPhysicalStamp, writtenConcurrencyStamp) = await _SetLocalEntryAsync(
                l1Store,
                key,
                entry,
                expectedConcurrencyStamp: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (committed && !_L1GenerationHolds(key, captured))
        {
            if (writtenConcurrencyStamp is not null && LocalCache is IStampedCacheStore stampedStore)
            {
                await stampedStore
                    .RemoveIfStampMatchesAsync(key, writtenConcurrencyStamp, CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            await _DropEntryFillIfStillOwnedAsync(l1Store, key, entry, writtenPhysicalStamp).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes a framed L1 fill that a concurrent mutation overtook, but only if L1 still holds this fill's own
    /// entry so a concurrent newer write (for example a background or auto-recovery write) is never deleted.
    /// </summary>
    private async ValueTask _DropEntryFillIfStillOwnedAsync<T>(
        IFactoryCacheStore l1Store,
        string key,
        CacheStoreEntry<T> filledEntry,
        DateTime? writtenPhysicalStamp
    )
    {
        var current = await l1Store
            .TryGetEntryAsync<T>(key, cancellationToken: CancellationToken.None)
            .ConfigureAwait(false);

        if (
            !current.Found
            || current.IsNull != filledEntry.IsNull
            || current.PhysicalExpiresAt != writtenPhysicalStamp
            || (filledEntry.CreatedAt.HasValue && current.CreatedAt != filledEntry.CreatedAt)
            || (!filledEntry.IsNull && !_ValuesEqual(current.Value, filledEntry.Value))
        )
        {
            return;
        }

        if (current.ConcurrencyStamp is { } stamp)
        {
            var evict = new CacheStoreEntryWrite<T>
            {
                Value = default,
                IsNull = true,
                LogicalExpiresAt = DateTime.MinValue,
                PhysicalExpiresAt = DateTime.MinValue,
                ExpectedConcurrencyStamp = stamp,
            };

            await l1Store.SetEntryAsync(key, in evict, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await LocalCache
            .RemoveIfEqualAsync(key, filledEntry.IsNull ? default : filledEntry.Value, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static bool _ValuesEqual<T>(T? current, T? expected)
    {
        return current is byte[] currentBytes
            ? expected is byte[] expectedBytes && currentBytes.AsSpan().SequenceEqual(expectedBytes)
            : Equals(current, expected);
    }

    private Dictionary<string, (long Global, long Key)> _CaptureL1Generations(List<string> keys)
    {
        var generations = new Dictionary<string, (long Global, long Key)>(keys.Count, StringComparer.Ordinal);

        foreach (var key in keys)
        {
            generations[key] = _CaptureL1Generation(key);
        }

        return generations;
    }

    /// <summary>The plain-value counterpart of <see cref="_PromoteReadToLocalAsync{T}"/> for an L2 that has no entry framing.</summary>
    private async ValueTask _PromoteValueToLocalAsync<T>(
        string key,
        T? value,
        TimeSpan? localExpiration,
        (long Global, long Key) captured,
        CancellationToken cancellationToken
    )
    {
        if (!_L1GenerationHolds(key, captured))
        {
            return;
        }

        if (LocalCache is IStampedCacheStore stampedStore)
        {
            var (committed, concurrencyStamp, _, _) = await stampedStore
                .UpsertWithStampAsync(key, value, localExpiration, cancellationToken)
                .ConfigureAwait(false);

            if (committed && concurrencyStamp is not null && !_L1GenerationHolds(key, captured))
            {
                // Stamp-matched removal avoids comparing cloned reference-equality values when CloneValues is enabled.
                await stampedStore
                    .RemoveIfStampMatchesAsync(key, concurrencyStamp, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }

        await LocalCache.UpsertAsync(key, value, localExpiration, cancellationToken).ConfigureAwait(false);

        if (!_L1GenerationHolds(key, captured))
        {
            // Compare-and-delete so a newer concurrent write that already replaced this fill stays intact.
            await LocalCache.RemoveIfEqualAsync(key, value, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
