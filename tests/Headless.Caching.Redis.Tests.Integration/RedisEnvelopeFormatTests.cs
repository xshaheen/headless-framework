// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using Headless.Caching;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisEnvelopeFormatTests(RedisCacheFixture fixture) : RedisCacheTestBase(fixture)
{
    private const int _HeaderLength = 35;
    private const byte _Magic = 0xFF;
    private const byte _Version = 0x04;
    private const byte _NullFlag = 1 << 0;
    private const byte _HasPhysicalExpiresAtFlag = 1 << 2;
    private const byte _HasSlidingExpirationFlag = 1 << 3;

    [Fact]
    public async Task should_store_scalar_value_as_framed_payload_with_magic_prefix()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Word();

        await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        var stored = await _GetRawBytesAsync(key);
        stored[0].Should().Be(_Magic);
        stored[1].Should().Be(_Version);
        stored.AsSpan(_HeaderLength).ToArray().Should().Equal(Encoding.UTF8.GetBytes(value));
    }

    [Fact]
    public async Task should_reject_factory_store_write_when_concurrency_stamp_changed()
    {
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var now = clock.GetUtcNow().UtcDateTime;
        var originalEntry = new CacheStoreEntryWrite<string>
        {
            Value = "original",
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(5),
            // Distinct CreatedAt so the two writes have different frame headers, hence different concurrency stamps.
            // With an identical/absent CreatedAt the header-only stamp (#13/#583) is byte-identical and the CAS
            // cannot distinguish them; this test exercises the CAS in the regime where it holds (different headers).
            CreatedAt = now,
        };
        await store.SetEntryAsync(key, in originalEntry, AbortToken);
        var snapshot = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        var concurrentEntry = originalEntry with { Value = "concurrent", CreatedAt = now.AddSeconds(1) };
        await store.SetEntryAsync(key, in concurrentEntry, AbortToken);

        var staleWrite = originalEntry with { Value = "late", ExpectedConcurrencyStamp = snapshot.ConcurrencyStamp };

        var committed = await store.SetEntryAsync(key, in staleWrite, AbortToken);

        committed.Should().BeFalse();
        var value = await cache.GetAsync<string>(key, AbortToken);
        value.Value.Should().Be("concurrent");
    }

    [Fact]
    public async Task should_map_physical_expiration_to_redis_ttl()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var duration = TimeSpan.FromMinutes(5);

        await cache.UpsertAsync(key, "value", duration, AbortToken);

        var ttl = await _Database().KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeCloseTo(duration, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task should_map_failsafe_physical_expiration_to_redis_ttl()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromSeconds(30),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(1),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        var ttl = await _Database().KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeCloseTo(options.FailSafeMaxDuration, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task should_store_sliding_expiration_flag_and_map_redis_ttl_to_logical_deadline()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(30),
            SlidingExpiration = TimeSpan.FromSeconds(5),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        var stored = await _GetRawBytesAsync(key);
        var ttl = await _Database().KeyTimeToLiveAsync(key);
        (stored[2] & _HasSlidingExpirationFlag).Should().Be(_HasSlidingExpirationFlag);
        // Value follows the fixed header (35) plus the 8-byte sliding section = offset 43.
        stored.AsSpan(43).ToArray().Should().Equal(Encoding.UTF8.GetBytes("value"));
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeCloseTo(options.SlidingExpiration.Value, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task should_store_null_as_frame_flag_with_empty_value_segment()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync<string?>(key, null, TimeSpan.FromMinutes(5), AbortToken);

        var stored = await _GetRawBytesAsync(key);
        (stored[2] & _NullFlag).Should().Be(_NullFlag);
        stored.Should().HaveCount(_HeaderLength);

        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.IsNull.Should().BeTrue();
    }

    [Fact]
    public async Task should_round_trip_literal_null_sentinel_string_as_value()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync(key, "@@NULL", TimeSpan.FromMinutes(5), AbortToken);

        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be("@@NULL");
    }

    [Fact]
    public async Task should_keep_legacy_raw_null_sentinel_readable_as_null()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await _Database().StringSetAsync(key, "@@NULL");

        var cached = await cache.GetAsync<string>(key, AbortToken);

        cached.HasValue.Should().BeTrue();
        cached.IsNull.Should().BeTrue();
    }

    [Fact]
    public async Task should_store_no_expiration_frame_without_physical_expiration_flag_or_ttl()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync(key, "value", expiration: null, AbortToken);

        var stored = await _GetRawBytesAsync(key);
        (stored[2] & _HasPhysicalExpiresAtFlag).Should().Be(0);
        var ttl = await _Database().KeyTimeToLiveAsync(key);
        ttl.Should().BeNull();
    }

    [Fact]
    public async Task should_store_upsert_all_members_as_framed_payloads()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var stringKey = Faker.Random.AlphaNumeric(10);
        var nullKey = Faker.Random.AlphaNumeric(10);
        var stringValue = Faker.Lorem.Word();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [stringKey] = stringValue,
            [nullKey] = null,
        };

        await cache.UpsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);

        var storedString = await _GetRawBytesAsync(stringKey);
        storedString[0].Should().Be(_Magic);
        storedString[1].Should().Be(_Version);
        storedString.AsSpan(_HeaderLength).ToArray().Should().Equal(Encoding.UTF8.GetBytes(stringValue));

        var storedNull = await _GetRawBytesAsync(nullKey);
        storedNull[0].Should().Be(_Magic);
        storedNull[1].Should().Be(_Version);
        (storedNull[2] & _NullFlag).Should().Be(_NullFlag);
    }

    [Fact]
    public async Task should_encode_logical_expiration_header_as_now_plus_duration()
    {
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(10);
        var duration = TimeSpan.FromMinutes(5);

        await cache.UpsertAsync(key, "value", duration, AbortToken);

        var stored = await _GetRawBytesAsync(key);
        var logicalMs = BinaryPrimitives.ReadInt64LittleEndian(stored.AsSpan(3, sizeof(long)));
        var logical = DateTimeOffset.FromUnixTimeMilliseconds(logicalMs);

        logical.Should().Be(clock.GetUtcNow() + duration);
    }

    [Fact]
    public async Task should_round_trip_entry_metadata_through_factory_store()
    {
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Lorem.Word();
        var now = clock.GetUtcNow().UtcDateTime;
        var entry = new CacheStoreEntryWrite<string>
        {
            Value = value,
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(10),
            EagerRefreshAt = now.AddMinutes(4),
            ETag = "W/\"v42\"",
            LastModifiedAt = now.AddMinutes(-30),
            Tags = ["tenant:1", "products"],
        };

        await store.SetEntryAsync(key, in entry, AbortToken);

        var roundTripped = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        roundTripped.Found.Should().BeTrue();
        roundTripped.Value.Should().Be(value);
        roundTripped.EagerRefreshAt.Should().BeCloseTo(entry.EagerRefreshAt!.Value, TimeSpan.FromMilliseconds(1));
        roundTripped.ETag.Should().Be(entry.ETag);
        roundTripped.LastModifiedAt.Should().BeCloseTo(entry.LastModifiedAt!.Value, TimeSpan.FromMilliseconds(1));
        roundTripped.Tags.Should().Equal("tenant:1", "products");
    }

    [Fact]
    public async Task should_bulk_read_framed_entries_position_aligned_through_factory_store()
    {
        // #554: the bulk framed cold read must return one snapshot per key, position-aligned, resolving the batch's
        // tag markers with a single prefetch rather than a per-key marker MGET fan-out.
        await FlushAsync();
        var clock = CreateFakeClock();
        using var cache = CreateCache(timeProvider: clock);
        var store = (IFactoryCacheStore)cache;
        var now = clock.GetUtcNow().UtcDateTime;

        var presentKey = Faker.Random.AlphaNumeric(10);
        var invalidatedKey = Faker.Random.AlphaNumeric(10);
        var missingKey = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await store.SetEntryAsync(
            presentKey,
            new CacheStoreEntryWrite<string>
            {
                Value = "present",
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(5),
                PhysicalExpiresAt = now.AddMinutes(5),
                Tags = [tag],
                CreatedAt = now.AddSeconds(-5),
            },
            AbortToken
        );

        await store.SetEntryAsync(
            invalidatedKey,
            new CacheStoreEntryWrite<string>
            {
                Value = "reserve",
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(5),
                PhysicalExpiresAt = now.AddMinutes(30),
                Tags = [tag, "other"],
                CreatedAt = now.AddSeconds(-5),
            },
            AbortToken
        );

        // Invalidate 'other' after both entries were born so invalidatedKey demotes to a physically-present reserve
        // while presentKey (which does not carry 'other') stays fresh.
        await cache.RemoveByTagAsync("other", AbortToken);

        // when — one bulk read; keys include a duplicate and a genuine miss.
        var keys = new[] { presentKey, missingKey, invalidatedKey, presentKey };
        var entries = await store.TryGetAllEntriesAsync<string>(keys, cancellationToken: AbortToken);
        var readNow = clock.GetUtcNow().UtcDateTime;

        // then — position-aligned, one element per key.
        entries.Should().HaveCount(4);

        entries[0].IsFresh(readNow).Should().BeTrue();
        entries[0].Value.Should().Be("present");
        entries[0].Tags.Should().Contain(tag);

        entries[1].Found.Should().BeFalse("the missing key is a miss");

        entries[2].IsPhysicallyPresent(readNow).Should().BeTrue("the reserve survives physically for fail-safe");
        entries[2].IsFresh(readNow).Should().BeFalse("the 'other' tag was invalidated after the entry's birth");
        entries[2].Value.Should().Be("reserve");

        entries[3].IsFresh(readNow).Should().BeTrue("the duplicate present key resolves independently");
        entries[3].Value.Should().Be("present");
    }

    [Fact]
    public async Task should_keep_increment_counter_raw_and_unframed()
    {
        await FlushAsync();
        using var cache = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);

        var stored = await _GetRawBytesAsync(key);
        stored.Should().Equal(Encoding.UTF8.GetBytes("5"));
    }

    private IDatabase _Database()
    {
        return Fixture.ConnectionMultiplexer.GetDatabase();
    }

    private async Task<byte[]> _GetRawBytesAsync(string key)
    {
        var value = await _Database().StringGetAsync(key);
        value.HasValue.Should().BeTrue();
        return (byte[])value!;
    }
}
