// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections.Concurrent;
using Headless.Caching;
using Headless.Testing.Tests;

namespace Tests;

public abstract class CacheConformanceTestsBase : TestBase
{
    private static readonly CacheEntry<int, CacheConformanceObject> _Orders = new("typed:orders");
    private static readonly CacheEntry<CacheConformanceObject> _Latest = new("typed-latest");

    protected abstract ICache CreateCache(string keyPrefix);

    protected virtual ValueTask ResetAsync()
    {
        return ValueTask.CompletedTask;
    }

    protected virtual ValueTask AdvancePastExpirationAsync(TimeSpan expiration)
    {
        return ValueTask.CompletedTask;
    }

    protected virtual ValueTask AdvanceAsync(TimeSpan duration)
    {
        return AdvancePastExpirationAsync(duration);
    }

    /// <summary>
    /// Returns a task that completes once the cache has armed its next timer whose due time is <paramref name="dueTime"/>,
    /// so advancing time past it fires that timer. The default completes at once, which suits a provider on real
    /// time, where the timer runs whether or not the test waits for it. A fake-clock provider must override this
    /// (usually through <see cref="TimerSignalingFakeTimeProvider"/>): advancing a fake clock before the cache arms its
    /// timeout timer leaves that timer unfired and the call pending.
    /// </summary>
    protected virtual Task WatchForTimer(TimeSpan dueTime)
    {
        return Task.CompletedTask;
    }

    #region Typed keys

    [Fact]
    public virtual async Task should_reach_the_same_entry_by_its_typed_key_and_its_string()
    {
        // given
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var duration = TimeSpan.FromMinutes(5);
        var first = new CacheConformanceObject(Guid.NewGuid(), "first");
        var second = new CacheConformanceObject(Guid.NewGuid(), "second");

        // when
        var added = await cache.GetOrAddAsync(
            _Orders,
            7,
            _ => new ValueTask<CacheConformanceObject?>(first),
            new CacheEntryOptions { Duration = duration },
            AbortToken
        );
        await cache.UpsertAsync("typed-latest", second, duration, AbortToken);

        // then
        added.Value.Should().Be(first);
        (await cache.GetAsync<CacheConformanceObject>("typed:orders:7", AbortToken)).Value.Should().Be(first);
        (await cache.GetAsync(_Orders, 7, AbortToken)).Value.Should().Be(first);
        (await cache.GetAsync(_Latest, AbortToken)).Value.Should().Be(second);

        // and a set of keys comes back under the keys the caller gave
        await cache.UpsertAsync(_Orders, 8, second, duration, AbortToken);
        var found = await cache.GetAllAsync(_Orders, [7, 8], AbortToken);
        found[7].Value.Should().Be(first);
        found[8].Value.Should().Be(second);

        (await cache.RemoveAsync(_Orders, 7, AbortToken)).Should().BeTrue();
        (await cache.ExistsAsync("typed:orders:7", AbortToken)).Should().BeFalse();
        (await cache.ExistsAsync(_Orders, 8, AbortToken)).Should().BeTrue();
    }

    #endregion

    #region Events (cross-provider contract)

    [Fact]
    public virtual async Task should_raise_set_and_hit_events_on_contract_operations()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sets = new ConcurrentBag<CacheKeyEventArgs>();
        var hits = new ConcurrentBag<CacheHitEventArgs>();
        var setSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hitSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _1 = cache.Events.Set.AddHandler(e =>
        {
            sets.Add(e);

            if (string.Equals(e.Key, key, StringComparison.Ordinal))
            {
                setSeen.TrySetResult();
            }
        });
        using var _2 = cache.Events.Hit.AddHandler(e =>
        {
            hits.Add(e);

            if (string.Equals(e.Key, key, StringComparison.Ordinal))
            {
                hitSeen.TrySetResult();
            }
        });

        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);
        var read = await cache.GetAsync<string>(key, AbortToken);

        // Handlers dispatch through the bounded background FIFO, so wait for each handler to see its event.
        await Task.WhenAll(setSeen.Task, hitSeen.Task).Bounded();

        read.HasValue.Should().BeTrue();
        sets.Should().Contain(e => e.Key == key, "the contract UpsertAsync must raise a keyed Set event");
        hits.Should().Contain(e => e.Key == key, "the contract GetAsync hit must raise a keyed Hit event");
    }

    [Fact]
    public virtual async Task should_raise_remove_event_on_contract_remove()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var removes = new ConcurrentBag<CacheKeyEventArgs>();
        var removeSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = cache.Events.Remove.AddHandler(e =>
        {
            removes.Add(e);

            if (string.Equals(e.Key, key, StringComparison.Ordinal))
            {
                removeSeen.TrySetResult();
            }
        });

        await cache.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);
        var removed = await cache.RemoveAsync(key, AbortToken);

        await removeSeen.Task.Bounded();

        removed.Should().BeTrue();
        removes.Should().Contain(e => e.Key == key, "the contract RemoveAsync must raise a keyed Remove event");
    }

    [Fact]
    public virtual async Task should_expose_events_hub_through_wrappers()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));

        var typed = new Cache<string>(cache);
        var scoped = new ScopedCache<string>(cache, () => Faker.Random.AlphaNumeric(6));

        // Cache<T> is the same keyspace, so it forwards the inner hub identity unchanged.
        typed.Events.Should().BeSameAs(cache.Events);

        // ScopedCache<T> prefixes keys over a shared inner cache, so it must NOT forward the inner hub (would leak
        // cross-scope events with prefixed keys); it returns the shared allocation-free no-op hub instead.
        scoped.Events.Should().BeSameAs(CacheEvents.NoOp);
    }

    #endregion

    [Fact]
    public virtual async Task should_round_trip_object_and_string_values()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var objectKey = Faker.Random.AlphaNumeric(10);
        var stringKey = Faker.Random.AlphaNumeric(10);
        var value = new CacheConformanceObject(Faker.Random.Guid(), Faker.Name.FullName());
        var stringValue = Faker.Lorem.Sentence();

        await cache.UpsertAsync(objectKey, value, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync(stringKey, stringValue, TimeSpan.FromMinutes(5), AbortToken);

        var cachedObject = await cache.GetAsync<CacheConformanceObject>(objectKey, AbortToken);
        var cachedString = await cache.GetAsync<string>(stringKey, AbortToken);

        cachedObject.HasValue.Should().BeTrue();
        cachedObject.Value.Should().Be(value);
        cachedString.HasValue.Should().BeTrue();
        cachedString.Value.Should().Be(stringValue);
    }

    [Fact]
    public virtual async Task should_round_trip_null_and_null_sentinel_string()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var nullKey = Faker.Random.AlphaNumeric(10);
        var sentinelKey = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync<string?>(nullKey, null, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync(sentinelKey, "@@NULL", TimeSpan.FromMinutes(5), AbortToken);

        var nullValue = await cache.GetAsync<string>(nullKey, AbortToken);
        var sentinelValue = await cache.GetAsync<string>(sentinelKey, AbortToken);

        nullValue.HasValue.Should().BeTrue();
        nullValue.IsNull.Should().BeTrue();
        sentinelValue.HasValue.Should().BeTrue();
        sentinelValue.Value.Should().Be("@@NULL");
    }

    [Fact]
    public virtual async Task should_round_trip_empty_string_value()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync(key, "", TimeSpan.FromMinutes(5), AbortToken);

        var cached = await cache.GetAsync<string>(key, AbortToken);

        cached.HasValue.Should().BeTrue();
        cached.IsNull.Should().BeFalse();
        cached.Value.Should().Be("");
    }

    [Fact]
    public virtual async Task should_expire_values_after_duration()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMilliseconds(250);

        await cache.UpsertAsync(key, "value", expiration, AbortToken);

        var beforeExpiry = await cache.GetAsync<string>(key, AbortToken);
        await AdvancePastExpirationAsync(expiration);
        var afterExpiry = await cache.GetAsync<string>(key, AbortToken);

        beforeExpiry.HasValue.Should().BeTrue();
        afterExpiry.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_get_all_values_including_null_members()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var firstKey = Faker.Random.AlphaNumeric(10);
        var nullKey = Faker.Random.AlphaNumeric(10);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [firstKey] = "value", [nullKey] = null };

        var written = await cache.UpsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);
        var cached = await cache.GetAllAsync<string>(values.Keys, AbortToken);

        written.Should().Be(values.Count);
        cached[firstKey].Value.Should().Be("value");
        cached[nullKey].HasValue.Should().BeTrue();
        cached[nullKey].IsNull.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_increment_and_read_back_number()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        await cache.IncrementAsync(key, 2L, TimeSpan.FromMinutes(5), AbortToken);
        var result = await cache.IncrementAsync(key, 3L, TimeSpan.FromMinutes(5), AbortToken);
        var cached = await cache.GetAsync<long>(key, AbortToken);

        result.Should().Be(5);
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be(5);
    }

    // A cache that stores JSON reads the number's text back; one that keeps the object must agree with it.
    [Fact]
    public virtual async Task should_read_a_floating_point_number_as_the_decimal_its_text_spells()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var doubleKey = Faker.Random.AlphaNumeric(10);
        var floatKey = Faker.Random.AlphaNumeric(11);

        await cache.UpsertAsync(doubleKey, 0.1d, TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync(floatKey, 0.1f, TimeSpan.FromMinutes(5), AbortToken);

        (await cache.GetAsync<decimal>(doubleKey, AbortToken)).Value.Should().Be(0.1m);
        (await cache.GetAsync<decimal?>(doubleKey, AbortToken)).Value.Should().Be(0.1m);
        (await cache.GetAsync<decimal>(floatKey, AbortToken)).Value.Should().Be(0.1m);
    }

    [Fact]
    public virtual async Task should_keep_the_expiration_when_incrementing_without_one()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(5), AbortToken);
        var result = await cache.IncrementAsync(key, 1L, expiration: null, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        result.Should().Be(2);
        expiration.Should().NotBeNull("a null expiration leaves the counter's expiration as it was");
        expiration!
            .Value.Should()
            .BeGreaterThan(TimeSpan.FromMinutes(4))
            .And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public virtual async Task should_reject_an_empty_prefix_when_listing_by_prefix()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.UpsertEntryAsync(
            Faker.Random.AlphaNumeric(10),
            "value",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );
        await cache.RemoveByTagAsync(tag, AbortToken);

        var listKeys = async () => await cache.GetAllKeysByPrefixAsync("", AbortToken);
        var readValues = async () => await cache.GetByPrefixAsync<string>("", AbortToken);

        await listKeys.Should().ThrowAsync<ArgumentException>();
        await readValues.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public virtual async Task should_compare_and_swap_on_matching_values_only()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var replaceKey = Faker.Random.AlphaNumeric(10);
        var removeKey = Faker.Random.AlphaNumeric(10);

        await cache.UpsertAsync(replaceKey, "first", TimeSpan.FromMinutes(5), AbortToken);
        await cache.UpsertAsync(removeKey, "remove", TimeSpan.FromMinutes(5), AbortToken);

        var replaceMiss = await cache.TryReplaceIfEqualAsync(
            replaceKey,
            "wrong",
            "second",
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var replaceHit = await cache.TryReplaceIfEqualAsync(
            replaceKey,
            "first",
            "second",
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        var removeMiss = await cache.RemoveIfEqualAsync(removeKey, "wrong", AbortToken);
        var removeHit = await cache.RemoveIfEqualAsync(removeKey, "remove", AbortToken);

        var replaced = await cache.GetAsync<string>(replaceKey, AbortToken);
        var removed = await cache.GetAsync<string>(removeKey, AbortToken);

        replaceMiss.Should().BeFalse();
        replaceHit.Should().BeTrue();
        replaced.Value.Should().Be("second");
        removeMiss.Should().BeFalse();
        removeHit.Should().BeTrue();
        removed.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_insert_only_when_missing_and_replace_only_when_present()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var missingKey = Faker.Random.AlphaNumeric(10);

        var inserted = await cache.TryInsertAsync(key, "first", TimeSpan.FromMinutes(5), AbortToken);
        var duplicateInsert = await cache.TryInsertAsync(key, "second", TimeSpan.FromMinutes(5), AbortToken);
        var replaceMissing = await cache.TryReplaceAsync(missingKey, "missing", TimeSpan.FromMinutes(5), AbortToken);
        var replaceExisting = await cache.TryReplaceAsync(key, "second", TimeSpan.FromMinutes(5), AbortToken);
        var cached = await cache.GetAsync<string>(key, AbortToken);

        inserted.Should().BeTrue();
        duplicateInsert.Should().BeFalse();
        replaceMissing.Should().BeFalse();
        replaceExisting.Should().BeTrue();
        cached.Value.Should().Be("second");
    }

    [Fact]
    public virtual async Task should_try_insert_all_absent_mixed_and_existing_entries()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var k1 = Faker.Random.AlphaNumeric(10);
        var k2 = Faker.Random.AlphaNumeric(10);
        var k3 = Faker.Random.AlphaNumeric(10);

        // empty dictionary
        var emptyInserted = await cache.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal),
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        emptyInserted.Should().Be(0);

        // all absent
        var firstInserted = await cache.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [k1] = "v1", [k2] = "v2" },
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        firstInserted.Should().Be(2);

        // mixed existing + absent
        var mixedInserted = await cache.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [k1] = "overwrite", [k3] = "v3" },
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        mixedInserted.Should().Be(1);

        // all existing
        var noneInserted = await cache.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [k1] = "x1",
                [k2] = "x2",
                [k3] = "x3",
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );
        noneInserted.Should().Be(0);

        var values = await cache.GetAllAsync<string>([k1, k2, k3], AbortToken);
        values[k1].Value.Should().Be("v1");
        values[k2].Value.Should().Be("v2");
        values[k3].Value.Should().Be("v3");
    }

    [Fact]
    public virtual async Task should_validate_arguments_for_try_insert_all()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { [Faker.Random.AlphaNumeric(10)] = "v1" };

        var nullDict = async () => await cache.TryInsertAllAsync<string>(null!, TimeSpan.FromMinutes(5), AbortToken);
        var negativeExp = async () => await cache.TryInsertAllAsync(values, TimeSpan.FromSeconds(-1), AbortToken);
        var zeroExp = async () => await cache.TryInsertAllAsync(values, TimeSpan.Zero, AbortToken);

        await nullDict.Should().ThrowAsync<ArgumentNullException>();
        await negativeExp.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await zeroExp.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public virtual async Task should_try_insert_all_overwrite_logically_expired_entries_only()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var expiredKey = Faker.Random.AlphaNumeric(10);
        var liveKey = Faker.Random.AlphaNumeric(10);
        var options = _CreateFailSafeOptions();

        await cache.UpsertEntryAsync(expiredKey, "stale", options, AbortToken);
        await cache.UpsertAsync(liveKey, "live", TimeSpan.FromMinutes(5), AbortToken);
        await cache.ExpireAsync(expiredKey, AbortToken);

        var inserted = await cache.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [expiredKey] = "fresh", [liveKey] = "overwrite" },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        inserted.Should().Be(1);
        (await cache.GetAsync<string>(expiredKey, AbortToken)).Value.Should().Be("fresh");
        (await cache.GetAsync<string>(liveKey, AbortToken)).Value.Should().Be("live");
    }

    [Fact]
    public virtual async Task should_serve_stale_when_failsafe_factory_throws_within_window()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateFailSafeOptions();

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        var result = await cache.GetOrAddAsync<string>(
            key,
            _ => throw new InvalidOperationException("downstream unavailable"),
            options,
            AbortToken
        );

        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
        result.IsStale.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_propagate_factory_exception_after_failsafe_physical_window()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateFailSafeOptions();

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(options.FailSafeMaxDuration + TimeSpan.FromMilliseconds(50));

        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new InvalidOperationException("downstream unavailable"),
                options,
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public virtual async Task should_propagate_factory_exception_when_failsafe_cache_is_cold()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new InvalidOperationException("downstream unavailable"),
                _CreateFailSafeOptions(),
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public virtual async Task should_throttle_failsafe_factory_retries()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateFailSafeOptions(throttleDuration: TimeSpan.FromMilliseconds(250));
        var factoryCalls = 0;

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        var activated = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("downstream unavailable");
            },
            options,
            AbortToken
        );

        var throttled = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                return ValueTask.FromResult<string?>("new");
            },
            options,
            AbortToken
        );

        await AdvanceAsync(options.FailSafeThrottleDuration + TimeSpan.FromMilliseconds(50));
        var refreshed = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                return ValueTask.FromResult<string?>("new");
            },
            options,
            AbortToken
        );

        activated.IsStale.Should().BeTrue();
        throttled.Value.Should().Be("value");
        throttled.IsStale.Should().BeFalse();
        refreshed.Value.Should().Be("new");
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public virtual async Task should_not_serve_stale_when_failsafe_disabled_by_default()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var duration = TimeSpan.FromMilliseconds(100);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), duration, AbortToken);
        await AdvanceAsync(duration + TimeSpan.FromMilliseconds(50));

        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new InvalidOperationException("downstream unavailable"),
                duration,
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public virtual async Task should_not_serve_stale_when_caller_cancels()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateFailSafeOptions();
        using var cts = new CancellationTokenSource();

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));
        await cts.CancelAsync();

        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new OperationCanceledException(cts.Token),
                options,
                cts.Token
            );

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public virtual async Task should_return_stale_on_soft_timeout_and_refresh_in_background()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateTimeoutOptions();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("stale"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            factoryStarted.SetResult();
            return await factoryGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        using var backgroundRefreshed = _SubscribeBackgroundRefresh(cache);
        var timerArmed = WatchForTimer(options.FactorySoftTimeout);
        var timeoutTask = cache.GetOrAddAsync(key, factory, options, AbortToken).AsTask();
        await factoryStarted.Task.Bounded();
        await _TriggerTimeoutAsync(options.FactorySoftTimeout, timerArmed);

        var timedOut = await _CompletedWithinBoundAsync(timeoutTask);
        factoryGate.SetResult("fresh");

        // The coordinator raises the background-refresh event only after the detached factory's value is committed.
        await _AwaitRefreshAsync(backgroundRefreshed);
        var cached = await cache.GetAsync<string>(key, AbortToken);
        cached.Value.Should().Be("fresh");

        timedOut.Value.Should().Be("stale");
        timedOut.IsStale.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_throw_cache_factory_timeout_when_hard_timeout_fires_without_fallback()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateTimeoutOptions(isFailSafeEnabled: false);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            factoryStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return "fresh";
        }

        var timerArmed = WatchForTimer(options.FactoryHardTimeout);
        var timeoutTask = cache.GetOrAddAsync(key, factory, options, AbortToken).AsTask();
        await factoryStarted.Task.Bounded();
        await _TriggerTimeoutAsync(options.FactoryHardTimeout, timerArmed);
        var act = async () => await _CompletedWithinBoundAsync(timeoutTask);

        await act.Should().ThrowAsync<CacheFactoryTimeoutException>();
    }

    [Fact]
    public virtual async Task should_serve_stale_when_hard_timeout_fires_with_fallback()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateTimeoutOptions(factorySoftTimeout: Timeout.InfiniteTimeSpan);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("stale"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            factoryStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return "fresh";
        }

        var timerArmed = WatchForTimer(options.FactoryHardTimeout);
        var timeoutTask = cache.GetOrAddAsync(key, factory, options, AbortToken).AsTask();
        await factoryStarted.Task.Bounded();
        await _TriggerTimeoutAsync(options.FactoryHardTimeout, timerArmed);
        var result = await _CompletedWithinBoundAsync(timeoutTask);

        result.Value.Should().Be("stale");
        result.IsStale.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_return_stale_to_waiter_when_soft_timeout_elapses_acquiring_lock()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateTimeoutOptions();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFactoryCalls = 0;

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("stale"), options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        async ValueTask<string?> firstFactory(CancellationToken cancellationToken)
        {
            firstStarted.SetResult();
            return await firstGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        ValueTask<string?> secondFactory(CancellationToken _)
        {
            secondFactoryCalls++;
            return ValueTask.FromResult<string?>("second");
        }

        // The first call arms its own factory timer with the same due time just after its factory starts, on its own
        // thread. Wait for that timer before watching for the second caller's lock-wait timer, so the watch cannot
        // match the first call's timer instead.
        var firstTimerArmed = WatchForTimer(options.FactorySoftTimeout);
        var first = cache.GetOrAddAsync(key, firstFactory, options, AbortToken).AsTask();
        await firstStarted.Task.Bounded();
        await firstTimerArmed.WaitAsync(_TimeoutWaitBound, AbortToken);
        var timerArmed = WatchForTimer(options.FactorySoftTimeout);
        var second = cache.GetOrAddAsync(key, secondFactory, options, AbortToken).AsTask();
        await _TriggerTimeoutAsync(options.FactorySoftTimeout, timerArmed);
        var secondResult = await _CompletedWithinBoundAsync(second);
        firstGate.SetResult("fresh");
        await first;

        secondResult.Value.Should().Be("stale");
        secondResult.IsStale.Should().BeTrue();
        secondFactoryCalls.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_eager_refresh_before_expiration()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateEagerOptions();
        using var eagerRefreshed = _SubscribeEagerRefresh(cache);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v1"), options, AbortToken);
        // Past the eager point (50% of 400ms) but well before logical expiration.
        await AdvanceAsync(TimeSpan.FromMilliseconds(250));

        var hit = await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v2"), options, AbortToken);

        hit.Value.Should().Be("v1");
        hit.IsStale.Should().BeFalse();

        await _AwaitRefreshAsync(eagerRefreshed);
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v2");
    }

    [Fact]
    public virtual async Task should_not_stampede_eager_refresh_across_concurrent_readers()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateEagerOptions();
        var factoryCalls = 0;
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var eagerRefreshed = _SubscribeEagerRefresh(cache);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v1"), options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(250));

        async ValueTask<string?> factory(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref factoryCalls);
            return await factoryGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => cache.GetOrAddAsync(key, factory, options, AbortToken).AsTask())
        );

        results.Should().AllSatisfy(result => result.Value.Should().Be("v1"));

        factoryGate.SetResult("v2");

        await _AwaitRefreshAsync(eagerRefreshed);
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v2");
        factoryCalls.Should().Be(1);
    }

    [Fact]
    public virtual async Task should_keep_sliding_entry_alive_when_read_within_idle_window()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateSlidingOptions();

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(options.SlidingExpiration!.Value - TimeSpan.FromMilliseconds(25));

        var firstRead = await cache.GetAsync<string>(key, AbortToken);

        await AdvanceAsync(options.SlidingExpiration.Value - TimeSpan.FromMilliseconds(25));
        var secondRead = await cache.GetAsync<string>(key, AbortToken);

        await AdvanceAsync(options.SlidingExpiration.Value + TimeSpan.FromMilliseconds(75));
        var idleRead = await cache.GetAsync<string>(key, AbortToken);

        firstRead.Value.Should().Be("value");
        secondRead.Value.Should().Be("value");
        idleRead.HasValue.Should().BeFalse();
    }

    // Pins the shortest idle lifetime: a read early in the window re-arms, so the entry outlives the old
    // deadline and lives at least its window minus the re-arm tolerance after that read.
    [Fact]
    public virtual async Task should_keep_sliding_entry_for_window_minus_tolerance_after_an_early_read()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sliding = TimeSpan.FromSeconds(1);
        var tolerance = TimeSpan.FromMilliseconds(100); // min(1s, 10% of the window)
        var options = _CreateSlidingOptions(duration: TimeSpan.FromSeconds(5), sliding: sliding);

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(300));

        var earlyRead = await cache.GetAsync<string>(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        // Idle to just short of window minus tolerance: past the un-re-armed deadline, inside the re-armed one.
        await AdvanceAsync(sliding - tolerance - TimeSpan.FromMilliseconds(50));
        var idleRead = await cache.GetAsync<string>(key, AbortToken);

        earlyRead.Value.Should().Be("value");
        expiration.Should().BeGreaterThanOrEqualTo(sliding - tolerance);
        idleRead.Value.Should().Be("value");
    }

    [Fact]
    public virtual async Task should_expire_sliding_entry_at_absolute_duration_cap()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateSlidingOptions(
            duration: TimeSpan.FromMilliseconds(450),
            sliding: TimeSpan.FromMilliseconds(150)
        );

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        for (var i = 0; i < 3; i++)
        {
            await AdvanceAsync(TimeSpan.FromMilliseconds(100));
            (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();
        }

        await AdvanceAsync(TimeSpan.FromMilliseconds(180));
        var capped = await cache.GetAsync<string>(key, AbortToken);

        capped.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_not_rearm_sliding_entry_when_metadata_is_read()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateSlidingOptions(sliding: TimeSpan.FromMilliseconds(150));

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(100));

        (await cache.ExistsAsync(key, AbortToken)).Should().BeTrue();

        await AdvanceAsync(TimeSpan.FromMilliseconds(90));
        var expired = await cache.GetAsync<string>(key, AbortToken);

        expired.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_not_rearm_non_sliding_entry()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMilliseconds(180) };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(120));

        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();

        await AdvanceAsync(TimeSpan.FromMilliseconds(100));
        var expired = await cache.GetAsync<string>(key, AbortToken);

        expired.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_refresh_sliding_entry_without_reading_value()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        // A provider whose store keeps real time (Redis) advances by a real delay, so each wait ends a full second
        // inside the window it must stay inside: a 150 ms window with 50 ms margins failed whenever a loaded machine
        // ran the delay late. The two waits still total a second past the first window, so only the refresh keeps
        // the entry alive.
        var options = _CreateSlidingOptions(duration: TimeSpan.FromSeconds(10), sliding: TimeSpan.FromSeconds(3));

        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        await AdvanceAsync(TimeSpan.FromSeconds(2));

        await cache.RefreshAsync(key, AbortToken);

        await AdvanceAsync(TimeSpan.FromSeconds(2));
        var refreshed = await cache.GetAsync<string>(key, AbortToken);

        refreshed.HasValue.Should().BeTrue();
        refreshed.Value.Should().Be("value");
    }

    [Fact]
    public virtual async Task should_not_refresh_non_sliding_entry()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMilliseconds(180) };

        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(120));

        await cache.RefreshAsync(key, AbortToken);

        await AdvanceAsync(TimeSpan.FromMilliseconds(100));
        var expired = await cache.GetAsync<string>(key, AbortToken);

        expired.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_ignore_refresh_for_missing_entry()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));

        var act = async () => await cache.RefreshAsync(Faker.Random.AlphaNumeric(10), AbortToken);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public virtual async Task should_refresh_tagged_sliding_entry()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        // A provider whose store keeps real time (Redis) advances by a real delay, so each wait leaves half a second
        // of slack before the window it must stay inside: a 50 ms margin failed whenever a loaded machine ran the
        // delay late.
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(7),
            SlidingExpiration = TimeSpan.FromMilliseconds(1500),
            Tags = [tag],
        };

        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(1000));

        // A tagged entry exercises the Redis full-frame fallback (the header-only read cannot recover tags).
        await cache.RefreshAsync(key, AbortToken);

        await AdvanceAsync(TimeSpan.FromMilliseconds(900));
        var refreshed = await cache.GetAsync<string>(key, AbortToken);

        refreshed.HasValue.Should().BeTrue();
        refreshed.Value.Should().Be("value");
    }

    [Fact]
    public virtual async Task should_not_resurrect_tag_invalidated_entry_on_refresh()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            SlidingExpiration = TimeSpan.FromMilliseconds(200),
            Tags = [tag],
        };

        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // Refresh must not re-arm (or otherwise revive) a tag-invalidated entry: the read stays a miss.
        await cache.RefreshAsync(key, AbortToken);

        var invalidated = await cache.GetAsync<string>(key, AbortToken);
        invalidated.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_expire_immediately_when_upsert_duration_is_non_positive()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        // A non-positive Duration (e.g. a past BCL absolute expiration) is "expire immediately" across providers,
        // not an error: the write is an immediate eviction and the entry is never observable.
        await cache.UpsertEntryAsync(key, "value", new CacheEntryOptions { Duration = TimeSpan.Zero }, AbortToken);

        var immediate = await cache.GetAsync<string>(key, AbortToken);
        immediate.HasValue.Should().BeFalse();
    }

    public virtual async Task should_report_no_expiration_when_upsert_duration_is_max_value()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        // TimeSpan.MaxValue saturates the stamps at DateTime.MaxValue, which means "never expires", not a deadline
        // thousands of years away.
        await cache.UpsertEntryAsync(key, "value", new CacheEntryOptions { Duration = TimeSpan.MaxValue }, AbortToken);

        var read = await cache.GetAsync<string>(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        read.Value.Should().Be("value");
        expiration.Should().BeNull("a DateTime.MaxValue expiry stamp means the entry never expires");
    }

    public virtual async Task should_report_no_expiration_when_set_entry_stamps_are_max_value()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var store = (IFactoryCacheStore)cache;
        var key = Faker.Random.AlphaNumeric(10);

        await cache.UpsertEntryAsync(
            key,
            "seed",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var seeded = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        // A compare-and-set write with DateTime.MaxValue stamps, the shape of a replayed write that had no
        // expiration: the store must keep no deadline for it.
        var written = await store.SetEntryAsync(
            key,
            new CacheStoreEntryWrite<string>
            {
                Value = "value",
                IsNull = false,
                LogicalExpiresAt = DateTime.MaxValue,
                PhysicalExpiresAt = DateTime.MaxValue,
                CreatedAt = seeded.CreatedAt,
                ExpectedConcurrencyStamp = seeded.ConcurrencyStamp,
            },
            AbortToken
        );

        var read = await cache.GetAsync<string>(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        written.Should().BeTrue();
        read.Value.Should().Be("value");
        expiration.Should().BeNull("a DateTime.MaxValue expiry stamp means the entry never expires");
    }

    [Fact]
    public virtual async Task should_extend_entry_when_conditional_factory_reports_not_modified()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateConditionalOptions();

        var seeded = await cache.GetOrAddAsync<string>(
            key,
            (context, _) => ValueTask.FromResult(context.Modified("v1", "etag-v1")),
            options,
            AbortToken
        );

        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        // Capture observations and assert after the call: an assertion failure thrown inside the factory
        // would be swallowed by fail-safe (stale present) and the test would pass vacuously.
        var observedHasStale = false;
        string? observedETag = null;

        var extended = await cache.GetOrAddAsync<string>(
            key,
            (context, _) =>
            {
                observedHasStale = context.HasStaleValue;
                observedETag = context.ETag;
                return ValueTask.FromResult(context.NotModified());
            },
            options,
            AbortToken
        );

        var cached = await cache.GetAsync<string>(key, AbortToken);

        seeded.Value.Should().Be("v1");
        observedHasStale.Should().BeTrue();
        observedETag.Should().Be("etag-v1");
        extended.HasValue.Should().BeTrue();
        extended.Value.Should().Be("v1");
        extended.IsStale.Should().BeFalse();
        cached.HasValue.Should().BeTrue("the NotModified restamp must leave the entry fresh again");
        cached.Value.Should().Be("v1");
    }

    [Fact]
    public virtual async Task should_replace_entry_when_conditional_factory_reports_modified()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateConditionalOptions();

        await cache.GetOrAddAsync<string>(
            key,
            (context, _) => ValueTask.FromResult(context.Modified("v1", "etag-v1")),
            options,
            AbortToken
        );

        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        var replaced = await cache.GetOrAddAsync<string>(
            key,
            (context, _) => ValueTask.FromResult(context.Modified("v2", "etag-v2")),
            options,
            AbortToken
        );

        var cached = await cache.GetAsync<string>(key, AbortToken);

        replaced.HasValue.Should().BeTrue();
        replaced.Value.Should().Be("v2");
        replaced.IsStale.Should().BeFalse();
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("v2");
    }

    [Fact]
    public virtual async Task should_remove_entries_by_tag()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var keyA = Faker.Random.AlphaNumeric(10);
        var keyB = Faker.Random.AlphaNumeric(10);
        var keyC = Faker.Random.AlphaNumeric(10);
        var firstTag = Faker.Random.AlphaNumeric(8);
        var secondTag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            keyA,
            _ => ValueTask.FromResult<string?>("a"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [firstTag] },
            AbortToken
        );

        await cache.GetOrAddAsync(
            keyB,
            _ => ValueTask.FromResult<string?>("b"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [firstTag, secondTag] },
            AbortToken
        );

        await cache.GetOrAddAsync(
            keyC,
            _ => ValueTask.FromResult<string?>("c"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [secondTag] },
            AbortToken
        );

        // Advance so the invalidation marker is strictly newer than the entries' birth times (Family-2 compares
        // CreatedAt against the marker; with a frozen test clock they would otherwise tie).
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(firstTag, AbortToken);

        var cachedA = await cache.GetAsync<string>(keyA, AbortToken);
        var cachedB = await cache.GetAsync<string>(keyB, AbortToken);
        var cachedC = await cache.GetAsync<string>(keyC, AbortToken);

        // Logical invalidation: every entry carrying firstTag now reads as a miss; entries without it are intact.
        cachedA.HasValue.Should().BeFalse();
        cachedB.HasValue.Should().BeFalse();
        cachedC.HasValue.Should().BeTrue();
        cachedC.Value.Should().Be("c");
    }

    [Fact]
    public virtual async Task should_remove_entry_via_any_of_its_tags()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var firstTag = Faker.Random.AlphaNumeric(8);
        var secondTag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("value"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [firstTag, secondTag] },
            AbortToken
        );

        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(secondTag, AbortToken);
        var cached = await cache.GetAsync<string>(key, AbortToken);

        cached.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_not_remove_recreated_entry_without_tag()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("tagged"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // Remove the KEY (not the tag), then re-create the same key WITHOUT the tag. The tag membership is
        // pinned to the removed entry's version, so it must not take the re-created entry down with it.
        await cache.RemoveAsync(key, AbortToken);
        await cache.UpsertAsync(key, "recreated", TimeSpan.FromMinutes(10), AbortToken);

        await cache.RemoveByTagAsync(tag, AbortToken);
        var cached = await cache.GetAsync<string>(key, AbortToken);

        // Version-pinned: the re-created entry has a newer birth time than the tag marker, so it survives.
        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Be("recreated");
    }

    [Fact]
    public virtual async Task should_tag_entries_via_conditional_context_and_tagged_upsert()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var conditionalKey = Faker.Random.AlphaNumeric(10);
        var upsertKey = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync<string>(
            conditionalKey,
            (context, _) =>
            {
                context.Tags = [tag];
                return ValueTask.FromResult(context.Modified("v1"));
            },
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        await cache.UpsertEntryAsync(
            upsertKey,
            "v2",
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);
        var conditionalCached = await cache.GetAsync<string>(conditionalKey, AbortToken);
        var upsertCached = await cache.GetAsync<string>(upsertKey, AbortToken);

        conditionalCached.HasValue.Should().BeFalse();
        upsertCached.HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_honor_failsafe_options_in_tagged_upsert()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMilliseconds(100),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMilliseconds(900),
            FailSafeThrottleDuration = TimeSpan.FromMilliseconds(200),
            Tags = [tag],
        };

        // The tagged upsert must extend physical retention exactly like a factory write would, so the entry
        // can serve as a fail-safe stale reserve after its logical expiry.
        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        await AdvanceAsync(options.Duration + TimeSpan.FromMilliseconds(50));

        var result = await cache.GetOrAddAsync<string>(
            key,
            _ => throw new InvalidOperationException("downstream unavailable"),
            options,
            AbortToken
        );

        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
        result.IsStale.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_serve_tag_invalidated_entry_as_failsafe_reserve()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            // Long enough that the repeat reads below always land inside the window, even on a real clock.
            FailSafeThrottleDuration = TimeSpan.FromMinutes(1),
            Tags = [tag],
        };
        var factoryCalls = 0;

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        // Logical tag invalidation demotes the entry to a fail-safe reserve: a direct read misses, but a
        // GetOrAddAsync whose factory fails still serves the stale value (the reserve was preserved, not deleted).
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        var directRead = await cache.GetAsync<string>(key, AbortToken);
        directRead.HasValue.Should().BeFalse();

        var result = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("downstream unavailable");
            },
            options,
            AbortToken
        );

        result.HasValue.Should().BeTrue();
        result.Value.Should().Be("value");
        result.IsStale.Should().BeTrue();

        // The failure throttles the factory: repeat factory reads inside the window serve the reserve without
        // calling it again, while a direct read still misses because the reserve stays invalidated.
        var throttled = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("downstream unavailable");
            },
            options,
            AbortToken
        );

        throttled.Value.Should().Be("value");
        factoryCalls.Should().Be(1);
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_logically_clear_with_clear_async_preserving_reserves()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var taggedKey = Faker.Random.AlphaNumeric(10);
        var untaggedKey = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var failSafe = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            // Long enough that the repeat read below always lands inside the window, even on a real clock.
            FailSafeThrottleDuration = TimeSpan.FromMinutes(1),
        };
        var factoryCalls = 0;

        await cache.GetOrAddAsync(
            taggedKey,
            _ => ValueTask.FromResult<string?>("tagged"),
            failSafe with
            {
                Tags = [tag],
            },
            AbortToken
        );
        await cache.GetOrAddAsync(untaggedKey, _ => ValueTask.FromResult<string?>("untagged"), failSafe, AbortToken);

        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.ClearAsync(AbortToken);

        // Both tagged and untagged entries read as misses after a logical clear.
        (await cache.GetAsync<string>(taggedKey, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAsync<string>(untaggedKey, AbortToken)).HasValue.Should().BeFalse();

        // ...but their fail-safe reserves are preserved: a failing factory still serves the stale value.
        var stale = await cache.GetOrAddAsync<string>(
            untaggedKey,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("downstream unavailable");
            },
            failSafe,
            AbortToken
        );

        stale.HasValue.Should().BeTrue();
        stale.Value.Should().Be("untagged");
        stale.IsStale.Should().BeTrue();

        // The failure throttles the factory on the cleared reserve too, and a direct read still misses.
        var throttled = await cache.GetOrAddAsync<string>(
            untaggedKey,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("downstream unavailable");
            },
            failSafe,
            AbortToken
        );

        throttled.Value.Should().Be("untagged");
        factoryCalls.Should().Be(1);
        (await cache.GetAsync<string>(untaggedKey, AbortToken)).HasValue.Should().BeFalse();

        // A re-created entry (newer birth time) is unaffected by the earlier clear marker.
        await cache.UpsertAsync(taggedKey, "recreated", TimeSpan.FromMinutes(5), AbortToken);
        var recreated = await cache.GetAsync<string>(taggedKey, AbortToken);
        recreated.HasValue.Should().BeTrue();
        recreated.Value.Should().Be("recreated");
    }

    [Fact]
    public virtual async Task should_drop_reserves_with_flush_async()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var failSafe = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
            FailSafeThrottleDuration = TimeSpan.FromMilliseconds(200),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), failSafe, AbortToken);

        // Advance so the logical remove-generation marker (distributed providers) is strictly newer than the
        // entry's birth time; a physical wipe is unaffected by the gap.
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));

        // Flush drops reserves: unlike ClearAsync, no fail-safe reserve survives, so a failing factory cannot serve
        // a stale value. Removal may be physical (in-process L1) or logical (distributed remove-generation marker);
        // this contract is about the observable outcome, not the mechanism.
        await cache.FlushAsync(AbortToken);

        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        var act = async () =>
            await cache.GetOrAddAsync<string>(
                key,
                _ => throw new InvalidOperationException("downstream unavailable"),
                failSafe,
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public virtual async Task should_drop_counters_and_sets_with_flush_async()
    {
        await _ShouldDropCountersAndSetsAsync(
            async (cache, setKey) =>
            {
                await cache.FlushAsync(AbortToken);

                // Not checked after a clear, which may keep an entry in place and only hide it.
                (await cache.ExpireAsync(setKey, AbortToken)).Should().BeFalse();
            }
        );
    }

    [Fact]
    public virtual async Task should_drop_counters_and_sets_with_clear_async()
    {
        await _ShouldDropCountersAndSetsAsync(async (cache, _) => await cache.ClearAsync(AbortToken));
    }

    private async Task _ShouldDropCountersAndSetsAsync(Func<ICache, string, Task> invalidateAll)
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var expiration = TimeSpan.FromMinutes(5);
        await cache.IncrementAsync(counterKey, 5L, expiration, AbortToken);
        await cache.SetAddAsync(setKey, new[] { "before" }, expiration, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));

        await invalidateAll(cache, setKey);

        (await cache.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync(counterKey, AbortToken)).Should().BeFalse();
        (await cache.GetAllAsync<long>([counterKey], AbortToken))[counterKey].HasValue.Should().BeFalse();
        (await cache.ExistsAsync(setKey, AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync(setKey, AbortToken)).Should().BeNull();

        var set = await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken);
        var counter = await cache.IncrementAsync(counterKey, 1L, expiration, AbortToken);
        set.HasValue.Should().BeFalse();
        counter.Should().Be(1);
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1L);
        (await cache.ExistsAsync(counterKey, AbortToken)).Should().BeTrue();
        (await cache.GetAllAsync<long>([counterKey], AbortToken))[counterKey].Value.Should().Be(1L);
    }

    [Fact]
    public virtual async Task should_start_counters_and_sets_over_after_flush_async()
    {
        await _ShouldStartCountersAndSetsOverAsync(async cache => await cache.FlushAsync(AbortToken));
    }

    [Fact]
    public virtual async Task should_start_counters_and_sets_over_after_clear_async()
    {
        await _ShouldStartCountersAndSetsOverAsync(async cache => await cache.ClearAsync(AbortToken));
    }

    private async Task _ShouldStartCountersAndSetsOverAsync(Func<ICache, Task> invalidateAll)
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var higherKey = Faker.Random.AlphaNumeric(10);
        var lowerKey = Faker.Random.AlphaNumeric(11);
        var addKey = Faker.Random.AlphaNumeric(12);
        var removeKey = Faker.Random.AlphaNumeric(13);
        var expiration = TimeSpan.FromMinutes(5);
        await cache.IncrementAsync(higherKey, 5L, expiration, AbortToken);
        await cache.IncrementAsync(lowerKey, 5L, expiration, AbortToken);
        await cache.SetAddAsync(addKey, new[] { "first", "second" }, expiration, AbortToken);
        await cache.SetAddAsync(removeKey, new[] { "first", "second" }, expiration, AbortToken);
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));

        await invalidateAll(cache);

        // The old value 5 would refuse both writes. An absent counter takes the new value and returns it.
        (await cache.SetIfHigherAsync(higherKey, 3L, expiration, AbortToken)).Should().Be(3);
        (await cache.GetAsync<long>(higherKey, AbortToken)).Value.Should().Be(3);
        (await cache.SetIfLowerAsync(lowerKey, 9L, expiration, AbortToken)).Should().Be(9);
        (await cache.GetAsync<long>(lowerKey, AbortToken)).Value.Should().Be(9);

        // An old member is new again, and the other one does not come back with it.
        (await cache.SetAddAsync(addKey, new[] { "first" }, expiration, AbortToken)).Should().Be(1);
        (await cache.GetSetAsync<string>(addKey, cancellationToken: AbortToken)).Value.Should().Equal("first");
        (await cache.SetRemoveAsync(removeKey, new[] { "first" }, expiration, AbortToken)).Should().Be(0);
        (await cache.GetSetAsync<string>(removeKey, cancellationToken: AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_treat_a_dropped_key_as_a_new_one_after_flush_async()
    {
        await _ShouldTreatDroppedKeysAsNewAsync(async cache => await cache.FlushAsync(AbortToken));
    }

    [Fact]
    public virtual async Task should_treat_a_dropped_key_as_a_new_one_after_clear_async()
    {
        await _ShouldTreatDroppedKeysAsNewAsync(async cache => await cache.ClearAsync(AbortToken));
    }

    // Every call must answer as it does for a key nobody ever wrote, whatever kind of entry the key held before.
    private async Task _ShouldTreatDroppedKeysAsNewAsync(Func<ICache, Task> invalidateAll)
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var expiration = TimeSpan.FromMinutes(5);

        var oldEntries = new Dictionary<string, Func<string, Task>>(StringComparer.Ordinal)
        {
            ["value"] = async key => await cache.UpsertAsync(key, "old", expiration, AbortToken),
            ["counter"] = async key => await cache.IncrementAsync(key, 5L, expiration, AbortToken),
            ["set"] = async key => await cache.SetAddAsync(key, new[] { "old" }, expiration, AbortToken),
        };

        var calls = new Dictionary<string, (Func<string, Task<object?>> Run, object? Expected)>(StringComparer.Ordinal)
        {
            [nameof(cache.GetAsync)] = (async key => (await cache.GetAsync<string>(key, AbortToken)).HasValue, false),
            [nameof(cache.GetAllAsync)] = (
                async key => (await cache.GetAllAsync<string>([key], AbortToken))[key].HasValue,
                false
            ),
            [nameof(cache.GetSetAsync)] = (
                async key => (await cache.GetSetAsync<string>(key, cancellationToken: AbortToken)).HasValue,
                false
            ),
            [nameof(cache.ExistsAsync)] = (async key => await cache.ExistsAsync(key, AbortToken), false),
            [nameof(cache.GetExpirationAsync)] = (async key => await cache.GetExpirationAsync(key, AbortToken), null),
            [nameof(cache.TryReplaceAsync)] = (
                async key => await cache.TryReplaceAsync(key, "new", expiration, AbortToken),
                false
            ),
            [nameof(cache.TryReplaceIfEqualAsync)] = (
                async key => await cache.TryReplaceIfEqualAsync(key, "old", "new", expiration, AbortToken),
                false
            ),
            [nameof(cache.RemoveIfEqualAsync)] = (
                async key => await cache.RemoveIfEqualAsync(key, "old", AbortToken),
                false
            ),
            [nameof(cache.UpsertAsync)] = (
                async key => (await cache.UpsertAsync(key, "new", expiration, AbortToken), await readValueAsync(key)),
                (true, "new")
            ),
            [nameof(cache.TryInsertAsync)] = (
                async key =>
                    (await cache.TryInsertAsync(key, "new", expiration, AbortToken), await readValueAsync(key)),
                (true, "new")
            ),
            [nameof(cache.TryInsertAllAsync)] = (
                async key =>
                {
                    var entries = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = "new" };
                    return (await cache.TryInsertAllAsync(entries, expiration, AbortToken), await readValueAsync(key));
                },
                (1, "new")
            ),
            [nameof(cache.GetOrAddAsync)] = (
                async key =>
                {
                    var added = await cache.GetOrAddAsync(
                        key,
                        _ => ValueTask.FromResult<string?>("new"),
                        expiration,
                        AbortToken
                    );
                    return (added.Value, await readValueAsync(key));
                },
                ("new", "new")
            ),
            [nameof(cache.IncrementAsync)] = (
                async key => (await cache.IncrementAsync(key, 1L, expiration, AbortToken), await readCounterAsync(key)),
                (1L, 1L)
            ),
            [nameof(cache.SetIfHigherAsync)] = (
                async key =>
                    (await cache.SetIfHigherAsync(key, 3L, expiration, AbortToken), await readCounterAsync(key)),
                (3L, 3L)
            ),
            [nameof(cache.SetIfLowerAsync)] = (
                async key =>
                    (await cache.SetIfLowerAsync(key, 9L, expiration, AbortToken), await readCounterAsync(key)),
                (9L, 9L)
            ),
            [nameof(cache.SetAddAsync)] = (
                async key =>
                {
                    var added = await cache.SetAddAsync(key, new[] { "new" }, expiration, AbortToken);
                    var members = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
                    return (added, string.Join(',', members.Value ?? []));
                },
                (1L, "new")
            ),
            [nameof(cache.SetRemoveAsync)] = (
                async key => await cache.SetRemoveAsync(key, new[] { "old" }, expiration, AbortToken),
                0L
            ),
        };

        foreach (var (oldKind, writeAsync) in oldEntries)
        {
            foreach (var call in calls.Keys)
            {
                // Each call gets its own key, because the first call on a dropped key can free it for the next one.
                await writeAsync($"{oldKind}:{call}");
            }
        }

        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await invalidateAll(cache);

        foreach (var oldKind in oldEntries.Keys)
        {
            foreach (var (call, (runAsync, expected)) in calls)
            {
                var act = () => runAsync($"{oldKind}:{call}");

                (await act.Should().NotThrowAsync("{0} must not notice the dropped {1}", call, oldKind))
                    .Which.Should()
                    .Be(expected, "{0} must not notice the dropped {1}", call, oldKind);
            }
        }

        async Task<string?> readValueAsync(string key)
        {
            return (await cache.GetAsync<string>(key, AbortToken)).Value;
        }

        async Task<long> readCounterAsync(string key)
        {
            return (await cache.GetAsync<long>(key, AbortToken)).Value;
        }
    }

    // A factory refreshes the entry the caller found. What another writer stored meanwhile is newer and stays, of
    // whatever kind it is, and the caller still gets the factory's value.
    [Fact]
    public virtual async Task should_keep_a_counter_or_set_stored_while_a_factory_runs()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var expiration = TimeSpan.FromMinutes(5);
        var options = new CacheEntryOptions
        {
            Duration = expiration,
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(30),
        };

        var besideCounter = await refreshAsync(counterKey, async () =>
            await cache.IncrementAsync(counterKey, 1L, expiration, AbortToken)
        );
        var besideSet = await refreshAsync(setKey, async () =>
            await cache.SetAddAsync(setKey, new[] { "member" }, expiration, AbortToken)
        );

        besideCounter.Should().Be("new");
        besideSet.Should().Be("new");
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1);
        (await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken)).Value.Should().Equal("member");

        async Task<string?> refreshAsync(string key, Func<Task> writeMeanwhileAsync)
        {
            await cache.UpsertEntryAsync(key, "old", options, AbortToken);
            await cache.ExpireAsync(key, AbortToken);

            var refreshed = await cache.GetOrAddAsync<string>(
                key,
                async _ =>
                {
                    await writeMeanwhileAsync();
                    return "new";
                },
                options,
                AbortToken
            );
            return refreshed.Value;
        }
    }

    [Fact]
    public virtual async Task should_add_only_new_set_members_and_compare_strings_case_sensitively()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var countKey = Faker.Random.AlphaNumeric(10);
        var caseKey = Faker.Random.AlphaNumeric(10);

        // Added-count: SetAddAsync returns only members that were not already present (matches Redis ZADD); the
        // re-add of "b" must not be counted.
        var firstAdd = await cache.SetAddAsync(countKey, new[] { "a", "b" }, TimeSpan.FromMinutes(5), AbortToken);
        var secondAdd = await cache.SetAddAsync(countKey, new[] { "b", "c" }, TimeSpan.FromMinutes(5), AbortToken);

        // Case-sensitivity: string members use ordinal equality across every provider, so "X" and "x" are distinct.
        var caseAdd = await cache.SetAddAsync(caseKey, new[] { "X", "x" }, TimeSpan.FromMinutes(5), AbortToken);
        var members = await cache.GetSetAsync<string>(caseKey, cancellationToken: AbortToken);

        firstAdd.Should().Be(2);
        secondAdd.Should().Be(1); // only "c" is genuinely new
        caseAdd.Should().Be(2);
        members.HasValue.Should().BeTrue();
        members.Value.Should().HaveCount(2);
    }

    [Fact]
    public virtual async Task should_evict_set_members_when_set_add_uses_zero_expiration()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        await cache.SetAddAsync(key, new[] { "a", "b" }, TimeSpan.FromMinutes(5), AbortToken);

        // TimeSpan.Zero is expire-immediately (matching the numeric mutations): the members are removed from the
        // set instead of added and the call reports 0 added.
        var added = await cache.SetAddAsync(key, new[] { "a", "b" }, TimeSpan.Zero, AbortToken);
        var members = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        added.Should().Be(0);
        members.HasValue.Should().BeFalse("expiring every member immediately leaves no set behind");
    }

    [Fact]
    public virtual async Task should_return_no_value_from_get_set_when_key_is_absent()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        // #553: an absent key is a miss on every provider — CacheValue.NoValue (Value is null), never a non-null
        // empty collection. The full and paged reads must agree.
        var unpaged = await cache.GetAllSetMembersAsync<string>(key, AbortToken);
        var paged = await cache.GetSetAsync<string>(key, pageIndex: 1, pageSize: 10, cancellationToken: AbortToken);

        unpaged.HasValue.Should().BeFalse();
        unpaged.Value.Should().BeNull();
        paged.HasValue.Should().BeFalse();
        paged.Value.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_return_no_value_from_get_set_when_page_is_past_live_members()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, new[] { "a", "b", "c" }, TimeSpan.FromMinutes(5), AbortToken);

        // #584: a page past the last live member is a miss on every provider (NoValue), even though the set itself
        // still has live members — HasValue reflects the requested page's members, not key existence. Page 1 of the
        // 3-member set is full; page 2 at pageSize 3 runs past the end.
        var firstPage = await cache.GetSetAsync<string>(key, pageIndex: 1, pageSize: 3, cancellationToken: AbortToken);
        var pastPage = await cache.GetSetAsync<string>(key, pageIndex: 2, pageSize: 3, cancellationToken: AbortToken);

        firstPage.HasValue.Should().BeTrue("the set still has live members on the first page");
        firstPage.Value.Should().HaveCount(3);
        pastPage.HasValue.Should().BeFalse("a page past the last live member has no members");
        pastPage.Value.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_return_no_value_from_get_set_when_all_members_expired()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMilliseconds(250);
        await cache.SetAddAsync(key, new[] { "a", "b" }, expiration, AbortToken);

        // Once every member's individual expiry has passed, GetSetAsync is a miss on every provider (NoValue) — no
        // non-null empty collection, no extra existence probe.
        await AdvancePastExpirationAsync(expiration);

        var unpaged = await cache.GetAllSetMembersAsync<string>(key, AbortToken);
        var paged = await cache.GetSetAsync<string>(key, pageIndex: 1, pageSize: 10, cancellationToken: AbortToken);

        unpaged.HasValue.Should().BeFalse();
        unpaged.Value.Should().BeNull();
        paged.HasValue.Should().BeFalse();
        paged.Value.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_read_at_most_the_default_page_size_from_get_set()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var members = Enumerable.Range(0, 150).Select(i => $"member-{i:D3}").ToArray();
        await cache.SetAddAsync(key, members, TimeSpan.FromMinutes(5), AbortToken);

        // A call that names no page reads page 1 at the default size of 100, never the whole set.
        var defaultPage = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        var smallPage = await cache.GetSetAsync<string>(key, pageSize: 10, cancellationToken: AbortToken);
        var secondPage = await cache.GetSetAsync<string>(key, pageIndex: 2, cancellationToken: AbortToken);

        defaultPage.HasValue.Should().BeTrue();
        defaultPage.Value.Should().HaveCount(100).And.OnlyHaveUniqueItems().And.BeSubsetOf(members);
        smallPage.Value.Should().HaveCount(10);
        secondPage.Value.Should().HaveCount(50);
        defaultPage.Value.Concat(secondPage.Value!).Should().BeEquivalentTo(members);
    }

    [Fact]
    public virtual async Task should_read_every_live_member_from_get_all_set_members()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var members = Enumerable.Range(0, 150).Select(i => $"member-{i:D3}").ToArray();
        await cache.SetAddAsync(key, members, TimeSpan.FromMinutes(5), AbortToken);
        await cache.SetAddAsync(key, new[] { "short-lived" }, TimeSpan.FromMilliseconds(250), AbortToken);
        await AdvancePastExpirationAsync(TimeSpan.FromMilliseconds(250));

        // The explicit full read returns every live member past the default page size and drops expired members.
        var all = await cache.GetAllSetMembersAsync<string>(key, AbortToken);

        all.HasValue.Should().BeTrue();
        all.Value.Should().BeEquivalentTo(members);
    }

    [Fact]
    public virtual async Task should_report_a_set_with_the_expiration_of_its_longest_lived_member()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, new[] { "longer" }, TimeSpan.FromMinutes(10), AbortToken);
        await cache.SetAddAsync(key, new[] { "shorter" }, TimeSpan.FromMinutes(5), AbortToken);

        var exists = await cache.ExistsAsync(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);
        await cache.SetRemoveAsync(key, new[] { "longer" }, expiration: null, AbortToken);
        var remaining = await cache.GetExpirationAsync(key, AbortToken);

        exists.Should().BeTrue();
        expiration.Should().BeGreaterThan(TimeSpan.FromMinutes(9)).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(10));
        remaining.Should().BeGreaterThan(TimeSpan.FromMinutes(4)).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public virtual async Task should_report_no_expiration_for_a_set_with_a_member_that_never_expires()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, new[] { "permanent" }, expiration: null, AbortToken);
        await cache.SetAddAsync(key, new[] { "expiring" }, TimeSpan.FromMinutes(5), AbortToken);

        var exists = await cache.ExistsAsync(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        exists.Should().BeTrue();
        expiration.Should().BeNull();
    }

    [Fact]
    public virtual async Task should_remove_a_set_when_expiring_its_key()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync(key, new[] { "a", "b" }, TimeSpan.FromMinutes(5), AbortToken);

        // A set has no fail-safe reserve to keep, so expiring it leaves nothing for the second call to find.
        var expired = await cache.ExpireAsync(key, AbortToken);
        var expiredAgain = await cache.ExpireAsync(key, AbortToken);

        expired.Should().BeTrue();
        expiredAgain.Should().BeFalse();
        (await cache.GetAllSetMembersAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_reject_a_page_index_or_size_below_one_from_get_set()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        var zeroIndex = async () => await cache.GetSetAsync<string>(key, pageIndex: 0, cancellationToken: AbortToken);
        var zeroSize = async () => await cache.GetSetAsync<string>(key, pageSize: 0, cancellationToken: AbortToken);

        await zeroIndex.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await zeroSize.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public virtual async Task should_keep_zero_total_after_decrementing_to_zero()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);

        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);
        var result = await cache.IncrementAsync(key, -5L, TimeSpan.FromMinutes(5), AbortToken);
        var cached = await cache.GetAsync<long>(key, AbortToken);

        // A decrement that lands on exactly 0 keeps 0 as a valid stored value across providers — not a miss.
        result.Should().Be(0);
        cached.HasValue.Should().BeTrue("a 0 total is a valid stored value, not a miss");
        cached.Value.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_preserve_ttl_when_set_if_higher_is_a_no_op()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var shortExpiration = TimeSpan.FromMilliseconds(250);

        await cache.SetIfHigherAsync(key, 10L, TimeSpan.FromMinutes(5), AbortToken);

        // A no-op (value not higher) must not re-arm the entry's TTL to the caller's newly-requested expiration —
        // Redis's Lua issues no pexpire on the no-op branch, and InMemory must match.
        var difference = await cache.SetIfHigherAsync(key, 5L, shortExpiration, AbortToken);
        await AdvancePastExpirationAsync(shortExpiration);
        var cached = await cache.GetAsync<long>(key, AbortToken);

        difference.Should().Be(0);
        cached.HasValue.Should().BeTrue("a no-op SetIfHigher must not shorten the original TTL");
        cached.Value.Should().Be(10);
    }

    // Fail-safe keeps the entry physically retained past its logical expiry, so a stale last-known-good value
    // (and its validators) is still available to the conditional factory after AdvanceAsync(Duration).
    private static CacheEntryOptions _CreateConditionalOptions()
    {
        return new()
        {
            Duration = TimeSpan.FromMilliseconds(250),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromSeconds(5),
            FailSafeThrottleDuration = TimeSpan.FromMilliseconds(200),
        };
    }

    private static CacheEntryOptions _CreateFailSafeOptions(TimeSpan? throttleDuration = null)
    {
        return new()
        {
            Duration = TimeSpan.FromMilliseconds(100),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMilliseconds(900),
            FailSafeThrottleDuration = throttleDuration ?? TimeSpan.FromMilliseconds(200),
        };
    }

    private static CacheEntryOptions _CreateTimeoutOptions(
        bool isFailSafeEnabled = true,
        TimeSpan? factorySoftTimeout = null
    )
    {
        return new()
        {
            Duration = TimeSpan.FromMilliseconds(100),
            IsFailSafeEnabled = isFailSafeEnabled,
            FailSafeMaxDuration = TimeSpan.FromSeconds(2),
            FailSafeThrottleDuration = TimeSpan.FromMilliseconds(200),
            FactorySoftTimeout = factorySoftTimeout ?? TimeSpan.FromMilliseconds(75),
            FactoryHardTimeout = TimeSpan.FromMilliseconds(250),
            BackgroundFactoryCeiling = TimeSpan.FromSeconds(2),
        };
    }

    // Real-time ceiling on a wait that should finish within milliseconds, so a regression fails one test with a
    // message instead of hanging the module until the runner's timeout.
    private static readonly TimeSpan _TimeoutWaitBound = TimeSpan.FromSeconds(10);

    private async ValueTask _TriggerTimeoutAsync(TimeSpan timeout, Task timerArmed)
    {
        try
        {
            await timerArmed.WaitAsync(_TimeoutWaitBound, AbortToken);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException(
                $"The cache did not arm a {timeout.TotalMilliseconds}ms timer within {_TimeoutWaitBound}.",
                e
            );
        }

        await AdvanceAsync(timeout);
    }

    private static async Task<T> _CompletedWithinBoundAsync<T>(Task<T> pending)
    {
        try
        {
            return await pending.WaitAsync(_TimeoutWaitBound, AbortToken);
        }
        // The guard keeps a TimeoutException the cache call itself threw as that call's own outcome.
        catch (TimeoutException e) when (!pending.IsCompleted)
        {
            throw new TimeoutException(
                $"The cache call did not complete within {_TimeoutWaitBound} after its timeout elapsed.",
                e
            );
        }
    }

    private static RefreshSignal _SubscribeBackgroundRefresh(ICache cache)
    {
        var completion = new TaskCompletionSource<CacheRefreshEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        return new RefreshSignal(
            completion,
            cache.Events.BackgroundRefresh.AddHandler(args => completion.TrySetResult(args))
        );
    }

    private static RefreshSignal _SubscribeEagerRefresh(ICache cache)
    {
        // Subscribe before the read that triggers the refresh: the refresh is detached, so its signal can land at
        // any point afterwards, and the cache buffers a signal only for an event that already has a handler.
        var completion = new TaskCompletionSource<CacheRefreshEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        return new RefreshSignal(
            completion,
            cache.Events.EagerRefresh.AddHandler(args => completion.TrySetResult(args))
        );
    }

    /// <summary>
    /// Waits for the cache's own eager-refresh completion signal. The coordinator raises it only after the refreshed
    /// value has been committed, so a read taken afterwards observes that value without polling — and without moving
    /// the clock, which would otherwise be free to expire the very entry the in-flight refresh is about to rewrite.
    /// </summary>
    private static async Task _AwaitRefreshAsync(RefreshSignal signal)
    {
        var args = await signal.Completion.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        args.Outcome.Should().Be(CacheFactoryOutcome.Success);
    }

    private sealed class RefreshSignal(TaskCompletionSource<CacheRefreshEventArgs> completion, IDisposable registration)
        : IDisposable
    {
        public Task<CacheRefreshEventArgs> Completion => completion.Task;

        public void Dispose()
        {
            registration.Dispose();
        }
    }

    private static CacheEntryOptions _CreateSlidingOptions(TimeSpan? duration = null, TimeSpan? sliding = null)
    {
        return new()
        {
            Duration = duration ?? TimeSpan.FromMilliseconds(700),
            SlidingExpiration = sliding ?? TimeSpan.FromMilliseconds(200),
        };
    }

    private static CacheEntryOptions _CreateEagerOptions()
    {
        return new() { Duration = TimeSpan.FromMilliseconds(400), EagerRefreshThreshold = 0.5f };
    }

    #region IBufferCache (zero-intermediate-copy buffer path)

    [Fact]
    public virtual async Task should_round_trip_raw_payload_via_buffer_path()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var payload = Faker.Random.Bytes(1024);
        var writer = new ArrayBufferWriter<byte>();

        await buffer.UpsertRawAsync(
            key,
            new ReadOnlySequence<byte>(payload),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var found = await buffer.TryGetToAsync(key, writer, AbortToken);

        found.Should().BeTrue();
        writer.WrittenSpan.ToArray().Should().Equal(payload);
    }

    [Fact]
    public virtual async Task should_round_trip_multi_segment_raw_payload_via_buffer_path()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var first = Faker.Random.Bytes(300);
        var second = Faker.Random.Bytes(300);
        var third = Faker.Random.Bytes(300);
        var expected = first.Concat(second).Concat(third).ToArray();
        var writer = new ArrayBufferWriter<byte>();

        await buffer.UpsertRawAsync(
            key,
            _MultiSegment(first, second, third),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var found = await buffer.TryGetToAsync(key, writer, AbortToken);

        found.Should().BeTrue();
        writer.WrittenSpan.ToArray().Should().Equal(expected);
    }

    [Fact]
    public virtual async Task should_read_raw_written_payload_via_generic_path()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var payload = Faker.Random.Bytes(512);

        // Raw write must be readable by the typed byte[] path: the framing is identical to UpsertEntryAsync.
        await buffer.UpsertRawAsync(
            key,
            new ReadOnlySequence<byte>(payload),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var cached = await cache.GetAsync<byte[]>(key, AbortToken);

        cached.HasValue.Should().BeTrue();
        cached.Value.Should().Equal(payload);
    }

    [Fact]
    public virtual async Task should_read_generic_written_payload_via_buffer_path()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var payload = Faker.Random.Bytes(512);
        var writer = new ArrayBufferWriter<byte>();

        // Typed byte[] write must be readable by the buffer path (cross-path fidelity, the reverse direction).
        await cache.UpsertEntryAsync(
            key,
            payload,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var found = await buffer.TryGetToAsync(key, writer, AbortToken);

        found.Should().BeTrue();
        writer.WrittenSpan.ToArray().Should().Equal(payload);
    }

    [Fact]
    public virtual async Task should_invalidate_raw_written_payload_by_tag()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var payload = Faker.Random.Bytes(256);
        var writer = new ArrayBufferWriter<byte>();

        await buffer.UpsertRawAsync(
            key,
            new ReadOnlySequence<byte>(payload),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // Advance so the invalidation marker is strictly newer than the entry's birth time (Family-2 compares
        // CreatedAt against the marker; with a frozen test clock they would otherwise tie).
        await AdvanceAsync(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);
        var found = await buffer.TryGetToAsync(key, writer, AbortToken);

        found.Should().BeFalse();
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_return_false_and_write_nothing_on_buffer_miss()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var writer = new ArrayBufferWriter<byte>();

        var found = await buffer.TryGetToAsync(Faker.Random.AlphaNumeric(10), writer, AbortToken);

        found.Should().BeFalse();
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_round_trip_empty_raw_payload_via_buffer_path()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var writer = new ArrayBufferWriter<byte>();

        await buffer.UpsertRawAsync(
            key,
            ReadOnlySequence<byte>.Empty,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );
        var found = await buffer.TryGetToAsync(key, writer, AbortToken);

        // An empty raw upsert is a present-but-empty entry across every provider: the read is a hit that writes
        // zero bytes (distinct from a miss, which the previous test pins to false + nothing written).
        found.Should().BeTrue();
        writer.WrittenCount.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_expire_raw_written_payload_after_duration()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var buffer = (IBufferCache)cache;
        var key = Faker.Random.AlphaNumeric(10);
        var payload = Faker.Random.Bytes(128);
        var expiration = TimeSpan.FromMilliseconds(250);

        await buffer.UpsertRawAsync(
            key,
            new ReadOnlySequence<byte>(payload),
            new CacheEntryOptions { Duration = expiration },
            AbortToken
        );

        var beforeWriter = new ArrayBufferWriter<byte>();
        var beforeExpiry = await buffer.TryGetToAsync(key, beforeWriter, AbortToken);

        await AdvancePastExpirationAsync(expiration);

        var afterWriter = new ArrayBufferWriter<byte>();
        var afterExpiry = await buffer.TryGetToAsync(key, afterWriter, AbortToken);

        beforeExpiry.Should().BeTrue();
        beforeWriter.WrittenSpan.ToArray().Should().Equal(payload);
        afterExpiry.Should().BeFalse();
        afterWriter.WrittenCount.Should().Be(0);
    }

    private static ReadOnlySequence<byte> _MultiSegment(params byte[][] segments)
    {
        BufferSegment? first = null;
        BufferSegment? last = null;

        foreach (var segment in segments)
        {
            last = last is null ? first = new BufferSegment(segment) : last.Append(segment);
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public BufferSegment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new BufferSegment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;

            return next;
        }
    }

    #endregion

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task should_reject_non_finite_double_values_on_numeric_mutations(double invalidValue)
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMinutes(5);

        await FluentActions
            .Awaiting(async () => await cache.IncrementAsync(key, invalidValue, expiration, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () => await cache.SetIfHigherAsync(key, invalidValue, expiration, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () => await cache.SetIfLowerAsync(key, invalidValue, expiration, AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
    }

    protected sealed record CacheConformanceObject(Guid Id, string Name);
}
