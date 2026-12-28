// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Behavioral tests for <see cref="InMemoryCache.ExpireAsync"/> — logical expiration that preserves a fail-safe
/// reserve when (and only when) the entry was written with fail-safe (Physical &gt; Logical, non-sliding).
/// </summary>
public sealed class InMemoryCacheExpireTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    private InMemoryCache _CreateCache(InMemoryCacheOptions? options = null)
    {
        options ??= new InMemoryCacheOptions { CloneValues = true };
        return new InMemoryCache(_timeProvider, options);
    }

    private static CacheEntryOptions _FailSafeOptions()
    {
        return new()
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
        };
    }

    [Fact]
    public async Task should_preserve_reserve_when_expiring_a_failsafe_entry()
    {
        // given — a fresh fail-safe entry (Physical >> Logical, non-sliding)
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        var options = _FailSafeOptions();

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<int?>(staleValue), options, AbortToken);

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — ExpireAsync succeeds and a plain read now misses
        expired.Should().BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();

        // and — the physical reserve survived: a failing fail-safe factory still serves the stale value
        var result = await cache.GetOrAddAsync<int>(
            key,
            _ => throw new InvalidOperationException("upstream unavailable"),
            options,
            AbortToken
        );

        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(staleValue);
        result.IsStale.Should().BeTrue("the preserved reserve is served as stale");
    }

    [Fact]
    public async Task should_remove_outright_when_expiring_a_non_failsafe_entry()
    {
        // given — a plain (non-fail-safe) entry: Physical == Logical, no reserve to keep
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — succeeds, read misses, and the entry is physically gone
        expired.Should().BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync(key, AbortToken)).Should().BeNull();

        // and — a subsequent failing fail-safe factory has NO reserve to fall back on: it propagates
        var act = async () =>
            await cache.GetOrAddAsync<int>(
                key,
                _ => throw new InvalidOperationException("no reserve"),
                _FailSafeOptions(),
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no reserve");
    }

    [Fact]
    public async Task should_remove_outright_when_expiring_a_sliding_entry()
    {
        // given — a sliding entry whose absolute Duration cap exceeds the idle window (Physical > Logical),
        // but that surplus is the sliding cap, NOT a fail-safe reserve, so it must collapse to a removal.
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)), options, AbortToken);

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — succeeds and the entry is gone (no phantom reserve manufactured)
        expired.Should().BeTrue();
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await cache.GetExpirationAsync(key, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_return_false_when_expiring_an_absent_key()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then
        expired.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_true_when_expiring_an_existing_fresh_entry()
    {
        // given
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then
        expired.Should().BeTrue();
    }

    [Fact]
    public async Task should_return_false_when_entry_is_already_physically_expired()
    {
        // given — a short fail-safe entry, advanced beyond its physical window so the reserve is gone
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromSeconds(2),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(1),
        };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<int?>(Faker.Random.Int(1, 100)), options, AbortToken);

        _timeProvider.Advance(TimeSpan.FromSeconds(5));

        // when
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then — a physically-expired entry reports false
        expired.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_a_replacement_written_while_a_factory_read_reaps_an_expired_entry()
    {
        var clock = new CallbackTimeProvider(_timeProvider);
        using var cache = new InMemoryCache(
            clock,
            new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.MaxValue, SizeCalculator = static _ => 1 }
        );
        const string key = "entry";
        await cache.UpsertAsync(key, "original", TimeSpan.FromSeconds(1), AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));

        // The expiry check reads the clock after capturing the original entry.
        Task<bool>? replacement = null;
        clock.BeforeNextRead = () =>
            replacement = cache.UpsertAsync(key, "current", TimeSpan.FromMinutes(1), AbortToken).AsTask();

        var store = (IFactoryCacheStore)cache;
        var expired = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        expired.Found.Should().BeFalse();
        replacement.Should().NotBeNull();
        (await replacement!).Should().BeTrue();
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("current");
        cache.CurrentMemorySize.Should().Be(1);
    }

    [Theory]
    [InlineData("original", true)]
    [InlineData("replacement", false)]
    [InlineData(null, false)]
    public async Task should_delete_an_already_expired_cas_write_only_when_its_snapshot_matches(
        string? currentValue,
        bool matchesSnapshot
    )
    {
        using var cache = _CreateCache(new InMemoryCacheOptions { SizeCalculator = static _ => 1 });
        var store = (IFactoryCacheStore)cache;
        const string key = "entry";
        await cache.UpsertAsync(key, "original", TimeSpan.FromMinutes(1), AbortToken);
        var snapshot = await store.TryGetEntryAsync<string>(key, cancellationToken: AbortToken);

        if (currentValue is null)
        {
            await cache.RemoveAsync(key, AbortToken);
        }
        else if (!matchesSnapshot)
        {
            await cache.UpsertAsync(key, currentValue, TimeSpan.FromMinutes(1), AbortToken);
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var expired = new CacheStoreEntryWrite<string>
        {
            Value = "unused",
            IsNull = false,
            LogicalExpiresAt = now,
            PhysicalExpiresAt = now,
            ExpectedConcurrencyStamp = snapshot.ConcurrencyStamp,
        };

        (await store.SetEntryAsync(key, in expired, AbortToken)).Should().Be(matchesSnapshot);
        var remaining = await cache.GetAsync<string>(key, AbortToken);
        var shouldRemain = currentValue is not null && !matchesSnapshot;
        remaining.HasValue.Should().Be(shouldRemain);
        remaining.Value.Should().Be(shouldRemain ? currentValue : null);
        cache.CurrentMemorySize.Should().Be(shouldRemain ? 1 : 0);
    }

    [Fact]
    public async Task should_not_rearm_sliding_expiration_on_bulk_reads_get_all_and_get_by_prefix()
    {
        // given — a sliding entry (Duration 10s, SlidingExpiration 1s)
        using var cache = _CreateCache();
        const string key = "slide:key";
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(10),
            SlidingExpiration = TimeSpan.FromSeconds(1),
        };
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v"), options, AbortToken);
        var initialDeadline = (
            await ((IFactoryCacheStore)cache).TryGetEntryAsync<string>(key, cancellationToken: AbortToken)
        ).LogicalExpiresAt;

        // when — advance 600ms (past the 100ms re-arm throttle) and perform bulk reads
        _timeProvider.Advance(TimeSpan.FromMilliseconds(600));
        var all = await cache.GetAllAsync<string>([key], AbortToken);
        var byPrefix = await cache.GetByPrefixAsync<string>("slide:", AbortToken);

        // then — bulk reads return the value without extending LogicalExpiresAt
        all[key].Value.Should().Be("v");
        byPrefix[key].Value.Should().Be("v");
        var afterBulk = await ((IFactoryCacheStore)cache).TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        afterBulk.LogicalExpiresAt.Should().Be(initialDeadline, "bulk reads must not re-arm SlidingExpiration");

        // and — advancing past the original 1s idle window expires the entry
        _timeProvider.Advance(TimeSpan.FromMilliseconds(450));
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_throw_when_rearming_sliding_entry_with_max_value_sliding_expiration()
    {
        // given — valid sliding entry with SlidingExpiration = TimeSpan.MaxValue (clamped to absolute cap)
        using var cache = _CreateCache();
        const string key = "max-sliding";
        var options = new CacheEntryOptions { Duration = TimeSpan.FromDays(30), SlidingExpiration = TimeSpan.MaxValue };
        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // when / then — reads and RefreshAsync clamp safely via SafeAdd instead of overflowing DateTime.Add
        var hit = await cache.GetAsync<string>(key, AbortToken);
        hit.HasValue.Should().BeTrue();
        hit.Value.Should().Be("value");
        await cache.RefreshAsync(key, AbortToken);
    }

    [Fact]
    public async Task should_not_rearm_already_idle_expired_sliding_entry_via_try_rearm_sliding()
    {
        // given — a sliding entry whose logical idle window has already elapsed
        using var cache = _CreateCache();
        const string key = "idle-expired-rearm";
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        };
        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));

        // when — TryRearmSlidingAsync is called past LogicalExpiresAt
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await ((IFactoryCacheStore)cache).TryRearmSlidingAsync(
            key,
            TimeSpan.FromMinutes(1),
            now.AddMinutes(8),
            now,
            AbortToken
        );

        // then — the already-idle-expired entry must not be resurrected
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_false_from_expire_and_not_found_from_try_get_entry_when_sliding_entry_is_idle_expired()
    {
        // given — a sliding entry past its idle window (LogicalExpiresAt <= now < PhysicalExpiresAt)
        using var cache = _CreateCache(new InMemoryCacheOptions { MaintenanceInterval = TimeSpan.MaxValue });
        const string key = "sliding-idle-expired";
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(10),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        };
        await cache.UpsertEntryAsync(key, "value", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));

        // when / then — TryGetEntryAsync must not treat an idle-expired sliding entry as a fail-safe reserve
        var storeEntry = await ((IFactoryCacheStore)cache).TryGetEntryAsync<string>(key, cancellationToken: AbortToken);
        storeEntry.Found.Should().BeFalse();

        // and — ExpireAsync on a second idle-expired sliding entry must return false (already absent)
        const string key2 = "sliding-idle-expired-2";
        await cache.UpsertEntryAsync(key2, "value", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));

        (await cache.ExpireAsync(key2, AbortToken)).Should().BeFalse("an already idle-expired sliding entry is absent");
    }

    [Fact]
    public async Task should_never_return_zero_or_negative_expiration_when_clock_advances_during_get_expiration()
    {
        // given — a clock that advances past LogicalExpiresAt after the first expiry read inside GetExpirationAsync
        var clock = new CallbackTimeProvider(_timeProvider);
        using var cache = new InMemoryCache(clock, new InMemoryCacheOptions());
        const string key = "expiring-now";
        await cache.UpsertAsync(key, "value", TimeSpan.FromSeconds(10), AbortToken);

        var reads = 0;
        clock.OnEveryRead = () =>
        {
            if (++reads == 3)
            {
                _timeProvider.Advance(TimeSpan.FromSeconds(20));
            }
        };

        // when
        var remaining = await cache.GetExpirationAsync(key, AbortToken);

        // then — with a single clock read, GetExpirationAsync never returns zero or negative
        if (remaining.HasValue)
        {
            remaining.Value.Should().BeGreaterThan(TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task should_return_false_and_preserve_throttled_until_when_expiring_cleared_tag_invalidated_or_logically_expired_entries()
    {
        // given - fail-safe entry that was tag-invalidated and entered a fail-safe throttle window
        using var cache = _CreateCache();
        var throttledKey = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
            Tags = ["group"],
        };
        await cache.UpsertEntryAsync(throttledKey, "original", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RemoveByTagAsync("group", AbortToken);

        var factoryCalls = 0;
        var stale = await cache.GetOrAddAsync<string>(
            throttledKey,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("origin down");
            },
            options,
            AbortToken
        );
        stale.IsStale.Should().BeTrue();
        factoryCalls.Should().Be(1);

        // when - ExpireAsync runs on the already tag-invalidated, throttled fail-safe reserve
        var expiredTagInvalidated = await cache.ExpireAsync(throttledKey, AbortToken);

        // then - returns false and keeps the active fail-safe ThrottledUntil window intact
        expiredTagInvalidated.Should().BeFalse();
        var duringThrottle = await cache.GetOrAddAsync<string>(
            throttledKey,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("should not hammer origin while throttled");
            },
            options,
            AbortToken
        );
        duringThrottle.Value.Should().Be("original");
        factoryCalls.Should().Be(1);

        // given - already logically expired fail-safe entry
        var expiredKey = Faker.Random.AlphaNumeric(10);
        var plainFailSafe = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(5),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
        };
        await cache.UpsertEntryAsync(expiredKey, "old", plainFailSafe, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(10));

        // when / then - already logically expired -> returns false
        (await cache.ExpireAsync(expiredKey, AbortToken)).Should().BeFalse();

        // given - cleared entry
        var clearedKey = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(clearedKey, "before-clear", plainFailSafe, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await cache.ClearAsync(AbortToken);

        // when / then - cleared entry is already logically invalidated -> returns false
        (await cache.ExpireAsync(clearedKey, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_clear_throttled_until_and_invoke_factory_when_expiring_a_live_throttled_fail_safe_entry()
    {
        // given - fail-safe entry that logically expired, then failed factory refresh to enter a live throttle window
        using var cache = _CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromMinutes(10),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
        };
        await cache.UpsertEntryAsync(key, "stale-v1", options, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(10));

        var factoryCalls = 0;
        var throttled = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                throw new InvalidOperationException("origin down");
            },
            options,
            AbortToken
        );
        throttled.IsStale.Should().BeTrue();
        factoryCalls.Should().Be(1);

        // when - caller explicitly expires the live throttled entry
        var expired = await cache.ExpireAsync(key, AbortToken);

        // then - ExpireAsync succeeds and clears ThrottledUntil so the next GetOrAddAsync runs the factory
        expired.Should().BeTrue();
        var refreshed = await cache.GetOrAddAsync<string>(
            key,
            _ =>
            {
                factoryCalls++;
                return ValueTask.FromResult<string?>("fresh-v2");
            },
            options,
            AbortToken
        );
        factoryCalls.Should().Be(2);
        refreshed.Value.Should().Be("fresh-v2");
        refreshed.IsStale.Should().BeFalse();
    }

    private sealed class CallbackTimeProvider(TimeProvider inner) : TimeProvider
    {
        public Action? BeforeNextRead { get; set; }

        public Action? OnEveryRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var callback = BeforeNextRead;
            BeforeNextRead = null;
            callback?.Invoke();
            OnEveryRead?.Invoke();
            return inner.GetUtcNow();
        }
    }
}
