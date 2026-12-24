// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.Redis;

namespace Tests;

/// <summary>Integration tests for <see cref="RedisDistributedSemaphoreStorage"/>.</summary>
[Collection<RedisTestFixture>]
public sealed class RedisDistributedSemaphoreStorageTests(RedisTestFixture fixture)
    : DistributedSemaphoreStorageTestsBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await fixture.FlushAllAsync(AbortToken);
    }

    protected override IDistributedSemaphoreStorage SemaphoreStorage => fixture.SemaphoreStorage;

    protected override TimeProvider TimeProvider => TimeProvider.System;

    protected override async Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        // real-wait: the lease and TTL the base scenarios advance past are enforced by Redis's own clock (key expiry and the scripts' TIME), which no fake clock moves
        await Task.Delay(amount + TimeSpan.FromMilliseconds(50), TimeProvider.System, cancellationToken);
    }

    // Redis-specific tests stay in leaf:

    [Fact]
    public async Task should_not_shrink_holders_key_ttl_when_shorter_holder_acquires()
    {
        var resource = $"semaphore:{Faker.Random.AlphaNumeric(10)}";
        var holdersKey = _GetHoldersKey(resource);
        await fixture.SemaphoreStorage.TryAcquireAsync(resource, "lock-1", 2, TimeSpan.FromSeconds(5), AbortToken);

        var second = await fixture.SemaphoreStorage.TryAcquireAsync(
            resource,
            "lock-2",
            2,
            TimeSpan.FromMilliseconds(100),
            AbortToken
        );

        second.Acquired.Should().BeTrue();
        var ttl = await fixture.ConnectionMultiplexer.GetDatabase().KeyTimeToLiveAsync(holdersKey);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task should_not_shrink_holders_key_ttl_when_shorter_holder_extends()
    {
        var resource = $"semaphore:{Faker.Random.AlphaNumeric(10)}";
        var holdersKey = _GetHoldersKey(resource);
        await fixture.SemaphoreStorage.TryAcquireAsync(resource, "lock-1", 2, TimeSpan.FromSeconds(5), AbortToken);
        await fixture.SemaphoreStorage.TryAcquireAsync(resource, "lock-2", 2, TimeSpan.FromSeconds(5), AbortToken);

        var extended = await fixture.SemaphoreStorage.TryExtendAsync(
            resource,
            "lock-2",
            TimeSpan.FromMilliseconds(100),
            AbortToken
        );

        extended.Should().BeTrue();
        var ttl = await fixture.ConnectionMultiplexer.GetDatabase().KeyTimeToLiveAsync(holdersKey);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task should_set_holders_key_safety_ttl_approximately_double_slot_ttl()
    {
        var resource = $"semaphore:{Faker.Random.AlphaNumeric(10)}";
        var holdersKey = _GetHoldersKey(resource);
        var slotTtl = TimeSpan.FromSeconds(10);

        await fixture.SemaphoreStorage.TryAcquireAsync(resource, "lock-1", 1, slotTtl, AbortToken);

        var keyTtl = await fixture.ConnectionMultiplexer.GetDatabase().KeyTimeToLiveAsync(holdersKey);
        keyTtl.Should().NotBeNull();
        keyTtl!.Value.Should().BeGreaterThan(slotTtl);
        keyTtl!.Value.Should().BeLessThanOrEqualTo(slotTtl * 2);
    }

    [Fact]
    public async Task should_exclude_expired_but_unpruned_slot_from_count_and_validate()
    {
        var resource = $"semaphore:{Faker.Random.AlphaNumeric(10)}";
        var holdersKey = _GetHoldersKey(resource);
        const string leaseId = "expired-lock-1";
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        // Redis compares the score with its own TIME, so any instant long past counts as expired.
        var pastExpiry = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await db.SortedSetAddAsync(holdersKey, leaseId, pastExpiry.ToUnixTimeMilliseconds());

        var count = await fixture.SemaphoreStorage.GetCountAsync(resource, AbortToken);
        var valid = await fixture.SemaphoreStorage.ValidateAsync(resource, leaseId, AbortToken);

        count.Should().Be(0);
        valid.Should().BeFalse();
    }

    [Fact]
    public async Task should_acquire_with_thirty_day_ttl_beyond_int_overflow_boundary()
    {
        var resource = $"semaphore:{Faker.Random.AlphaNumeric(10)}";
        var holdersKey = _GetHoldersKey(resource);
        const string leaseId = "long-ttl-lock";
        var ttl = TimeSpan.FromDays(30);
        var before = await _ReadRedisTimeMsAsync();

        var result = await fixture.SemaphoreStorage.TryAcquireAsync(resource, leaseId, 1, ttl, AbortToken);

        var after = await _ReadRedisTimeMsAsync();
        result.Acquired.Should().BeTrue();
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        var score = await db.SortedSetScoreAsync(holdersKey, leaseId);
        score.Should().NotBeNull();
        score!.Value.Should().BeGreaterThan(int.MaxValue);
        score!.Value.Should().BeInRange(before + ttl.TotalMilliseconds, after + ttl.TotalMilliseconds);
    }

    // The acquire script scores a slot by Redis's own TIME, so its expiry is compared with that clock.
    private async Task<long> _ReadRedisTimeMsAsync()
    {
        var time = await fixture.ConnectionMultiplexer.GetServers()[0].TimeAsync();

        return new DateTimeOffset(time).ToUnixTimeMilliseconds();
    }

    private static string _GetHoldersKey(string resource)
    {
        return "{" + resource + "}:holders";
    }
}
