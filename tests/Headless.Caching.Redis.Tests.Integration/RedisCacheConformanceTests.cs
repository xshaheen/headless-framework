// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Serializer;
using Microsoft.Extensions.Logging;

namespace Tests;

[Collection(nameof(RedisCacheFixture))]
public sealed class RedisCacheConformanceTests(RedisCacheFixture fixture) : CacheConformanceTestsBase
{
    // Sliding expiry for Redis is enforced by the live Redis TTL (re-armed on read), not the injected clock, so
    // it cannot be driven off a FakeTimeProvider — these tests must pass real time. To stay robust under
    // parallel load, the sliding-timing scenarios are overridden below with a large window read at ~mid-window
    // (margins in whole seconds), so scheduler/Redis-I/O jitter (tens of ms) never crosses an expiry boundary.
    protected override ICache CreateCache(string keyPrefix)
    {
        return _CreateCache(keyPrefix, new SystemJsonSerializer());
    }

    private ICache _CreateCache(string keyPrefix, ISerializer serializer)
    {
        var options = new RedisCacheOptions
        {
            ConnectionMultiplexer = fixture.ConnectionMultiplexer,
            KeyPrefix = $"{keyPrefix}:",
        };

        var logger = LoggerFactory.CreateLogger<RedisCache>();
        return new RedisCache(serializer, TimeProvider.System, options, fixture.ScriptsLoader, logger);
    }

    protected override async ValueTask ResetAsync()
    {
        await fixture.FlushAllAsync(AbortToken);
    }

    protected override async ValueTask AdvancePastExpirationAsync(TimeSpan expiration)
    {
        // real-wait: the shared conformance suite's expiries are Redis TTLs enforced on the Redis server clock, which no app clock can advance
        await TimeProvider.System.Delay(expiration + TimeSpan.FromMilliseconds(250), AbortToken);
    }

    protected override async ValueTask AdvanceAsync(TimeSpan duration)
    {
        // real-wait: the shared conformance suite's windows are Redis TTLs enforced on the Redis server clock, which no app clock can advance
        await TimeProvider.System.Delay(duration, AbortToken);
    }

    // Overridden with whole-second timings: the base's 400ms entry with its eager point at 200ms gives the read after
    // the 250ms wait only 50ms to pass the eager point and 150ms before expiry, all on real time, which parallel-suite
    // load can cross. A 4s entry read 2.5s in sits 0.5s past the eager point (2s) and 1.5s before expiry.
    [Fact]
    public override async Task should_eager_refresh_before_expiration()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateWholeSecondEagerOptions();
        var eagerRefreshed = _SubscribeEagerRefresh(cache, out var registration);
        using var subscription = registration;

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v1"), options, AbortToken);
        // real-wait: the eager point and the expiry are measured on real time, and the expiry is the key's Redis TTL, which no app clock can advance
        await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(2500), AbortToken);

        var hit = await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v2"), options, AbortToken);

        hit.Value.Should().Be("v1");
        hit.IsStale.Should().BeFalse();

        (await eagerRefreshed.WaitAsync(TimeSpan.FromSeconds(30), AbortToken))
            .Outcome.Should()
            .Be(CacheFactoryOutcome.Success);
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v2");
    }

    // Overridden with whole-second timings for the same reason as the case above.
    [Fact]
    public override async Task should_not_stampede_eager_refresh_across_concurrent_readers()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var options = _CreateWholeSecondEagerOptions();
        var factoryCalls = 0;
        var factoryGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eagerRefreshed = _SubscribeEagerRefresh(cache, out var registration);
        using var subscription = registration;

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("v1"), options, AbortToken);
        // real-wait: the eager point and the expiry are measured on real time, and the expiry is the key's Redis TTL, which no app clock can advance
        await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(2500), AbortToken);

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

        (await eagerRefreshed.WaitAsync(TimeSpan.FromSeconds(30), AbortToken))
            .Outcome.Should()
            .Be(CacheFactoryOutcome.Success);
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("v2");
        factoryCalls.Should().Be(1);
    }

    // Overridden with a large (whole-second) window instead of the base's sub-second one: Redis sliding rides
    // the live Redis TTL (real time), so ~1s of slack each side keeps this deterministic under parallel load.
    [Fact]
    public override async Task should_keep_sliding_entry_alive_when_read_within_idle_window()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sliding = TimeSpan.FromSeconds(2);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(30), SlidingExpiration = sliding };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
        var firstRead = await cache.GetAsync<string>(key, AbortToken);

        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
        var secondRead = await cache.GetAsync<string>(key, AbortToken);

        // Idle a full window past the last read so the entry lapses.
        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(sliding + TimeSpan.FromSeconds(1), AbortToken);
        var idleRead = await cache.GetAsync<string>(key, AbortToken);

        firstRead.Value.Should().Be("value");
        secondRead.Value.Should().Be("value");
        idleRead.HasValue.Should().BeFalse();
    }

    // Overridden with whole-second timings (see note above). A 4s window has a 400ms re-arm tolerance. The read at
    // 1.5s re-arms the TTL to 4s; a half-window rule would have skipped it and left 2.5s. The idle read at 4.5s
    // lands 0.5s past the un-re-armed deadline and 1s inside the re-armed one.
    [Fact]
    public override async Task should_keep_sliding_entry_for_window_minus_tolerance_after_an_early_read()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sliding = TimeSpan.FromSeconds(4);
        var tolerance = TimeSpan.FromMilliseconds(400); // min(1s, 10% of the window)
        var options = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(30), SlidingExpiration = sliding };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromSeconds(1.5), AbortToken);

        var earlyRead = await cache.GetAsync<string>(key, AbortToken);
        var expiration = await cache.GetExpirationAsync(key, AbortToken);

        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromSeconds(3), AbortToken);
        var idleRead = await cache.GetAsync<string>(key, AbortToken);

        earlyRead.Value.Should().Be("value");
        expiration.Should().BeGreaterThan(sliding - tolerance - TimeSpan.FromMilliseconds(200));
        idleRead.Value.Should().Be("value");
    }

    // Overridden with whole-second timings (see note above): the base's 150ms sliding window leaves only tens
    // of ms of slack per keep-alive read, which parallel-suite scheduling jitter can consume. Every keep-alive
    // read below sits 1s inside its window, and the final read lands past the absolute cap while the sliding
    // window is still open, so the cap - not an accidental sliding lapse - is what expires the entry.
    [Fact]
    public override async Task should_expire_sliding_entry_at_absolute_duration_cap()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sliding = TimeSpan.FromSeconds(2);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(4), SlidingExpiration = sliding };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        for (var i = 0; i < 3; i++)
        {
            // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
            await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
            (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue();
        }

        // 1.5s after the last keep-alive read: inside the re-armed sliding window (2s), past the 4s cap.
        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromMilliseconds(1500), AbortToken);
        var capped = await cache.GetAsync<string>(key, AbortToken);

        capped.HasValue.Should().BeFalse();
    }

    // Overridden with a whole-second window (see note above): ExistsAsync must not extend the window, so after
    // the original 2s window lapses the entry is gone despite the mid-window metadata read.
    [Fact]
    public override async Task should_not_rearm_sliding_entry_when_metadata_is_read()
    {
        await ResetAsync();
        var cache = CreateCache(Faker.Random.AlphaNumeric(8));
        var key = Faker.Random.AlphaNumeric(10);
        var sliding = TimeSpan.FromSeconds(2);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(30), SlidingExpiration = sliding };

        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);

        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
        (await cache.ExistsAsync(key, AbortToken)).Should().BeTrue();

        // Past the original window (metadata read did not re-arm) -> expired.
        // real-wait: the sliding window is the key's Redis TTL, re-armed and expired by the Redis server clock, which no app clock can advance
        await Task.Delay(sliding, AbortToken);
        var expired = await cache.GetAsync<string>(key, AbortToken);

        expired.HasValue.Should().BeFalse();
    }

    [Fact]
    public override Task should_report_no_expiration_when_upsert_duration_is_max_value()
    {
        return base.should_report_no_expiration_when_upsert_duration_is_max_value();
    }

    [Fact]
    public override Task should_report_no_expiration_when_set_entry_stamps_are_max_value()
    {
        return base.should_report_no_expiration_when_set_entry_stamps_are_max_value();
    }

    private static CacheEntryOptions _CreateWholeSecondEagerOptions()
    {
        return new() { Duration = TimeSpan.FromSeconds(4), EagerRefreshThreshold = 0.5f };
    }

    private static Task<CacheRefreshEventArgs> _SubscribeEagerRefresh(ICache cache, out IDisposable registration)
    {
        // Subscribe before the read that triggers the refresh: the refresh is detached, so its signal can land at any
        // point afterwards, and the cache buffers a signal only for an event that already has a handler.
        var completion = new TaskCompletionSource<CacheRefreshEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        registration = cache.Events.EagerRefresh.AddHandler(args => completion.TrySetResult(args));

        return completion.Task;
    }
}
