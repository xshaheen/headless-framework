// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

public sealed class SetOperationsTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    [Fact]
    public async Task should_add_to_set()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var values = new List<string> { "value1", "value2", "value3" };

        // when
        var result = await cache.SetAddAsync(key, values, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(3);
    }

    [Fact]
    public async Task should_get_set_values()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var values = new List<string> { "value1", "value2", "value3" };
        await cache.SetAddAsync(key, values, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().HaveCount(3);
        result.Value.Should().BeEquivalentTo(values);
    }

    [Fact]
    public async Task should_get_set_values_with_pagination()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var values = Enumerable.Range(1, 10).Select(i => $"value{i}").ToList();
        await cache.SetAddAsync(key, values, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.GetSetAsync<string>(key, pageIndex: 1, pageSize: 3, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_remove_from_set()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var values = new List<string> { "value1", "value2", "value3" };
        await cache.SetAddAsync(key, values, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.SetRemoveAsync(key, ["value1", "value2"], TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(2);
        var remaining = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        remaining.Value.Should().ContainSingle();
        remaining.Value.Should().Contain("value3");
    }

    [Fact]
    public async Task should_return_no_value_when_set_not_exists()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var result = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then - #553: an absent key is NoValue (Value is null), not a non-null empty collection
        result.HasValue.Should().BeFalse();
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_return_zero_when_add_empty_set()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var result = await cache.SetAddAsync<string>(key, [], TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(0);
    }

    [Fact]
    public async Task should_add_string_as_single_value()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when - passing string directly (will be treated as enumerable of chars if not handled)
        var result = await cache.SetAddAsync(key, new[] { "single-value" }, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(1);
        var values = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        values.Value.Should().Contain("single-value");
    }

    [Fact]
    public async Task should_handle_complex_objects_in_set()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var values = new List<TestSetObject>
        {
            new() { Id = 1, Name = "First" },
            new() { Id = 2, Name = "Second" },
        };

        // when
        var result = await cache.SetAddAsync(key, values, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(2);
        var retrieved = await cache.GetSetAsync<TestSetObject>(key, cancellationToken: AbortToken);
        retrieved.Value.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_extend_key_ttl_when_existing_set_member_is_readded_with_later_expiration()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var database = Fixture.ConnectionMultiplexer.GetDatabase();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.SetAddAsync(key, ["value"], TimeSpan.FromSeconds(1), AbortToken);

        // when
        var added = await cache.SetAddAsync(key, ["value"], TimeSpan.FromSeconds(5), AbortToken);

        // then
        added.Should().Be(0);

        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeCloseTo(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task should_rearm_key_ttl_after_removing_furthest_expiring_set_member()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var database = Fixture.ConnectionMultiplexer.GetDatabase();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.SetAddAsync(key, ["short"], TimeSpan.FromSeconds(3), AbortToken);
        await cache.SetAddAsync(key, ["long"], TimeSpan.FromSeconds(20), AbortToken);

        // when
        var removed = await cache.SetRemoveAsync(key, ["long"], expiration: null, AbortToken);

        // then
        removed.Should().Be(1);

        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeLessThan(TimeSpan.FromSeconds(10));
        ttl.Value.Should().BeCloseTo(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task should_persist_set_key_when_member_without_expiration_is_added()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var database = Fixture.ConnectionMultiplexer.GetDatabase();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.SetAddAsync(key, ["expiring"], TimeSpan.FromSeconds(5), AbortToken);

        // when
        var added = await cache.SetAddAsync(key, ["immortal"], expiration: null, AbortToken);

        // then
        added.Should().Be(1);

        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().BeNull();
    }

    [Fact]
    public async Task should_report_a_set_as_absent_when_every_member_expired_but_its_key_remains()
    {
        // given - a member already expired on Redis's clock, under a key Redis has not dropped yet
        await FlushAsync();
        using var cache = CreateCache();
        var database = Fixture.ConnectionMultiplexer.GetDatabase();
        var key = Faker.Random.AlphaNumeric(10);
        await database.SortedSetAddAsync(key, "expired", score: 1);
        await database.KeyExpireAsync(key, TimeSpan.FromMinutes(5));

        // when
        var exists = await cache.ExistsAsync(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then
        exists.Should().BeFalse();
        expiration.Should().BeNull();
        expired.Should().BeFalse();
    }

    // A clear or flush hides what the cache wrote before it, and the cache did not write this key.
    [Theory]
    [InlineData(null)]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_fail_instead_of_reporting_absence_when_the_key_holds_a_type_the_cache_never_writes(
        string? invalidation
    )
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var database = Fixture.ConnectionMultiplexer.GetDatabase();
        var key = Faker.Random.AlphaNumeric(10);
        var newExpiration = TimeSpan.FromMinutes(5);
        await database.HashSetAsync(key, "field", "value");

        if (invalidation is "clear")
        {
            await cache.ClearAsync(AbortToken);
        }
        else if (invalidation is "flush")
        {
            await cache.FlushAsync(AbortToken);
        }

        // when
        Func<Task>[] calls =
        [
            async () => await cache.ExistsAsync(key, AbortToken),
            async () => await cache.GetExpirationAsync(key, AbortToken),
            async () => await cache.ExpireAsync(key, AbortToken),
            async () => await cache.GetSetAsync<string>(key, cancellationToken: AbortToken),
            async () => await cache.GetAsync<string>(key, AbortToken),
            async () => await cache.TryInsertAsync(key, "new", newExpiration, AbortToken),
            async () => await cache.TryReplaceAsync(key, "new", newExpiration, AbortToken),
            async () => await cache.IncrementAsync(key, 1L, newExpiration, AbortToken),
            async () => await cache.SetAddAsync(key, new[] { "new" }, newExpiration, AbortToken),
        ];

        // then
        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<RedisServerException>()).Which.Kind.Should().Be(RedisErrorKind.WrongType);
        }

        (await database.HashGetAsync(key, "field")).ToString().Should().Be("value");
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_fail_a_set_read_only_while_the_key_holds_a_live_value(string invalidation)
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var droppedKey = Faker.Random.AlphaNumeric(10);
        var liveKey = Faker.Random.AlphaNumeric(11);
        await cache.UpsertAsync(droppedKey, "dropped", TimeSpan.FromMinutes(5), AbortToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        await (invalidation is "clear" ? cache.ClearAsync(AbortToken) : cache.FlushAsync(AbortToken));
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.UpsertAsync(liveKey, "live", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var dropped = await cache.GetSetAsync<string>(droppedKey, cancellationToken: AbortToken);
        var readLive = async () => await cache.GetSetAsync<string>(liveKey, cancellationToken: AbortToken);

        // then
        dropped.HasValue.Should().BeFalse("every read misses a value written before the clear or flush");
        (await readLive.Should().ThrowAsync<RedisServerException>()).Which.Kind.Should().Be(RedisErrorKind.WrongType);
    }

    [Fact]
    public async Task should_start_a_new_set_when_the_key_held_a_counter_before_a_clear()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.ClearAsync(AbortToken);
        var beforeAdd = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        var added = await cache.SetAddAsync(key, new[] { "member" }, TimeSpan.FromMinutes(5), AbortToken);
        var afterAdd = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        beforeAdd.HasValue.Should().BeFalse();
        added.Should().Be(1);
        afterAdd.Value.Should().Equal("member");
    }

    private sealed record TestSetObject
    {
        public int Id { get; init; }
        public required string Name { get; init; }
    }

    [Fact]
    public async Task should_read_set_members_by_the_redis_clock_when_the_app_clock_runs_ahead()
    {
        // given - an app clock years ahead of Redis; members expire by Redis's clock
        await FlushAsync();
        using var cache = CreateCache(
            timeProvider: new FakeTimeProvider(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero))
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, [1, 2], TimeSpan.FromMinutes(5), AbortToken);

        // when
        var all = await cache.GetSetAsync<int>(key, cancellationToken: AbortToken);
        var page = await cache.GetSetAsync<int>(key, pageIndex: 1, pageSize: 1, cancellationToken: AbortToken);

        // then - the members are still live on Redis, so the read returns them
        all.Value.Should().BeEquivalentTo([1, 2]);
        page.Value.Should().ContainSingle();
    }

    [Fact]
    public async Task should_hide_expired_set_members_when_the_app_clock_runs_behind()
    {
        // given - an app clock years behind Redis
        await FlushAsync();
        using var cache = CreateCache(
            timeProvider: new FakeTimeProvider(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero))
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, [1], TimeSpan.FromMilliseconds(200), AbortToken);
        await cache.SetAddAsync(key, [2], TimeSpan.FromMinutes(5), AbortToken);

        // when - the short member expires on Redis's clock
        // real-wait: the member's expiry is decided by the Redis server clock (the app clock here is deliberately skewed years away), so only real time moves it
        await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(700), AbortToken);
        var result = await cache.GetSetAsync<int>(key, cancellationToken: AbortToken);

        // then
        result.Value.Should().BeEquivalentTo([2]);
    }

    [Fact]
    public async Task should_round_trip_literal_null_sentinel_string_in_set()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var added = await cache.SetAddAsync(key, ["@@NULL"], TimeSpan.FromMinutes(5), AbortToken);
        var paged = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        var all = await cache.GetAllSetMembersAsync<string>(key, AbortToken);

        // then
        added.Should().Be(1);
        paged.HasValue.Should().BeTrue();
        paged.Value.Should().Equal("@@NULL");
        all.HasValue.Should().BeTrue();
        all.Value.Should().Equal("@@NULL");
    }
}
