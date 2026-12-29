// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Primitives;
using Headless.RateLimiting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class CacheAttemptLimiterTests : TestBase
{
    private const string _Purpose = "otp-delivery";
    private const string _Subject = "+201000000000";

    private static readonly string _SubjectKey = Convert.ToBase64String(new byte[32]);
    private static readonly AttemptQuota _FivePerMinute = new(5, TimeSpan.FromMinutes(1));

    // 10s into a minute-aligned window, so the window closes in 50s.
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 9, 25, 10, 0, 10, TimeSpan.Zero));

    private readonly InMemoryCache _cache;

    public CacheAttemptLimiterTests()
    {
        _cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
    }

    [Fact]
    public async Task should_admit_attempts_up_to_the_limit_and_refuse_the_next()
    {
        // given
        var limiter = _CreateLimiter();
        var results = new List<AttemptResult>();

        // when
        for (var i = 0; i < 6; i++)
        {
            results.Add(await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken));
        }

        // then
        results.Take(5).Should().AllSatisfy(r => r.IsAllowed.Should().BeTrue());
        results[4].Remaining.Should().Be(0);
        results[5].IsAllowed.Should().BeFalse();
        results.Select(r => r.Count).Should().Equal(1, 2, 3, 4, 5, 6);
    }

    [Fact]
    public async Task should_keep_charging_refused_attempts()
    {
        // given
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1));
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // when
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var third = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // then
        third.IsAllowed.Should().BeFalse();
        third.Count.Should().Be(3);
    }

    [Fact]
    public async Task should_report_retry_after_as_time_left_in_the_aligned_window()
    {
        // given
        var limiter = _CreateLimiter();

        // when
        var result = await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // then
        result.RetryAfter.Should().Be(TimeSpan.FromSeconds(50));
    }

    [Fact]
    public async Task should_open_a_fresh_budget_when_the_window_rolls_over()
    {
        // given
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1));
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        (await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).IsAllowed.Should().BeFalse();

        // when
        _timeProvider.Advance(TimeSpan.FromSeconds(50));
        var result = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // then
        result.IsAllowed.Should().BeTrue();
        result.Count.Should().Be(1);
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task should_apply_a_lowered_limit_to_the_running_window()
    {
        // given
        var limiter = _CreateLimiter();

        for (var i = 0; i < 3; i++)
        {
            await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);
        }

        // when
        var result = await limiter.AcquireAsync(
            _Purpose,
            _Subject,
            new AttemptQuota(3, TimeSpan.FromMinutes(1)),
            AbortToken
        );

        // then
        result.IsAllowed.Should().BeFalse();
        result.Limit.Should().Be(3);
    }

    [Fact]
    public async Task should_start_a_fresh_counter_when_the_window_length_changes()
    {
        // given
        var limiter = _CreateLimiter();
        await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // when
        var result = await limiter.AcquireAsync(
            _Purpose,
            _Subject,
            new AttemptQuota(5, TimeSpan.FromMinutes(2)),
            AbortToken
        );

        // then
        result.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_count_purposes_and_subjects_separately()
    {
        // given
        var limiter = _CreateLimiter();
        await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // when
        var otherPurpose = await limiter.AcquireAsync("password-reset", _Subject, _FivePerMinute, AbortToken);
        var otherSubject = await limiter.AcquireAsync(_Purpose, "+201111111111", _FivePerMinute, AbortToken);

        // then
        otherPurpose.Count.Should().Be(1);
        otherSubject.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_not_share_counters_across_subject_keys()
    {
        // given
        var limiter = _CreateLimiter();
        var rotated = _CreateLimiter(Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()));
        await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // when
        var result = await rotated.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // then
        result.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_count_a_multi_megabyte_subject_when_it_exceeds_the_stack()
    {
        // given: a subject far larger than a thread stack, as a request body field can carry
        var limiter = _CreateLimiter();
        var subject = new string('a', 4_000_000);
        await limiter.AcquireAsync(_Purpose, subject, _FivePerMinute, AbortToken);

        // when
        var result = await limiter.AcquireAsync(_Purpose, subject, _FivePerMinute, AbortToken);
        var other = await limiter.AcquireAsync(_Purpose, subject + "b", _FivePerMinute, AbortToken);

        // then
        result.Count.Should().Be(2);
        other.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_clear_the_budget_on_reset()
    {
        // given
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(2, TimeSpan.FromMinutes(1));
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var second = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // when
        await limiter.ResetAsync(second, AbortToken);
        var result = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // then
        result.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_throw_rate_limited_with_retry_after_when_rejected()
    {
        // given
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1));
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var rejected = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);

        // when
        var act = () =>
            rejected.ThrowIfRejected(wait => new RateLimitedError("otp_attempts_exceeded", "Too many codes.", wait));

        // then
        var exception = act.Should().ThrowExactly<RateLimitedException>().Which;
        exception
            .Error.Should()
            .Be(new RateLimitedError("otp_attempts_exceeded", "Too many codes.", TimeSpan.FromSeconds(50)));
    }

    [Fact]
    public async Task should_not_throw_when_the_attempt_is_allowed()
    {
        // given
        var limiter = _CreateLimiter();
        var allowed = await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // when
        var act = () => allowed.ThrowIfRejected();

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_refuse_to_reset_a_result_without_a_reset_token()
    {
        // given
        var limiter = _CreateLimiter();
        var stub = new AttemptResult(_Purpose, count: 1, limit: 5, retryAfter: TimeSpan.FromSeconds(30));

        // when
        var act = async () => await limiter.ResetAsync(stub, AbortToken);

        // then
        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("attempt");
    }

    [Theory]
    [InlineData("", _Subject)]
    [InlineData(_Purpose, "")]
    public async Task should_reject_empty_purpose_or_subject(string purpose, string subject)
    {
        // given
        var limiter = _CreateLimiter();

        // when
        var act = async () => await limiter.AcquireAsync(purpose, subject, _FivePerMinute, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_report_the_limiter_unavailable_without_the_store_text_when_the_counter_store_fails()
    {
        // given - a store whose own message names the server, as a Redis connection failure does
        var store = Substitute.For<IRemoteCache>();
        var failure = new InvalidOperationException("It was not possible to connect to redis-prod-01:6379");
        store
            .IncrementAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<long>>(_ => throw failure);
        var limiter = _CreateLimiter(cache: store);

        // when
        var act = async () => await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // then
        var thrown = (await act.Should().ThrowAsync<AttemptLimiterUnavailableException>()).Which;
        thrown.Purpose.Should().Be(_Purpose);
        thrown.InnerException.Should().BeSameAs(failure);
        thrown.Message.Should().NotContain("redis-prod-01");
        thrown.Should().BeAssignableTo<UnavailableException>();
        thrown.Error.Should().Be(Error.Unavailable());

        var failures = new List<AttemptStoreFailureContext>();
        var policy = new AttemptAcquireOptions
        {
            StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
            OnStoreUnavailable = failures.Add,
        };
        var fallback = await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, policy, AbortToken);
        fallback.IsFailOpen.Should().BeTrue();
        failures.Should().ContainSingle(f => !f.IsTimeout && f.Purpose == _Purpose);
    }

    [Fact]
    public async Task should_report_the_limiter_unavailable_when_a_reset_cannot_reach_the_counter_store()
    {
        // given
        var limiter = _CreateLimiter();
        var attempt = await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);
        var store = Substitute.For<IRemoteCache>();
        store
            .RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ => throw new TimeoutException("redis timed out"));
        var failingLimiter = _CreateLimiter(cache: store);

        // when
        var act = async () => await failingLimiter.ResetAsync(attempt, AbortToken);

        // then
        (await act.Should().ThrowAsync<AttemptLimiterUnavailableException>()).Which.Purpose.Should().Be(_Purpose);
    }

    [Fact]
    public async Task should_surface_the_callers_cancellation_as_cancellation()
    {
        // given
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var store = Substitute.For<IRemoteCache>();
        store
            .IncrementAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<long>>(call => throw new OperationCanceledException(call.Arg<CancellationToken>()));
        var limiter = _CreateLimiter(cache: store);

        // when
        var act = async () => await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, cancellation.Token);

        // then - an aborted request is reported as aborted, not as a store outage
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_anchor_the_window_to_first_use_and_lock_from_the_final_permit()
    {
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(3, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(2) };
        (await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(0);
        (await _cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);

        _timeProvider.Advance(TimeSpan.FromSeconds(49));
        var start = _timeProvider.GetUtcNow();
        var first = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        first.RetryAfter.Should().Be(quota.Window);
        _timeProvider.Advance(TimeSpan.FromSeconds(50));
        var second = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        second.RetryAfter.Should().Be(TimeSpan.FromSeconds(10));
        _timeProvider.Advance(TimeSpan.FromSeconds(9));
        var last = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        last.IsAllowed.Should().BeTrue();
        last.Remaining.Should().Be(0);
        last.RetryAfter.Should().Be(TimeSpan.FromMinutes(2));

        _timeProvider.Advance(TimeSpan.FromSeconds(119));
        var raised = new AttemptQuota(10, quota.Window) { Lockout = TimeSpan.FromMinutes(10) };
        var refused = await limiter.AcquireAsync(_Purpose, _Subject, raised, AbortToken);
        refused.IsAllowed.Should().BeFalse();
        refused.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));
        var snapshot = await limiter.PeekAsync(_Purpose, _Subject, raised, AbortToken);
        snapshot.WindowStartsAt.Should().Be(start);
        snapshot.WindowEndsAt.Should().Be(start.AddSeconds(179));
        snapshot.Count.Should().Be(4);
        snapshot.IsLockedOut.Should().BeTrue();
        snapshot.RetryAfter.Should().Be(refused.RetryAfter);

        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        (await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_expire_an_unspent_window_and_keep_fixed_budgets_separate()
    {
        var limiter = _CreateLimiter();
        var quota = _FivePerMinute with { Lockout = TimeSpan.FromSeconds(10) };
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        (await limiter.PeekAsync(_Purpose, _Subject, _FivePerMinute, AbortToken)).Count.Should().Be(0);
        _timeProvider.Advance(TimeSpan.FromSeconds(59));
        (await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(2);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        (await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(0);
        (await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_only_clear_the_exact_rolling_charge_even_after_recreation_at_the_same_instant()
    {
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromSeconds(10) };
        var original = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        original.RetryAfter.Should().Be(TimeSpan.FromSeconds(10));
        await limiter.ResetAsync(original, AbortToken);
        var fresh = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        fresh.IsAllowed.Should().BeTrue();
        fresh.ResetToken.Should().NotBe(original.ResetToken);
        await limiter.ResetAsync(original, AbortToken);
        var refused = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        refused.IsAllowed.Should().BeFalse();
        await limiter.ResetAsync(fresh, AbortToken);
        (await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(2);

        _timeProvider.Advance(TimeSpan.FromSeconds(10));
        (await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).IsAllowed.Should().BeTrue();
        (await limiter.ResetAsync(_Purpose, _Subject, quota, AbortToken)).Should().BeTrue();
        (await limiter.ResetAsync(_Purpose, _Subject, quota, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_preserve_a_concurrent_rolling_charge_when_a_success_resets()
    {
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(5, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(1) };
        var first = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var charges = Enumerable
            .Range(0, 32)
            .Select(async _ =>
            {
                await start.Task;
                return await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
            })
            .ToArray();
        var reset = resetAsync();
        start.SetResult();
        var results = await Task.WhenAll(charges);
        await reset;

        var snapshot = await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken);
        snapshot.Count.Should().BeOneOf(32L, 33L);
        results.Select(r => r.Count).Should().BeEquivalentTo(Enumerable.Range(0, 32).Select(i => snapshot.Count - i));
        results.Count(r => r.IsAllowed).Should().Be(snapshot.Count == 32 ? 5 : 4);

        async Task resetAsync()
        {
            await start.Task;
            await limiter.ResetAsync(first, AbortToken);
        }
    }

    [Fact]
    public async Task should_never_turn_a_refusal_or_invalid_input_into_a_fail_open_admission()
    {
        var limiter = _CreateLimiter();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1));
        var options = new AttemptAcquireOptions { StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen };
        await limiter.AcquireAsync(_Purpose, _Subject, quota, options, AbortToken);
        var denied = await limiter.AcquireAsync(_Purpose, _Subject, quota, options, AbortToken);
        denied.IsAllowed.Should().BeFalse();
        denied.IsFailOpen.Should().BeFalse();
        var invalid = async () => await limiter.AcquireAsync(_Purpose, "", quota, options, AbortToken);
        await invalid.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_bound_direct_store_waits_and_report_an_unknown_charge_without_resetting()
    {
        var cache = Substitute.For<IRemoteCache>();
        var pending = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken storeToken = default;
        cache
            .IncrementAsync(Arg.Any<string>(), 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                storeToken = call.Arg<CancellationToken>();
                return new ValueTask<long>(pending.Task);
            });
        var limiter = _CreateLimiter(cache: cache);
        var failures = new List<AttemptStoreFailureContext>();
        var policy = new AttemptAcquireOptions
        {
            StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
            StoreTimeout = TimeSpan.FromMilliseconds(20),
            OnStoreUnavailable = failures.Add,
        };
        var result = await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, policy, AbortToken);
        storeToken.IsCancellationRequested.Should().BeTrue();
        pending.SetException(new TimeoutException("late store failure"));
        result.IsAllowed.Should().BeTrue();
        result.IsFailOpen.Should().BeTrue();
        result.Count.Should().Be(0);
        result.Remaining.Should().Be(0);
        result.RetryAfter.Should().Be(TimeSpan.Zero);
        result.ResetToken.Should().BeNull();
        await limiter.ResetAsync(result, AbortToken);
        await cache.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        failures.Should().ContainSingle(f => f.IsTimeout && f.Purpose == _Purpose);
    }

    [Fact]
    public async Task should_propagate_in_flight_caller_cancellation_even_when_direct_calls_fail_open()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var cache = Substitute.For<IRemoteCache>();
        var pending = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        cache
            .IncrementAsync(Arg.Any<string>(), 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<long>(pending.Task));
        var options = new AttemptAcquireOptions
        {
            StoreTimeout = TimeSpan.FromMinutes(1),
            StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen,
        };
        var task = _CreateLimiter(cache: cache)
            .AcquireAsync(_Purpose, _Subject, _FivePerMinute, options, cancellation.Token)
            .AsTask();
        await cancellation.CancelAsync();
        var act = async () => await task;
        await act.Should().ThrowAsync<OperationCanceledException>();
        pending.SetResult(1);
    }

    [Fact]
    public async Task should_fail_closed_on_a_direct_timeout_and_cancel_the_store_operation()
    {
        var cache = Substitute.For<IRemoteCache>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cache
            .IncrementAsync(Arg.Any<string>(), 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => blockUntilCancelledAsync(call.Arg<CancellationToken>()));
        var limiter = _CreateLimiter(cache: cache);
        var options = new AttemptAcquireOptions { StoreTimeout = TimeSpan.FromMilliseconds(20) };
        var act = async () => await limiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, options, AbortToken);
        (await act.Should().ThrowAsync<AttemptLimiterUnavailableException>())
            .Which.InnerException.Should()
            .BeOfType<TimeoutException>();
        await stopped.Task.WaitAsync(AbortToken);

        async ValueTask<long> blockUntilCancelledAsync(CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() =>
            {
                pending.TrySetCanceled(cancellationToken);
                stopped.SetResult();
            });
            return await pending.Task;
        }
    }

    [Fact]
    public async Task should_store_rolling_attempts_as_primitive_cache_values_without_custom_type_serialization()
    {
        // given - a cache refusing non-primitive types, matching MessagePack ContractlessStandardResolver and AOT JSON
        var primitiveOnlyCache = PrimitiveOnlyCacheProxy.Wrap(_cache);
        var limiter = _CreateLimiter(cache: primitiveOnlyCache);
        var quota = new AttemptQuota(2, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(5) };

        // when
        var first = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var second = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var third = await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        var peeked = await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken);

        // then
        first.IsAllowed.Should().BeTrue();
        first.Count.Should().Be(1);
        second.IsAllowed.Should().BeTrue();
        second.Count.Should().Be(2);
        second.RetryAfter.Should().Be(TimeSpan.FromMinutes(5));
        third.IsAllowed.Should().BeFalse();
        third.Count.Should().Be(3);
        peeked.IsLockedOut.Should().BeTrue();
        peeked.Count.Should().Be(3);

        // Targeted reset of earlier attempt leaves the newer attempt intact; reset of latest clears the budget.
        await limiter.ResetAsync(first, AbortToken);
        (await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(3);
        await limiter.ResetAsync(third, AbortToken);
        (await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken)).Count.Should().Be(0);
    }

    [Fact]
    public async Task should_handle_large_fixed_windows_and_pre_epoch_clocks_without_overflow_or_skew()
    {
        // given - a valid large fixed window exceeding DateTimeOffset.MaxValue when added to current Unix time
        var limiter = _CreateLimiter();
        var hugeQuota = new AttemptQuota(5, TimeSpan.FromDays(3_000_000));

        // when
        var hugeAttempt = await limiter.AcquireAsync(_Purpose, _Subject, hugeQuota, AbortToken);
        var hugePeek = await limiter.PeekAsync(_Purpose, _Subject, hugeQuota, AbortToken);
        var hugeReset = await limiter.ResetAsync(_Purpose, _Subject, hugeQuota, AbortToken);

        // then
        hugeAttempt.IsAllowed.Should().BeTrue();
        hugeAttempt.Count.Should().Be(1);
        hugeAttempt.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero);
        hugePeek.Count.Should().Be(1);
        hugePeek.WindowEndsAt.Should().Be(DateTimeOffset.MaxValue);
        hugeReset.Should().BeTrue();

        // given - a clock before the Unix epoch (1969-12-31T23:59:59Z, Unix = -1) with a 60s fixed window
        var preEpochTime = new FakeTimeProvider(new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero));
        using var preEpochCache = new InMemoryCache(preEpochTime, new InMemoryCacheOptions());
        var services = new ServiceCollection();
        services.AddSingleton<ICache>(preEpochCache);
        services.AddSingleton<TimeProvider>(preEpochTime);
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();
        var preEpochLimiter = provider.GetRequiredService<IAttemptLimiter>();

        // when
        var beforeEpoch = await preEpochLimiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);
        var beforePeek = await preEpochLimiter.PeekAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);
        preEpochTime.Advance(TimeSpan.FromSeconds(2)); // 1970-01-01T00:00:01Z (new window 0)
        var afterEpoch = await preEpochLimiter.AcquireAsync(_Purpose, _Subject, _FivePerMinute, AbortToken);

        // then - pre-epoch window [-60, 0) must not collapse into post-epoch window [0, 60)
        beforePeek.WindowStartsAt.Should().Be(new DateTimeOffset(1969, 12, 31, 23, 59, 0, TimeSpan.Zero));
        beforePeek.WindowEndsAt.Should().Be(DateTimeOffset.UnixEpoch);
        beforeEpoch.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));
        afterEpoch.Count.Should().Be(1, "the post-epoch window is a distinct bucket from the pre-epoch window");
    }

    [Fact]
    public async Task should_surface_unavailable_when_rolling_attempt_cache_payload_is_corrupted()
    {
        // given - seed a rolling attempt key and overwrite its cache value with a corrupted payload
        var rollingQuota = new AttemptQuota(3, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(5) };
        var limiter = _CreateLimiter();
        var seeded = await limiter.AcquireAsync(_Purpose, _Subject, rollingQuota, AbortToken);
        var cacheKey = seeded.RollingReset!.Value.Key;
        cacheKey.Should().Contain(":rolling-v2:");
        await _cache.UpsertAsync(cacheKey, "corrupted-payload", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var acquireAct = async () => await limiter.AcquireAsync(_Purpose, _Subject, rollingQuota, AbortToken);
        var peekAct = async () => await limiter.PeekAsync(_Purpose, _Subject, rollingQuota, AbortToken);

        // then
        (
            await acquireAct.Should().ThrowAsync<AttemptLimiterUnavailableException>()
        ).WithInnerException<FormatException>();
        (await peekAct.Should().ThrowAsync<AttemptLimiterUnavailableException>()).WithInnerException<FormatException>();
    }

    [Fact]
    public async Task should_miss_cleanly_on_legacy_rolling_key_and_charge_under_rolling_v2_key()
    {
        // given - a pre-deploy serialized RollingAttempt living under the legacy :rolling: key segment
        var rollingQuota = new AttemptQuota(3, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(5) };
        var limiter = _CreateLimiter();
        var fingerprinter = new AttemptSubjectFingerprinter(
            Options.Create(new AttemptLimiterOptions { SubjectKey = _SubjectKey })
        );
        var fingerprint = fingerprinter.Compute(_Purpose, _Subject);
        var legacyKey = $"attempts:{AttemptSubjectFingerprinter.KeyVersion}:{_Purpose}:60:rolling:{fingerprint}";
        await _cache.UpsertAsync(legacyKey, "{\"Count\":2}", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var peek = await limiter.PeekAsync(_Purpose, _Subject, rollingQuota, AbortToken);
        var acquired = await limiter.AcquireAsync(_Purpose, _Subject, rollingQuota, AbortToken);

        // then - legacy payload is ignored cleanly and new writes use the :rolling-v2: key
        peek.Count.Should().Be(0);
        acquired.IsAllowed.Should().BeTrue();
        acquired.Count.Should().Be(1);
        acquired.RollingReset!.Value.Key.Should().Contain(":rolling-v2:");
    }

    [Fact]
    public async Task should_peek_active_rolling_lockout_when_clock_skews_backward_past_lockout()
    {
        // given — node A runs attempt 1 at T+2s, node B runs the locking attempt 2 at T with a 1s lockout
        var nodeAClock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 25, 10, 0, 12, TimeSpan.Zero));
        var nodeBClock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 25, 10, 0, 10, TimeSpan.Zero));
        using var sharedCache = new InMemoryCache(nodeBClock, new InMemoryCacheOptions());

        var nodeA = _CreateLimiter(cache: sharedCache, timeProvider: nodeAClock);
        var nodeB = _CreateLimiter(cache: sharedCache, timeProvider: nodeBClock);
        var quota = new AttemptQuota(2, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromSeconds(1) };

        (await nodeA.AcquireAsync(_Purpose, _Subject, quota, AbortToken)).IsAllowed.Should().BeTrue();
        var locking = await nodeB.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        locking.IsAllowed.Should().BeTrue();

        // when
        var snapshot = await nodeB.PeekAsync(_Purpose, _Subject, quota, AbortToken);

        // then
        snapshot.Count.Should().Be(2);
        snapshot.IsLockedOut.Should().BeTrue();
        snapshot.WindowEndsAt.Should().BeAfter(snapshot.WindowStartsAt);
        snapshot.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_defensively_clamp_skewed_stored_rolling_entry_on_peek_and_preserve_normal_start()
    {
        // given — a skewed cache entry whose StartedAt is after EndsAt while EndsAt is still after now
        var quota = new AttemptQuota(2, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromSeconds(1) };
        var limiter = _CreateLimiter();
        var fingerprinter = new AttemptSubjectFingerprinter(
            Options.Create(new AttemptLimiterOptions { SubjectKey = _SubjectKey })
        );
        var fingerprint = fingerprinter.Compute(_Purpose, _Subject);
        var key = $"attempts:{AttemptSubjectFingerprinter.KeyVersion}:{_Purpose}:60:rolling-v2:{fingerprint}";
        var now = _timeProvider.GetUtcNow();
        var skewed = new RollingAttempt(
            Guid.NewGuid(),
            Count: 2,
            StartedAt: now.AddSeconds(2),
            EndsAt: now.AddSeconds(1),
            LockedLimit: 2
        );
        await _cache.UpsertAsync(key, skewed.Encode(), TimeSpan.FromSeconds(5), AbortToken);

        // when
        var skewedPeek = await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken);

        // then — defensive clamp returns a valid snapshot instead of throwing AttemptLimiterUnavailableException
        skewedPeek.Count.Should().Be(2);
        skewedPeek.WindowStartsAt.Should().Be(now);
        skewedPeek.WindowEndsAt.Should().Be(now.AddSeconds(1));
        skewedPeek.RetryAfter.Should().Be(TimeSpan.FromSeconds(1));

        // and under normal forward time progression, original StartedAt is preserved
        await limiter.ResetAsync(_Purpose, _Subject, quota, AbortToken);
        await limiter.AcquireAsync(_Purpose, _Subject, quota, AbortToken);
        _timeProvider.Advance(TimeSpan.FromSeconds(10));
        var normalPeek = await limiter.PeekAsync(_Purpose, _Subject, quota, AbortToken);
        normalPeek.WindowStartsAt.Should().Be(now);
        normalPeek.WindowEndsAt.Should().Be(now.AddMinutes(1));
    }

#pragma warning disable CA1852 // Cannot seal: DispatchProxy subclasses this type when the proxy is created.
    private class PrimitiveOnlyCacheProxy : System.Reflection.DispatchProxy
#pragma warning restore CA1852
    {
        private ICache _inner = null!;

        public static IRemoteCache Wrap(ICache inner)
        {
            var proxy = Create<IRemoteCache, PrimitiveOnlyCacheProxy>();
            ((PrimitiveOnlyCacheProxy)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod ?? throw new InvalidOperationException("No target method.");
            if (method.IsGenericMethod)
            {
                foreach (var typeArg in method.GetGenericArguments())
                {
                    if (
                        typeArg != typeof(string)
                        && typeArg != typeof(byte[])
                        && typeArg != typeof(long)
                        && typeArg != typeof(double)
                    )
                    {
                        throw new NotSupportedException(
                            $"Type '{typeArg.Name}' is not a primitive cache value and cannot be serialized."
                        );
                    }
                }
            }

            return method.Invoke(_inner, System.Reflection.BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    private IAttemptLimiter _CreateLimiter(
        string? subjectKey = null,
        ICache? cache = null,
        TimeProvider? timeProvider = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(cache ?? _cache);
        services.AddSingleton<TimeProvider>(timeProvider ?? _timeProvider);
        services.AddAttemptLimiter(options => options.SubjectKey = subjectKey ?? _SubjectKey);

        return services.BuildServiceProvider().GetRequiredService<IAttemptLimiter>();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _cache.Dispose();
        await base.DisposeAsyncCore();
    }
}
