// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Reflection;
using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryCacheTests : TestBase
{
    private static readonly TimeSpan _DefaultExpiration = TimeSpan.FromMinutes(5);
    private readonly FakeTimeProvider _timeProvider = new();

    private InMemoryCache _CreateCache(InMemoryCacheOptions? options = null)
    {
        options ??= new InMemoryCacheOptions();
        return new InMemoryCache(_timeProvider, options);
    }

    private InMemoryCache _CreateSizedCache(long maxMemorySize = 10_000, long entrySize = 100)
    {
        return _CreateCache(
            new InMemoryCacheOptions { MaxMemorySize = maxMemorySize, SizeCalculator = _ => entrySize }
        );
    }

    private string _RandomKey() => Faker.Random.AlphaNumeric(10);

    private async Task _SeedSequentialKeysAsync(InMemoryCache cache, int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await cache.UpsertAsync($"key{i}", $"value{i}", _DefaultExpiration, AbortToken);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        }
    }

    private static CacheEntryEnvelope _GetEntryEnvelope(InMemoryCache cache, string key)
    {
        var memory = (IEnumerable)_GetMemory(cache);

        foreach (var item in memory)
        {
            var type = item.GetType();
            var itemKey = (string)type.GetProperty("Key")!.GetValue(item)!;

            if (string.Equals(itemKey, key, StringComparison.Ordinal))
            {
                var entry = type.GetProperty("Value")!.GetValue(item)!;

                return new CacheEntryEnvelope(
                    _GetEntryProperty<DateTime?>(entry, "LogicalExpiresAt"),
                    _GetEntryProperty<DateTime?>(entry, "PhysicalExpiresAt"),
                    _GetEntryProperty<TimeSpan?>(entry, "SlidingExpiration"),
                    _GetEntryProperty<IReadOnlySet<string>?>(entry, "Tags")
                );
            }
        }

        throw new InvalidOperationException($"Cache entry '{key}' was not found.");
    }

    private static void _ReplaceEntryEnvelope(
        InMemoryCache cache,
        string key,
        object? value,
        DateTime? logicalExpiresAt,
        DateTime? physicalExpiresAt
    )
    {
        var memory = _GetMemory(cache);
        var entryType = typeof(InMemoryCache).GetNestedType("CacheEntry", BindingFlags.NonPublic);
        entryType.Should().NotBeNull();

        // Binds the CacheEntry constructor by exact signature. Each M1 envelope PR (#373 fail-safe,
        // #378 tags) adds parameters here; when that happens GetConstructor returns null and the NotBeNull
        // assertion below fails with a descriptive message instead of an opaque NRE at Invoke.
        var constructor = entryType!.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            [
                typeof(object),
                typeof(DateTime?),
                typeof(DateTime?),
                typeof(TimeSpan?),
                typeof(TimeProvider),
                typeof(bool),
                typeof(bool),
                typeof(long),
                typeof(IReadOnlyCollection<string>),
                typeof(DateTime?),
                typeof(string),
                typeof(DateTime?),
                typeof(DateTime?),
                typeof(DateTime?),
                typeof(long),
                typeof(long),
            ],
            modifiers: null
        );
        constructor
            .Should()
            .NotBeNull("the private CacheEntry constructor signature changed — update _ReplaceEntryEnvelope to match");

        var entry = constructor!.Invoke([
            value,
            logicalExpiresAt,
            physicalExpiresAt,
            null,
            typeof(InMemoryCache)
                .GetField("_timeProvider", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                .GetValue(cache),
            false,
            true,
            0L,
            null,
            null,
            null,
            null,
            null,
            null,
            -1L,
            0L,
        ]);
        memory.GetType().GetProperty("Item")!.SetValue(memory, entry, [key]);
    }

    // The first write starts the one background sweep a frozen test clock allows. That sweep resyncs the item counter
    // on a pool thread, and when it races a later write it can leave the counter one low, which hides an over-cap cache
    // from the write-path trigger. Run that sweep before the test's own writes and wait for it to finish.
    private static async Task _SettleStartupSweepAsync(InMemoryCache cache)
    {
        await cache.UpsertAsync("startup-sweep", 0, TimeSpan.FromMinutes(5), AbortToken);

        var running = typeof(InMemoryCache).GetField(
            "_maintenanceRunning",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        running.Should().NotBeNull();

        // The startup sweep must finish before the test writes.
        await Eventually.UntilAsync(
            () => (int)running!.GetValue(cache)!,
            sweeping => sweeping == 0,
            TimeSpan.FromSeconds(10)
        );

        // Removed only after the sweep ends: the sweep resyncs the item counter from the dictionary, and a resync that
        // lands between this removal's delete and its decrement leaves the counter one low, so a later write past
        // MaxItems would not compact until the next sweep.
        await cache.RemoveAsync("startup-sweep", AbortToken);
    }

    private static object _GetMemory(InMemoryCache cache)
    {
        var field = typeof(InMemoryCache).GetField(
            "_state",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        field.Should().NotBeNull();

        var state = field!.GetValue(cache)!;
        return state.GetType().GetProperty("Entries")!.GetValue(state)!;
    }

    private static async Task _StartMaintenanceAsync(InMemoryCache cache)
    {
        var method = typeof(InMemoryCache).GetMethod(
            "_StartMaintenanceAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            null,
            [typeof(bool)],
            null
        );
        method.Should().NotBeNull();

        var task = (Task)method!.Invoke(cache, [true])!;
        await task;

        // The call above only schedules the background sweep on a pool thread and exposes no completion signal, so
        // run the same sweep here and await it: the expired entries are gone once this returns.
        var sweep = typeof(InMemoryCache).GetMethod(
            "_DoMaintenanceAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
            null,
            Type.EmptyTypes,
            null
        );
        sweep.Should().NotBeNull();
        await (Task)sweep!.Invoke(cache, null)!;
    }

    private static T? _GetEntryProperty<T>(object entry, string propertyName)
    {
        var property = entry
            .GetType()
            .GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        property.Should().NotBeNull();

        return (T?)property.GetValue(entry);
    }

    private static void _AssertEnvelopeParity(InMemoryCache cache, string key, DateTime expectedExpiration)
    {
        var envelope = _GetEntryEnvelope(cache, key);
        envelope.LogicalExpiresAt.Should().Be(expectedExpiration);
        envelope.PhysicalExpiresAt.Should().Be(expectedExpiration);
        envelope.SlidingExpiration.Should().BeNull();
        envelope.Tags.Should().BeNull();
    }

    private sealed record CacheEntryEnvelope(
        DateTime? LogicalExpiresAt,
        DateTime? PhysicalExpiresAt,
        TimeSpan? SlidingExpiration,
        IReadOnlySet<string>? Tags
    );

    #region UpsertAsync

    [Fact]
    public async Task should_evict_when_expiration_is_zero()
    {
        // given - non-positive duration is "expire immediately" across every provider (matches Redis)
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        var result = await cache.UpsertAsync(key, 42, TimeSpan.Zero, AbortToken);

        // then
        result.Should().BeFalse();
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    #endregion

    #region CacheEntry Envelope

    [Fact]
    public async Task should_rearm_sliding_entry_on_value_read_without_moving_physical_cap()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(2),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        var before = _GetEntryEnvelope(cache, key);
        before.LogicalExpiresAt.Should().Be(now.Add(options.SlidingExpiration.Value));
        before.PhysicalExpiresAt.Should().Be(now.Add(options.Duration));
        before.SlidingExpiration.Should().Be(options.SlidingExpiration);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1300));

        // metadata reads must not re-arm the sliding envelope
        (await cache.ExistsAsync(key, AbortToken)).Should().BeTrue();
        (await cache.GetExpirationAsync(key, AbortToken))
            .Should()
            .BeCloseTo(TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(1));
        _GetEntryEnvelope(cache, key).LogicalExpiresAt.Should().Be(before.LogicalExpiresAt);

        // when
        var cached = await cache.GetAsync<string>(key, AbortToken);

        // then
        var after = _GetEntryEnvelope(cache, key);
        cached.Value.Should().Be("value");
        after.LogicalExpiresAt.Should().Be(_timeProvider.GetUtcNow().UtcDateTime.Add(options.SlidingExpiration.Value));
        after.PhysicalExpiresAt.Should().Be(before.PhysicalExpiresAt);
        after.SlidingExpiration.Should().Be(options.SlidingExpiration);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    public async Task should_rearm_sliding_entry_only_when_elapsed_exceeds_tolerance(
        long extraTicksPastTolerance,
        bool expectRearmed
    )
    {
        // given - a 2s window, so the re-arm tolerance is min(1s, 200ms) = 200ms
        using var cache = _CreateCache();
        var key = _RandomKey();
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(2),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        var before = _GetEntryEnvelope(cache, key);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(200) + TimeSpan.FromTicks(extraTicksPastTolerance));

        // when
        var cached = await cache.GetAsync<string>(key, AbortToken);

        // then
        var after = _GetEntryEnvelope(cache, key);
        cached.Value.Should().Be("value");
        var expectedDeadline = expectRearmed
            ? _timeProvider.GetUtcNow().UtcDateTime.Add(options.SlidingExpiration.Value)
            : before.LogicalExpiresAt;
        after.LogicalExpiresAt.Should().Be(expectedDeadline);
    }

    [Fact]
    public async Task should_remove_idle_sliding_entry_during_maintenance_before_physical_cap()
    {
        // given
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.FromMilliseconds(1) });
        var key = _RandomKey();
        var options = new CacheEntryOptions
        {
            Duration = _DefaultExpiration,
            SlidingExpiration = TimeSpan.FromMilliseconds(100),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(150));

        // when
        await _StartMaintenanceAsync(cache);

        // then
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_store_null_logical_and_physical_expiration_for_eternal_entry()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        await cache.UpsertAsync(key, "value", expiration: null, AbortToken);

        // then
        var envelope = _GetEntryEnvelope(cache, key);
        envelope.LogicalExpiresAt.Should().BeNull();
        envelope.PhysicalExpiresAt.Should().BeNull();
        envelope.SlidingExpiration.Should().BeNull();
        (await cache.GetExpirationAsync(key, AbortToken)).Should().BeNull();

        _timeProvider.Advance(TimeSpan.FromDays(365));
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_use_logical_expiration_for_value_reads_and_physical_expiration_for_key_presence()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        _ReplaceEntryEnvelope(
            cache,
            key,
            "value",
            logicalExpiresAt: now.AddMinutes(-1),
            physicalExpiresAt: now.AddMinutes(5)
        );

        // when
        var cached = await cache.GetAsync<string>(key, AbortToken);
        var exists = await cache.ExistsAsync(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);
        var count = await cache.GetCountAsync(cancellationToken: AbortToken);
        var keys = await cache.GetAllKeysByPrefixAsync(key, AbortToken);

        // then
        cached.HasValue.Should().BeFalse();
        exists.Should().BeFalse();
        expiration.Should().BeNull();
        count.Should().Be(1);
        keys.Should().Contain(key);
    }

    [Fact]
    public async Task should_store_logical_and_physical_expiration_for_representative_write_entries()
    {
        // given
        using var cache = _CreateCache();
        var expectedExpiration = _timeProvider.GetUtcNow().UtcDateTime.Add(_DefaultExpiration);

        // when
        await cache.UpsertAsync("upsert", "value", _DefaultExpiration, AbortToken);
        await cache.GetOrAddAsync(
            "get-or-add",
            _ => ValueTask.FromResult<string?>("value"),
            _DefaultExpiration,
            AbortToken
        );
        await cache.TryInsertAsync("try-insert", "value", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("try-replace", "old", _DefaultExpiration, AbortToken);
        await cache.TryReplaceAsync("try-replace", "new", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("try-replace-equal", "old", _DefaultExpiration, AbortToken);
        await cache.TryReplaceIfEqualAsync("try-replace-equal", "old", "new", _DefaultExpiration, AbortToken);
        await cache.UpsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["upsert-all"] = "value" },
            _DefaultExpiration,
            AbortToken
        );
        await cache.IncrementAsync("increment", 1L, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("set-if-higher-refresh", 10L, _DefaultExpiration, AbortToken);
        await cache.SetIfHigherAsync("set-if-higher-refresh", 5L, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("set-if-lower-refresh", 5L, _DefaultExpiration, AbortToken);
        await cache.SetIfLowerAsync("set-if-lower-refresh", 10L, _DefaultExpiration, AbortToken);
        await cache.SetAddAsync("set-add", ["value"], _DefaultExpiration, AbortToken);

        // then
        _AssertEnvelopeParity(cache, "upsert", expectedExpiration);
        _AssertEnvelopeParity(cache, "get-or-add", expectedExpiration);
        _AssertEnvelopeParity(cache, "try-insert", expectedExpiration);
        _AssertEnvelopeParity(cache, "try-replace", expectedExpiration);
        _AssertEnvelopeParity(cache, "try-replace-equal", expectedExpiration);
        _AssertEnvelopeParity(cache, "upsert-all", expectedExpiration);
        _AssertEnvelopeParity(cache, "increment", expectedExpiration);
        _AssertEnvelopeParity(cache, "set-if-higher-refresh", expectedExpiration);
        _AssertEnvelopeParity(cache, "set-if-lower-refresh", expectedExpiration);
        _AssertEnvelopeParity(cache, "set-add", expectedExpiration);
    }

    #endregion

    #region UpsertAllAsync

    [Fact]
    public async Task should_return_zero_when_dictionary_is_empty()
    {
        // given
        using var cache = _CreateCache();

        // when
        var result = await cache.UpsertAllAsync(
            new Dictionary<string, int>(StringComparer.Ordinal),
            _DefaultExpiration,
            AbortToken
        );

        // then
        result.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_when_upsert_all_expiration_is_zero()
    {
        // given
        using var cache = _CreateCache();
        var values = new Dictionary<string, int>(StringComparer.Ordinal) { ["key1"] = 1, ["key2"] = 2 };

        // when
        var act = async () => await cache.UpsertAllAsync(values, TimeSpan.Zero, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    #endregion

    #region TryInsertAsync

    [Fact]
    public async Task should_insert_when_existing_key_is_expired()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.UpsertAsync(key, 42, TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));

        // when
        var result = await cache.TryInsertAsync(key, 99, _DefaultExpiration, AbortToken);

        // then
        result.Should().BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).Value.Should().Be(99);
    }

    [Fact]
    public async Task should_throw_when_try_insert_expiration_is_zero()
    {
        // given
        using var cache = _CreateCache();

        // when
        var act = async () => await cache.TryInsertAsync(_RandomKey(), 42, TimeSpan.Zero, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    #endregion

    #region TryReplaceIfEqualAsync and Byte-Array CAS

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_false_for_replace_if_equal_when_missing_or_expired(bool seedExpired)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (seedExpired)
        {
            await cache.UpsertAsync(key, 42, TimeSpan.FromMilliseconds(50), AbortToken);
            _timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        }

        // when
        var result = await cache.TryReplaceIfEqualAsync(key, 42, 99, _DefaultExpiration, AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("first", true, "second")]
    [InlineData("other", false, "first")]
    public async Task should_replace_byte_array_only_when_content_equals_expected(
        string expectedContent,
        bool expectReplaced,
        string expectedStored
    )
    {
        // Equality on byte arrays is content equality: a stored payload is a different array instance on every
        // read, so reference equality would refuse every compare-and-swap of binary records.
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.UpsertAsync(key, Encoding.UTF8.GetBytes("first"), _DefaultExpiration, AbortToken);

        // when
        var result = await cache.TryReplaceIfEqualAsync(
            key,
            Encoding.UTF8.GetBytes(expectedContent),
            Encoding.UTF8.GetBytes("second"),
            _DefaultExpiration,
            AbortToken
        );

        // then
        result.Should().Be(expectReplaced);
        (await cache.GetAsync<byte[]>(key, AbortToken)).Value.Should().Equal(Encoding.UTF8.GetBytes(expectedStored));
    }

    [Theory]
    [InlineData("payload", true)]
    [InlineData("different", false)]
    public async Task should_remove_byte_array_only_when_content_equals_expected(
        string expectedContent,
        bool expectRemoved
    )
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.UpsertAsync(key, Encoding.UTF8.GetBytes("payload"), _DefaultExpiration, AbortToken);

        // when
        var result = await cache.RemoveIfEqualAsync(key, Encoding.UTF8.GetBytes(expectedContent), AbortToken);

        // then
        result.Should().Be(expectRemoved);
        var cached = await cache.GetAsync<byte[]>(key, AbortToken);
        cached.HasValue.Should().Be(!expectRemoved);

        if (!expectRemoved)
        {
            cached.Value.Should().Equal(Encoding.UTF8.GetBytes("payload"));
        }
    }

    #endregion

    #region IncrementAsync

    [Theory]
    [InlineData(null, 5.5, 5.5)]
    [InlineData(10.0, 5.5, 15.5)]
    [InlineData(10.0, -3.5, 6.5)]
    public async Task should_increment_double(double? initial, double delta, double expected)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.UpsertAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.IncrementAsync(key, delta, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expected);
        (await cache.GetAsync<double>(key, AbortToken)).Value.Should().Be(expected);
    }

    [Fact]
    public async Task should_evict_and_return_zero_when_increment_expiration_is_zero()
    {
        // given - non-positive duration is "expire immediately" across every provider (matches Redis)
        using var cache = _CreateCache();
        var doubleKey = _RandomKey();
        var longKey = _RandomKey();

        // when
        var doubleResult = await cache.IncrementAsync(doubleKey, 5.5, TimeSpan.Zero, AbortToken);
        var longResult = await cache.IncrementAsync(longKey, 5L, TimeSpan.Zero, AbortToken);

        // then
        doubleResult.Should().Be(0);
        (await cache.GetAsync<double>(doubleKey, AbortToken)).HasValue.Should().BeFalse();
        longResult.Should().Be(0L);
        (await cache.GetAsync<long>(longKey, AbortToken)).HasValue.Should().BeFalse();
    }

    #endregion

    #region SetIfHigherAsync and SetIfLowerAsync

    [Theory]
    [InlineData(null, 10.0, 10.0, 10.0)]
    [InlineData(5.0, 10.0, 5.0, 10.0)]
    [InlineData(10.0, 5.0, 0.0, 10.0)]
    public async Task should_set_double_if_higher(
        double? initial,
        double candidate,
        double expectedDelta,
        double expectedStored
    )
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.UpsertAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.SetIfHigherAsync(key, candidate, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expectedDelta);
        (await cache.GetAsync<double>(key, AbortToken)).Value.Should().Be(expectedStored);
    }

    [Theory]
    [InlineData(null, 10L, 10L, 10L)]
    [InlineData(5L, 10L, 5L, 10L)]
    [InlineData(10L, 5L, 0L, 10L)]
    public async Task should_set_long_if_higher(long? initial, long candidate, long expectedDelta, long expectedStored)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.IncrementAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.SetIfHigherAsync(key, candidate, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expectedDelta);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(expectedStored);
    }

    [Theory]
    [InlineData(null, 10.0, 10.0, 10.0)]
    [InlineData(10.0, 5.0, 5.0, 5.0)]
    [InlineData(5.0, 10.0, 0.0, 5.0)]
    public async Task should_set_double_if_lower(
        double? initial,
        double candidate,
        double expectedDelta,
        double expectedStored
    )
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.UpsertAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.SetIfLowerAsync(key, candidate, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expectedDelta);
        (await cache.GetAsync<double>(key, AbortToken)).Value.Should().Be(expectedStored);
    }

    [Theory]
    [InlineData(null, 10L, 10L, 10L)]
    [InlineData(10L, 5L, 5L, 5L)]
    [InlineData(5L, 10L, 0L, 5L)]
    public async Task should_set_long_if_lower(long? initial, long candidate, long expectedDelta, long expectedStored)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.IncrementAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.SetIfLowerAsync(key, candidate, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expectedDelta);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(expectedStored);
    }

    #endregion

    #region SetAddAsync

    [Theory]
    [InlineData(null, "1,2,3", 3)]
    [InlineData("1,2", "3,4", 2)]
    [InlineData("1,2", "2,3", 1)]
    public async Task should_add_int_items_to_set_and_count_only_newly_added_members(
        string? initialCsv,
        string toAddCsv,
        int expectedAdded
    )
    {
        // SetAddAsync returns the count of members actually added (mirrors Redis ZADD), excluding members already
        // present in the set.
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initialCsv is not null)
        {
            await cache.SetAddAsync(
                key,
                initialCsv.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray(),
                _DefaultExpiration,
                AbortToken
            );
        }

        // when
        var result = await cache.SetAddAsync(
            key,
            toAddCsv.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray(),
            _DefaultExpiration,
            AbortToken
        );

        // then
        result.Should().Be(expectedAdded);
    }

    [Fact]
    public async Task should_return_zero_when_adding_only_null_items_to_set()
    {
        // Regression: both non-string and string branches must ignore null items rather than counting them.
        using var cache = _CreateCache();

        // when / then
        (await cache.SetAddAsync(_RandomKey(), new int?[] { null, null }, _DefaultExpiration, AbortToken))
            .Should()
            .Be(0);
        (await cache.SetAddAsync(_RandomKey(), new string?[] { null, null }!, _DefaultExpiration, AbortToken))
            .Should()
            .Be(0);
    }

    #endregion

    #region GetSetAsync

    [Fact]
    public async Task should_page_object_set_items_after_filtering_expired_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, [1, 2], TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await cache.SetAddAsync(key, [3, 4, 5], _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetSetAsync<object>(key, pageIndex: 2, pageSize: 2, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo([5]);
    }

    #endregion

    #region SetRemoveAsync

    [Fact]
    public async Task should_remove_items_from_set()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, [1, 2, 3], _DefaultExpiration, AbortToken);

        // when
        var result = await cache.SetRemoveAsync(key, [2], null, AbortToken);

        // then
        result.Should().Be(1);
        (await cache.GetSetAsync<object>(key, cancellationToken: AbortToken)).Value.Should().BeEquivalentTo([1, 3]);
    }

    [Theory]
    [InlineData("item1,item2", "item1", 1, "item2")]
    [InlineData("a,b,c", "a,c", 2, "b")]
    public async Task should_remove_strings_from_set(
        string initialCsv,
        string removeCsv,
        int expectedRemoved,
        string remainingCsv
    )
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, initialCsv.Split(','), _DefaultExpiration, AbortToken);

        // when
        var removed = await cache.SetRemoveAsync(key, removeCsv.Split(','), null, AbortToken);
        var remaining = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        removed.Should().Be(expectedRemoved);
        remaining.HasValue.Should().BeTrue();
        remaining.Value.Should().BeEquivalentTo(remainingCsv.Split(','));
    }

    [Fact]
    public async Task should_roundtrip_guid_set_through_get_set()
    {
        // Regression: non-string T must still use the object-keyed branch end-to-end (including null expiration).
        using var cache = _CreateCache();
        var key = _RandomKey();
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        // when
        await cache.SetAddAsync(key, ids, expiration: null, AbortToken);
        var result = await cache.GetSetAsync<Guid>(key, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task should_return_zero_when_removing_from_nonexistent_set()
    {
        // Both object-keyed and string-keyed branches must hit the TryUpdate no-op path without throwing.
        using var cache = _CreateCache();

        // when / then
        (await cache.SetRemoveAsync(_RandomKey(), [1], null, AbortToken)).Should().Be(0);
        (await cache.SetRemoveAsync(_RandomKey(), ["missing"], null, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_page_string_set_items_after_filtering_expired_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, ["expired-a", "expired-b"], TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await cache.SetAddAsync(key, ["live-a", "live-b", "live-c"], _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetSetAsync<string>(key, pageIndex: 2, pageSize: 2, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(["live-c"]);
    }

    #endregion

    #region GetByPrefixAsync, ExistsAsync, GetCountAsync, and RemoveAsync

    [Fact]
    public async Task should_get_values_by_prefix()
    {
        // given
        using var cache = _CreateCache();
        var prefix = Faker.Random.AlphaNumeric(5);
        await cache.UpsertAsync($"{prefix}:key1", "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync($"{prefix}:key2", "value2", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("other:key3", "value3", _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetByPrefixAsync<string>($"{prefix}:", AbortToken);

        // then
        result.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("present", true)]
    [InlineData("missing", false)]
    [InlineData("expired", false)]
    public async Task should_report_key_existence_based_on_state(string state, bool expected)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (string.Equals(state, "present", StringComparison.Ordinal))
        {
            await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);
        }
        else if (string.Equals(state, "expired", StringComparison.Ordinal))
        {
            await cache.UpsertAsync(key, "value", TimeSpan.FromSeconds(1), AbortToken);
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
        }

        // when / then
        (await cache.ExistsAsync(key, AbortToken)).Should().Be(expected);
    }

    [Fact]
    public async Task should_return_count_by_prefix()
    {
        // given
        using var cache = _CreateCache();
        var prefix = Faker.Random.AlphaNumeric(5);
        await cache.UpsertAsync($"{prefix}:key1", "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync($"{prefix}:key2", "value2", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("other:key3", "value3", _DefaultExpiration, AbortToken);

        // when / then
        (await cache.GetCountAsync($"{prefix}:", AbortToken)).Should().Be(2);
    }

    [Fact]
    public async Task should_exclude_expired_items_from_count()
    {
        // given
        using var cache = _CreateCache();
        await cache.UpsertAsync("key1", "value1", TimeSpan.FromSeconds(1), AbortToken);
        await cache.UpsertAsync("key2", "value2", _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));

        // when / then
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData("present", true)]
    [InlineData("missing", false)]
    [InlineData("expired", false)]
    public async Task should_remove_only_live_keys(string state, bool expectedRemoved)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (string.Equals(state, "present", StringComparison.Ordinal))
        {
            await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);
        }
        else if (string.Equals(state, "expired", StringComparison.Ordinal))
        {
            await cache.UpsertAsync(key, "value", TimeSpan.FromSeconds(1), AbortToken);
            _timeProvider.Advance(TimeSpan.FromSeconds(2));
        }

        // when
        var result = await cache.RemoveAsync(key, AbortToken);

        // then
        result.Should().Be(expectedRemoved);
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
    }

    #endregion

    #region Physically-expired resident entries

    // Physical eviction is lazy: an entry past its absolute expiration stays in the dictionary until a value read
    // or a maintenance sweep reaps it, and the sweep only runs off cache activity. Every mutation that inspects
    // the resident value must therefore treat such an entry as a MISS — matching Redis, whose key is already gone
    // when the equivalent INCRBY / CAS / ZADD runs. The envelope helper plants exactly that state (resident but
    // expired) without depending on when a background sweep happens to fire.

    private void _PlantExpiredEntry(InMemoryCache cache, string key, object? value)
    {
        var expiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-1);
        _ReplaceEntryEnvelope(cache, key, value, logicalExpiresAt: expiredAt, physicalExpiresAt: expiredAt);

        // Precondition: the entry really is still resident (this throws when the key is absent).
        _GetEntryEnvelope(cache, key).PhysicalExpiresAt.Should().Be(expiredAt);
    }

    [Fact]
    public async Task should_restart_increment_from_scratch_when_resident_entry_is_expired()
    {
        // given — rate-limit counters that outlived their window but have not been reaped
        using var cache = _CreateCache();
        var longKey = _RandomKey();
        var doubleKey = _RandomKey();
        _PlantExpiredEntry(cache, longKey, 100L);
        _PlantExpiredEntry(cache, doubleKey, 100.5);

        // when
        var longResult = await cache.IncrementAsync(longKey, 1L, TimeSpan.FromMinutes(1), AbortToken);
        var doubleResult = await cache.IncrementAsync(doubleKey, 1.5, TimeSpan.FromMinutes(1), AbortToken);

        // then — each window resets instead of resuming from the stale value
        longResult.Should().Be(1L);
        (await cache.GetAsync<long>(longKey, AbortToken)).Value.Should().Be(1L);
        doubleResult.Should().Be(1.5);
        (await cache.GetAsync<double>(doubleKey, AbortToken)).Value.Should().Be(1.5);
    }

    [Fact]
    public async Task should_ignore_expired_baseline_in_set_if_higher_and_lower()
    {
        // given — stale baselines that would otherwise reject lower/higher values forever
        using var cache = _CreateCache();
        var highKey = _RandomKey();
        var lowKey = _RandomKey();
        _PlantExpiredEntry(cache, highKey, 100L);
        _PlantExpiredEntry(cache, lowKey, 1L);

        // when
        var highResult = await cache.SetIfHigherAsync(highKey, 5L, TimeSpan.FromMinutes(1), AbortToken);
        var lowResult = await cache.SetIfLowerAsync(lowKey, 50L, TimeSpan.FromMinutes(1), AbortToken);

        // then — treated as absent, so each value is stored and returned like a first write
        highResult.Should().Be(5L);
        (await cache.GetAsync<long>(highKey, AbortToken)).Value.Should().Be(5L);
        lowResult.Should().Be(50L);
        (await cache.GetAsync<long>(lowKey, AbortToken)).Value.Should().Be(50L);
    }

    [Fact]
    public async Task should_not_remove_if_equal_when_resident_entry_is_expired()
    {
        // given — the stale value still matches what the caller expects
        using var cache = _CreateCache();
        var key = _RandomKey();
        _PlantExpiredEntry(cache, key, 42);

        // when
        var result = await cache.RemoveIfEqualAsync(key, 42, AbortToken);

        // then — the CAS sees a miss, and the expired entry is reaped on the way out
        result.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_start_a_fresh_set_when_resident_set_entry_is_expired()
    {
        // given — an expired entry whose value is not a set at all (a counter under a reused key)
        using var cache = _CreateCache();
        var key = _RandomKey();
        _PlantExpiredEntry(cache, key, 42L);

        // when — previously this threw because the stale non-set value was type-checked
        var added = await cache.SetAddAsync(key, ["first"], TimeSpan.FromMinutes(1), AbortToken);

        // then
        added.Should().Be(1);
        var members = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        members.Value.Should().BeEquivalentTo(["first"]);
    }

    [Fact]
    public async Task should_report_no_set_removals_when_resident_set_entry_is_expired()
    {
        // given — a set whose members are all past their expiry, still resident
        using var cache = _CreateCache();
        var key = _RandomKey();
        var expiredAt = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-1);
        _PlantExpiredEntry(
            cache,
            key,
            new Dictionary<string, DateTime?>(StringComparer.Ordinal) { ["member"] = expiredAt }
        );

        // when
        var removed = await cache.SetRemoveAsync(key, ["member"], expiration: null, AbortToken);

        // then — nothing live was removed, matching Redis on an already-dropped key
        removed.Should().Be(0);
    }

    #endregion

    #region RemoveAllAsync and RemoveByPrefixAsync

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_remove_all_existing_keys_and_ignore_missing_ones(bool includeMissingKey)
    {
        // given
        using var cache = _CreateCache();
        var key1 = _RandomKey();
        var key2 = _RandomKey();
        await cache.UpsertAsync(key1, "value1", _DefaultExpiration, AbortToken);

        if (!includeMissingKey)
        {
            await cache.UpsertAsync(key2, "value2", _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.RemoveAllAsync([key1, key2], AbortToken);

        // then
        result.Should().Be(includeMissingKey ? 1 : 2);
        (await cache.ExistsAsync(key1, AbortToken)).Should().BeFalse();
        (await cache.ExistsAsync(key2, AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData("pref:", "pref:key1,pref:key2", "other:key3")]
    [InlineData("test.*", "test.*key", "test.other")]
    [InlineData("[test]", "[test]key1,[test]key2", "other")]
    public async Task should_remove_keys_matching_literal_prefix(
        string prefix,
        string matchingCsv,
        string nonMatchingKey
    )
    {
        // given - prefixes including regex metacharacters ('*', '.', '[', ']') are matched literally
        using var cache = _CreateCache();
        var matchingKeys = matchingCsv.Split(',');

        foreach (var key in matchingKeys)
        {
            await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);
        }

        await cache.UpsertAsync(nonMatchingKey, "other", _DefaultExpiration, AbortToken);

        // when
        var removed = await cache.RemoveByPrefixAsync(prefix, AbortToken);

        // then
        removed.Should().Be(matchingKeys.Length);
        (await cache.ExistsAsync(nonMatchingKey, AbortToken)).Should().BeTrue();
    }

    #endregion

    #region Missing Key Read and Expiration Behavior

    [Fact]
    public async Task should_not_write_cache_when_reading_a_missing_key()
    {
        // FusionCache parity (GetOrDefaultDoesNotSetAsync): a plain read never writes the cache.
        // Reading a missing key must not materialize an entry.
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        var result = await cache.GetAsync<int>(key, AbortToken);

        // then
        result.HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync(key, AbortToken)).Should().BeNull();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(-1L, true)]
    public async Task should_honor_inclusive_expiration_tick_boundary(long tickOffset, bool expectHit)
    {
        // Pins the `<= now` inclusive boundary: an entry is expired at PhysicalExpiresAt == GetUtcNow() (0 ticks),
        // and still alive one tick before (-1 tick).
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);

        // when
        _timeProvider.Advance(_DefaultExpiration + TimeSpan.FromTicks(tickOffset));

        // then
        var result = await cache.GetAsync<string>(key, AbortToken);
        result.HasValue.Should().Be(expectHit);

        if (expectHit)
        {
            result.Value.Should().Be("value");
        }
    }

    #endregion

    #region MaxItems/LRU Eviction

    // #31 — Concurrent LRU eviction stress: 50+ parallel tasks inserting random entries into a capacity-capped
    // InMemoryCache (small MaxItems). After Task.WhenAll, CurrentMemorySize must be >= 0 and must equal the
    // sum of sizes of surviving (live, non-expired) entries. Verifies that Interlocked.Add across 10+ call
    // sites never leaves _currentMemorySize negative or inconsistent under contention.
    [Fact]
    public async Task should_keep_current_memory_size_non_negative_and_consistent_under_concurrent_lru_eviction()
    {
        // given — small MaxItems cap (10) to provoke heavy eviction under concurrent writes
        const int maxItems = 10;
        const long entrySize = 100;
        const int parallelTasks = 60;
        var options = new InMemoryCacheOptions
        {
            MaxItems = maxItems,
            MaxMemorySize = maxItems * entrySize,
            SizeCalculator = _ => entrySize,
        };
        using var cache = _CreateCache(options);

        // when — 60 tasks each insert a unique random-key entry concurrently
        var tasks = Enumerable
            .Range(0, parallelTasks)
            .Select(i =>
                Task.Run(
                    async () =>
                    {
                        var key = Faker.Random.AlphaNumeric(20) + i.ToString(CultureInfo.InvariantCulture);
                        await cache.UpsertAsync(key, Faker.Random.AlphaNumeric(5), _DefaultExpiration, AbortToken);
                    },
                    AbortToken
                )
            )
            .ToArray();

        await Task.WhenAll(tasks);

        // Eviction runs inline in each write (the write awaits its compaction), so it has settled once every write
        // has returned.

        // then — CurrentMemorySize must be non-negative
        var reportedSize = cache.CurrentMemorySize;
        reportedSize
            .Should()
            .BeGreaterThanOrEqualTo(0, "Interlocked.Add across concurrent evictions must never go negative");

        // CurrentMemorySize must equal the sum of live surviving entries' sizes
        // (surviving = not yet evicted; each entry has size = entrySize)
        var survivingCount = await cache.GetCountAsync(cancellationToken: AbortToken);
        var expectedSize = survivingCount * entrySize;
        reportedSize
            .Should()
            .Be(
                expectedSize,
                $"CurrentMemorySize ({reportedSize}) must equal surviving entries ({survivingCount}) × entry size ({entrySize})"
            );

        // surviving count must not exceed the cap
        survivingCount.Should().BeLessThanOrEqualTo(maxItems);
    }

    [Fact]
    public async Task should_account_each_key_once_and_report_one_winner_when_try_insert_races_on_the_same_key()
    {
        // given
        const long entrySize = 100;
        const int keyCount = 400;
        const int racersPerKey = 8;
        using var cache = _CreateSizedCache(long.MaxValue / 2, entrySize);

        // when: several writers race to add every key, so add-only retries between the add and update paths
        var outcomes = await Task.WhenAll(
            Enumerable
                .Range(0, keyCount)
                .SelectMany(k =>
                    Enumerable
                        .Range(0, racersPerKey)
                        .Select(_ =>
                            Task.Run(
                                async () =>
                                    await cache.TryInsertAsync($"race-{k}", "value", _DefaultExpiration, AbortToken),
                                AbortToken
                            )
                        )
                )
        );

        // then: a lost race must neither add its size nor swallow the winner's result
        outcomes.Count(inserted => inserted).Should().Be(keyCount);
        cache.CurrentMemorySize.Should().Be(keyCount * entrySize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_evict_the_older_unread_key_when_a_read_happened_within_the_same_second(bool memoryCapOnly)
    {
        // given — the read lands only 10 ms after the last write (under either MaxItems or MaxMemorySize-only),
        // so any sub-second throttle on the access stamp would leave key1 the oldest and evict it instead of key2
        var options = memoryCapOnly
            ? new InMemoryCacheOptions
            {
                MaxItems = null,
                MaxMemorySize = 300,
                SizeCalculator = _ => 100,
            }
            : new InMemoryCacheOptions { MaxItems = 3 };
        using var cache = _CreateCache(options);
        await _SeedSequentialKeysAsync(cache, 3);
        await cache.GetAsync<string>("key1", AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        // when
        await cache.UpsertAsync("key4", "value4", _DefaultExpiration, AbortToken);

        // then
        (await cache.ExistsAsync("key1", AbortToken)).Should().BeTrue();
        (await cache.ExistsAsync("key2", AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_return_values_without_eviction_when_no_cap_is_configured()
    {
        // given
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = null });

        for (var i = 0; i < 20; i++)
        {
            await cache.UpsertAsync($"key{i}", i, TimeSpan.FromMinutes(5), AbortToken);
        }

        // when
        var read = await cache.GetAsync<int>("key3", AbortToken);

        // then
        read.Value.Should().Be(3);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(20);
    }

    [Fact]
    public async Task should_not_evict_when_existing_keys_are_rewritten_past_max_items()
    {
        // given — three live keys at the cap, one per write path that can either add or update
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);
        await cache.UpsertAsync("str", "v", TimeSpan.FromMinutes(5), AbortToken);
        await cache.IncrementAsync("counter", 1L, TimeSpan.FromMinutes(5), AbortToken);
        await cache.SetAddAsync("set", ["m0"], TimeSpan.FromMinutes(5), AbortToken);

        // when — every path rewrites an existing key well past the cap
        for (var i = 0; i < maxItems * 3; i++)
        {
            await cache.UpsertAsync("str", $"v{i}", TimeSpan.FromMinutes(5), AbortToken);
            await cache.TryInsertAsync("str", "ignored", TimeSpan.FromMinutes(5), AbortToken);
            await cache.UpsertAllAsync(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["str"] = $"all{i}" },
                TimeSpan.FromMinutes(5),
                AbortToken
            );
            await cache.IncrementAsync("counter", 1L, TimeSpan.FromMinutes(5), AbortToken);
            await cache.SetAddAsync("set", [$"m{i}"], TimeSpan.FromMinutes(5), AbortToken);
        }

        // then
        await _ShouldAllExistAsync(cache, "str", "counter", "set");
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Theory]
    [InlineData("upsert")]
    [InlineData("upsert-all")]
    [InlineData("try-insert")]
    [InlineData("increment")]
    [InlineData("set-add")]
    public async Task should_evict_down_to_max_items_when_new_keys_from_any_write_path_exceed_it(string writePath)
    {
        // given — the cap is filled entirely through one write path
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);

        for (var i = 0; i < maxItems; i++)
        {
            var key = $"key{i}";
            var expiration = TimeSpan.FromMinutes(5);

            switch (writePath)
            {
                case "upsert":
                    await cache.UpsertAsync(key, i, expiration, AbortToken);
                    break;
                case "upsert-all":
                    await cache.UpsertAllAsync(
                        new Dictionary<string, int>(StringComparer.Ordinal) { [key] = i },
                        expiration,
                        AbortToken
                    );
                    break;
                case "try-insert":
                    await cache.TryInsertAsync(key, i, expiration, AbortToken);
                    break;
                case "increment":
                    await cache.IncrementAsync(key, 1L, expiration, AbortToken);
                    break;
                case "set-add":
                    await cache.SetAddAsync(key, [i], expiration, AbortToken);
                    break;
            }
        }

        // when — one more distinct key
        await cache.UpsertAsync("overflow", 0, TimeSpan.FromMinutes(5), AbortToken);

        // then
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
        (await cache.ExistsAsync("overflow", AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("remove-all")]
    [InlineData("remove-by-prefix")]
    public async Task should_evict_only_past_max_items_when_refilling_after_removals(string removal)
    {
        // given — a full cache with two removable keys
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);
        await cache.UpsertAsync("keep", 0, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("gone:1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("gone:2", 2, TimeSpan.FromMinutes(5), AbortToken);

        switch (removal)
        {
            case "remove":
                await cache.RemoveAsync("gone:1", AbortToken);
                await cache.RemoveAsync("gone:2", AbortToken);
                break;
            case "remove-all":
                await cache.RemoveAllAsync(["gone:1", "gone:2"], AbortToken);
                break;
            case "remove-by-prefix":
                await cache.RemoveByPrefixAsync("gone:", AbortToken);
                break;
        }

        // when — refill exactly to the cap
        await cache.UpsertAsync("new:1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("new:2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // then — nothing evicted at the cap, and one more key still evicts down to it
        await _ShouldAllExistAsync(cache, "keep", "new:1", "new:2");
        await cache.UpsertAsync("new:3", 3, TimeSpan.FromMinutes(5), AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_evict_only_past_max_items_when_refilling_after_flush()
    {
        // given
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);

        for (var i = 0; i < maxItems; i++)
        {
            await cache.UpsertAsync($"old{i}", i, TimeSpan.FromMinutes(5), AbortToken);
        }

        await cache.FlushAsync(AbortToken);

        // when
        for (var i = 0; i < maxItems; i++)
        {
            await cache.UpsertAsync($"new{i}", i, TimeSpan.FromMinutes(5), AbortToken);
        }

        // then
        await _ShouldAllExistAsync(cache, "new0", "new1", "new2");
        await cache.UpsertAsync("new3", 3, TimeSpan.FromMinutes(5), AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_not_capacity_evict_when_refilling_to_max_items_after_flush_races_writers()
    {
        // given — flushes interleaved with concurrent inserts, which can leave the item counter off by the
        // in-flight writers
        const int maxItems = 1000;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);
        var capacityEvictions = 0;
        using var _ = cache.Events.Eviction.AddHandler(e =>
        {
            if (e.Reason == CacheEvictionReason.Capacity)
            {
                Interlocked.Increment(ref capacityEvictions);
            }
        });

        var writers = Enumerable
            .Range(0, 8)
            .Select(w =>
                Task.Run(
                    async () =>
                    {
                        for (var i = 0; i < 50; i++)
                        {
                            await cache.UpsertAsync($"race:{w}:{i}", i, TimeSpan.FromMinutes(5), AbortToken);
                        }
                    },
                    AbortToken
                )
            )
            .Append(
                Task.Run(
                    async () =>
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            await cache.FlushAsync(AbortToken);
                            await Task.Yield();
                        }
                    },
                    AbortToken
                )
            )
            .ToArray();

        await Task.WhenAll(writers);

        // when — refill exactly to the cap
        var survivors = await cache.GetCountAsync(cancellationToken: AbortToken);

        for (var i = 0; i < maxItems - survivors; i++)
        {
            await cache.UpsertAsync($"fill:{i}", i, TimeSpan.FromMinutes(5), AbortToken);
        }

        await ((CacheEventsHub)cache.Events).DrainAsync(AbortToken);

        // then
        capacityEvictions.Should().Be(0);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_keep_byte_accounting_consistent_when_flush_interrupts_a_bulk_write()
    {
        const long entrySize = 100;
        var flush = ValueTask.CompletedTask;
        Action? flushDuringWrite = null;
        using var cache = _CreateCache(
            new InMemoryCacheOptions
            {
                MaxMemorySize = 2 * entrySize,
                SizeCalculator = value =>
                {
                    // The first entry has landed but the batch has yet to apply its combined size delta.
                    if (value is 2)
                    {
                        flushDuringWrite!();
                    }

                    return entrySize;
                },
            }
        );
        flushDuringWrite = () => flush = cache.FlushAsync(AbortToken);

        await cache.UpsertAllAsync(
            new Dictionary<string, int> { ["first"] = 1, ["second"] = 2 },
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        await flush;

        (await cache.GetAsync<int>("first", AbortToken)).HasValue.Should().BeFalse();
        var count = await cache.GetCountAsync(cancellationToken: AbortToken);
        cache.CurrentMemorySize.Should().Be(count * entrySize);
    }

    [Fact]
    public async Task should_evict_only_past_max_items_when_refilling_after_expired_entries_are_reaped_by_reads()
    {
        // given — two of three entries expire and a read reaps each of them
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);
        await cache.UpsertAsync("short1", 1, TimeSpan.FromSeconds(1), AbortToken);
        await cache.UpsertAsync("short2", 2, TimeSpan.FromSeconds(1), AbortToken);
        await cache.UpsertAsync("long", 3, TimeSpan.FromMinutes(5), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        (await cache.GetAsync<int>("short1", AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAsync<int>("short2", AbortToken)).HasValue.Should().BeFalse();

        // when — refill to the cap
        await cache.UpsertAsync("new1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("new2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // then
        await _ShouldAllExistAsync(cache, "long", "new1", "new2");
        await cache.UpsertAsync("new3", 3, TimeSpan.FromMinutes(5), AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_count_a_key_once_when_upserted_concurrently()
    {
        // given
        const int maxItems = 5;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);

        await Task.WhenAll(
            Enumerable
                .Range(0, 32)
                .Select(i =>
                    Task.Run(
                        async () => await cache.UpsertAsync("hot", i, TimeSpan.FromMinutes(5), AbortToken),
                        AbortToken
                    )
                )
        );

        // when — fill the rest of the cap with distinct keys
        for (var i = 0; i < maxItems - 1; i++)
        {
            await cache.UpsertAsync($"key{i}", i, TimeSpan.FromMinutes(5), AbortToken);
        }

        // then
        await _ShouldAllExistAsync(cache, "hot", "key0", "key1", "key2", "key3");
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_leave_the_item_count_unchanged_when_set_add_fails_on_a_non_set_value()
    {
        // given
        const int maxItems = 3;
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems });
        await _SettleStartupSweepAsync(cache);
        await cache.UpsertAsync("scalar", "not-a-set", TimeSpan.FromMinutes(5), AbortToken);

        var act = async () => await cache.SetAddAsync("scalar", ["member"], TimeSpan.FromMinutes(5), AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>();

        // when — fill to the cap, then one past it
        await cache.UpsertAsync("key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("key2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // then
        await _ShouldAllExistAsync(cache, "scalar", "key1", "key2");
        await cache.UpsertAsync("key3", 3, TimeSpan.FromMinutes(5), AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    private static async Task _ShouldAllExistAsync(InMemoryCache cache, params string[] keys)
    {
        foreach (var key in keys)
        {
            (await cache.ExistsAsync(key, AbortToken)).Should().BeTrue($"'{key}' fits within MaxItems");
        }
    }

    #endregion

    #region CloneValues Option

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task should_respect_clone_values_option_when_mutating_original(
        bool cloneValues,
        int expectedCachedValue
    )
    {
        // given
        using var cache = _CreateCache(new InMemoryCacheOptions { CloneValues = cloneValues });
        var key = _RandomKey();
        var original = new TestClass { Value = 1 };
        await cache.UpsertAsync(key, original, _DefaultExpiration, AbortToken);

        // when - modify original
        original.Value = 2;

        // then - cached value is isolated when cloning is enabled, shared when disabled
        (await cache.GetAsync<TestClass>(key, AbortToken)).Value!.Value.Should().Be(expectedCachedValue);
    }

    [Fact]
    public async Task should_return_different_instance_on_each_get_when_clone_enabled()
    {
        // given
        var options = new InMemoryCacheOptions { CloneValues = true };
        using var cache = _CreateCache(options);
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, new TestClass { Value = 1 }, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result1 = await cache.GetAsync<TestClass>(key, AbortToken);
        var result2 = await cache.GetAsync<TestClass>(key, AbortToken);

        // then
        ReferenceEquals(result1.Value, result2.Value).Should().BeFalse();
    }

    [Fact]
    public async Task should_clone_get_or_add_hits_when_option_enabled()
    {
        // given
        var options = new InMemoryCacheOptions { CloneValues = true };
        using var cache = _CreateCache(options);
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, new TestClass { Value = 1 }, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var first = await cache.GetOrAddAsync<TestClass>(
            key,
            _ => ValueTask.FromResult<TestClass?>(new TestClass { Value = 2 }),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var second = await cache.GetOrAddAsync<TestClass>(
            key,
            _ => ValueTask.FromResult<TestClass?>(new TestClass { Value = 3 }),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        first.Value!.Value = 99;

        // then
        ReferenceEquals(first.Value, second.Value).Should().BeFalse();
        second.Value!.Value.Should().Be(1);
    }

    [Fact]
    public async Task should_clone_failsafe_stale_value_when_option_enabled()
    {
        // given
        var options = new InMemoryCacheOptions { CloneValues = true };
        using var cache = _CreateCache(options);
        var key = Faker.Random.AlphaNumeric(10);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        await ((IFactoryCacheStore)cache).SetEntryAsync(
            key,
            new CacheStoreEntryWrite<TestClass>
            {
                Value = new TestClass { Value = 1 },
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(-1),
                PhysicalExpiresAt = now.AddMinutes(5),
            },
            AbortToken
        );

        var failSafeOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
        };

        // when
        var stale = await cache.GetOrAddAsync<TestClass>(
            key,
            _ => throw new InvalidOperationException("factory failed"),
            failSafeOptions,
            AbortToken
        );
        stale.Value!.Value = 99;
        var cached = await cache.GetOrAddAsync<TestClass>(
            key,
            _ => ValueTask.FromResult<TestClass?>(new TestClass { Value = 2 }),
            failSafeOptions,
            AbortToken
        );

        // then
        stale.IsStale.Should().BeTrue();
        cached.Value!.Value.Should().Be(1);
    }

    [Fact]
    public async Task should_handle_reference_equality_limitation_when_clone_enabled()
    {
        // given
        var options = new InMemoryCacheOptions { CloneValues = true };
        using var cache = _CreateCache(options);
        var key = Faker.Random.AlphaNumeric(10);
        var original = new TestClass { Value = 42 };
        await cache.UpsertAsync(key, original, TimeSpan.FromMinutes(5), AbortToken);

        // when
        // even though 'original' has the same values, it is a different instance than what's in cache
        // because the cache stores a deep-cloned copy. object.Equals will fail.
        var result = await cache.TryReplaceIfEqualAsync(
            key,
            original,
            new TestClass { Value = 99 },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Should().BeFalse("reference equality fails for cloned custom classes that don't override Equals");
    }

    [Fact]
    public async Task should_round_trip_entry_metadata_through_factory_store()
    {
        // given
        using var cache = _CreateCache();
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var entry = new CacheStoreEntryWrite<string>
        {
            Value = "value",
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(10),
            EagerRefreshAt = now.AddMinutes(4),
            ETag = "W/\"v42\"",
            LastModifiedAt = now.AddMinutes(-30),
            Tags = ["tenant:1", "products"],
        };

        // when
        await store.SetEntryAsync(key, in entry, AbortToken);
        var roundTripped = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        // then
        roundTripped.Found.Should().BeTrue();
        roundTripped.Value.Should().Be("value");
        roundTripped.LogicalExpiresAt.Should().Be(entry.LogicalExpiresAt);
        roundTripped.PhysicalExpiresAt.Should().Be(entry.PhysicalExpiresAt);
        roundTripped.EagerRefreshAt.Should().Be(entry.EagerRefreshAt);
        roundTripped.ETag.Should().Be(entry.ETag);
        roundTripped.LastModifiedAt.Should().Be(entry.LastModifiedAt);
        roundTripped.Tags.Should().BeEquivalentTo("tenant:1", "products");
    }

    [Fact]
    public async Task should_return_position_aligned_bulk_entries_through_factory_store()
    {
        // given — a present tagged entry, a genuine miss, and a tag-invalidated entry, plus a duplicate key.
        using var cache = _CreateCache();
        var store = (IFactoryCacheStore)cache;
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var presentKey = Faker.Random.AlphaNumeric(10);
        var invalidatedKey = Faker.Random.AlphaNumeric(10);
        var missingKey = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(6);

        await store.SetEntryAsync(
            presentKey,
            new CacheStoreEntryWrite<int>
            {
                Value = 42,
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(5),
                PhysicalExpiresAt = now.AddMinutes(5),
                CreatedAt = now,
            },
            AbortToken
        );

        await store.SetEntryAsync(
            invalidatedKey,
            new CacheStoreEntryWrite<int>
            {
                Value = 7,
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(5),
                PhysicalExpiresAt = now.AddMinutes(30),
                Tags = [tag],
                CreatedAt = now,
            },
            AbortToken
        );

        // Invalidate the tag after the entry was born so it demotes to a physically-present stale reserve.
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);
        now = _timeProvider.GetUtcNow().UtcDateTime;

        // when — one bulk read, keys deliberately include a duplicate (presentKey twice) and a miss.
        var keys = new[] { presentKey, missingKey, invalidatedKey, presentKey };
        var entries = await store.TryGetAllEntriesAsync<int>(keys, cancellationToken: AbortToken);

        // then — position-aligned, one element per key (duplicates each resolved).
        entries.Should().HaveCount(4);

        entries[0].IsFresh(now).Should().BeTrue("present entry is logically fresh");
        entries[0].Value.Should().Be(42);

        entries[1].Found.Should().BeFalse("the missing key is a miss");

        // Tag-invalidated: physically present (fail-safe reserve) but no longer logically fresh.
        entries[2].IsPhysicallyPresent(now).Should().BeTrue();
        entries[2].IsFresh(now).Should().BeFalse("the tag was invalidated after the entry's birth");
        entries[2].Value.Should().Be(7);

        entries[3].IsFresh(now).Should().BeTrue("the duplicate present key resolves independently");
        entries[3].Value.Should().Be(42);
    }

    [Fact]
    public async Task should_not_corrupt_memory_size_on_failed_replace_with_cloning()
    {
        // given
        var options = new InMemoryCacheOptions
        {
            CloneValues = true,
            SizeCalculator = _ => 100,
            MaxMemorySize = 1000,
        };
        using var cache = _CreateCache(options);
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, new TestClass { Value = 1 }, TimeSpan.FromMinutes(5), AbortToken);
        var initialSize = cache.CurrentMemorySize;

        // when - failed replacement (wrong expected value)
        await cache.TryReplaceIfEqualAsync(
            key,
            new TestClass { Value = 99 },
            new TestClass { Value = 2 },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then - size should still be exactly 100
        cache.CurrentMemorySize.Should().Be(initialSize);
    }

    #endregion

    #region KeyPrefix Handling

    [Fact]
    public async Task should_use_key_prefix_across_operations()
    {
        // given
        using var cache = _CreateCache(new InMemoryCacheOptions { KeyPrefix = "myapp:" });
        var key = _RandomKey();

        // when
        await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);
        var cached = await cache.GetAsync<string>(key, AbortToken);
        var exists = await cache.ExistsAsync(key, AbortToken);
        var removed = await cache.RemoveAsync(key, AbortToken);

        // then
        cached.HasValue.Should().BeTrue();
        exists.Should().BeTrue();
        removed.Should().BeTrue();
    }

    #endregion

    #region Complex Type Support

    [Theory]
    [InlineData(42)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public async Task should_convert_boxed_simple_value_to_concrete_int_on_read(int boxedInt)
    {
        // FusionCache parity (HandlesFlexibleSimpleTypeConversionsAsync): a value written boxed as
        // object round-trips to its concrete type on read. Headless only tested the failure side
        // (should_throw_on_invalid_type_conversion...); this pins the success round-trip.
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        object boxed = boxedInt;

        // when
        await cache.UpsertAsync(key, boxed, TimeSpan.FromMinutes(5), AbortToken);
        var result = await cache.GetAsync<int>(key, AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(boxedInt);
    }

    [Fact]
    public async Task should_convert_boxed_values_to_concrete_types_on_read()
    {
        // Covers boxed long/bool/string and complex object -> concrete type reads.
        using var cache = _CreateCache();
        var longKey = _RandomKey();
        var boolKey = _RandomKey();
        var stringKey = _RandomKey();
        var complexKey = _RandomKey();

        // when
        await cache.UpsertAsync<object>(longKey, 9_000_000_000L, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync<object>(boolKey, true, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync<object>(stringKey, "boxed-string", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync<object>(complexKey, new TestClass { Value = 1234 }, _DefaultExpiration, AbortToken);

        // then
        (await cache.GetAsync<long>(longKey, AbortToken)).Value.Should().Be(9_000_000_000L);
        (await cache.GetAsync<bool>(boolKey, AbortToken)).Value.Should().BeTrue();
        (await cache.GetAsync<string>(stringKey, AbortToken)).Value.Should().Be("boxed-string");
        var complex = await cache.GetAsync<TestClass>(complexKey, AbortToken);
        complex.HasValue.Should().BeTrue();
        complex.Value!.Value.Should().Be(1234);
    }

    [Fact]
    public async Task should_cache_collections_and_dictionaries()
    {
        // given
        using var cache = _CreateCache();
        var listKey = _RandomKey();
        var dictKey = _RandomKey();

        // when
        await cache.UpsertAsync(listKey, new List<int> { 1, 2, 3 }, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync(
            dictKey,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 },
            _DefaultExpiration,
            AbortToken
        );

        // then
        var list = await cache.GetAsync<List<int>>(listKey, AbortToken);
        list.HasValue.Should().BeTrue();
        list.Value.Should().BeEquivalentTo([1, 2, 3]);

        var dict = await cache.GetAsync<Dictionary<string, int>>(dictKey, AbortToken);
        dict.HasValue.Should().BeTrue();
        dict.Value.Should()
            .BeEquivalentTo(new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 });
    }

    #endregion

    #region Memory Management

    [Theory]
    [InlineData(1024L, null)]
    [InlineData(null, 100L)]
    public void should_throw_when_memory_limit_set_without_size_calculator(long? maxMemorySize, long? maxEntrySize)
    {
        // given
        var options = new InMemoryCacheOptions { MaxMemorySize = maxMemorySize, MaxEntrySize = maxEntrySize };

        // when
        var act = () => _CreateCache(options);

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*SizeCalculator*");
    }

    [Theory]
    [InlineData(2, 200L)]
    [InlineData(5, 500L)]
    public async Task should_track_memory_size_on_fixed_size_upserts(int entryCount, long expectedSize)
    {
        // given
        using var cache = _CreateSizedCache();

        // when
        for (var i = 0; i < entryCount; i++)
        {
            await cache.UpsertAsync($"key{i}", $"value{i}", _DefaultExpiration, AbortToken);
        }

        // then
        cache.CurrentMemorySize.Should().Be(expectedSize);
    }

    [Fact]
    public async Task should_update_memory_size_on_replace()
    {
        // given
        var sizeMap = new Dictionary<string, long>(StringComparer.Ordinal) { ["small"] = 50, ["large"] = 150 };
        var options = new InMemoryCacheOptions
        {
            MaxMemorySize = 10000,
            SizeCalculator = v => v is string s ? sizeMap.GetValueOrDefault(s, 100) : 100,
        };
        using var cache = _CreateCache(options);
        await cache.UpsertAsync("key1", "small", _DefaultExpiration, AbortToken);
        var initialSize = cache.CurrentMemorySize;

        // when
        await cache.UpsertAsync("key1", "large", _DefaultExpiration, AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(initialSize + 100); // 150 - 50 = 100 delta
        (await cache.GetAsync<string>("key1", AbortToken)).Value.Should().Be("large");
    }

    [Fact]
    public async Task should_decrease_memory_size_on_remove()
    {
        // given
        using var cache = _CreateSizedCache();
        await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("key2", "value2", _DefaultExpiration, AbortToken);

        // when
        await cache.RemoveAsync("key1", AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(100);
    }

    [Fact]
    public async Task should_reset_memory_size_on_flush()
    {
        // given
        using var cache = _CreateSizedCache();
        await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("key2", "value2", _DefaultExpiration, AbortToken);

        // when
        await cache.FlushAsync(AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(0);
    }

    [Theory]
    [InlineData(50L, false)]
    [InlineData(150L, true)]
    public async Task should_enforce_max_entry_size_when_throw_disabled(long maxEntrySize, bool expectedStored)
    {
        // given - all entries are 100 bytes
        using var cache = _CreateCache(
            new InMemoryCacheOptions { MaxEntrySize = maxEntrySize, SizeCalculator = _ => 100 }
        );

        // when
        var result = await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expectedStored);
        (await cache.ExistsAsync("key1", AbortToken)).Should().Be(expectedStored);
    }

    [Fact]
    public async Task should_throw_when_entry_exceeds_max_entry_size_and_throw_enabled()
    {
        // given
        var options = new InMemoryCacheOptions
        {
            MaxEntrySize = 50,
            SizeCalculator = _ => 100,
            ShouldThrowOnMaxEntrySizeExceeded = true,
        };
        using var cache = _CreateCache(options);

        // when
        var act = async () => await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);

        // then
        await act.Should().ThrowAsync<MaxEntrySizeExceededException>();
    }

    [Fact]
    public async Task should_track_memory_with_dynamic_sizing()
    {
        // given - dynamic sizing based on string length
        var options = new InMemoryCacheOptions
        {
            MaxMemorySize = 10000,
            SizeCalculator = v => v is string s ? s.Length * 2 : 100,
        };
        using var cache = _CreateCache(options);

        // when
        await cache.UpsertAsync("key1", "short", _DefaultExpiration, AbortToken); // 5*2 = 10
        await cache.UpsertAsync("key2", "longer", _DefaultExpiration, AbortToken); // 6*2 = 12

        // then
        cache.CurrentMemorySize.Should().Be(22);
    }

    [Fact]
    public async Task should_handle_negative_size_from_calculator()
    {
        // given - calculator that returns negative for some values
        var options = new InMemoryCacheOptions
        {
            MaxMemorySize = 10000,
            SizeCalculator = v => v is string s && string.Equals(s, "skip", StringComparison.Ordinal) ? -1 : 100,
        };
        using var cache = _CreateCache(options);

        // when
        await cache.UpsertAsync("key1", "skip", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("key2", "keep", _DefaultExpiration, AbortToken);

        // then - negative sizes are treated as 0
        cache.CurrentMemorySize.Should().Be(100); // Only key2 counted
    }

    [Fact]
    public async Task should_track_memory_only_when_try_insert_succeeds()
    {
        // given
        using var cache = _CreateSizedCache();

        // when / then - succeeds and adds size
        await cache.TryInsertAsync("key1", "value1", _DefaultExpiration, AbortToken);
        cache.CurrentMemorySize.Should().Be(100);

        // when / then - duplicate fails and leaves size unchanged
        await cache.TryInsertAsync("key1", "new", _DefaultExpiration, AbortToken);
        cache.CurrentMemorySize.Should().Be(100);
    }

    [Fact]
    public async Task should_track_memory_on_increment_and_set_add()
    {
        // given
        using var incrementCache = _CreateSizedCache(entrySize: 8);
        using var setCache = _CreateSizedCache(entrySize: 50);

        // when
        await incrementCache.IncrementAsync("counter", 1L, _DefaultExpiration, AbortToken);
        await setCache.SetAddAsync("set1", [1, 2, 3], _DefaultExpiration, AbortToken);

        // then
        incrementCache.CurrentMemorySize.Should().Be(8);
        setCache.CurrentMemorySize.Should().Be(50);
    }

    [Fact]
    public async Task should_reset_memory_and_be_idempotent_on_dispose()
    {
        // given
        var cache = _CreateSizedCache();
        await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);

        // when - disposing resets memory and repeated dispose does not throw
        cache.Dispose();
        cache.Dispose();

        // then
        cache.CurrentMemorySize.Should().Be(0);
    }

    [Fact]
    public async Task should_prefer_larger_items_for_eviction_when_memory_constrained()
    {
        // given - cache with memory constraint
        var sizeMap = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["small1"] = 50,
            ["small2"] = 50,
            ["large"] = 200,
        };
        var options = new InMemoryCacheOptions
        {
            MaxMemorySize = 250, // Will trigger eviction when adding large
            SizeCalculator = v => v is string s ? sizeMap.GetValueOrDefault(s, 100) : 100,
        };
        using var cache = _CreateCache(options);

        // Add entries with time gaps
        await cache.UpsertAsync("key1", "small1", _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.UpsertAsync("key2", "small2", _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        // when - add large entry that exceeds limit
        await cache.UpsertAsync("key3", "large", _DefaultExpiration, AbortToken);

        // then - eviction should have occurred
        cache.CurrentMemorySize.Should().BeLessThanOrEqualTo(250);
    }

    #endregion

    #region Serialization Error Handling

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_respect_should_throw_on_serialization_error_on_invalid_type_conversion(bool shouldThrow)
    {
        // given
        using var cache = _CreateCache(
            new InMemoryCacheOptions { CloneValues = false, ShouldThrowOnSerializationError = shouldThrow }
        );
        await cache.UpsertAsync("key1", 42, _DefaultExpiration, AbortToken);

        // when / then
        if (shouldThrow)
        {
            var act = async () => await cache.GetAsync<TestClass>("key1", AbortToken);
            await act.Should().ThrowAsync<Exception>();
        }
        else
        {
            var result = await cache.GetAsync<TestClass>("key1", AbortToken);
            result.HasValue.Should().BeFalse();
        }
    }

    #endregion

    #region Case Sensitivity

    [Fact]
    public async Task should_treat_keys_as_case_sensitive()
    {
        // given
        using var cache = _CreateCache();

        // when
        await cache.UpsertAsync("test", "lowercase", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("Test", "capitalized", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("TEST", "uppercase", _DefaultExpiration, AbortToken);

        // then
        (await cache.GetAsync<string>("test", AbortToken)).Value.Should().Be("lowercase");
        (await cache.GetAsync<string>("Test", AbortToken)).Value.Should().Be("capitalized");
        (await cache.GetAsync<string>("TEST", AbortToken)).Value.Should().Be("uppercase");
    }

    #endregion

    #region Very Long Expiration

    [Fact]
    public async Task should_handle_very_long_expiration()
    {
        // given
        using var cache = _CreateCache();

        // when - use a very long but valid expiration (100 years)
        await cache.UpsertAsync("key", "value", TimeSpan.FromDays(365 * 100), AbortToken);
        _timeProvider.Advance(TimeSpan.FromDays(365 * 50)); // Advance 50 years

        // then - still valid
        var result = await cache.GetAsync<string>("key", AbortToken);
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_store_without_expiry_when_expiration_passes_the_largest_date()
    {
        // given - DateTime.Add throws past DateTime.MaxValue, while Redis treats such an expiration as no expiry
        using var cache = _CreateCache();

        // when
        var upserted = await cache.UpsertAsync("key", "value", TimeSpan.MaxValue, AbortToken);
        var incremented = await cache.IncrementAsync("counter", 2L, TimeSpan.MaxValue, AbortToken);

        // then
        upserted.Should().BeTrue();
        incremented.Should().Be(2L);
        (await cache.GetAsync<string>("key", AbortToken)).Value.Should().Be("value");
        (await cache.GetExpirationAsync("key", AbortToken)).Should().BeNull();
    }

    #endregion

    #region Sets, Numeric Bounds, Compaction, Removal, CAS, and Disposal

    [Fact]
    public async Task should_roundtrip_non_string_and_mutable_sets_when_clone_values_is_enabled()
    {
        // given — CloneValues = true with default ShouldThrowOnSerializationError = true
        using var cache = _CreateCache(new InMemoryCacheOptions { CloneValues = true });
        var guid = Guid.NewGuid();
        var mutable = new MutableSetMember { Value = 10 };

        // when
        (await cache.SetAddAsync("ints", [1, 2, 3], _DefaultExpiration, AbortToken)).Should().Be(3);
        (await cache.SetAddAsync("guids", [guid], _DefaultExpiration, AbortToken)).Should().Be(1);
        (await cache.SetAddAsync("mutable", [mutable], _DefaultExpiration, AbortToken)).Should().Be(1);
        mutable.Value = 999;

        // then
        var ints = await cache.GetSetAsync<int>("ints", cancellationToken: AbortToken);
        ints.HasValue.Should().BeTrue();
        ints.Value.Should().BeEquivalentTo([1, 2, 3]);

        var guids = await cache.GetSetAsync<Guid>("guids", cancellationToken: AbortToken);
        guids.HasValue.Should().BeTrue();
        guids.Value.Should().ContainSingle().Which.Should().Be(guid);

        var readMutable = await cache.GetSetAsync<MutableSetMember>("mutable", cancellationToken: AbortToken);
        readMutable.HasValue.Should().BeTrue();
        readMutable.Value!.Single().Value.Should().Be(10, "CloneValues must isolate stored mutable set members");

        (await cache.SetRemoveAsync("ints", [2], null, AbortToken)).Should().Be(1);
        (await cache.GetSetAsync<int>("ints", cancellationToken: AbortToken)).Value.Should().BeEquivalentTo([1, 3]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_enforce_max_entry_size_on_numeric_and_set_writes(bool shouldThrow)
    {
        // given — MaxEntrySize = 10; SizeCalculator returns 20 for values >= 100 or sets with >= 2 items
        using var cache = _CreateCache(
            new InMemoryCacheOptions
            {
                MaxEntrySize = 10,
                ShouldThrowOnMaxEntrySizeExceeded = shouldThrow,
                SizeCalculator = static value =>
                    value switch
                    {
                        long l => l >= 100 ? 20 : 5,
                        IDictionary<string, DateTime?> d => d.Count * 6L,
                        _ => 5,
                    },
            }
        );

        await cache.IncrementAsync("small-counter", 10L, _DefaultExpiration, AbortToken);
        await cache.SetAddAsync("small-set", ["a"], _DefaultExpiration, AbortToken);

        if (shouldThrow)
        {
            var incNew = () => cache.IncrementAsync("oversized-new", 200L, _DefaultExpiration, AbortToken).AsTask();
            var incGrow = () => cache.IncrementAsync("small-counter", 100L, _DefaultExpiration, AbortToken).AsTask();
            var setHigher = () =>
                cache.SetIfHigherAsync("small-counter", 200L, _DefaultExpiration, AbortToken).AsTask();
            var setNew = () => cache.SetAddAsync("oversized-set", ["a", "b"], _DefaultExpiration, AbortToken).AsTask();
            var setGrow = () => cache.SetAddAsync("small-set", ["b"], _DefaultExpiration, AbortToken).AsTask();

            await incNew.Should().ThrowAsync<MaxEntrySizeExceededException>();
            await incGrow.Should().ThrowAsync<MaxEntrySizeExceededException>();
            await setHigher.Should().ThrowAsync<MaxEntrySizeExceededException>();
            await setNew.Should().ThrowAsync<MaxEntrySizeExceededException>();
            await setGrow.Should().ThrowAsync<MaxEntrySizeExceededException>();
        }
        else
        {
            (await cache.IncrementAsync("oversized-new", 200L, _DefaultExpiration, AbortToken)).Should().Be(0L);
            (await cache.ExistsAsync("oversized-new", AbortToken)).Should().BeFalse();

            (await cache.IncrementAsync("small-counter", 100L, _DefaultExpiration, AbortToken)).Should().Be(0L);
            (await cache.GetAsync<long>("small-counter", AbortToken)).Value.Should().Be(10L);

            (await cache.SetIfHigherAsync("small-counter", 200L, _DefaultExpiration, AbortToken)).Should().Be(0L);
            (await cache.GetAsync<long>("small-counter", AbortToken)).Value.Should().Be(10L);

            (await cache.SetAddAsync("oversized-set", ["a", "b"], _DefaultExpiration, AbortToken)).Should().Be(0L);
            (await cache.ExistsAsync("oversized-set", AbortToken)).Should().BeFalse();

            (await cache.SetAddAsync("small-set", ["b"], _DefaultExpiration, AbortToken)).Should().Be(0L);
            (await cache.GetSetAsync<string>("small-set", cancellationToken: AbortToken))
                .Value.Should()
                .BeEquivalentTo(["a"]);
        }
    }

    [Fact]
    public async Task should_shorten_set_outer_expiration_when_re_adding_member_with_shorter_ttl()
    {
        // given — member "a" added with infinite TTL, then overwritten with a 10-second TTL
        using var cache = _CreateCache();
        await cache.SetAddAsync("s", ["a"], expiration: null, AbortToken);
        await cache.SetAddAsync("s", ["a"], TimeSpan.FromSeconds(10), AbortToken);

        // when — time advances past the shortened 10-second TTL
        _timeProvider.Advance(TimeSpan.FromSeconds(11));

        // then — outer set entry is expired too (does not leak forever)
        (await cache.ExistsAsync("s", AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync("s", AbortToken)).Should().BeNull();
        (await cache.GetCountAsync("s", AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_not_count_already_expired_members_as_removed_in_set_remove()
    {
        // given — "a" expires in 10s, "b" keeps the outer set live for 60s
        using var cache = _CreateCache();
        await cache.SetAddAsync("s", ["a"], TimeSpan.FromSeconds(10), AbortToken);
        await cache.SetAddAsync("s", ["b"], TimeSpan.FromSeconds(60), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(15));

        // when — removing already-expired "a"
        var removed = await cache.SetRemoveAsync("s", ["a"], expiration: null, AbortToken);

        // then — expired member is pruned first, so removed count is 0 (matching Redis)
        removed.Should().Be(0);
        (await cache.GetSetAsync<string>("s", cancellationToken: AbortToken)).Value.Should().BeEquivalentTo(["b"]);
    }

    [Fact]
    public async Task should_compact_immediately_under_evict_lru_on_replace_numeric_and_set_writes()
    {
        // given — EvictLru with MaxItems = 2 and a long MaintenanceInterval so only immediate compaction fires
        using var cache = _CreateCache(
            new InMemoryCacheOptions
            {
                MaxItems = 2,
                CapacityPolicy = InMemoryCacheCapacityPolicy.EvictLru,
                MaintenanceInterval = TimeSpan.FromHours(1),
            }
        );

        await cache.IncrementAsync("k1", 1L, _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.IncrementAsync("k2", 1L, _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        // when — numeric and set writes push count past MaxItems without waiting for MaintenanceInterval
        await cache.IncrementAsync("k3", 1L, _DefaultExpiration, AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().BeLessThanOrEqualTo(2);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.SetAddAsync("k4", ["m1"], _DefaultExpiration, AbortToken);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().BeLessThanOrEqualTo(2);

        // and — TryReplaceAsync / TryReplaceIfEqualAsync growing past MaxMemorySize compact immediately too
        using var memCache = _CreateCache(
            new InMemoryCacheOptions
            {
                MaxMemorySize = 100,
                CapacityPolicy = InMemoryCacheCapacityPolicy.EvictLru,
                MaintenanceInterval = TimeSpan.FromHours(1),
                SizeCalculator = static v => v is string s ? s.Length : 10,
            }
        );
        await memCache.UpsertAsync("a", new string('x', 40), _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await memCache.UpsertAsync("b", new string('x', 40), _DefaultExpiration, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));

        await memCache.TryReplaceAsync("b", new string('y', 80), _DefaultExpiration, AbortToken);
        memCache.CurrentMemorySize.Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    public async Task should_replace_null_or_non_numeric_value_on_set_if_higher_and_set_if_lower()
    {
        // given — keys holding cached null and non-numeric strings
        using var cache = _CreateCache();
        await cache.UpsertAsync<string>("null-high-long", null, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("text-high-double", "abc", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync<string>("null-low-long", null, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("text-low-double", "abc", _DefaultExpiration, AbortToken);

        // when / then — SetIfHigher/SetIfLower treat unconvertible/null entries as absent (store and return input)
        (await cache.SetIfHigherAsync("null-high-long", 5L, _DefaultExpiration, AbortToken)).Should().Be(5L);
        (await cache.GetAsync<long>("null-high-long", AbortToken)).Value.Should().Be(5L);

        (await cache.SetIfHigherAsync("text-high-double", 5.5, _DefaultExpiration, AbortToken)).Should().Be(5.5);
        (await cache.GetAsync<double>("text-high-double", AbortToken)).Value.Should().Be(5.5);

        (await cache.SetIfLowerAsync("null-low-long", 7L, _DefaultExpiration, AbortToken)).Should().Be(7L);
        (await cache.GetAsync<long>("null-low-long", AbortToken)).Value.Should().Be(7L);

        (await cache.SetIfLowerAsync("text-low-double", 7.5, _DefaultExpiration, AbortToken)).Should().Be(7.5);
        (await cache.GetAsync<double>("text-low-double", AbortToken)).Value.Should().Be(7.5);
    }

    [Fact]
    public async Task should_not_count_or_emit_remove_for_expired_entries_in_remove_operations()
    {
        // given — expired entries not yet swept by maintenance
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.FromHours(1) });
        await cache.UpsertAsync("p:1", "a", TimeSpan.FromSeconds(5), AbortToken);
        await cache.UpsertAsync("p:2", "b", TimeSpan.FromSeconds(5), AbortToken);
        await cache.UpsertAsync("single", "c", TimeSpan.FromSeconds(5), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(10));

        var removeEventCount = 0;
        var removedEvictionCount = 0;
        using var removeSub = cache.Events.Remove.AddHandler(_ => Interlocked.Increment(ref removeEventCount));
        using var evictSub = cache.Events.Eviction.AddHandler(args =>
        {
            if (args.Reason == CacheEvictionReason.Removed)
            {
                Interlocked.Increment(ref removedEvictionCount);
            }
        });

        // when
        var removedAll = await cache.RemoveAllAsync(["p:1"], AbortToken);
        var removedPrefix = await cache.RemoveByPrefixAsync("p:", AbortToken);
        var removedSingle = await cache.RemoveAsync("single", AbortToken);
        await ((CacheEventsHub)cache.Events).DrainAsync(AbortToken);

        // then — expired entries are never counted or reported as Removed
        removedAll.Should().Be(0);
        removedPrefix.Should().Be(0);
        removedSingle.Should().BeFalse();
        Volatile.Read(ref removeEventCount).Should().Be(0);
        Volatile.Read(ref removedEvictionCount).Should().Be(0);
    }

    [Fact]
    public async Task should_return_false_instead_of_throwing_on_cas_with_cached_null_or_mismatched_type()
    {
        // given — keys storing null and a non-numeric string
        using var cache = _CreateCache(new InMemoryCacheOptions { ShouldThrowOnSerializationError = false });
        await cache.UpsertAsync<string>("null-key", null, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("string-key", "abc", _DefaultExpiration, AbortToken);

        // when / then — TryReplaceIfEqualAsync and RemoveIfEqualAsync return false instead of throwing
        (await cache.TryReplaceIfEqualAsync<int>("null-key", 0, 1, _DefaultExpiration, AbortToken)).Should().BeFalse();
        (await cache.TryReplaceIfEqualAsync<int>("string-key", 0, 1, _DefaultExpiration, AbortToken))
            .Should()
            .BeFalse();
        (await cache.RemoveIfEqualAsync<int>("null-key", 0, AbortToken)).Should().BeFalse();
        (await cache.RemoveIfEqualAsync<int>("string-key", 0, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_throw_ode_or_fault_maintenance_when_disposed_concurrently_with_writes_and_compaction()
    {
        // given — race Dispose() against concurrent writes that trigger compaction and maintenance scheduling.
        // Without a cached _disposedToken, reads of _disposedCts.Token in _ScheduleMaintenance / _CompactAsync
        // throw ObjectDisposedException after the write already passed _ThrowIfDisposed().
        for (var i = 0; i < 200; i++)
        {
            var time = new FakeTimeProvider();
            var cache = new InMemoryCache(
                time,
                new InMemoryCacheOptions
                {
                    MaxItems = 1,
                    MaintenanceInterval = TimeSpan.FromTicks(1),
                    CapacityPolicy = InMemoryCacheCapacityPolicy.EvictLru,
                }
            );
            await cache.UpsertAsync("k1", "v1", _DefaultExpiration, AbortToken);
            time.Advance(TimeSpan.FromMilliseconds(1));

            using var gate = new ManualResetEventSlim(false);
            var writer = Task.Run(
                async () =>
                {
                    gate.Wait(AbortToken);
                    try
                    {
                        await cache.UpsertAsync("k2", "v2", _DefaultExpiration, AbortToken);
                    }
                    catch (ObjectDisposedException ex)
                        when (ex.ObjectName?.Contains(nameof(InMemoryCache), StringComparison.Ordinal) == true)
                    {
                        // Expected when Dispose() ran before _ThrowIfDisposed() at entry; a disposed
                        // CancellationTokenSource ("CancellationTokenSource") leaking from internal scheduling is a bug.
                    }
                },
                AbortToken
            );

            var seeder = Task.Run(
                () =>
                {
                    gate.Wait(AbortToken);
                    cache.SeedTagMarker("tag", time.GetUtcNow());
                },
                AbortToken
            );

            var disposer = Task.Run(
                () =>
                {
                    gate.Wait(AbortToken);
                    cache.Dispose();
                },
                AbortToken
            );

            gate.Set();
            await Task.WhenAll(writer, seeder, disposer);
        }
    }

    #endregion

    private sealed class MutableSetMember
    {
        public int Value { get; set; }

        public override bool Equals(object? obj) => obj is MutableSetMember other && Value == other.Value;

        public override int GetHashCode() => Value.GetHashCode();
    }

    private sealed class TestClass
    {
        public int Value { get; set; }
    }
}
