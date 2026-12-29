// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Regression tests for the stale <c>_minExpiryItem</c> pointer bug: the expiry-sweep path inside
/// <see cref="HybridCacheRecoveryQueue.ProcessAsync"/> was removing expired items without nulling the
/// incremental-minimum pointer. The next queue-full <c>Enqueue</c> would call <c>_FindEarliestExpiry</c>,
/// get the stale pointer (fast path), try to evict the already-removed item (no-op), then add the new
/// item anyway — causing <c>Count</c> to overshoot <c>AutoRecoveryMaxItems</c>.
/// </summary>
public sealed class HybridCacheRecoveryQueueMinExpiryStaleTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    // The HybridCache returned here is disposed per test via `await using`, but it does not own the injected
    // L1/L2 stores. This fixture collects those disposable backends (InMemoryCache L1 and TogglableRemoteCache L2)
    // and disposes them at teardown.
    private readonly List<object> _disposables = [];

    private (HybridCache cache, TogglableRemoteCache l2) _CreateCache(int maxItems)
    {
        var options = new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryMaxItems = maxItems };

        var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        var l2 = new TogglableRemoteCache(_timeProvider);

        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        var cache = new HybridCache(l1, l2, publisher, options, timeProvider: _timeProvider);

        _disposables.Add(l1);
        _disposables.Add(l2);

        return (cache, l2);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var disposable in _disposables)
        {
            switch (disposable)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable syncDisposable:
                    syncDisposable.Dispose();
                    break;
            }
        }

        _disposables.Clear();
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    [Fact]
    public async Task count_must_not_overshoot_max_items_after_expiry_sweep_removes_tracked_minimum()
    {
        // given — capacity of 3; L2 is down so every write queues a recovery item
        const int maxItems = 3;
        var (cache, l2) = _CreateCache(maxItems);
        await using var _ = cache;

        l2.FailWrites = true;

        // Fill the queue: the item with the shortest TTL becomes _minExpiryItem.
        // Enqueue order: short (2 min) first so it becomes the tracked minimum,
        // then two items with longer TTLs to fill the remaining slots.
        await cache.GetOrAddAsync("key-short", _ => new ValueTask<int?>(1), TimeSpan.FromMinutes(2), AbortToken);
        await cache.GetOrAddAsync("key-long-a", _ => new ValueTask<int?>(2), TimeSpan.FromMinutes(10), AbortToken);
        await cache.GetOrAddAsync("key-long-b", _ => new ValueTask<int?>(3), TimeSpan.FromMinutes(10), AbortToken);

        cache.RecoveryQueue!.Count.Should().Be(maxItems);
        cache.RecoveryQueue.Contains("key-short").Should().BeTrue("the short-TTL item must be in the queue");

        // when — advance time past the short item's recovery window so the sweep inside ProcessAsync
        // removes it, leaving _minExpiryItem pointing at the now-deleted item (the bug).
        _timeProvider.Advance(TimeSpan.FromMinutes(3));
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // The short-TTL item was swept; the queue now holds the two long items.
        cache.RecoveryQueue.Contains("key-short").Should().BeFalse("the expired item must have been swept");
        cache.RecoveryQueue.Count.Should().Be(2);

        // and — enqueue two new items with longer TTLs to push the queue back to (and then over) capacity.
        // Without the fix, both would be admitted because _FindEarliestExpiry returns the stale pointer,
        // TryRemove is a no-op, and the new item is added unconditionally — making Count exceed max_items.
        await cache.GetOrAddAsync("key-new-1", _ => new ValueTask<int?>(4), TimeSpan.FromMinutes(15), AbortToken);
        await cache.GetOrAddAsync("key-new-2", _ => new ValueTask<int?>(5), TimeSpan.FromMinutes(15), AbortToken);

        // then — Count must never exceed the configured cap
        cache
            .RecoveryQueue.Count.Should()
            .BeLessThanOrEqualTo(
                maxItems,
                "the queue must not overshoot AutoRecoveryMaxItems after the expiry sweep removes the tracked minimum"
            );
    }

    [Fact]
    public async Task should_evict_actual_earliest_item_after_same_key_overwrite_extends_minimum_expiry()
    {
        // given — capacity 2: K1 (5m) is tracked minimum, K2 (10m) fills the queue
        var (cache, l2) = _CreateCache(maxItems: 2);
        await using var _ = cache;
        l2.FailWrites = true;

        await cache.UpsertAsync("k1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("k2", 2, TimeSpan.FromMinutes(10), AbortToken);

        // when — overwrite K1 with a much longer TTL (60m), then enqueue K3 (15m) at capacity
        await cache.UpsertAsync("k1", 10, TimeSpan.FromMinutes(60), AbortToken);
        await cache.UpsertAsync("k3", 3, TimeSpan.FromMinutes(15), AbortToken);

        // then — K2 (10m) is the earliest expiring item and must be evicted; K1 (60m) and K3 (15m) must remain
        cache.RecoveryQueue!.Count.Should().Be(2);
        cache.RecoveryQueue.Contains("k1").Should().BeTrue("k1 now has the longest TTL (60m)");
        cache.RecoveryQueue.Contains("k3").Should().BeTrue("k3 (15m) outlives k2 (10m)");
        cache.RecoveryQueue.Contains("k2").Should().BeFalse("k2 (10m) is the earliest expiring item");
    }

    [Fact]
    public async Task should_evict_earliest_existing_item_after_non_full_enqueue_follows_superseding_removal()
    {
        // given — capacity 2: K1 (5m), K2 (10m), then K1 succeeds on L2 and is superseded
        var (cache, l2) = _CreateCache(maxItems: 2);
        await using var _ = cache;
        l2.FailWrites = true;

        await cache.UpsertAsync("k1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("k2", 2, TimeSpan.FromMinutes(10), AbortToken);

        l2.FailWrites = false;
        await cache.UpsertAsync("k1", 11, TimeSpan.FromMinutes(5), AbortToken);
        cache.RecoveryQueue!.Contains("k1").Should().BeFalse();

        // when — L2 fails again; enqueue K3 (60m) while below capacity, then K4 (30m) at capacity
        l2.FailWrites = true;
        await cache.UpsertAsync("k3", 3, TimeSpan.FromMinutes(60), AbortToken);
        await cache.UpsertAsync("k4", 4, TimeSpan.FromMinutes(30), AbortToken);

        // then — K2 (10m) must be evicted in favor of K4 (30m), keeping K3 (60m) and K4 (30m)
        cache.RecoveryQueue.Count.Should().Be(2);
        cache.RecoveryQueue.Contains("k3").Should().BeTrue("k3 has the longest TTL (60m)");
        cache.RecoveryQueue.Contains("k4").Should().BeTrue("k4 (30m) outlives k2 (10m) and must not be rejected");
        cache.RecoveryQueue.Contains("k2").Should().BeFalse("k2 (10m) is the earliest expiring item");
    }
}
