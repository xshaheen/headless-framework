// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Redis;
using Headless.Serializer;
using StackExchange.Redis;

namespace Tests;

public sealed class RemoveTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    [Fact]
    public async Task should_remove_existing_key()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveAsync(key, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_false_when_remove_non_existing_key()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var result = await cache.RemoveAsync(key, AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_if_equal_when_expected_matches()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync(key, value, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_if_equal_when_frame_carries_all_optional_metadata_sections()
    {
        // given — a frame with every optional section present (sliding, eager-refresh, last-modified,
        // etag, tags) so the CAS script has to skip the full variable-length chain to reach the value.
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();
        var now = clock.GetUtcNow().UtcDateTime;
        var entry = new CacheStoreEntryWrite<string>
        {
            Value = value,
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(5),
            EagerRefreshAt = now.AddMinutes(4),
            ETag = "W/\"v42\"",
            LastModifiedAt = now.AddMinutes(-30),
            Tags = ["tenant:1", "products"],
        };
        await store.SetEntryAsync(key, in entry, AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync(key, value, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_remove_if_equal_when_expected_not_matches()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();
        var wrongExpected = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync(key, wrongExpected, AbortToken);

        // then
        result.Should().BeFalse();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeTrue();
    }

    [Fact]
    public async Task should_remove_if_equal_when_expected_is_null_and_stored_frame_is_null()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync<string?>(key, null, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync<string?>(key, null, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_remove_if_equal_when_expected_is_null_and_stored_frame_is_not_null()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync<string?>(key, null, AbortToken);

        // then
        result.Should().BeFalse();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeTrue();
    }

    [Fact]
    public async Task should_remove_if_equal_on_raw_unframed_counter_value()
    {
        // given — counters are stored raw/unframed, exercising the Lua else branch
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync(key, 5L, AbortToken);

        // then
        result.Should().BeTrue();
        var exists = await cache.ExistsAsync(key, AbortToken);
        exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_all_keys()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var keys = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var key = Faker.Random.AlphaNumeric(10);
            keys.Add(key);
            await cache.UpsertAsync(key, $"value-{i}", TimeSpan.FromMinutes(5), AbortToken);
        }

        // when
        var result = await cache.RemoveAllAsync(keys, AbortToken);

        // then
        result.Should().Be(3);
        foreach (var key in keys)
        {
            var exists = await cache.ExistsAsync(key, AbortToken);
            exists.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_remove_the_other_batches_when_one_batch_fails_during_remove_all()
    {
        // given a Redis user that may not touch the 250 keys of the first batch
        await FlushAsync();
        const string user = "remove-all-limited";
        using var cache = CreateCache();
        var denied = Enumerable.Range(0, 250).Select(i => $"denied:{i}").ToArray();
        var allowed = Enumerable.Range(0, 3).Select(i => $"allowed:{i}").ToArray();
        await cache.UpsertAllAsync(
            denied.Concat(allowed).ToDictionary(key => key, _ => "value", StringComparer.Ordinal),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var server = Fixture.ConnectionMultiplexer.GetServers()[0];
        await server.ExecuteAsync("ACL", "SETUSER", user, "on", "nopass", "+@all", "&*", "~*allowed:*");

        try
        {
            var options = ConfigurationOptions.Parse(Fixture.ConnectionString);
            options.User = user;
            options.Password = "any";
            await using var limited = await ConnectionMultiplexer.ConnectAsync(options);
            using var scripts = new HeadlessRedisScriptsLoader(limited);
            using var limitedCache = new RedisCache(
                new SystemJsonSerializer(),
                TimeProvider.System,
                new RedisCacheOptions { ConnectionMultiplexer = limited },
                scripts
            );

            // when
            var act = async () => await limitedCache.RemoveAllAsync([.. denied, .. allowed], AbortToken);

            // then
            await act.Should().ThrowAsync<RedisServerException>().WithMessage("*NOPERM*");
        }
        finally
        {
            await server.ExecuteAsync("ACL", "DELUSER", user);
        }

        (await cache.GetAllAsync<string>(allowed, AbortToken)).Values.Should().OnlyContain(value => !value.HasValue);
        (await cache.GetAllAsync<string>(denied, AbortToken)).Values.Should().OnlyContain(value => value.HasValue);
    }

    [Fact]
    public async Task should_return_zero_when_remove_all_empty_keys()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();

        // when
        var result = await cache.RemoveAllAsync([], AbortToken);

        // then
        result.Should().Be(0);
    }

    [Fact]
    public async Task should_remove_by_prefix()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        const string prefix = "removeprefix:";
        await cache.UpsertAsync($"{prefix}key1", "value1", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync($"{prefix}key2", "value2", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("other:key3", "value3", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.RemoveByPrefixAsync(prefix, AbortToken);

        // then
        result.Should().Be(2);
        var exists1 = await cache.ExistsAsync($"{prefix}key1", AbortToken);
        var exists2 = await cache.ExistsAsync($"{prefix}key2", AbortToken);
        var exists3 = await cache.ExistsAsync("other:key3", AbortToken);
        exists1.Should().BeFalse();
        exists2.Should().BeFalse();
        exists3.Should().BeTrue();
    }

    [Fact]
    public async Task should_flush_all()
    {
        // given
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var keys = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var key = Faker.Random.AlphaNumeric(10);
            keys.Add(key);
            await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);
        }

        // The logical remove-generation marker must postdate the writes (both are ms on the app clock).
        clock.Advance(TimeSpan.FromMilliseconds(1));

        // when
        await cache.FlushAsync(AbortToken);

        // then — every entry reads as a miss. FlushAsync is a logical remove-generation marker (FusionCache
        // Clear(false) parity), not a physical FLUSHDB, so entries are physically retained until TTL; the observable
        // contract is the read miss, not GetCountAsync == 0.
        foreach (var key in keys)
        {
            (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_return_false_instead_of_throwing_when_remove_if_equal_encounters_non_v4_or_malformed_0xff_bytes()
    {
        // given - non-v4 0xFF payload (e.g. rolling-upgrade v5 frame or raw JPEG header >= 35 bytes) and truncated v4 frame
        await FlushAsync();
        using var cache = CreateCache();
        var db = Fixture.ConnectionMultiplexer.GetDatabase();
        var nonV4Key = Faker.Random.AlphaNumeric(10);
        var malformedV4Key = Faker.Random.AlphaNumeric(11);

        var nonV4Payload = new byte[40];
        nonV4Payload[0] = 0xFF;
        nonV4Payload[1] = 0x05;
        await db.StringSetAsync(nonV4Key, nonV4Payload);

        // v4 header (35 bytes) with ETag flag (0x20) set but truncated before the 2-byte length prefix
        var malformedV4 = new byte[RedisCacheEntryFrame.HeaderLength];
        malformedV4[0] = 0xFF;
        malformedV4[1] = 0x04;
        malformedV4[2] = 0x20;
        await db.StringSetAsync(malformedV4Key, malformedV4);

        // when
        var removedNonV4 = await cache.RemoveIfEqualAsync(nonV4Key, "expected", AbortToken);
        var removedMalformed = await cache.RemoveIfEqualAsync(malformedV4Key, "expected", AbortToken);

        // then
        removedNonV4.Should().BeFalse();
        removedMalformed.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_false_instead_of_throwing_when_concurrent_set_replaces_key_before_remove_if_equal_script()
    {
        // given - live string key replaced by a sorted set right before the CAS Lua script runs
        await FlushAsync();
        using var writer = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await writer.UpsertAsync(key, "v1", TimeSpan.FromMinutes(5), AbortToken);

        var interleaving = InterleavingDatabase.CreateBeforeScripts(
            Fixture.ConnectionMultiplexer.GetDatabase(),
            async () =>
            {
                await writer.RemoveAsync(key, AbortToken);
                await writer.SetAddAsync(key, ["member"], TimeSpan.FromMinutes(5), AbortToken);
            }
        );
        using var caller = CreateCache(interleaving);

        // when
        var removed = await caller.RemoveIfEqualAsync(key, "v1", AbortToken);

        // then - concurrent type change is a CAS mismatch, not WRONGTYPE
        removed.Should().BeFalse();
        (await writer.GetSetAsync<string>(key, cancellationToken: AbortToken)).Value.Should().Equal("member");
    }
}
