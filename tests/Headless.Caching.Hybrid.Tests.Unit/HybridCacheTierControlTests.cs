// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// Per-call tier-write control (<see cref="CacheEntryOptions.SkipMemoryCacheWrite"/>,
/// <see cref="CacheEntryOptions.SkipDistributedCacheWrite"/>), per-tier read skips, and force-refresh
/// (<see cref="CacheEntryOptions.SkipCacheRead"/>).
/// </summary>
public sealed class HybridCacheTierControlTests : HybridCacheTestBase
{
    private static CacheEntryOptions _Options(
        bool skipMemory = false,
        bool skipDistributed = false,
        bool skipRead = false,
        bool skipMemoryRead = false,
        bool skipDistributedRead = false,
        bool failSafe = false
    ) =>
        new()
        {
            Duration = TimeSpan.FromMinutes(5),
            SkipMemoryCacheWrite = skipMemory,
            SkipDistributedCacheWrite = skipDistributed,
            SkipCacheRead = skipRead,
            SkipMemoryCacheRead = skipMemoryRead,
            SkipDistributedCacheRead = skipDistributedRead,
            IsFailSafeEnabled = failSafe,
            FailSafeMaxDuration = TimeSpan.FromHours(1),
        };

    [Fact]
    public async Task skip_cache_read_runs_factory_even_when_a_fresh_value_already_exists()
    {
        // given — a fresh value is already cached in both tiers
        var (cache, _, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var factoryCalls = 0;

        var first = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return new ValueTask<int?>(1);
            },
            _Options(),
            AbortToken
        );
        first.Value.Should().Be(1);
        factoryCalls.Should().Be(1);

        // when — force-refresh bypasses the cached read and re-runs the factory
        var second = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return new ValueTask<int?>(2);
            },
            _Options(skipRead: true),
            AbortToken
        );

        // then
        factoryCalls.Should().Be(2, "SkipCacheRead must force the factory to run even on a fresh hit");
        second.Value.Should().Be(2);
        second.IsStale.Should().BeFalse();
    }

    [Fact]
    public async Task skip_cache_read_with_failsafe_propagates_when_factory_throws_because_no_reserve_was_read()
    {
        // given — a physically-present stale reserve exists in both tiers that fail-safe would normally serve
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));
        await PlantEntryAsync(l2, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));

        // when / then — SkipCacheRead skips the reserve read, so factory failure propagates even with fail-safe enabled
        var act = async () =>
            await cache.GetOrAddAsync<int>(
                key,
                _ => throw new InvalidOperationException("upstream unavailable"),
                _Options(skipRead: true, failSafe: true),
                AbortToken
            );
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(true, false, false, false, true)] // SkipMemoryCacheWrite via factory -> L2 only
    [InlineData(true, false, true, false, true)] // SkipMemoryCacheWrite via upsert -> L2 only
    [InlineData(false, true, false, true, false)] // SkipDistributedCacheWrite via factory -> L1 only
    [InlineData(false, true, true, true, false)] // SkipDistributedCacheWrite via upsert -> L1 only
    [InlineData(false, false, false, true, true)] // All flags false via factory -> both tiers
    public async Task should_honor_tier_write_skip_flags(
        bool skipMemory,
        bool skipDistributed,
        bool viaUpsert,
        bool expectL1,
        bool expectL2
    )
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 100);
        var options = _Options(skipMemory: skipMemory, skipDistributed: skipDistributed);

        // when
        if (viaUpsert)
        {
            await cache.UpsertEntryAsync(key, value, options, AbortToken);
        }
        else
        {
            var result = await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(value), options, AbortToken);
            result.Value.Should().Be(value);
        }

        // then
        var l1Entry = await l1.GetAsync<int>(key, AbortToken);
        var l2Entry = await l2.GetAsync<int>(key, AbortToken);
        l1Entry.HasValue.Should().Be(expectL1);
        l2Entry.HasValue.Should().Be(expectL2);

        if (expectL1)
        {
            l1Entry.Value.Should().Be(value);
        }

        if (expectL2)
        {
            l2Entry.Value.Should().Be(value);
        }
    }

    [Theory]
    [InlineData(true, true, false, 22, 0, 22, 22)] // SkipMemoryRead bypasses L1(11), serves L2(22) and promotes to L1
    [InlineData(true, false, true, 11, 0, 11, 22)] // SkipDistributedRead serves L1(11) without reading L2
    [InlineData(false, false, true, 33, 1, 33, 33)] // SkipDistributedRead + L1 miss runs factory(33) without reading L2
    [InlineData(true, true, true, 33, 1, 33, 33)] // Both read flags set runs factory(33) like SkipCacheRead
    [InlineData(false, false, false, 22, 0, 22, 22)] // Neither flag + L1 miss reads L2(22) and promotes to L1
    public async Task should_honor_per_tier_read_skip_flags(
        bool seedL1,
        bool skipMemoryRead,
        bool skipDistributedRead,
        int expectedValue,
        int expectedFactoryCalls,
        int expectedL1After,
        int expectedL2After
    )
    {
        // given — L2 holds 22 (always), L1 optionally holds 11, and a factory returns 33 if invoked
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(key, 22, _Options(skipMemory: true), AbortToken);

        if (seedL1)
        {
            await cache.UpsertEntryAsync(key, 11, _Options(skipDistributed: true), AbortToken);
        }

        var factoryCalls = 0;

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return new ValueTask<int?>(33);
            },
            _Options(skipMemoryRead: skipMemoryRead, skipDistributedRead: skipDistributedRead),
            AbortToken
        );

        // then
        result.Value.Should().Be(expectedValue);
        result.IsStale.Should().BeFalse();
        factoryCalls.Should().Be(expectedFactoryCalls);
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(expectedL1After);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(expectedL2After);
    }

    [Fact]
    public async Task should_not_promote_l2_hit_to_l1_when_get_or_add_sets_skip_memory_cache_write()
    {
        // given — entry exists in L2 only
        var (cache, l1, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(key, 22, _Options(skipMemory: true), AbortToken);
        var factoryCalls = 0;

        // when — GetOrAddAsync hits L2 with SkipMemoryCacheWrite = true
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCalls++;
                return new ValueTask<int?>(99);
            },
            _Options(skipMemory: true),
            AbortToken
        );

        // then — L2 hit is returned without running the factory, and L1 stays empty
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(22);
        factoryCalls.Should().Be(0);
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_serve_get_or_add_from_plain_remote_cache_that_does_not_implement_factory_store()
    {
        // given — a plain IRemoteCache L2 (no IFactoryCacheStore) holding "from-l2"
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<string>("k", Arg.Any<CancellationToken>())
            .Returns(
                new CacheValueWithExpiration<string>(
                    new CacheValue<string>("from-l2", hasValue: true),
                    TimeSpan.FromMinutes(5)
                )
            );
        var cache = CreateHybridCache(l1, l2);
        var factoryCalls = 0;

        // when — cold L1 GetOrAddAsync runs
        var result = await cache.GetOrAddAsync(
            "k",
            _ =>
            {
                factoryCalls++;
                return new ValueTask<string?>("from-factory");
            },
            _Options(),
            AbortToken
        );

        // then — served from plain L2 without running factory and promoted to L1
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("from-l2");
        factoryCalls.Should().Be(0);
        (await l1.GetAsync<string>("k", AbortToken)).Value.Should().Be("from-l2");
    }

    [Fact]
    public async Task should_clamp_expired_and_max_value_expirations_on_plain_non_factory_tiers()
    {
        // given — plain IInMemoryCache L1 and plain IRemoteCache L2 (neither implements IFactoryCacheStore)
        var l1 = Substitute.For<IInMemoryCache>();
        var l2 = Substitute.For<IRemoteCache>();
        TimeSpan? capturedL1Expiration = null;
        TimeSpan? capturedL2Expiration = null;
        l2.UpsertAsync("expired", Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedL2Expiration = call.ArgAt<TimeSpan?>(2);
                // Advance clock between L2 write and L1 write so PhysicalExpiresAt - now becomes negative.
                FakeTime.Advance(TimeSpan.FromMilliseconds(10));
                return new ValueTask<bool>(false);
            });
        l1.UpsertAsync("expired", Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var exp = call.ArgAt<TimeSpan?>(2);
                if (exp < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(call), "expiration must be non-negative");
                }

                capturedL1Expiration = exp;
                return new ValueTask<bool>(false);
            });
        l2.UpsertAsync("forever", Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedL2Expiration = call.ArgAt<TimeSpan?>(2);
                return new ValueTask<bool>(true);
            });
        l1.UpsertAsync("forever", Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedL1Expiration = call.ArgAt<TimeSpan?>(2);
                return new ValueTask<bool>(true);
            });

        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { DefaultLocalExpiration = null });

        // when — expire-immediately entry written when clock ticks before L1 write
        await cache.UpsertEntryAsync("expired", 1, new CacheEntryOptions { Duration = TimeSpan.Zero }, AbortToken);

        // then — L1 receives TimeSpan.Zero instead of throwing on negative expiration
        capturedL1Expiration.Should().Be(TimeSpan.Zero);
        capturedL2Expiration.Should().Be(TimeSpan.Zero);

        // when — TimeSpan.MaxValue (never expire) entry written
        await cache.UpsertEntryAsync("forever", 2, new CacheEntryOptions { Duration = TimeSpan.MaxValue }, AbortToken);

        // then — both plain tiers receive null expiration instead of ~8000 years
        capturedL2Expiration.Should().BeNull();
        capturedL1Expiration.Should().BeNull();
    }

    [Fact]
    public async Task should_saturate_default_local_expiration_when_adding_to_now_would_overflow()
    {
        // given — valid TimeSpan.MaxValue DefaultLocalExpiration
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = TimeSpan.MaxValue });
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var act = async () =>
            await cache.UpsertEntryAsync(
                key,
                42,
                new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
                AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
    }
}
