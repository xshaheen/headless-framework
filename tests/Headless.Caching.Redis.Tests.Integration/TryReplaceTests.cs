// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

public sealed class TryReplaceTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    [Fact]
    public async Task should_replace_when_key_exists()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var originalValue = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, originalValue, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceAsync(key, newValue, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be(newValue);
    }

    [Fact]
    public async Task should_not_replace_when_key_not_exists()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();

        // when
        var result = await cache.TryReplaceAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeFalse();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_replace_if_equal_when_expected_matches()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var originalValue = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, originalValue, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync(
            key,
            originalValue,
            newValue,
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be(newValue);
    }

    [Fact]
    public async Task should_not_replace_if_equal_when_expected_not_matches()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var originalValue = Faker.Lorem.Sentence();
        var wrongExpected = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, originalValue, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync(
            key,
            wrongExpected,
            newValue,
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be(originalValue);
    }

    [Fact]
    public async Task should_not_replace_if_equal_when_key_not_exists()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var expected = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();

        // when
        var result = await cache.TryReplaceIfEqualAsync(key, expected, newValue, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_replace_if_equal_when_expected_is_null_and_stored_frame_is_null()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync<string?>(key, null, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync<string?>(
            key,
            null,
            "value",
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_replace_if_equal_on_raw_unframed_counter_value()
    {
        // given — counters are stored raw/unframed, exercising the Lua else branch
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync(key, 5L, 10L, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<long>(key, AbortToken);
        cached.Value.Should().Be(10L);
    }

    [Fact]
    public async Task should_replace_if_equal_comparing_value_segment_only_when_headers_differ()
    {
        // given — re-upserting the same value rewrites the physical timestamp in the frame header,
        // so a whole-blob compare would fail; only a value-segment comparison succeeds.
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // Re-upsert the identical value at a later instant so the header bytes (physical timestamp) drift
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync(key, value, newValue, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be(newValue);
    }

    [Fact]
    public async Task should_replace_if_equal_when_frame_carries_all_optional_metadata_sections()
    {
        // given — a frame with every optional section present (sliding, eager-refresh, last-modified,
        // etag, tags) so the CAS script has to skip the full variable-length chain to reach the value.
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Sentence();
        var newValue = Faker.Lorem.Sentence();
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
        var result = await cache.TryReplaceIfEqualAsync(key, value, newValue, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be(newValue);
    }

    [Fact]
    public async Task should_not_replace_if_equal_when_expected_is_null_and_stored_frame_is_not_null()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync<string?>(
            key,
            null,
            "new-value",
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_return_false_instead_of_throwing_when_replace_if_equal_encounters_non_v4_or_malformed_0xff_bytes()
    {
        // given
        await FlushAsync();
        using var cache = CreateCache();
        var db = Fixture.ConnectionMultiplexer.GetDatabase();
        var nonV4Key = Faker.Random.AlphaNumeric(10);
        var malformedV4Key = Faker.Random.AlphaNumeric(11);

        var nonV4Payload = new byte[40];
        nonV4Payload[0] = 0xFF;
        nonV4Payload[1] = 0x05;
        await db.StringSetAsync(nonV4Key, nonV4Payload);

        var malformedV4 = new byte[RedisCacheEntryFrame.HeaderLength];
        malformedV4[0] = 0xFF;
        malformedV4[1] = 0x04;
        malformedV4[2] = 0x20;
        await db.StringSetAsync(malformedV4Key, malformedV4);

        // when
        var replacedNonV4 = await cache.TryReplaceIfEqualAsync(
            nonV4Key,
            "expected",
            "new",
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var replacedMalformed = await cache.TryReplaceIfEqualAsync(
            malformedV4Key,
            "expected",
            "new",
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        replacedNonV4.Should().BeFalse();
        replacedMalformed.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_false_instead_of_throwing_when_concurrent_set_replaces_key_before_replace_if_equal_script()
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
        var replaced = await caller.TryReplaceIfEqualAsync(key, "v1", "v2", TimeSpan.FromMinutes(5), AbortToken);

        // then - concurrent type change is a CAS mismatch, not WRONGTYPE
        replaced.Should().BeFalse();
        (await writer.GetSetAsync<string>(key, cancellationToken: AbortToken)).Value.Should().Equal("member");
    }
}
