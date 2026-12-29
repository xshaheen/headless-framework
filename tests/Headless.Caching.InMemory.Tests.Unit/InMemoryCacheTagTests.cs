// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests;

public sealed class InMemoryCacheTagTests : TestBase
{
    private readonly TimerSignalingFakeTimeProvider _timeProvider = new();

    private InMemoryCache _CreateCache(InMemoryCacheOptions? options = null)
    {
        options ??= new InMemoryCacheOptions();
        return new InMemoryCache(_timeProvider, options);
    }

    // The maintenance sweep (which prunes stale tag markers) runs on a throttled background task in production; drive
    // it deterministically here via the same private entry point the performance tests invoke.
    private static async Task _RunMaintenanceAsync(InMemoryCache cache)
    {
        var method = typeof(InMemoryCache).GetMethod(
            "_DoMaintenanceAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            binder: null,
            Type.EmptyTypes,
            modifiers: null
        );
        method.Should().NotBeNull();

        await (Task)method!.Invoke(cache, parameters: null)!;
    }

    private static int _GetTagMarkerCount(InMemoryCache cache)
    {
        var field = typeof(InMemoryCache).GetField(
            "_state",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        if (field is null)
        {
            // The base revision stores markers directly on the cache.
            var originalMarkers = typeof(InMemoryCache)
                .GetField("_tagMarkers", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                .GetValue(cache)!;
            return (int)originalMarkers.GetType().GetProperty("Count")!.GetValue(originalMarkers)!;
        }

        var state = field.GetValue(cache)!;
        var markers = state.GetType().GetProperty("TagMarkers")!.GetValue(state)!;
        return (int)markers.GetType().GetProperty("Count")!.GetValue(markers)!;
    }

    [Fact]
    public async Task should_miss_tagged_entry_after_remove_by_tag()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "key",
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // O(1) logical invalidation: the entry now reads as a miss (advance so the marker postdates the write).
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        (await cache.GetAsync<string>("key", AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync("key", AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync("key", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_no_op_seed_remove_marker_leaving_entries_readable()
    {
        using var cache = _CreateCache();

        await cache.UpsertAsync("key", "value", TimeSpan.FromMinutes(5), AbortToken);

        // SeedRemoveMarker is a documented no-op for the in-process cache (its FlushAsync wipes physically, so there
        // is no logical remove-generation marker to seed). Even a future-dated seed must not invalidate any entry.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        cache.SeedRemoveMarker(_timeProvider.GetUtcNow());

        var value = await cache.GetAsync<string>("key", AbortToken);
        value.HasValue.Should().BeTrue();
        value.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_not_invalidate_entry_lacking_the_tag()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var otherTag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "key",
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        await cache.RemoveByTagAsync(otherTag, AbortToken);

        var cached = await cache.GetAsync<string>("key", AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_not_invalidate_entry_recreated_after_tag_bump()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "key",
            "v1",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        await cache.RemoveByTagAsync(tag, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        // Version-pin: a re-created entry has a newer birth time than the tag marker, so it survives.
        await cache.UpsertEntryAsync(
            "key",
            "v2",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        var cached = await cache.GetAsync<string>("key", AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("v2");
    }

    [Fact]
    public async Task should_not_invalidate_entry_overwritten_without_tag()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "key",
            "tagged",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // Overwrite with an untagged direct write (fresh birth time, no tags).
        await cache.TryReplaceAsync("key", "untagged", TimeSpan.FromMinutes(5), AbortToken);

        await cache.RemoveByTagAsync(tag, AbortToken);

        var cached = await cache.GetAsync<string>("key", AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("untagged");
    }

    [Fact]
    public async Task should_reset_markers_on_flush()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "key",
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // Physical wipe also drops the markers: a subsequent same-tag write is not invalidated by the old marker.
        await cache.FlushAsync(AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        await cache.UpsertEntryAsync(
            "key",
            "fresh",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        var cached = await cache.GetAsync<string>("key", AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("fresh");
    }

    [Fact]
    public async Task should_logically_clear_all_entries_with_clear_async()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            "tagged",
            "t",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );
        await cache.UpsertAsync("untagged", "u", TimeSpan.FromMinutes(5), AbortToken);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.ClearAsync(AbortToken);

        (await cache.GetAsync<string>("tagged", AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAsync<string>("untagged", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_marker_and_not_resurrect_entry_when_pruning_before_max_lifetime_elapses()
    {
        // SAFETY (#546): a marker must NOT be pruned while a still-live entry it invalidates could be resurrected.
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.FromHours(1) });
        var tag = Faker.Random.AlphaNumeric(8);
        var duration = TimeSpan.FromMinutes(5); // maxObservedEntryLifetime becomes 5 minutes.

        await cache.UpsertEntryAsync(
            "key",
            "value",
            new CacheEntryOptions { Duration = duration, Tags = [tag] },
            AbortToken
        );

        // Marker postdates the entry's birth, so the entry is logically invalidated.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);
        _GetTagMarkerCount(cache).Should().Be(1);

        // Advance LESS than the max lifetime: the entry is still physically present, so the marker is still needed.
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await _RunMaintenanceAsync(cache);

        // The marker must survive...
        _GetTagMarkerCount(cache).Should().Be(1, "the marker is still needed by a physically-present entry");

        // ...and the pre-marker entry must still read as invalidated (a wrongly-pruned marker would resurrect it).
        (await cache.GetAsync<string>("key", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_prune_tag_markers_older_than_max_observed_entry_lifetime()
    {
        // BOUND (#546): once every entry a marker could invalidate is guaranteed physically gone, the marker is
        // pruned so the store cannot grow unbounded with process-lifetime distinct-tag cardinality.
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.FromHours(1) });
        const int tagCount = 50;
        var duration = TimeSpan.FromMinutes(1); // maxObservedEntryLifetime becomes 1 minute.

        for (var i = 0; i < tagCount; i++)
        {
            var tag = $"tag-{i}";

            await cache.UpsertEntryAsync(
                $"key-{i}",
                "value",
                new CacheEntryOptions { Duration = duration, Tags = [tag] },
                AbortToken
            );
            await cache.RemoveByTagAsync(tag, AbortToken);
        }

        _GetTagMarkerCount(cache).Should().Be(tagCount);

        // Advance beyond the max observed lifetime: every entry is physically gone, so every marker is safe to prune.
        _timeProvider.Advance(TimeSpan.FromMinutes(2));
        await _RunMaintenanceAsync(cache);

        _GetTagMarkerCount(cache)
            .Should()
            .Be(0, "markers whose invalidation instant predates now - maxObservedEntryLifetime must be pruned");
    }

    [Fact]
    public async Task should_discard_idle_tag_history_and_reject_backdated_manual_writes()
    {
        using var cache = _CreateCache();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var write = new CacheStoreEntryWrite<string>
        {
            Value = "old",
            IsNull = false,
            CreatedAt = now,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            Tags = ["tag-0"],
        };
        _timeProvider.Advance(TimeSpan.FromSeconds(1));

        for (var i = 0; i < 100; i++)
        {
            await cache.RemoveByTagAsync($"tag-{i}", AbortToken);
        }

        _GetTagMarkerCount(cache).Should().Be(0);
        var store = (IFactoryCacheStore)cache;
        (await store.SetEntryAsync("key", in write, AbortToken)).Should().BeFalse();
        (await store.TryGetEntryAsync<string>("key", cancellationToken: AbortToken)).Found.Should().BeFalse();

        await cache.UpsertEntryAsync(
            "key",
            "fresh",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(1), Tags = ["tag-0"] },
            AbortToken
        );
        (await cache.GetAsync<string>("key", AbortToken)).Value.Should().Be("fresh");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_keep_exact_seeded_markers_for_backdated_peer_writes(bool matches)
    {
        using var cache = _CreateCache();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var write = new CacheStoreEntryWrite<string>
        {
            Value = "peer",
            IsNull = false,
            CreatedAt = now,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            Tags = ["peer-tag"],
        };
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        cache.SeedTagMarker(matches ? "peer-tag" : "unrelated", _timeProvider.GetUtcNow());
        await _RunMaintenanceAsync(cache);

        var store = (IFactoryCacheStore)cache;
        (await store.SetEntryAsync("key", in write, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("key", AbortToken)).HasValue.Should().Be(!matches);
    }

    [Fact]
    public async Task should_prune_expired_local_markers_while_an_unconfirmed_seed_is_retained()
    {
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.MaxValue });
        cache.SeedTagMarker("pending", _timeProvider.GetUtcNow());
        var options = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(1), Tags = ["local"] };
        await cache.UpsertEntryAsync("key", "value", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync("local", AbortToken);
        _GetTagMarkerCount(cache).Should().Be(2);

        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await _RunMaintenanceAsync(cache);

        _GetTagMarkerCount(cache).Should().Be(1);
    }

    [Fact]
    public async Task should_serve_tag_invalidated_reserve_as_stale_via_factory()
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            FailSafeThrottleDuration = TimeSpan.FromMilliseconds(200),
            Tags = [tag],
        };

        await cache.GetOrAddAsync("key", _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // Demoted to a fail-safe reserve: a failing factory still serves the stale value.
        var result = await cache.GetOrAddAsync<string>(
            "key",
            _ => throw new InvalidOperationException("boom"),
            options,
            AbortToken
        );

        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
        result.IsStale.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_invalidate_an_in_flight_factory_only_when_the_removed_tag_matches(bool matches)
    {
        using var cache = _CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] };
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            factoryStarted.SetResult();
            return await factoryGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // The factory read its source before the invalidation; the value it returns afterwards is already stale.
        var getOrAdd = cache.GetOrAddAsync("key", factory, options, AbortToken).AsTask();
        await factoryStarted.Task.Bounded();
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await cache.RemoveByTagAsync(matches ? tag : "unrelated", AbortToken);
        await _RunMaintenanceAsync(cache);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        factoryGate.SetResult("read-before-invalidation");
        (await getOrAdd).Value.Should().Be("read-before-invalidation");

        (await cache.GetAsync<string>("key", AbortToken)).HasValue.Should().Be(!matches);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task should_keep_matching_tag_history_until_detached_refresh_publishes(bool eager, bool matches)
    {
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        const string key = "key";
        const string tag = "refresh-tag";
        var initialOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(eager ? 10 : 1),
            EagerRefreshThreshold = eager ? 0.5f : null,
            IsFailSafeEnabled = !eager,
            FailSafeMaxDuration = TimeSpan.FromMinutes(5),
        };
        await cache.UpsertEntryAsync(key, "original", initialOptions, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(6));

        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshFinished = new TaskCompletionSource<CacheRefreshEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var refreshEvent = eager ? cache.Events.EagerRefresh : cache.Events.BackgroundRefresh;
        using var subscription = refreshEvent.AddHandler(args => refreshFinished.TrySetResult(args));
        var options = initialOptions with
        {
            Tags = [tag],
            FactorySoftTimeout = eager ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1),
            BackgroundFactoryCeiling = TimeSpan.FromSeconds(10),
        };
        var timerArmed = eager ? Task.CompletedTask : _timeProvider.WatchForTimer(options.FactorySoftTimeout);

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            factoryStarted.SetResult();
            return await factoryGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var getOrAdd = cache.GetOrAddAsync(key, factory, options, AbortToken).AsTask();
        await factoryStarted.Task.Bounded();
        await timerArmed.Bounded();
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        (await getOrAdd.Bounded()).Value.Should().Be("original");

        await cache.RemoveByTagAsync(matches ? tag : "unrelated", AbortToken);
        await _RunMaintenanceAsync(cache);
        factoryGate.SetResult("refreshed");
        (await refreshFinished.Task.Bounded()).Outcome.Should().Be(CacheFactoryOutcome.Success);

        var result = await cache.GetAsync<string>(key, AbortToken);
        if (matches)
        {
            result.HasValue.Should().BeFalse();
        }
        else
        {
            result.Value.Should().Be("refreshed");
        }
    }

    [Fact]
    public async Task should_reject_pre_flush_factory_write_and_not_serve_stale_data_after_flush()
    {
        // given — a factory started before FlushAsync reads stale source data while FlushAsync runs concurrently
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        const string key = "stale-after-flush";
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) };

        var getOrAddTask = cache
            .GetOrAddAsync(
                key,
                async ct =>
                {
                    factoryStarted.SetResult();
                    return await factoryGate.Task.WaitAsync(ct).ConfigureAwait(false);
                },
                options,
                AbortToken
            )
            .AsTask();

        await factoryStarted.Task.Bounded();

        // when — time advances, FlushAsync runs, and then the pre-flush factory returns its stale value
        _timeProvider.Advance(TimeSpan.FromMilliseconds(50));
        await cache.FlushAsync(AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(50));

        factoryGate.SetResult("pre-flush-stale");
        _ = await getOrAddTask.Bounded();

        // then — the stale pre-flush value must not be served from the flushed cache
        (await cache.GetAsync<string>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("a factory started before FlushAsync must not populate the flushed cache with stale data");
    }

    [Fact]
    public async Task should_floor_clear_generation_ticks_to_entry_tag_timestamp_resolution()
    {
        // given — ClearAsync runs at a sub-millisecond timestamp (...123.5ms)
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        _timeProvider.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 2));
        await cache.ClearAsync(AbortToken);

        // when — a fresh post-clear L2 entry promoted with millisecond-floored CreatedAt (...123.0ms) and
        // TagTimestampResolutionTicks = 1ms is stored in L1
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var flooredCreatedAt = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
        var store = (IFactoryCacheStore)cache;
        object boxed = new CacheStoreEntryWrite<string>
        {
            Value = "fresh-post-clear",
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            CreatedAt = flooredCreatedAt,
        };
        typeof(CacheStoreEntryWrite<string>)
            .GetProperty("TagTimestampResolutionTicks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(boxed, TimeSpan.TicksPerMillisecond);
        var write = (CacheStoreEntryWrite<string>)boxed;
        (await store.SetEntryAsync("k", in write, AbortToken)).Should().BeTrue();

        // then — the clear marker is floored to the entry's 1ms resolution, so the fresh entry is NOT invalidated
        var hit = await cache.GetAsync<string>("k", AbortToken);
        hit.HasValue.Should().BeTrue();
        hit.Value.Should().Be("fresh-post-clear");
    }

    [Fact]
    public async Task should_exclude_invalidated_and_logically_expired_entries_from_get_by_prefix()
    {
        // given — three entries under prefix "p:": one live, one tag-invalidated, one logically expired fail-safe reserve
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var failSafeOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
        };
        var taggedOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = ["stale-tag"] };

        await cache.UpsertEntryAsync("p:tagged", "old-tagged", taggedOptions, AbortToken);
        await cache.UpsertEntryAsync("p:expired", "old-expired", failSafeOptions, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync("stale-tag", AbortToken);
        await cache.ExpireAsync("p:expired", AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.UpsertAsync("p:live", "live-value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var results = await cache.GetByPrefixAsync<string>("p:", AbortToken);

        // then — GetByPrefixAsync returns only live hits, never CacheValue.NoValue misses
        results.Should().ContainSingle();
        results.Should().ContainKey("p:live");
        results["p:live"].HasValue.Should().BeTrue();
        results["p:live"].Value.Should().Be("live-value");
    }

    [Fact]
    public async Task should_accept_and_serve_direct_writes_after_clock_ahead_clear_marker()
    {
        // given — a remote Clear marker 30s ahead of this node's local clock
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        cache.SeedClearMarker(_timeProvider.GetUtcNow() + TimeSpan.FromSeconds(30));
        var ttl = TimeSpan.FromMinutes(5);

        // when / then — every direct write succeeds and is immediately readable
        (await cache.UpsertAsync("upsert", "v1", ttl, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1");

        (
            await cache.UpsertAllAsync(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["upsert-all"] = "v2" },
                ttl,
                AbortToken
            )
        )
            .Should()
            .Be(1);
        (await cache.GetAsync<string>("upsert-all", AbortToken)).Value.Should().Be("v2");

        (await cache.TryInsertAsync("try-insert", "v3", ttl, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("try-insert", AbortToken)).Value.Should().Be("v3");

        (
            await cache.TryInsertAllAsync(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["try-insert-all"] = "v4" },
                ttl,
                AbortToken
            )
        )
            .Should()
            .Be(1);
        (await cache.GetAsync<string>("try-insert-all", AbortToken)).Value.Should().Be("v4");

        (await cache.TryReplaceAsync("upsert", "v1-replaced", ttl, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1-replaced");

        (await cache.TryReplaceIfEqualAsync("upsert", "v1-replaced", "v1-cas", ttl, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1-cas");
    }

    [Fact]
    public async Task should_not_fire_set_event_when_upsert_is_rejected_by_entry_size()
    {
        // given
        using var cache = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions { MaxEntrySize = 4, SizeCalculator = _ => 10 }
        );
        var fired = 0;
        cache.Events.Set.AddHandler(_ => fired++);

        // when
        var committed = await cache.UpsertAsync("oversized", "value", TimeSpan.FromMinutes(5), AbortToken);

        // then
        committed.Should().BeFalse();
        fired.Should().Be(0);
    }
}
