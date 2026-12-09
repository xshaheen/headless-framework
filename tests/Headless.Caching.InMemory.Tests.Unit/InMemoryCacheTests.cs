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
#pragma warning disable REFL009 // Reflection targets runtime KeyValuePair entries from ConcurrentDictionary.
            var itemKey = (string)type.GetProperty("Key")!.GetValue(item)!;
#pragma warning restore REFL009

            if (string.Equals(itemKey, key, StringComparison.Ordinal))
            {
#pragma warning disable REFL009 // Reflection targets runtime KeyValuePair entries from ConcurrentDictionary.
                var entry = type.GetProperty("Value")!.GetValue(item)!;
#pragma warning restore REFL009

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
#pragma warning disable REFL009 // ConcurrentDictionary indexer is reached through runtime reflection.
        memory.GetType().GetProperty("Item")!.SetValue(memory, entry, [key]);
#pragma warning restore REFL009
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
#pragma warning disable REFL009 // The backing state type is private.
        return state.GetType().GetProperty("Entries")!.GetValue(state)!;
#pragma warning restore REFL009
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
    public async Task should_upsert_new_and_overwrite_existing_value()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var initialValue = Faker.Random.Int();
        var newValue = Faker.Random.Int();

        // when / then - insert new
        (await cache.UpsertAsync(key, initialValue, _DefaultExpiration, AbortToken))
            .Should()
            .BeTrue();
        var first = await cache.GetAsync<int>(key, AbortToken);
        first.HasValue.Should().BeTrue();
        first.Value.Should().Be(initialValue);

        // when / then - overwrite existing
        (await cache.UpsertAsync(key, newValue, _DefaultExpiration, AbortToken))
            .Should()
            .BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).Value.Should().Be(newValue);
    }

    [Fact]
    public async Task should_upsert_null_value_when_value_is_null()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        var result = await cache.UpsertAsync<string>(key, null, _DefaultExpiration, AbortToken);

        // then
        result.Should().BeTrue();
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().BeNull();
    }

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

    [Fact]
    public async Task should_store_without_expiration_when_expiration_is_null()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        await cache.UpsertAsync(key, 42, null, AbortToken);
        _timeProvider.Advance(TimeSpan.FromDays(365));

        // then
        var cached = await cache.GetAsync<int>(key, AbortToken);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be(42);
    }

    #endregion

    #region CacheEntry Envelope

    [Fact]
    public async Task should_store_logical_and_physical_expiration_for_factory_entry()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var duration = TimeSpan.FromMinutes(10);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // when
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), duration, AbortToken);

        // then
        _AssertEnvelopeParity(cache, key, now.Add(duration));
    }

    [Fact]
    public async Task should_store_sliding_expiration_for_factory_entry()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(2),
        };

        // when
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        // then
        var envelope = _GetEntryEnvelope(cache, key);
        envelope.LogicalExpiresAt.Should().Be(now.Add(options.SlidingExpiration.Value));
        envelope.PhysicalExpiresAt.Should().Be(now.Add(options.Duration));
        envelope.SlidingExpiration.Should().Be(options.SlidingExpiration);
    }

    [Fact]
    public async Task should_rearm_sliding_entry_on_value_read_without_moving_physical_cap()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(2),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        var before = _GetEntryEnvelope(cache, key);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1300));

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
    public async Task should_keep_sliding_entry_for_window_minus_tolerance_after_an_early_read()
    {
        // given - a 10s window (1s tolerance cap), read 3s in: a half-window rule would leave only 7s after this read
        using var cache = _CreateCache();
        var key = _RandomKey();
        var sliding = TimeSpan.FromSeconds(10);
        var options = new CacheEntryOptions { Duration = _DefaultExpiration, SlidingExpiration = sliding };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("value");

        // when - the entry idles for the window minus the tolerance
        _timeProvider.Advance(sliding - TimeSpan.FromSeconds(1));
        var idleRead = await cache.GetAsync<string>(key, AbortToken);

        // then
        idleRead.Value.Should().Be("value");
    }

    [Fact]
    public async Task should_not_rearm_sliding_entry_on_metadata_read()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(2),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        var before = _GetEntryEnvelope(cache, key);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1300));

        // when
        var exists = await cache.ExistsAsync(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        // then
        var after = _GetEntryEnvelope(cache, key);
        exists.Should().BeTrue();
        expiration.Should().BeCloseTo(TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(1));
        after.LogicalExpiresAt.Should().Be(before.LogicalExpiresAt);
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
        (await cache.GetCountAsync(cancellationToken: AbortToken))
            .Should()
            .Be(0);
    }

    [Fact]
    public async Task should_store_logical_physical_and_empty_reserved_envelope_slots_for_upsert_entry()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // when
        await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);

        // then
        _AssertEnvelopeParity(cache, key, now.Add(_DefaultExpiration));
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
    public async Task should_upsert_all_values_when_dictionary_has_items()
    {
        // given
        using var cache = _CreateCache();
        var values = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [_RandomKey()] = 1,
            [_RandomKey()] = 2,
            [_RandomKey()] = 3,
        };

        // when
        var result = await cache.UpsertAllAsync(values, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(3);
        foreach (var (k, v) in values)
        {
            (await cache.GetAsync<int>(k, AbortToken)).Value.Should().Be(v);
        }
    }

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
    public async Task should_insert_only_when_key_does_not_exist()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when / then - inserts missing key
        (await cache.TryInsertAsync(key, 42, _DefaultExpiration, AbortToken))
            .Should()
            .BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);

        // when / then - refuses duplicate insert and preserves original value
        (await cache.TryInsertAsync(key, 99, _DefaultExpiration, AbortToken))
            .Should()
            .BeFalse();
        (await cache.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
    }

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

    [Theory]
    [InlineData(null, 5L, 5L)]
    [InlineData(10L, 5L, 15L)]
    [InlineData(10L, -3L, 7L)]
    public async Task should_increment_long(long? initial, long delta, long expected)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (initial.HasValue)
        {
            await cache.IncrementAsync(key, initial.Value, _DefaultExpiration, AbortToken);
        }

        // when
        var result = await cache.IncrementAsync(key, delta, _DefaultExpiration, AbortToken);

        // then
        result.Should().Be(expected);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(expected);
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
    public async Task should_roundtrip_string_set_through_get_set()
    {
        // Regression: SetAddAsync<string> previously stored Dictionary<object, DateTime?>
        // while GetSetAsync<string> read Dictionary<string, DateTime?>, causing InvalidCastException.
        using var cache = _CreateCache();
        var key = _RandomKey();

        // when
        await cache.SetAddAsync(key, new[] { "a", "b" }, expiration: null, AbortToken);
        var result = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(["a", "b"]);
    }

    [Fact]
    public async Task should_merge_strings_into_existing_set()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { "a", "b" }, _DefaultExpiration, AbortToken);

        // when
        await cache.SetAddAsync(key, new[] { "c", "d" }, _DefaultExpiration, AbortToken);
        var result = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(["a", "b", "c", "d"]);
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
    public async Task should_get_all_set_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { 1, 2, 3 }, _DefaultExpiration, AbortToken);

        // when - SetAddAsync with non-string stores as IDictionary<object, DateTime?>
        var result = await cache.GetSetAsync<object>(key, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo([1, 2, 3]);
    }

    [Fact]
    public async Task should_read_one_default_page_when_get_set_names_no_page()
    {
        // given - a set larger than the default page size of 100
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, Enumerable.Range(0, 150).ToArray(), _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetSetAsync<object>(key, cancellationToken: AbortToken);

        // then - the default call is bounded by the page size, never the whole set
        result.HasValue.Should().BeTrue();
        result.Value.Should().HaveCount(100);
    }

    [Fact]
    public async Task should_return_no_value_when_set_does_not_exist()
    {
        // given
        using var cache = _CreateCache();

        // when
        var result = await cache.GetSetAsync<object>(_RandomKey(), cancellationToken: AbortToken);

        // then - an absent key returns CacheValue<T>.NoValue (Value is null, not an empty collection)
        result.HasValue.Should().BeFalse();
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_page_set_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { 1, 2, 3, 4, 5 }, _DefaultExpiration, AbortToken);

        // when - SetAddAsync with non-string stores as IDictionary<object, DateTime?>
        var result = await cache.GetSetAsync<object>(key, pageIndex: 1, pageSize: 2, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_return_no_value_when_page_is_past_live_members()
    {
        // #584: a page past the last live member is a miss (NoValue), even though the set still has live members.
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { 1, 2, 3 }, _DefaultExpiration, AbortToken);

        // when - page 1 is full (3 members at pageSize 3); page 2 runs past the last live member
        var firstPage = await cache.GetSetAsync<object>(key, pageIndex: 1, pageSize: 3, cancellationToken: AbortToken);
        var pastPage = await cache.GetSetAsync<object>(key, pageIndex: 2, pageSize: 3, cancellationToken: AbortToken);

        // then - HasValue reflects the requested page's members, not key existence
        firstPage.HasValue.Should().BeTrue();
        firstPage.Value.Should().HaveCount(3);
        pastPage.HasValue.Should().BeFalse();
        pastPage.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_return_no_value_when_all_set_members_are_expired()
    {
        // A set whose members have all passed their individual expiry reads as NoValue (not a non-null empty list).
        using var cache = _CreateCache();
        var key = _RandomKey();
        var expiration = TimeSpan.FromMilliseconds(250);
        await cache.SetAddAsync(key, new[] { 1, 2 }, expiration, AbortToken);

        // when
        _timeProvider.Advance(expiration + TimeSpan.FromMilliseconds(50));
        var unpaged = await cache.GetSetAsync<object>(key, cancellationToken: AbortToken);
        var paged = await cache.GetSetAsync<object>(key, pageIndex: 1, pageSize: 10, cancellationToken: AbortToken);

        // then
        unpaged.HasValue.Should().BeFalse();
        unpaged.Value.Should().BeNull();
        paged.HasValue.Should().BeFalse();
        paged.Value.Should().BeNull();
    }

    [Fact]
    public async Task should_page_object_set_items_after_filtering_expired_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { 1, 2 }, TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await cache.SetAddAsync(key, new[] { 3, 4, 5 }, _DefaultExpiration, AbortToken);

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
        await cache.SetAddAsync(key, new[] { 1, 2, 3 }, _DefaultExpiration, AbortToken);

        // when
        var result = await cache.SetRemoveAsync(key, new[] { 2 }, null, AbortToken);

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
        // Regression: non-string T must still use the object-keyed branch end-to-end.
        using var cache = _CreateCache();
        var key = _RandomKey();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        // when
        await cache.SetAddAsync(key, ids, _DefaultExpiration, AbortToken);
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
        (await cache.SetRemoveAsync(_RandomKey(), new[] { 1 }, null, AbortToken))
            .Should()
            .Be(0);
        (await cache.SetRemoveAsync(_RandomKey(), new[] { "missing" }, null, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_page_string_set_items_after_filtering_expired_items()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.SetAddAsync(key, new[] { "expired-a", "expired-b" }, TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await cache.SetAddAsync(key, new[] { "live-a", "live-b", "live-c" }, _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetSetAsync<string>(key, pageIndex: 2, pageSize: 2, cancellationToken: AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(["live-c"]);
    }

    #endregion

    #region GetAllAsync and GetByPrefixAsync

    [Fact]
    public async Task should_get_all_cached_values_and_no_value_for_missing_keys()
    {
        // given
        using var cache = _CreateCache();
        var key1 = _RandomKey();
        var key2 = _RandomKey();
        var missingKey = _RandomKey();
        await cache.UpsertAsync(key1, "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync(key2, "value2", _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetAllAsync<string>([key1, key2, missingKey], AbortToken);

        // then
        result.Should().HaveCount(3);
        result[key1].HasValue.Should().BeTrue();
        result[key1].Value.Should().Be("value1");
        result[key2].Value.Should().Be("value2");
        result[missingKey].HasValue.Should().BeFalse();
    }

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

    #endregion

    #region ExistsAsync, GetCountAsync, GetExpirationAsync, and RemoveAsync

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
        (await cache.ExistsAsync(key, AbortToken))
            .Should()
            .Be(expected);
    }

    [Fact]
    public async Task should_return_total_count()
    {
        // given
        using var cache = _CreateCache();
        await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);
        await cache.UpsertAsync("key2", "value2", _DefaultExpiration, AbortToken);

        // when / then
        (await cache.GetCountAsync(cancellationToken: AbortToken))
            .Should()
            .Be(2);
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
        (await cache.GetCountAsync($"{prefix}:", AbortToken))
            .Should()
            .Be(2);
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
        (await cache.GetCountAsync(cancellationToken: AbortToken))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_return_expiration_time()
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();
        await cache.UpsertAsync(key, "value", _DefaultExpiration, AbortToken);

        // when
        var result = await cache.GetExpirationAsync(key, AbortToken);

        // then
        result.Should().NotBeNull();
        result!.Value.Should().BeCloseTo(_DefaultExpiration, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_null_expiration_when_missing_or_eternal(bool upsertWithoutExpiration)
    {
        // given
        using var cache = _CreateCache();
        var key = _RandomKey();

        if (upsertWithoutExpiration)
        {
            await cache.UpsertAsync(key, "value", expiration: null, AbortToken);
        }

        // when / then
        (await cache.GetExpirationAsync(key, AbortToken))
            .Should()
            .BeNull();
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
    public async Task should_restart_long_increment_from_scratch_when_resident_entry_is_expired()
    {
        // given — a rate-limit counter that outlived its window but has not been reaped
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        _PlantExpiredEntry(cache, key, 100L);

        // when
        var result = await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(1), AbortToken);

        // then — the window resets instead of resuming from the stale 100
        result.Should().Be(1L);
        var cached = await cache.GetAsync<long>(key, AbortToken);
        cached.Value.Should().Be(1L);
    }

    [Fact]
    public async Task should_restart_double_increment_from_scratch_when_resident_entry_is_expired()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        _PlantExpiredEntry(cache, key, 100.5);

        // when
        var result = await cache.IncrementAsync(key, 1.5, TimeSpan.FromMinutes(1), AbortToken);

        // then
        result.Should().Be(1.5);
        var cached = await cache.GetAsync<double>(key, AbortToken);
        cached.Value.Should().Be(1.5);
    }

    [Fact]
    public async Task should_ignore_expired_baseline_in_set_if_higher()
    {
        // given — a stale baseline that would otherwise reject every lower value forever
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        _PlantExpiredEntry(cache, key, 100L);

        // when
        var result = await cache.SetIfHigherAsync(key, 5L, TimeSpan.FromMinutes(1), AbortToken);

        // then — treated as absent, so the value is stored and returned like a first write
        result.Should().Be(5L);
        var cached = await cache.GetAsync<long>(key, AbortToken);
        cached.Value.Should().Be(5L);
    }

    [Fact]
    public async Task should_ignore_expired_baseline_in_set_if_lower()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        _PlantExpiredEntry(cache, key, 1L);

        // when
        var result = await cache.SetIfLowerAsync(key, 50L, TimeSpan.FromMinutes(1), AbortToken);

        // then
        result.Should().Be(50L);
        var cached = await cache.GetAsync<long>(key, AbortToken);
        cached.Value.Should().Be(50L);
    }

    [Fact]
    public async Task should_not_remove_if_equal_when_resident_entry_is_expired()
    {
        // given — the stale value still matches what the caller expects
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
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
        var key = Faker.Random.AlphaNumeric(10);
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
        var key = Faker.Random.AlphaNumeric(10);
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

    #region FlushAsync

    [Fact]
    public async Task should_remove_all_keys_on_flush()
    {
        // given
        using var cache = _CreateCache();
        await cache.UpsertAsync("key1", "value1", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("key2", "value2", TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.FlushAsync(AbortToken);

        // then
        var count = await cache.GetCountAsync(cancellationToken: AbortToken);
        count.Should().Be(0);
    }

    [Fact]
    public async Task should_clear_fail_safe_stale_reserve_on_flush()
    {
        // FusionCache parity (CanClearWithFailSafeAsync): flush must wipe the physical fail-safe
        // reserve, not just logically-live entries. A fail-safe entry keeps a physical reserve
        // beyond logical expiry; after flush that reserve must be gone, so a fail-safe read whose
        // factory throws gets nothing instead of serving the stale value.
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // entry already past logical expiry but still within the physical fail-safe reserve
        await ((IFactoryCacheStore)cache).SetEntryAsync(
            key,
            new CacheStoreEntryWrite<int>
            {
                Value = 1,
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(-1),
                PhysicalExpiresAt = now.AddMinutes(10),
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

        // sanity: the stale reserve serves the old value before the flush
        var beforeFlush = await cache.GetOrAddAsync<int>(
            key,
            _ => throw new InvalidOperationException("factory failed"),
            failSafeOptions,
            AbortToken
        );
        beforeFlush.IsStale.Should().BeTrue();
        beforeFlush.Value.Should().Be(1);

        // re-seed the stale reserve (the read above may have refreshed logical expiry)
        await ((IFactoryCacheStore)cache).SetEntryAsync(
            key,
            new CacheStoreEntryWrite<int>
            {
                Value = 1,
                IsNull = false,
                LogicalExpiresAt = now.AddMinutes(-1),
                PhysicalExpiresAt = now.AddMinutes(10),
            },
            AbortToken
        );

        // when
        await cache.FlushAsync(AbortToken);

        // then — reserve is gone: no entry, and a throwing fail-safe factory cannot serve the old value
        (await cache.ExistsAsync(key, AbortToken))
            .Should()
            .BeFalse();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);

        var afterFlush = await cache.GetOrAddAsync(key, _ => ValueTask.FromResult(2), failSafeOptions, AbortToken);
        afterFlush.IsStale.Should().BeFalse("flush wiped the stale reserve, so the factory runs fresh");
        afterFlush.Value.Should().Be(2);
    }

    [Fact]
    public async Task should_not_write_cache_when_reading_a_missing_key()
    {
        // FusionCache parity (GetOrDefaultDoesNotSetAsync): a plain read never writes the cache.
        // Reading a missing key must not materialize an entry.
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var result = await cache.GetAsync<int>(key, AbortToken);

        // then
        result.HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    #endregion

    #region Expiration Behavior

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

    [Fact]
    public async Task should_evict_lru_item_when_max_items_exceeded()
    {
        // given
        using var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = 3 });
        await _SeedSequentialKeysAsync(cache, 3);

        // when - add 4th item
        await cache.UpsertAsync("key4", "value4", _DefaultExpiration, AbortToken);

        // then - key1 (oldest) should be evicted
        (await cache.GetCountAsync(cancellationToken: AbortToken))
            .Should()
            .BeLessThanOrEqualTo(3);
    }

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
        (await cache.ExistsAsync("key1", AbortToken))
            .Should()
            .BeTrue();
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
        (await cache.GetCountAsync(cancellationToken: AbortToken))
            .Should()
            .Be(maxItems);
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
        (await cache.GetAsync<TestClass>(key, AbortToken))
            .Value!.Value.Should()
            .Be(expectedCachedValue);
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
    public async Task should_convert_boxed_simple_values_of_various_types_on_read()
    {
        // Covers long/bool/string in addition to the int case above.
        // given
        using var cache = _CreateCache();
        var longKey = Faker.Random.AlphaNumeric(10);
        var boolKey = Faker.Random.AlphaNumeric(10);
        var stringKey = Faker.Random.AlphaNumeric(10);

        // when
        await cache.UpsertAsync<object>(longKey, 9_000_000_000L, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync<object>(boolKey, true, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync<object>(stringKey, "boxed-string", TimeSpan.FromMinutes(5), AbortToken);

        // then
        (await cache.GetAsync<long>(longKey, AbortToken))
            .Value.Should()
            .Be(9_000_000_000L);
        (await cache.GetAsync<bool>(boolKey, AbortToken)).Value.Should().BeTrue();
        (await cache.GetAsync<string>(stringKey, AbortToken)).Value.Should().Be("boxed-string");
    }

    [Fact]
    public async Task should_convert_boxed_complex_value_to_concrete_type_on_read()
    {
        // FusionCache parity (HandlesFlexibleComplexTypeConversionsAsync): a complex object written
        // boxed as object reads back as its concrete type with fields intact. Distinct from the typed
        // should_cache_complex_objects — this exercises the boxed-object -> concrete path.
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        object boxed = new TestClass { Value = 1234 };

        // when
        await cache.UpsertAsync(key, boxed, TimeSpan.FromMinutes(5), AbortToken);
        var result = await cache.GetAsync<TestClass>(key, AbortToken);

        // then
        result.HasValue.Should().BeTrue();
        result.Value!.Value.Should().Be(1234);
    }

    [Fact]
    public async Task should_cache_complex_objects_collections_and_dictionaries()
    {
        // given
        using var cache = _CreateCache();
        var objKey = _RandomKey();
        var listKey = _RandomKey();
        var dictKey = _RandomKey();

        // when
        await cache.UpsertAsync(objKey, new TestClass { Value = 42 }, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync(listKey, new List<int> { 1, 2, 3 }, _DefaultExpiration, AbortToken);
        await cache.UpsertAsync(
            dictKey,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 },
            _DefaultExpiration,
            AbortToken
        );

        // then
        var obj = await cache.GetAsync<TestClass>(objKey, AbortToken);
        obj.HasValue.Should().BeTrue();
        obj.Value!.Value.Should().Be(42);

        var list = await cache.GetAsync<List<int>>(listKey, AbortToken);
        list.HasValue.Should().BeTrue();
        list.Value.Should().BeEquivalentTo([1, 2, 3]);

        var dict = await cache.GetAsync<Dictionary<string, int>>(dictKey, AbortToken);
        dict.HasValue.Should().BeTrue();
        dict.Value.Should()
            .BeEquivalentTo(new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 });
    }

    #endregion

    #region Dispose

    [Fact]
    public async Task should_clear_cache_and_be_idempotent_on_dispose()
    {
        // given
        var cache = _CreateCache();
        await cache.UpsertAsync("key", "value", _DefaultExpiration, AbortToken);

        // when & then - disposing clears and repeated dispose does not throw
        cache.Dispose();
        cache.Dispose();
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

    [Fact]
    public async Task should_evict_when_max_memory_exceeded()
    {
        // given - only allows ~2 entries of 100 bytes each
        using var cache = _CreateSizedCache(maxMemorySize: 250);

        // when
        await _SeedSequentialKeysAsync(cache, 3);

        // then
        cache.CurrentMemorySize.Should().BeLessThanOrEqualTo(250);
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
    public async Task should_track_memory_on_increment()
    {
        // given
        using var cache = _CreateSizedCache(entrySize: 8);

        // when
        await cache.IncrementAsync("counter", 1L, _DefaultExpiration, AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(8);
    }

    [Fact]
    public async Task should_track_memory_on_set_add()
    {
        // given
        using var cache = _CreateSizedCache(entrySize: 50);

        // when
        await cache.SetAddAsync("set1", new[] { 1, 2, 3 }, _DefaultExpiration, AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(50);
    }

    [Fact]
    public async Task should_reset_memory_on_dispose()
    {
        // given
        var cache = _CreateSizedCache();
        await cache.UpsertAsync("key1", "value1", _DefaultExpiration, AbortToken);

        // when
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

    [Fact]
    public async Task should_return_no_value_on_get_when_serialization_error_and_throw_disabled()
    {
        // given
        var options = new InMemoryCacheOptions
        {
            CloneValues = false, // Don't clone on store
            ShouldThrowOnSerializationError = false,
        };
        using var cache = _CreateCache(options);

        // Store a value that will fail serialization on get
        await cache.UpsertAsync("key1", 42, TimeSpan.FromMinutes(5), AbortToken);

        // when - try to get as wrong type (which may cause serialization issues)
        var result = await cache.GetAsync<TestClass>("key1", AbortToken);

        // then - should return NoValue instead of throwing
        result.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_on_invalid_type_conversion_when_throw_enabled()
    {
        // given
        var options = new InMemoryCacheOptions { CloneValues = false, ShouldThrowOnSerializationError = true };
        using var cache = _CreateCache(options);
        await cache.UpsertAsync("key1", 42, TimeSpan.FromMinutes(5), AbortToken);

        // when - try to get as wrong type
        var act = async () => await cache.GetAsync<TestClass>("key1", AbortToken);

        // then - should throw
        await act.Should().ThrowAsync<Exception>();
    }

    #endregion

    #region Case Sensitivity

    [Fact]
    public async Task should_treat_keys_as_case_sensitive()
    {
        // given
        using var cache = _CreateCache();

        // when
        await cache.UpsertAsync("test", "lowercase", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("Test", "capitalized", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync("TEST", "uppercase", TimeSpan.FromMinutes(5), AbortToken);

        // then
        (await cache.GetAsync<string>("test", AbortToken))
            .Value.Should()
            .Be("lowercase");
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

    #endregion

    #region Concurrent Operations

    [Fact]
    public async Task should_handle_concurrent_add_only_one_succeeds()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var successCount = 0;

        // when
        var tasks = Enumerable
            .Range(0, 10)
            .Select(async i =>
            {
                if (await cache.TryInsertAsync(key, i, TimeSpan.FromMinutes(5), AbortToken))
                {
                    Interlocked.Increment(ref successCount);
                }
            });

        await Task.WhenAll(tasks);

        // then
        successCount.Should().Be(1);
    }

    #endregion

    private sealed class TestClass
    {
        public int Value { get; set; }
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
}
