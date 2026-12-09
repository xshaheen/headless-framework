// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

public sealed class HybridCacheFailSafeTests : HybridCacheTestBase
{
    #region Stale Reserve Fallback When Factory Throws

    [Theory]
    [InlineData("l1")]
    [InlineData("l2")]
    [InlineData("l1-with-throwing-l2")]
    [InlineData("l1-with-non-factory-l2")]
    public async Task should_serve_stale_reserve_when_factory_throws(string scenario)
    {
        // given — logically expired, physically present reserve planted in the target tier
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        HybridCache cache;

        switch (scenario)
        {
            case "l1":
            case "l2":
            {
                var (c, l1, l2, _) = CreateCache();
                cache = c;
                await PlantEntryAsync(
                    string.Equals(scenario, "l1", StringComparison.Ordinal) ? (ICache)l1 : l2,
                    key,
                    staleValue,
                    TimeSpan.FromMinutes(-1),
                    TimeSpan.FromHours(1)
                );
                break;
            }
            case "l1-with-throwing-l2":
            {
                var (c, l1) = CreateThrowingReadCache();
                cache = c;
                await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));
                break;
            }
            case "l1-with-non-factory-l2":
            {
                var l1 = CreateLocalCache();
                var l2 = Substitute.For<IRemoteCache>();
                l2.GetAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(CacheValue<int>.NoValue);
                l2.GetExpirationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((TimeSpan?)null);
                cache = CreateHybridCache(l1, l2);
                await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        // when — factory throws
        var result = await cache.GetOrAddAsync<int>(
            key,
            _ => throw new InvalidOperationException("upstream unavailable"),
            CreateFailSafeOptions(),
            AbortToken
        );

        // then — stale reserve served
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(staleValue);
        result.IsStale.Should().BeTrue("fail-safe must mark the value as stale");
    }

    #endregion

    #region No Behavior Change When Fail-Safe Disabled

    [Fact]
    public async Task should_preserve_two_tier_behavior_when_failsafe_disabled()
    {
        // given
        var (cache, _, _, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = null });
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 1000);
        var factoryCallCount = 0;
        var duration = TimeSpan.FromMinutes(10);
        var opts = new CacheEntryOptions { Duration = duration };

        // Phase 1: cold miss -> factory runs
        var result1 = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCallCount++;
                return new ValueTask<int?>(value);
            },
            opts,
            AbortToken
        );
        result1.HasValue.Should().BeTrue();
        result1.Value.Should().Be(value);
        result1.IsStale.Should().BeFalse();
        factoryCallCount.Should().Be(1, "factory called once on cold miss");

        // Phase 2: L1 hit -> factory not called
        var result2 = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCallCount++;
                return new ValueTask<int?>(999);
            },
            opts,
            AbortToken
        );
        result2.HasValue.Should().BeTrue();
        result2.Value.Should().Be(value);
        result2.IsStale.Should().BeFalse();
        factoryCallCount.Should().Be(1, "factory must NOT be called on L1 hit");

        // Phase 3: advance past Duration -> factory re-runs (not served stale)
        FakeTime.Advance(duration.Add(TimeSpan.FromSeconds(1)));
        var result3 = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCallCount++;
                return new ValueTask<int?>(value);
            },
            opts,
            AbortToken
        );
        result3.HasValue.Should().BeTrue();
        result3.IsStale.Should().BeFalse("fail-safe is off; expired entries must not be served stale");
        factoryCallCount.Should().Be(2, "factory must re-run after full expiry with fail-safe disabled");
    }

    #endregion

    #region Factory Writes & L1 Promotion Bounds

    [Fact]
    public async Task should_write_l2_physical_and_l1_local_expiration_on_factory_success()
    {
        // given
        var localCap = TimeSpan.FromMinutes(2);
        var duration = TimeSpan.FromMinutes(10);
        var (cache, l1, l2, publisher) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = localCap });
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 1000);
        var opts = CreateFailSafeOptions(duration: duration, failSafeMaxDuration: TimeSpan.FromHours(2));

        // when
        var result = await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(value), opts, AbortToken);

        // then — value returned fresh; L2 holds physical reserve; L1 capped by DefaultLocalExpiration; publish sent
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(value);
        result.IsStale.Should().BeFalse();

        var l2Entry = await ((IFactoryCacheStore)l2).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        l2Entry.Found.Should().BeTrue("coordinator must have written the entry to L2");
        l2Entry.PhysicalExpiresAt.Should().NotBeNull("fail-safe writes must include physical expiry");
        var now = FakeTime.GetUtcNow().UtcDateTime;
        (l2Entry.PhysicalExpiresAt!.Value - now)
            .Should()
            .BeGreaterThan(duration, "L2 must hold the fail-safe physical reserve beyond logical TTL");

        var l1Exp = await l1.GetExpirationAsync(key, AbortToken);
        l1Exp.Should().HaveValue();
        l1Exp!
            .Value.Should()
            .BeLessThanOrEqualTo(
                localCap.Add(TimeSpan.FromSeconds(1)),
                "L1 expiration must be capped by DefaultLocalExpiration"
            );

        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_cap_l1_promotion_by_l2_logical_expiration(bool bulk)
    {
        // given — DefaultLocalExpiration is wider than L2's logical TTL while L2 holds a longer physical reserve
        var localCap = bulk ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5);
        var logicalTtl = bulk ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
        var (cache, l1, l2, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = localCap });
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 100);

        if (bulk)
        {
            var options = CreateFailSafeOptions(duration: logicalTtl, failSafeMaxDuration: TimeSpan.FromHours(2));
            await l2.GetOrAddAsync(key, _ => ValueTask.FromResult<int?>(value), options, AbortToken);
        }
        else
        {
            await PlantEntryAsync(l2, key, value, logicalTtl, TimeSpan.FromHours(1));
        }

        // when — public Get or GetAll reads fresh L2 and promotes to L1
        var observed = bulk
            ? (await cache.GetAllAsync<int>([key], AbortToken))[key].Value
            : (await cache.GetAsync<int>(key, AbortToken)).Value;
        var l1Expiration = await l1.GetExpirationAsync(key, AbortToken);

        // then — promoted L1 copy expires at L2's logical boundary, not the longer local cap
        observed.Should().Be(value);
        l1Expiration.Should().HaveValue();
        l1Expiration!.Value.Should().BeLessThan(localCap);
        l1Expiration.Value.Should().BeLessThanOrEqualTo(logicalTtl, "promotion must not outlive L2 logical freshness");
        l1Expiration.Value.Should().BeCloseTo(logicalTtl, TimeSpan.FromSeconds(2));

        FakeTime.Advance(logicalTtl + TimeSpan.FromSeconds(1));
        (await cache.GetAsync<int>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("normal Hybrid reads must not serve fail-safe reserves after logical expiry");
    }

    [Fact]
    public async Task should_not_promote_logically_expired_l2_into_l1_on_read()
    {
        // given — only L2 holds a logically-expired (physically-present) reserve; L1 is empty
        var (cache, l1, l2, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = null });
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        await PlantEntryAsync(l2, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));

        // when — drive the composite read primitive directly
        var entry = await ((IFactoryCacheStore)cache).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);

        // then — surfaced as stale candidate, NOT promoted into L1
        entry.Found.Should().BeTrue("the composite read must surface the L2 reserve as a stale candidate");
        entry.Value.Should().Be(staleValue);
        var l1Entry = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        l1Entry
            .Found.Should()
            .BeFalse("the read-path guard must not promote a logically-expired L2 reserve into L1 (#9)");
    }

    #endregion

    #region Fail-Safe Activation Throttle Restamp

    [Fact]
    public async Task should_refresh_l1_with_throttled_entry_when_failsafe_activates()
    {
        // given — only L2 holds the reserve; L1 is empty
        var throttle = TimeSpan.FromSeconds(30);
        var (cache, l1, l2, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = null });
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        var now = FakeTime.GetUtcNow().UtcDateTime;
        await PlantEntryAsync(l2, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));

        var opts = CreateFailSafeOptions(throttleDuration: throttle);
        var factoryCallCount = 0;

        // when — factory throws -> fail-safe activates from the L2-only reserve
        var activation = await cache.GetOrAddAsync<int>(
            key,
            _ =>
            {
                factoryCallCount++;
                throw new InvalidOperationException("upstream unavailable");
            },
            opts,
            AbortToken
        );

        // then — activating call returns stale value and stamps a logically-fresh throttle entry into L1
        activation.HasValue.Should().BeTrue();
        activation.Value.Should().Be(staleValue);
        activation.IsStale.Should().BeTrue("fail-safe activation serves the reserve as stale");
        factoryCallCount.Should().Be(1, "factory ran once on the activating call");

        var l1Entry = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        l1Entry.Found.Should().BeTrue("fail-safe must write a throttle entry into L1 after activation");
        l1Entry.LogicalExpiresAt.Should().NotBeNull();
        l1Entry.LogicalExpiresAt!.Value.Should().BeAfter(now);
        l1Entry.PhysicalExpiresAt.Should().NotBeNull();
        l1Entry.PhysicalExpiresAt!.Value.Should().BeOnOrAfter(l1Entry.LogicalExpiresAt.Value);

        // and — subsequent read within throttle window is a normal fresh L1 hit without invoking the factory
        var second = await cache.GetOrAddAsync<int>(
            key,
            _ =>
            {
                factoryCallCount++;
                throw new InvalidOperationException("upstream STILL unavailable");
            },
            opts,
            AbortToken
        );
        second.HasValue.Should().BeTrue();
        second.Value.Should().Be(staleValue);
        second.IsStale.Should().BeFalse("the throttle entry is logically fresh, so the read is a normal L1 hit");
        factoryCallCount.Should().Be(1, "the throttle window must absorb the read without re-invoking the factory");
    }

    [Fact]
    public async Task should_not_publish_when_failsafe_throttle_restamps_stale_entry()
    {
        // given — a logically-expired, physically-present reserve in L1
        var (cache, l1, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1));

        // when — fail-safe activates and throttle restamp is written through the composite store
        var result = await cache.GetOrAddAsync<int>(
            key,
            _ => throw new InvalidOperationException("upstream unavailable"),
            CreateFailSafeOptions(),
            AbortToken
        );

        // then — restamp does not broadcast invalidation
        result.Value.Should().Be(staleValue);
        result.IsStale.Should().BeTrue();
        await publisher.DidNotReceive().PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region Null-Timestamp L2 Entry Promotion

    [Theory]
    [InlineData(3)]
    [InlineData(null)]
    public async Task should_promote_null_timestamp_l2_entry_only_when_default_local_expiration_is_configured(
        int? localExpirationMinutes
    )
    {
        // given — legacy/unframed L2 returning null LogicalExpiresAt and PhysicalExpiresAt
        var value = Faker.Random.Int(1, 1000);
        var localExp = localExpirationMinutes is { } mins ? TimeSpan.FromMinutes(mins) : (TimeSpan?)null;
        var l1 = CreateLocalCache();
        using var l2 = new NullTimestampL2Adapter<int>(value);
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { DefaultLocalExpiration = localExp });

        var key = Faker.Random.AlphaNumeric(10);
        var now = FakeTime.GetUtcNow().UtcDateTime;

        // when
        var entry = await ((IFactoryCacheStore)cache).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);

        // then — always surfaced to caller; promoted to L1 bounded by ceiling iff DefaultLocalExpiration is set
        entry.Found.Should().BeTrue("the null-timestamp L2 entry must be surfaced");
        entry.Value.Should().Be(value);

        var l1Entry = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);

        if (localExp is { } expectedCap)
        {
            l1Entry
                .Found.Should()
                .BeTrue("null-timestamp L2 entry must be promoted into L1 when DefaultLocalExpiration is configured");
            var ceiling = now.Add(expectedCap);
            l1Entry.LogicalExpiresAt.Should().NotBeNull();
            l1Entry.LogicalExpiresAt!.Value.Should().BeCloseTo(ceiling, TimeSpan.FromSeconds(1));
            l1Entry.PhysicalExpiresAt.Should().NotBeNull();
            l1Entry.PhysicalExpiresAt!.Value.Should().BeCloseTo(ceiling, TimeSpan.FromSeconds(1));
        }
        else
        {
            l1Entry
                .Found.Should()
                .BeFalse(
                    "without DefaultLocalExpiration there is no finite bound, so null-timestamp L2 entries must not be promoted into L1"
                );
        }
    }

    #endregion
}
