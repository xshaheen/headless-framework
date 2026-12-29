// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;

namespace Tests;

public sealed class HybridCacheDistributedResilienceTests : HybridCacheTestBase
{
    private static CacheEntryOptions _FailSafeOptions() => CreateFailSafeOptions(duration: TimeSpan.FromMinutes(1));

    [Fact]
    public async Task should_apply_l2_soft_timeout_and_serve_l1_stale_without_running_factory()
    {
        // given
        var (cache, l1, l2, _) = CreateGatedCache(
            new HybridCacheOptions
            {
                DistributedCacheSoftTimeout = TimeSpan.FromMilliseconds(50),
                DistributedCacheHardTimeout = TimeSpan.FromSeconds(5),
            },
            timeProvider: TimeProvider.System
        );
        l2.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        await PlantEntryAsync(
            l1,
            key,
            staleValue,
            TimeSpan.FromMinutes(-1),
            TimeSpan.FromHours(1),
            TimeProvider.System
        );

        var factoryCalls = 0;
        var task = cache
            .GetOrAddAsync(
                key,
                _ =>
                {
                    factoryCalls++;
                    return new ValueTask<int>(999);
                },
                _FailSafeOptions(),
                AbortToken
            )
            .AsTask();

        // when
        await l2.ReadStarted.Task.Bounded();
        var result = await task.Bounded();

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(staleValue);
        result.IsStale.Should().BeTrue();
        factoryCalls.Should().Be(0, "a soft L2 timeout with an L1 reserve should not run the origin factory");
        l2.ReadAttempts.Should().Be(1);
    }

    [Fact]
    public async Task should_apply_l2_hard_timeout_when_no_l1_fallback_exists()
    {
        // given
        var softTimeout = TimeSpan.FromMilliseconds(50);
        var hardTimeout = TimeSpan.FromSeconds(3);
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions
            {
                DistributedCacheSoftTimeout = softTimeout,
                DistributedCacheHardTimeout = hardTimeout,
            }
        );
        l2.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var key = Faker.Random.AlphaNumeric(10);
        var factoryCalls = 0;
        var hardTimerArmed = FakeTime.WatchForTimer(hardTimeout);
        var task = cache
            .GetOrAddAsync<int>(
                key,
                _ =>
                {
                    factoryCalls++;
                    throw new InvalidOperationException("origin unavailable");
                },
                _FailSafeOptions(),
                AbortToken
            )
            .AsTask();

        await l2.ReadStarted.Task.Bounded();

        // when — no L1 reserve exists, so the read waits for the hard timeout
        await hardTimerArmed.Bounded();
        FakeTime.Advance(softTimeout + TimeSpan.FromMilliseconds(25));

        // then
        task.IsCompleted.Should().BeFalse("without a local fallback the L2 read should wait for the hard timeout");

        FakeTime.Advance(hardTimeout);
        var act = async () => await task.Bounded();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("origin unavailable");
        factoryCalls.Should().Be(1);
        l2.ReadAttempts.Should()
            .Be(1, "no other caller held the per-key lock, so the coordinator skips the under-lock re-check");
    }

    [Fact]
    public async Task should_return_miss_from_plain_get_when_l2_soft_timeout_elapses()
    {
        // given
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions
            {
                DistributedCacheSoftTimeout = TimeSpan.FromMilliseconds(50),
                DistributedCacheHardTimeout = TimeSpan.FromSeconds(5),
            },
            timeProvider: TimeProvider.System
        );
        l2.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var task = cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken).AsTask();

        // when
        await l2.ReadStarted.Task.Bounded();
        var result = await task.Bounded();

        // then
        result.HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(1);
    }

    [Fact]
    public async Task should_skip_l2_reads_while_distributed_cache_circuit_is_open_then_probe_after_duration()
    {
        // given
        var circuitDuration = TimeSpan.FromSeconds(5);
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = circuitDuration }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(key, 42, TimeSpan.FromMinutes(5), AbortToken);

        // when — first L2 read fails and opens the circuit
        l2.FailReads = true;
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(1);

        // when — L2 recovers but circuit is still open
        l2.FailReads = false;
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(1);

        // when — breaker duration elapses
        FakeTime.Advance(circuitDuration + TimeSpan.FromTicks(1));
        var recoveredRead = await cache.GetAsync<int>(key, AbortToken);

        // then — Hybrid probes L2 again and promotes the recovered value
        recoveredRead.Value.Should().Be(42);
        l2.ReadAttempts.Should().Be(2, "value + expiration are now fused into a single GetWithExpirationAsync call");
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
    }

    [Fact]
    public async Task should_open_the_circuit_when_an_l2_read_fails_after_the_cache_gave_up_on_it()
    {
        // given - like the Redis client, this L2 takes no token, so a read outlives its timeout and fails by itself
        var readTimeout = TimeSpan.FromSeconds(1);
        var answer = new TaskCompletionSource<CacheValueWithExpiration<int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<CacheValueWithExpiration<int>>(answer.Task));
        using var logs = new RecordingLoggerProvider();
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions
            {
                DistributedCacheHardTimeout = readTimeout,
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30),
            },
            logger: logs.CreateLogger<HybridCache>()
        );

        // when
        var timerArmed = FakeTime.WatchForTimer(readTimeout);
        var pending = cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken).AsTask();
        await timerArmed.Bounded();
        FakeTime.Advance(readTimeout);
        (await pending.Bounded()).HasValue.Should().BeFalse("the read has timed out");

        answer.SetException(new TimeoutException("l2 timed out"));
        await logs.WaitForEntryAsync(
            entry => entry.EventId.Name is "FailedToReadFromL2Cache",
            TimeSpan.FromSeconds(30),
            AbortToken
        );

        // then
        l2.ClearReceivedCalls();
        await cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken);
        l2.ReceivedCalls().Should().BeEmpty("the late failure opened the circuit");
    }

    [Fact]
    public async Task should_keep_l1_tag_invalidation_and_trip_circuit_when_l2_marker_bump_fails()
    {
        // given — tagged entry in both tiers
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(5) }
        );
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        await cache.UpsertEntryAsync(
            key,
            42,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // when — L2 marker bump throws
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        l2.FailMarkerBumps = true;
        var act = async () => await cache.RemoveByTagAsync(tag, AbortToken);

        // then — best-effort call does not throw, L1 already invalidated, and circuit opened
        await act.Should().NotThrowAsync();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.FailMarkerBumps = false;
        await _AssertCircuitSkipsNextL2ReadAsync(cache, l2);
    }

    // L2 still holds the entry, so this node reads it again unless its own view of L2 has the invalidation.
    [Theory]
    [InlineData("tag", true)]
    [InlineData("tag", false)]
    [InlineData("clear", true)]
    [InlineData("clear", false)]
    public async Task should_load_a_new_value_on_this_node_when_the_l2_marker_bump_fails(string kind, bool autoRecovery)
    {
        // given
        var (cache, _, l2, _) = CreateTogglableCache(new HybridCacheOptions { EnableAutoRecovery = autoRecovery });
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        await _UpsertTaggedAsync(cache, key, 42, tag);
        l2.FailMarkerBumps = true;

        // when
        await (kind is "tag" ? cache.RemoveByTagAsync(tag, AbortToken) : cache.ClearAsync(AbortToken));

        // then
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        var loaded = await cache.GetOrAddAsync(key, _ => new ValueTask<int>(43), TimeSpan.FromMinutes(5), AbortToken);
        loaded.Value.Should().Be(43);
    }

    [Fact]
    public async Task should_load_a_new_value_on_this_node_when_an_open_circuit_skipped_the_l2_marker_bump()
    {
        // given - a first failed invalidation opened the circuit, and L2 has recovered since
        var breakerDuration = TimeSpan.FromSeconds(5);
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = breakerDuration }
        );
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        await _UpsertTaggedAsync(cache, key, 42, tag);
        l2.FailMarkerBumps = true;
        await cache.RemoveByTagAsync(Faker.Random.AlphaNumeric(9), AbortToken);
        l2.FailMarkerBumps = false;

        // when
        await cache.RemoveByTagAsync(tag, AbortToken);
        FakeTime.Advance(breakerDuration);

        // then
        var attempts = l2.ReadAttempts;
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(attempts + 1, "the circuit is closed again, so the read reaches L2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_handle_l2_read_exception_on_direct_get_according_to_rethrow_policy(bool rethrow)
    {
        // given
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions { ReThrowDistributedCacheExceptions = rethrow },
            timeProvider: TimeProvider.System
        );
        l2.ReadFault = new InvalidOperationException("l2 read down");

        // when / then
        if (rethrow)
        {
            var act = async () => await cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("l2 read down");
        }
        else
        {
            (await cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_handle_l2_read_exception_on_set_reads_according_to_rethrow_policy(bool rethrow)
    {
        // given - a set this node wrote itself, which it must not answer from a copy of its own
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions { ReThrowDistributedCacheExceptions = rethrow },
            timeProvider: TimeProvider.System
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.SetAddAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), AbortToken);
        l2.ReadFault = new InvalidOperationException("l2 read down");

        // when
        var readPage = async () => await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        var readAll = async () => await cache.GetAllSetMembersAsync<string>(key, AbortToken);

        // then
        if (rethrow)
        {
            await readPage.Should().ThrowAsync<InvalidOperationException>().WithMessage("l2 read down");
            await readAll.Should().ThrowAsync<InvalidOperationException>().WithMessage("l2 read down");
        }
        else
        {
            (await readPage()).HasValue.Should().BeFalse();
            (await readAll()).HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_rethrow_l2_write_exception_on_factory_write_when_enabled()
    {
        // given
        var (cache, _, l2, _) = CreateGatedCache(
            new HybridCacheOptions { ReThrowDistributedCacheExceptions = true },
            timeProvider: TimeProvider.System
        );
        l2.WriteFault = new InvalidOperationException("l2 write down");

        // when
        var act = async () =>
            await cache.GetOrAddAsync(
                Faker.Random.AlphaNumeric(10),
                _ => new ValueTask<int>(42),
                TimeSpan.FromMinutes(5),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("l2 write down");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_handle_backplane_exception_on_write_according_to_rethrow_policy(bool rethrow)
    {
        // given
        var (cache, _, _, _) = CreateGatedCache(
            new HybridCacheOptions { ReThrowBackplaneExceptions = rethrow },
            backplane: CreateFaultingBackplane("backplane down"),
            timeProvider: TimeProvider.System
        );

        // when
        var act = async () =>
            await cache.UpsertAsync(Faker.Random.AlphaNumeric(10), 7, TimeSpan.FromMinutes(5), AbortToken);

        // then
        if (rethrow)
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("backplane down");
        }
        else
        {
            await act.Should().NotThrowAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_rearm_l1_and_open_circuit_when_l2_refresh_throws(bool callerCancelled)
    {
        // given — sliding entry in both tiers; L1 ceiling is wide enough to re-arm within
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var slidingExpiration = TimeSpan.FromMilliseconds(400);
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions
            {
                DefaultLocalExpiration = TimeSpan.FromSeconds(1),
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(5),
            }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(
            key,
            Faker.Random.Int(),
            new CacheEntryOptions { Duration = TimeSpan.FromSeconds(2), SlidingExpiration = slidingExpiration },
            AbortToken
        );

        FakeTime.Advance(TimeSpan.FromMilliseconds(300));
        var rearmedAt = FakeTime.GetUtcNow().UtcDateTime;

        // when — L2 sliding re-arm throws
        l2.FailRefresh = true;
        l2.BeforeFailure = callerCancelled ? caller.Cancel : null;
        var act = async () => await cache.RefreshAsync(key, caller.Token);

        // then — best-effort refresh does not throw, L1 re-arms, and the circuit trips
        await act.Should().NotThrowAsync();
        var l1Entry = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        l1Entry.Found.Should().BeTrue();
        l1Entry
            .LogicalExpiresAt.Should()
            .Be(rearmedAt.Add(slidingExpiration), "L1 must re-arm even when the L2 refresh fails");

        l2.FailRefresh = false;
        await _AssertCircuitSkipsNextL2ReadAsync(cache, l2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_degrade_prefix_and_count_reads_to_empty_when_l2_unavailable(bool viaOpenCircuit)
    {
        // given — either a down L2 whose prefix/count reads throw (circuit disabled) or a healthy L2 behind an open circuit
        var prefix = Faker.Random.AlphaNumeric(6);
        HybridCache cache;

        if (viaOpenCircuit)
        {
            var (togglableCache, _, l2, _) = CreateTogglableCache(
                new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30) }
            );
            await l2.UpsertAsync(prefix + "-a", 1, TimeSpan.FromMinutes(5), AbortToken);
            await l2.UpsertAsync(prefix + "-b", 2, TimeSpan.FromMinutes(5), AbortToken);
            (await l2.GetCountAsync(prefix, AbortToken)).Should().Be(2);

            l2.FailReads = true;
            await togglableCache.GetAsync<int>(prefix + "-a", AbortToken);
            l2.FailReads = false;
            cache = togglableCache;
        }
        else
        {
            (cache, _) = CreateThrowingReadCache(timeProvider: TimeProvider.System);
        }

        // when / then — each rerouted read degrades to its empty shape without throwing
        (await cache.GetByPrefixAsync<int>(prefix, AbortToken)).Should().BeEmpty();
        (await cache.GetAllKeysByPrefixAsync(prefix, AbortToken)).Should().BeEmpty();
        (await cache.GetCountAsync(prefix, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_degrade_and_open_circuit_when_l2_read_throws_synchronously_under_finite_timeout()
    {
        // given — a custom IRemoteCache whose read method throws synchronously before returning a ValueTask
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<CacheValueWithExpiration<int>>>(_ =>
                throw new InvalidOperationException("synchronous l2 failure")
            );
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions
            {
                DistributedCacheHardTimeout = TimeSpan.FromSeconds(5),
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30),
                ReThrowDistributedCacheExceptions = false,
            }
        );

        // when
        var first = await cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken);

        // then — degraded to miss and opened the circuit
        first.HasValue.Should().BeFalse();
        l2.ClearReceivedCalls();
        (await cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken)).HasValue.Should().BeFalse();
        l2.ReceivedCalls().Should().BeEmpty("the synchronous failure should have opened the circuit");
    }

    [Fact]
    public async Task should_still_degrade_on_timeout_when_cancellation_callback_throws()
    {
        // given — a slow L2 read that registers a throwing callback on the timeout token
        var readTimeout = TimeSpan.FromSeconds(1);
        var answer = new TaskCompletionSource<CacheValueWithExpiration<int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var token = call.ArgAt<CancellationToken>(1);
                token.Register(() => throw new InvalidOperationException("callback failed"));
                return new ValueTask<CacheValueWithExpiration<int>>(answer.Task);
            });
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions { DistributedCacheHardTimeout = readTimeout }
        );

        // when — timeout fires and triggers the throwing callback
        var timerArmed = FakeTime.WatchForTimer(readTimeout);
        var pending = cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), AbortToken).AsTask();
        await timerArmed.Bounded();
        FakeTime.Advance(readTimeout);

        var result = await pending.Bounded();

        // then — timeout still degrades cleanly and abandoned read completes cleanly
        result.HasValue.Should().BeFalse();
        answer.TrySetResult(new CacheValueWithExpiration<int>(CacheValue<int>.NoValue, null));
    }

    [Fact]
    public async Task should_cancel_caller_promptly_on_non_cooperative_l2_read_under_finite_timeout()
    {
        // given — a non-cooperative L2 (like Redis) that ignores the token, behind a long finite timeout
        var answer = new TaskCompletionSource<CacheValueWithExpiration<int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<int>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<CacheValueWithExpiration<int>>(answer.Task));
        var cache = CreateHybridCache(
            CreateLocalCache(),
            l2,
            new HybridCacheOptions { DistributedCacheHardTimeout = TimeSpan.FromSeconds(30) }
        );

        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var pending = cache.GetAsync<int>(Faker.Random.AlphaNumeric(10), callerCts.Token).AsTask();

        // when — caller cancels without advancing FakeTime past the 30s timeout
        await callerCts.CancelAsync();

        // then — caller wakes immediately with cancellation instead of stalling for the full timeout
        var act = async () => await pending.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        answer.TrySetResult(new CacheValueWithExpiration<int>(CacheValue<int>.NoValue, null));
    }

    [Fact]
    public async Task should_keep_circuit_open_when_breaker_duration_overflows_ticks()
    {
        // given — valid TimeSpan.MaxValue breaker duration whose ticks overflow when added to UtcTicks
        var (cache, _, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.MaxValue }
        );
        var key = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(key, 42, TimeSpan.FromMinutes(5), AbortToken);

        // when — first read fails and opens the circuit
        l2.FailReads = true;
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(1);

        // then — circuit stays open on the next read instead of wrapping negative and closing immediately
        l2.FailReads = false;
        (await cache.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        l2.ReadAttempts.Should().Be(1);
    }

    // The clock moves on, so an invalidation that follows is newer than the entry.
    private async Task _UpsertTaggedAsync(HybridCache cache, string key, int value, string tag)
    {
        await cache.UpsertEntryAsync(
            key,
            value,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
    }

    private async ValueTask _AssertCircuitSkipsNextL2ReadAsync(HybridCache cache, TogglableRemoteCache l2)
    {
        var other = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(other, 7, TimeSpan.FromMinutes(5), AbortToken);
        var attemptsBefore = l2.ReadAttempts;

        var skipped = await cache.GetAsync<int>(other, AbortToken);

        skipped.HasValue.Should().BeFalse("an open circuit skips L2 reads until it closes");
        l2.ReadAttempts.Should().Be(attemptsBefore, "an open circuit must not issue the L2 read");
    }
}
