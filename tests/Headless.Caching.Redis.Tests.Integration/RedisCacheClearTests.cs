// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Caching;
using Headless.Redis;
using Headless.Serializer;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// What a clear does to sets and counters, which carry the generation of the newest clear or flush instead of a birth
/// time. The shared conformance suite covers the plain clear.
/// </summary>
public sealed class RedisCacheClearTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    private static readonly TimeSpan _Expiration = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task should_keep_counters_and_sets_written_after_a_clear_when_the_clear_is_replayed()
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache($"{Faker.Random.AlphaNumeric(8)}:", timeProvider: clock);
        var markers = (ISeedableTagMarkerCache)cache;
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var clearedAt = clock.GetUtcNow();
        await markers.WriteClearMarkerAsync(clearedAt, AbortToken);
        await cache.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await cache.SetAddAsync(setKey, new[] { "after" }, _Expiration, AbortToken);

        // when - a replay carries the original timestamp, and an older clear can still arrive late
        await markers.WriteClearMarkerAsync(clearedAt, AbortToken);
        await markers.WriteClearMarkerAsync(clearedAt - TimeSpan.FromSeconds(10), AbortToken);

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(5L);
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("after");

        // when
        await markers.WriteClearMarkerAsync(clearedAt + TimeSpan.FromSeconds(10), AbortToken);

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).HasValue.Should().BeFalse();
    }

    // The hybrid cache marks a clear on its own node and on its peers before it writes the clear to Redis.
    [Fact]
    public async Task should_keep_counters_and_sets_that_a_peer_writes_before_the_clear_reaches_redis()
    {
        // given
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        using var origin = CreateCache(prefix, timeProvider: clock);
        using var peer = CreateCache(prefix, timeProvider: clock);
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        await origin.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await origin.SetAddAsync(setKey, new[] { "before" }, _Expiration, AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var clearedAt = clock.GetUtcNow();

        // when
        ((ISeedableTagMarkerCache)origin).SeedClearMarker(clearedAt);
        ((ISeedableTagMarkerCache)peer).SeedClearMarker(clearedAt);
        var clearedCounter = await peer.GetAsync<long>(counterKey, AbortToken);
        var newCounter = await peer.IncrementAsync(counterKey, 1L, _Expiration, AbortToken);
        await peer.SetAddAsync(setKey, new[] { "after" }, _Expiration, AbortToken);
        await ((ISeedableTagMarkerCache)origin).WriteClearMarkerAsync(clearedAt, AbortToken);

        // then
        clearedCounter.HasValue.Should().BeFalse();
        newCounter.Should().Be(1L);
        (await origin.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1L);
        (await origin.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("after");
    }

    // A node can know a flush or clear that Redis does not have, because the write failed or a peer has yet to send it.
    // Counters and sets written since then carry its timestamp, and here the next clear gets the same one.
    [Theory]
    [InlineData("flush", "through the hybrid cache")]
    [InlineData("flush", "directly")]
    [InlineData("clear", "directly")]
    public async Task should_clear_counters_and_sets_written_after_an_invalidation_that_redis_does_not_have(
        string known,
        string cleared
    )
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache($"{Faker.Random.AlphaNumeric(8)}:", timeProvider: clock);
        var markers = (ISeedableTagMarkerCache)cache;
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var now = clock.GetUtcNow();

        if (known is "flush")
        {
            markers.SeedRemoveMarker(now);
        }
        else
        {
            markers.SeedClearMarker(now);
        }

        await cache.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await cache.SetAddAsync(setKey, new[] { "before" }, _Expiration, AbortToken);

        // when
        if (cleared is "directly")
        {
            await cache.ClearAsync(AbortToken);
        }
        else
        {
            markers.SeedClearMarker(now);
            await markers.WriteClearMarkerAsync(now, AbortToken);
        }

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_counters_and_sets_written_after_a_clear_when_an_older_clear_reaches_redis_late()
    {
        // given - this node knows both clears before Redis has either of them
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache($"{Faker.Random.AlphaNumeric(8)}:", timeProvider: clock);
        var markers = (ISeedableTagMarkerCache)cache;
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var older = clock.GetUtcNow();
        markers.SeedClearMarker(older);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var newer = clock.GetUtcNow();
        markers.SeedClearMarker(newer);
        await cache.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await cache.SetAddAsync(setKey, new[] { "after" }, _Expiration, AbortToken);

        // when
        await markers.WriteClearMarkerAsync(older, AbortToken);
        await markers.WriteClearMarkerAsync(newer, AbortToken);

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(5L);
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("after");
    }

    // Two flushes in one millisecond, or a flush by a host whose clock runs ahead, leave a generation that is not older
    // than the next clear.
    [Theory]
    [InlineData(2, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 5000)]
    public async Task should_clear_counters_and_sets_when_earlier_flushes_are_ahead_of_the_clear(
        int flushes,
        int millisecondsAhead
    )
    {
        // given
        await FlushAsync();
        var prefix = $"{Faker.Random.AlphaNumeric(8)}:";
        var clock = CreateFakeClock();
        var flushClock = CreateFakeClock();
        flushClock.Advance(TimeSpan.FromMilliseconds(millisecondsAhead));
        using var cache = CreateCache(prefix, timeProvider: clock);
        using var flushingHost = CreateCache(prefix, timeProvider: flushClock);

        for (var i = 0; i < flushes; i++)
        {
            await flushingHost.FlushAsync(AbortToken);
        }

        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        await cache.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await cache.SetAddAsync(setKey, new[] { "before" }, _Expiration, AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var clearedAt = clock.GetUtcNow();
        var markers = (ISeedableTagMarkerCache)cache;

        // when - this is how the hybrid cache clears its Redis tier
        markers.SeedClearMarker(clearedAt);
        await markers.WriteClearMarkerAsync(clearedAt, AbortToken);

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).HasValue.Should().BeFalse();

        // when - a replay of that clear finds a newer counter and a newer set
        (await cache.IncrementAsync(counterKey, 1L, _Expiration, AbortToken)).Should().Be(1L);
        await cache.SetAddAsync(setKey, new[] { "after" }, _Expiration, AbortToken);
        await markers.WriteClearMarkerAsync(clearedAt, AbortToken);

        // then
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1L);
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("after");
    }

    [Fact]
    public async Task should_clear_counters_and_sets_when_the_caller_cancels_after_the_entries_are_cleared()
    {
        // given - a caller who cancels while Redis answers the first of the clear's two writes
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var endpoint = new DnsEndPoint("redis-primary", 6379);
        var server = Substitute.For<IServer>();
        server.IsConnected.Returns(true);
        var database = Substitute.For<IDatabase>();
        database
            .StringGetAsync(Arg.Any<RedisKey[]>(), CommandFlags.DemandMaster)
            .Returns(Task.FromResult<RedisValue[]>([RedisValue.Null, RedisValue.Null]));
        var raisedKeys = new List<string?>();
        database
            .ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object?>())
            .Returns(call =>
            {
                var parameters = call.ArgAt<object>(1);
                raisedKeys.Add(parameters.GetType().GetProperty("key")!.GetValue(parameters)!.ToString());
                caller.Cancel();

                return Task.FromResult(RedisResult.Create((RedisValue)"1"));
            });
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        multiplexer.GetServer(endpoint, Arg.Any<object?>()).Returns(server);
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        multiplexer.HashSlot(Arg.Any<RedisKey>()).Returns(-1);
        using var scripts = new HeadlessRedisScriptsLoader(multiplexer);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            CreateFakeClock(),
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        // when
        await cache.ClearAsync(caller.Token);

        // then - the marker that clears the entries, then the generation that clears counters and sets
        raisedKeys
            .Should()
            .SatisfyRespectively(
                marker => marker.Should().Be("\0__clear"),
                generation => generation.Should().StartWith("\0__native:")
            );
    }

    [Fact]
    public async Task should_not_count_the_keys_a_clear_writes_when_the_cache_has_no_prefix()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        await cache.UpsertAsync(Faker.Random.AlphaNumeric(10), "value", _Expiration, AbortToken);

        // when
        await cache.ClearAsync(AbortToken);

        // then - the first count scans the keys, and the next one subtracts the marker keys from the database size
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
    }
}
