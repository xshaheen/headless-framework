// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisCacheTagTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    private const string _TagMarkerNamespace = "\0__tag:";
    private const string _ClearMarkerSuffix = "\0__clear";
    private const string _RemoveMarkerSuffix = "\0__remove";

    private IDatabase Database => Fixture.ConnectionMultiplexer.GetDatabase();

    [Fact]
    public async Task should_write_tag_marker_under_reserved_namespace()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        using var cache = CreateCache(prefix);
        var tag = Faker.Random.AlphaNumeric(8);

        // O(1) invalidation writes a single timestamp marker at {KeyPrefix}__tag:{tag}; no reverse-index hash.
        await cache.RemoveByTagAsync(tag, AbortToken);

        var markerKey = $"{prefix}{_TagMarkerNamespace}{tag}";
        (await Database.KeyExistsAsync(markerKey)).Should().BeTrue();
        var marker = await Database.StringGetAsync(markerKey);
        marker.HasValue.Should().BeTrue();
        long.TryParse(marker.ToString(), CultureInfo.InvariantCulture, out _)
            .Should()
            .BeTrue("the marker is a unix-ms timestamp");
    }

    [Fact]
    public async Task should_write_clear_marker_under_reserved_key()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        using var cache = CreateCache(prefix);

        await cache.ClearAsync(AbortToken);

        var clearKey = $"{prefix}{_ClearMarkerSuffix}";
        (await Database.KeyExistsAsync(clearKey)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_count_tag_and_clear_markers_as_entries()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        using var cache = CreateCache(prefix);
        await cache.UpsertAsync(Faker.Random.AlphaNumeric(10), "value", TimeSpan.FromMinutes(5), AbortToken);

        await cache.RemoveByTagAsync(Faker.Random.AlphaNumeric(8), AbortToken);
        await cache.ClearAsync(AbortToken);

        // The markers live under the instance prefix, so the prefix scan sees them; they are not entries.
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_write_tag_marker_raise_only()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        using var cache = CreateCache(prefix);
        var writer = (ISeedableTagMarkerCache)cache;
        var tag = Faker.Random.AlphaNumeric(8);
        var markerKey = $"{prefix}{_TagMarkerNamespace}{tag}";

        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var t0 = t1 - TimeSpan.FromSeconds(10);
        var t2 = t1 + TimeSpan.FromSeconds(10);

        // A durable write establishes the marker.
        await writer.WriteTagMarkerAsync(tag, t1, AbortToken);
        var afterT1 = (await Database.StringGetAsync(markerKey)).ToString();

        // An OLDER write must not lower it (raise-only — this is what makes an auto-recovery replay safe).
        await writer.WriteTagMarkerAsync(tag, t0, AbortToken);
        (await Database.StringGetAsync(markerKey))
            .ToString()
            .Should()
            .Be(afterT1, "an older raise-only write must not lower the stored marker");

        // A NEWER write does raise it.
        await writer.WriteTagMarkerAsync(tag, t2, AbortToken);
        (await Database.StringGetAsync(markerKey)).ToString().Should().NotBe(afterT1);
    }

    [Fact]
    public async Task should_miss_tagged_entry_after_remove_by_tag()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            key,
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // The marker timestamp must be strictly newer than the entry's birth time (both are ms on the app clock).
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);

        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();

        // The entry is still physically present (the marker invalidates logically, not by deletion).
        (await Database.KeyExistsAsync($"{prefix}{key}")).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_invalidate_entry_overwritten_without_tag()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        using var cache = CreateCache(prefix);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("tagged"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // Plain untagged overwrite stamps a fresh birth time and carries no tags.
        await cache.UpsertAsync(key, "overwritten", TimeSpan.FromMinutes(10), AbortToken);

        await cache.RemoveByTagAsync(tag, AbortToken);

        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("overwritten");
    }

    [Fact]
    public async Task should_not_invalidate_entry_recreated_after_tag_bump()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var oldTag = Faker.Random.AlphaNumeric(8);
        var newTag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            key,
            "v1",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [oldTag] },
            AbortToken
        );

        // Re-tag the same key. The new write's birth time is newer than the oldTag marker bumped below.
        await cache.UpsertEntryAsync(
            key,
            "v2",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [newTag] },
            AbortToken
        );

        // oldTag no longer applies to the live entry (it carries newTag now), so invalidating oldTag is a no-op.
        await cache.RemoveByTagAsync(oldTag, AbortToken);
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();

        // newTag does apply: the entry reads as a miss (the clock moves so the marker postdates the v2 write).
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(newTag, AbortToken);
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_preserve_failsafe_reserve_under_tag_invalidation()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var failSafeOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(1),
            Tags = [tag],
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), failSafeOptions, AbortToken);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // Direct read misses, but the physical reserve survives.
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await Database.KeyExistsAsync($"{prefix}{key}")).Should().BeTrue();

        // A failing fail-safe factory still serves the stale reserve.
        var result = await cache.GetOrAddAsync<string>(
            key,
            _ => throw new InvalidOperationException("downstream unavailable"),
            failSafeOptions,
            AbortToken
        );
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
        result.IsStale.Should().BeTrue();
    }

    [Fact]
    public async Task should_logically_clear_with_clear_async_preserving_physical_entries()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.ClearAsync(AbortToken);

        // Logical clear: direct read misses, but the key is physically retained (unlike FlushAsync).
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await Database.KeyExistsAsync($"{prefix}{key}")).Should().BeTrue();
    }

    [Fact]
    public async Task should_logically_remove_with_flush_async_dropping_reserves_keeping_keys_physical()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var failSafeOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(1),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), failSafeOptions, AbortToken);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.FlushAsync(AbortToken);

        // Logical flush (FusionCache Clear(false)): no FLUSHDB — the entry key is physically retained and the
        // remove-generation marker is written under its reserved key.
        (await Database.KeyExistsAsync($"{prefix}{key}")).Should().BeTrue();
        (await Database.KeyExistsAsync($"{prefix}{_RemoveMarkerSuffix}")).Should().BeTrue();

        // ...yet the entry reads as a hard miss.
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        // Unlike ClearAsync, FlushAsync drops the fail-safe reserve: a failing factory cannot serve the stale value.
        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new InvalidOperationException("downstream unavailable"),
                failSafeOptions,
                AbortToken
            );
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_stay_invalidated_when_marker_is_lost_because_markers_are_raise_only()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        // One-tick refresh window: the cache ages a marker snapshot on the injected clock, so advancing it one
        // millisecond before a read makes that read re-resolve the deleted marker (and see it absent).
        using var cache = CreateCache(prefix, TimeSpan.FromTicks(1), clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            key,
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        // Delete the tag marker key. This is anomalous: markers carry NO TTL (WriteTagMarkerAsync's durable
        // SetIfHigher write passes no expiry), so they never expire on their own — only a Redis maxmemory eviction
        // could drop one. The per-tag marker cache is RAISE-ONLY (review #5): a re-resolve that finds the marker
        // absent must NOT lower the invalidation this process already observed, or a stale/lagging read could
        // resurrect stale data. So a process that saw the RemoveByTag keeps the entry invalidated even after the
        // marker key is gone (the entry's own physical TTL is the ultimate backstop).
        await Database.KeyDeleteAsync($"{prefix}{_TagMarkerNamespace}{tag}");
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached
            .HasValue.Should()
            .BeFalse(
                "raise-only markers never lower, so a lost marker does not resurrect a previously-invalidated entry"
            );
    }

    [Fact]
    public async Task should_stay_invalidated_when_marker_is_lost_after_local_marker_cache_prune()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        // One-tick refresh window: the prune's stale threshold (window * 8) is measured on the injected clock, so
        // advancing it one millisecond before the reads below makes the next read run the prune.
        using var cache = CreateCache(prefix, TimeSpan.FromTicks(1), clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var otherKey = Faker.Random.AlphaNumeric(10);
        var otherTag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            key,
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // A second tagged entry whose reads drive the marker-cache prune without touching `tag` itself.
        await cache.UpsertEntryAsync(
            otherKey,
            "other",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [otherTag] },
            AbortToken
        );

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        // Lose the durable marker (in production only a maxmemory eviction can do this — markers carry no TTL).
        await Database.KeyDeleteAsync($"{prefix}{_TagMarkerNamespace}{tag}");
        clock.Advance(TimeSpan.FromMilliseconds(1));

        // `tag`'s raised local snapshot is now past the stale threshold, so reading a DIFFERENT tag makes
        // _PruneMarkerCacheIfDue run while `tag` is stale. Raised invalidation markers are exempt from the
        // age-prune (they are the raise-only floor); before that exemption these prunes evicted the floor, and
        // with the durable marker also gone the next read of `key` resurrected the invalidated entry.
        (await cache.GetAsync<string>(otherKey, AbortToken)).HasValue.Should().BeTrue();
        (await cache.GetAsync<string>(otherKey, AbortToken)).HasValue.Should().BeTrue();

        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached
            .HasValue.Should()
            .BeFalse("a raised invalidation marker must survive the local marker-cache prune (raise-only floor)");
    }

    [Fact]
    public async Task should_propagate_tag_invalidation_across_instances_within_refresh_window()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var window = TimeSpan.FromMilliseconds(50);
        var clock = CreateFakeClock();
        using var writer = CreateCache(prefix, window, clock);
        using var reader = CreateCache(prefix, window, clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await writer.UpsertEntryAsync(
            key,
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // Reader caches the (absent) marker now.
        (await reader.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();

        // Writer invalidates the tag (writes the L2 marker); the clock moves so the marker postdates the entry.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await writer.RemoveByTagAsync(tag, AbortToken);

        // Inside the window the reader still serves its cached marker; past it, it re-resolves and sees the
        // invalidation. Both instances age their marker snapshots on the shared injected clock.
        (await reader.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();

        clock.Advance(window);

        (await reader.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_invalidate_immediately_on_the_issuing_instance()
    {
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        // A long window proves the issuing instance does NOT depend on a refresh to observe its own bump.
        var clock = CreateFakeClock();
        using var cache = CreateCache(prefix, TimeSpan.FromHours(1), clock);
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            key,
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync(tag, AbortToken);

        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_be_noop_for_unknown_tag()
    {
        await FlushAsync();
        using var cache = CreateCache($"{Faker.Random.AlphaNumeric(8)}:");

        // RemoveByTag for a tag no entry carries is a harmless marker write.
        var act = async () => await cache.RemoveByTagAsync(Faker.Random.AlphaNumeric(12), AbortToken);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_exclude_invalidated_and_logically_expired_entries_from_get_by_prefix()
    {
        // given - live value, cached null, logically expired reserve, and tag-invalidated entry under one prefix
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache($"{Faker.Random.AlphaNumeric(8)}:", timeProvider: clock);
        var prefix = $"{Faker.Random.AlphaNumeric(6)}:";

        var shortReserve = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
        };
        var taggedOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(10), Tags = ["drop"] };

        await cache.UpsertEntryAsync($"{prefix}expired", "stale", shortReserve, AbortToken);
        await cache.UpsertEntryAsync($"{prefix}tagged", "gone", taggedOptions, AbortToken);
        await cache.UpsertAsync($"{prefix}live", "ok", TimeSpan.FromMinutes(10), AbortToken);
        await cache.UpsertAsync<string?>($"{prefix}null", null, TimeSpan.FromMinutes(10), AbortToken);

        clock.Advance(TimeSpan.FromSeconds(10));
        await cache.RemoveByTagAsync("drop", AbortToken);

        // when
        var results = await cache.GetByPrefixAsync<string>($"{prefix}", AbortToken);

        // then - only live hits (including cached null with HasValue == true) are returned; no NoValue entries
        results.Should().HaveCount(2);
        results[$"{prefix}live"].HasValue.Should().BeTrue();
        results[$"{prefix}live"].Value.Should().Be("ok");
        results[$"{prefix}null"].HasValue.Should().BeTrue();
        results[$"{prefix}null"].IsNull.Should().BeTrue();
        results.Should().NotContainKey($"{prefix}expired");
        results.Should().NotContainKey($"{prefix}tagged");
    }
}
