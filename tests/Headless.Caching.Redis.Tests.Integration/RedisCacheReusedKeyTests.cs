// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Caching;
using NSubstitute;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// An entry no read can see any more keeps its Redis key until the TTL ends, and Redis answers a command for another
/// kind of value with an error. Such a key must take any kind of value, and only a live entry may cause that error.
/// </summary>
public sealed class RedisCacheReusedKeyTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    private static readonly TimeSpan _Expiration = TimeSpan.FromMinutes(5);

    private IDatabase Database => Fixture.ConnectionMultiplexer.GetDatabase();

    [Theory]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_miss_a_dropped_set_on_an_expiration_or_buffer_read(string invalidation)
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var expirationKey = Faker.Random.AlphaNumeric(10);
        var bufferKey = Faker.Random.AlphaNumeric(11);
        await cache.SetAddAsync(expirationKey, new[] { "old" }, _Expiration, AbortToken);
        await cache.SetAddAsync(bufferKey, new[] { "old" }, _Expiration, AbortToken);
        await (invalidation is "clear" ? cache.ClearAsync(AbortToken) : cache.FlushAsync(AbortToken));

        // when
        var withExpiration = await cache.GetWithExpirationAsync<string>(expirationKey, AbortToken);
        var copied = await cache.TryGetToAsync(bufferKey, new ArrayBufferWriter<byte>(), AbortToken);

        // then
        withExpiration.Value.HasValue.Should().BeFalse();
        withExpiration.Expiration.Should().BeNull();
        copied.Should().BeFalse();
    }

    [Theory]
    [InlineData("tag removal")]
    [InlineData("logical expiry")]
    [InlineData("expire call")]
    public async Task should_start_a_counter_or_set_over_a_value_kept_only_as_a_reserve(string removal)
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var counterKey = Faker.Random.AlphaNumeric(10);
        var addKey = Faker.Random.AlphaNumeric(11);
        var removeKey = Faker.Random.AlphaNumeric(12);
        string[] keys = [counterKey, addKey, removeKey];
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            Tags = ["old"],
        };

        foreach (var key in keys)
        {
            await cache.UpsertEntryAsync(key, "old", options, AbortToken);
        }

        clock.Advance(TimeSpan.FromSeconds(1));

        if (removal is "tag removal")
        {
            await cache.RemoveByTagAsync("old", AbortToken);
        }
        else if (removal is "logical expiry")
        {
            clock.Advance(options.Duration);
        }

        foreach (var key in keys)
        {
            if (removal is "expire call")
            {
                await cache.ExpireAsync(key, AbortToken);
            }

            (await Database.KeyExistsAsync(key)).Should().BeTrue("the fail-safe reserve keeps the key");
        }

        // when
        var counter = await cache.IncrementAsync(counterKey, 1L, _Expiration, AbortToken);
        var added = await cache.SetAddAsync(addKey, new[] { "new" }, _Expiration, AbortToken);
        var removed = await cache.SetRemoveAsync(removeKey, new[] { "old" }, _Expiration, AbortToken);

        // then
        counter.Should().Be(1);
        added.Should().Be(1);
        removed.Should().Be(0);
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1);
        (await cache.GetSetAsync<string>(addKey, cancellationToken: AbortToken)).Value.Should().Equal("new");
    }

    [Fact]
    public async Task should_reuse_the_key_of_a_set_whose_members_have_all_expired()
    {
        // given - members already expired on Redis's clock, under keys Redis has not dropped yet
        await FlushAsync();
        using var cache = CreateCache();
        var readKey = Faker.Random.AlphaNumeric(10);
        var insertKey = Faker.Random.AlphaNumeric(11);
        var counterKey = Faker.Random.AlphaNumeric(12);

        foreach (var key in new[] { readKey, insertKey, counterKey })
        {
            await Database.SortedSetAddAsync(key, "expired", score: 1);
            await Database.KeyExpireAsync(key, _Expiration);
        }

        // when
        var read = await cache.GetAsync<string>(readKey, AbortToken);
        var inserted = await cache.TryInsertAsync(insertKey, "new", _Expiration, AbortToken);
        var counter = await cache.IncrementAsync(counterKey, 1L, _Expiration, AbortToken);

        // then
        read.HasValue.Should().BeFalse();
        inserted.Should().BeTrue();
        counter.Should().Be(1);
        (await cache.GetAsync<string>(insertKey, AbortToken)).Value.Should().Be("new");
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_keep_a_live_entry_and_fail_every_call_for_another_kind_of_value(
        string? earlierInvalidation
    )
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var setKey = Faker.Random.AlphaNumeric(10);
        var counterKey = Faker.Random.AlphaNumeric(11);
        var valueKey = Faker.Random.AlphaNumeric(12);

        if (earlierInvalidation is "clear")
        {
            await cache.ClearAsync(AbortToken);
        }
        else if (earlierInvalidation is "flush")
        {
            await cache.FlushAsync(AbortToken);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.SetAddAsync(setKey, new[] { "member" }, _Expiration, AbortToken);
        await cache.IncrementAsync(counterKey, 5L, _Expiration, AbortToken);
        await cache.UpsertAsync(valueKey, "value", _Expiration, AbortToken);

        // when
        Func<Task>[] calls =
        [
            async () => await cache.GetAsync<string>(setKey, AbortToken),
            async () => await cache.GetWithExpirationAsync<string>(setKey, AbortToken),
            async () => await cache.TryGetToAsync(setKey, new ArrayBufferWriter<byte>(), AbortToken),
            async () => await cache.TryInsertAsync(setKey, "new", _Expiration, AbortToken),
            async () => await cache.TryReplaceAsync(setKey, "new", _Expiration, AbortToken),
            async () => await cache.TryReplaceIfEqualAsync(setKey, "member", "new", _Expiration, AbortToken),
            async () => await cache.RemoveIfEqualAsync(setKey, "member", AbortToken),
            async () => await cache.IncrementAsync(setKey, 1L, _Expiration, AbortToken),
            async () => await cache.SetIfHigherAsync(setKey, 1L, _Expiration, AbortToken),
            async () => await cache.SetIfLowerAsync(setKey, 1L, _Expiration, AbortToken),
            async () => await cache.SetAddAsync(counterKey, new[] { "new" }, _Expiration, AbortToken),
            async () => await cache.SetRemoveAsync(counterKey, new[] { "5" }, _Expiration, AbortToken),
            async () => await cache.SetAddAsync(valueKey, new[] { "new" }, _Expiration, AbortToken),
            async () => await cache.SetRemoveAsync(valueKey, new[] { "value" }, _Expiration, AbortToken),
            async () => await cache.IncrementAsync(valueKey, 1L, _Expiration, AbortToken),
            async () => await cache.SetIfHigherAsync(valueKey, 1L, _Expiration, AbortToken),
            async () => await cache.SetIfLowerAsync(valueKey, 1L, _Expiration, AbortToken),
        ];

        // then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<RedisServerException>();
        }

        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("member");
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(5);
        (await cache.GetAsync<string>(valueKey, AbortToken)).Value.Should().Be("value");
    }

    [Fact]
    public async Task should_fail_and_preserve_live_framed_number_on_set_if_higher_and_set_if_lower()
    {
        // given - a live framed numeric entry written via UpsertAsync
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, 10L, _Expiration, AbortToken);

        // when
        var higherAct = async () => await cache.SetIfHigherAsync(key, 5L, _Expiration, AbortToken);
        var lowerAct = async () => await cache.SetIfLowerAsync(key, 20L, _Expiration, AbortToken);

        // then - never silently overwrite the live framed entry with a smaller/larger number
        await higherAct.Should().ThrowAsync<RedisServerException>();
        await lowerAct.Should().ThrowAsync<RedisServerException>();
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(10L);
    }

    [Fact]
    public async Task should_serve_a_value_another_writer_stores_while_a_read_drops_a_set()
    {
        // given
        await FlushAsync();
        using var writer = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await writer.SetAddAsync(key, new[] { "old" }, _Expiration, AbortToken);
        await writer.ClearAsync(AbortToken);

        // The other write lands after the read failed on the set, right before the command that deletes the set.
        var interleaving = InterleavingDatabase.Create(Database, key, async () =>
            _ = await writer.UpsertAsync(key, "new", _Expiration, AbortToken)
        );
        using var reader = CreateCache(interleaving);

        // when
        var read = await reader.GetAsync<string>(key, AbortToken);

        // then
        read.Value.Should().Be("new");
        (await writer.GetAsync<string>(key, AbortToken)).Value.Should().Be("new");
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_keep_a_new_counter_when_the_old_value_is_dropped_during_the_call(string invalidation)
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var writer = CreateCache(timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        await writer.UpsertAsync(key, "old", _Expiration, AbortToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        // The clear or flush lands after the counter call read the current generation, right before its script runs.
        var interleaving = InterleavingDatabase.Create(Database, key, async () =>
            await (invalidation is "clear" ? writer.ClearAsync(AbortToken) : writer.FlushAsync(AbortToken))
        );
        using var counters = CreateCache(interleaving, clock);

        // when
        var counter = await counters.IncrementAsync(key, 1L, _Expiration, AbortToken);

        // then - the counter belongs to the generation that the clear or flush started
        counter.Should().Be(1);
        (await writer.GetAsync<long>(key, AbortToken)).Value.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_a_value_another_writer_stores_while_a_counter_call_drops_a_dead_one()
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var writer = CreateCache(timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var liveKey = Faker.Random.AlphaNumeric(11);
        await writer.UpsertAsync(key, "dead", TimeSpan.FromMinutes(1), AbortToken);
        clock.Advance(TimeSpan.FromMinutes(2));
        await writer.UpsertAsync(liveKey, "live", _Expiration, AbortToken);
        var liveEntry = await Database.StringGetAsync(liveKey);

        // The counter call reads its clock for its own expiration first, then to judge the entry it found. The other
        // write lands at that second read, after the dead entry was read and before the command that deletes it.
        var clockReads = 0;
        var counterClock = Substitute.ForPartsOf<TimeProvider>();
        counterClock
            .GetUtcNow()
            .Returns(_ =>
            {
                if (++clockReads == 2)
                {
                    Database.StringSet(key, liveEntry, _Expiration).Should().BeTrue();
                }

                return clock.GetUtcNow();
            });
        using var counters = CreateCache(timeProvider: counterClock);

        // when
        var increment = async () => await counters.IncrementAsync(key, 1L, _Expiration, AbortToken);

        // then
        await increment.Should().ThrowAsync<RedisServerException>("the key holds a live value by then");
        clockReads.Should().BeGreaterThan(1, "the other write must have landed inside the call");
        (await writer.GetAsync<string>(key, AbortToken)).Value.Should().Be("live");
    }

    [Fact]
    public async Task should_keep_a_new_counter_that_reads_like_the_one_a_clear_dropped()
    {
        // given - a counter is only its digits, so nothing in its value tells the new one from the dropped one
        await FlushAsync();
        using var writer = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await writer.IncrementAsync(key, 1L, _Expiration, AbortToken);

        // The set call's first script fails on the counter, which the clear has dropped by then. The new counter lands
        // before the script that runs next.
        var interleaving = InterleavingDatabase.CreateBeforeScripts(
            Database,
            async () => await writer.ClearAsync(AbortToken),
            async () => _ = await writer.IncrementAsync(key, 1L, _Expiration, AbortToken)
        );
        using var sets = CreateCache(interleaving);

        // when
        var add = async () => await sets.SetAddAsync(key, new[] { "member" }, _Expiration, AbortToken);

        // then
        await add.Should().ThrowAsync<RedisServerException>("the key holds a live counter by then");
        (await writer.GetAsync<long>(key, AbortToken)).Value.Should().Be(1);
    }

    [Fact]
    public async Task should_insert_when_a_set_comes_and_goes_before_the_dead_value_is_overwritten()
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var writer = CreateCache(timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        await writer.UpsertAsync(key, "dead", TimeSpan.FromMinutes(1), AbortToken);
        clock.Advance(TimeSpan.FromMinutes(2));

        // The first script of an insert writes only a free key. The set lands before the second one, which overwrites
        // the dead value that the insert has read by then.
        var interleaving = InterleavingDatabase.CreateBeforeScripts(
            Database,
            () => Task.CompletedTask,
            async () =>
            {
                await writer.SetAddAsync(key, new[] { "member" }, _Expiration, AbortToken);
                await writer.ClearAsync(AbortToken);
            }
        );
        using var cache = CreateCache(interleaving, clock);

        // when
        var inserted = await cache.TryInsertAsync(key, "new", _Expiration, AbortToken);

        // then
        inserted.Should().BeTrue();
        (await writer.GetAsync<string>(key, AbortToken)).Value.Should().Be("new");
    }
}
