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
}
