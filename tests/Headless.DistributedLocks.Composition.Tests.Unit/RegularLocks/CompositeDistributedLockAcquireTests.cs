// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests.RegularLocks;

public sealed class CompositeDistributedLockAcquireTests : TestBase
{
    [Fact]
    public async Task should_reject_null_resource_sequence_before_calling_provider()
    {
        var provider = _CreateProvider();

        var act = async () => await provider.TryAcquireAllAsync(null!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
        await _AssertProviderNotCalledAsync(provider);
    }

    [Fact]
    public async Task should_validate_complete_resource_set_before_calling_provider()
    {
        var provider = _CreateProvider();
        IEnumerable<string>[] invalidSets =
        [
            [],
            [null!],
            [""],
            ["  "],
        ];

        foreach (var invalidSet in invalidSets)
        {
            var act = async () => await provider.TryAcquireAllAsync(invalidSet, cancellationToken: AbortToken);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        await _AssertProviderNotCalledAsync(provider);
    }

    [Theory]
    [InlineData(-1000)]
    [InlineData(int.MaxValue)]
    public async Task should_validate_acquire_timeout_before_calling_provider(int timeoutMs)
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAllAsync(
                ["A"],
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMilliseconds(timeoutMs) },
                AbortToken
            );

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await _AssertProviderNotCalledAsync(provider);
    }

    [Fact]
    public async Task should_allow_infinite_acquire_timeout()
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAllAsync(
                ["A"],
                new DistributedLockAcquireOptions { AcquireTimeout = Timeout.InfiniteTimeSpan },
                AbortToken
            );

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_enumerate_once_and_acquire_distinct_resources_in_ordinal_order()
    {
        var provider = _CreateProvider();
        List<string> calls = [];
        var enumerationCount = 0;

        IEnumerable<string> Resources()
        {
            enumerationCount++;
            yield return "B";
            yield return "A";
            yield return "B";
        }

        _StubAcquire(provider, (resource, _, _) =>
        {
            calls.Add(resource);
            return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
        });

        var result = await provider.TryAcquireAllAsync(Resources(), cancellationToken: AbortToken);

        result.Should().NotBeNull();
        result!.Resource.Should().Be("A+B");
        enumerationCount.Should().Be(1);
        calls.Should().Equal("A", "B");
    }

    [Fact]
    public async Task should_return_original_child_for_single_canonical_resource()
    {
        var provider = _CreateProvider();
        await using var child = new CompositeTestLease("A", fencingToken: new LockFencingToken(42));
        _StubAcquire(provider, (_, _, _) => Task.FromResult<IDistributedLease?>(child));

        var result = await provider.TryAcquireAllAsync(["A", "A"], cancellationToken: AbortToken);

        result.Should().BeSameAs(child);
        result!.LeaseId.Should().Be(child.LeaseId);
        result.FencingToken.Should().Be(new LockFencingToken(42));
        await provider
            .Received(1)
            .TryAcquireAsync("A", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_share_one_budget_across_child_acquisitions(bool useProviderDefault)
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<TimeSpan?> observedTimeouts = [];

        if (useProviderDefault)
        {
            provider.DefaultAcquireTimeout.Returns(TimeSpan.FromSeconds(10));
        }

        _StubAcquire(provider, (resource, options, _) =>
        {
            observedTimeouts.Add(options.AcquireTimeout);

            if (string.Equals(resource, "A", StringComparison.Ordinal))
            {
                timeProvider.Advance(TimeSpan.FromSeconds(3));
            }

            return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
        });

        var acquireOptions = useProviderDefault
            ? null
            : new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) };

        var result = await provider.TryAcquireAllAsync(["A", "B"], acquireOptions, AbortToken);

        result.Should().NotBeNull();
        observedTimeouts.Should().Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task should_give_every_canonical_child_one_zero_timeout_attempt()
    {
        var provider = _CreateProvider();
        List<(string Resource, TimeSpan? Timeout)> attempts = [];
        _StubAcquire(provider, (resource, options, _) =>
        {
            attempts.Add((resource, options.AcquireTimeout));
            return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
        });

        var result = await provider.TryAcquireAllAsync(
            ["B", "A", "B"],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().NotBeNull();
        attempts.Select(static attempt => attempt.Resource).Should().Equal("A", "B");
        attempts.Select(static attempt => attempt.Timeout).Should().OnlyContain(timeout => timeout == TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_release_and_dispose_held_children_when_later_acquire_fails(bool releaseOnDispose)
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events);
        _StubAcquireAB(provider, first, second: (IDistributedLease?)null);

        var options = releaseOnDispose ? null : new DistributedLockAcquireOptions { ReleaseOnDispose = false };
        var result = await provider.TryAcquireAllAsync(["A", "B"], options, AbortToken);

        result.Should().BeNull();
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_renew_held_child_at_half_ttl_while_later_acquire_is_pending()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        await using var first = new CompositeTestLease("A");
        await using var second = new CompositeTestLease("B");
        var secondStarted = _Tcs();
        var secondResult = _Tcs<IDistributedLease?>();
        _StubAcquireAB(provider, first, _ => _BlockSecondAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(5)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await CompositeTestScheduler.DrainUntilAsync(() => first.RenewalCount == 1);
        secondResult.SetResult(second);

        var result = await acquireTask.Bounded();

        result.Should().NotBeNull();
        first.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_renewal_cadence_across_multiple_later_child_acquisitions()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        var leases = new Dictionary<string, CompositeTestLease>(StringComparer.Ordinal)
        {
            ["A"] = new("A"),
            ["B"] = new("B"),
            ["C"] = new("C"),
            ["D"] = new("D"),
        };
        var started = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        var results = new Dictionary<string, TaskCompletionSource<IDistributedLease?>>(StringComparer.Ordinal);
        string[] pending = ["B", "C", "D"];

        foreach (var resource in pending)
        {
            started[resource] = _Tcs();
            results[resource] = _Tcs<IDistributedLease?>();
        }

        _StubAcquire(provider, (resource, _, _) =>
        {
            if (string.Equals(resource, "A", StringComparison.Ordinal))
            {
                return Task.FromResult<IDistributedLease?>(leases[resource]);
            }

            started[resource].TrySetResult();
            return results[resource].Task;
        });

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B", "C", "D"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await started["B"].Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(5)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        results["B"].SetResult(leases["B"]);
        await started["C"].Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(1)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        await CompositeTestScheduler.DrainUntilAsync(() => leases["A"].RenewalCount == 1);
        results["C"].SetResult(leases["C"]);
        await started["D"].Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        results["D"].SetResult(leases["D"]);

        (await acquireTask).Should().NotBeNull();
        leases["A"].RenewalCount.Should().Be(1);
        leases["B"].RenewalCount.Should().Be(1);
        leases["C"].RenewalCount.Should().Be(0);
    }

    [Fact]
    public async Task should_return_null_after_fake_deadline_and_reverse_rollback()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events);
        var secondStarted = _Tcs();
        _StubAcquireAB(provider, first, ct => _ReturnNullAfterCancellationAsync(secondStarted, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        var result = await acquireTask.Bounded();

        result.Should().BeNull();
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_cancel_and_drain_blocked_renewal_before_deadline_rollback_returns_null()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
        var renewalStarted = _Tcs();
        var renewalCancelled = _Tcs();
        await using var first = new CompositeTestLease("A", events, renewal: (_, cancellationToken) =>
            _BlockRenewalUntilCancellationAsync(renewalStarted, renewalCancelled, cancellationToken)
        );
        var secondStarted = _Tcs();
        _StubAcquireAB(provider, first, ct => _ReturnNullAfterCancellationAsync(secondStarted, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = TimeSpan.FromSeconds(10),
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(5)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await renewalStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var result = await acquireTask.Bounded();

        result.Should().BeNull();
        renewalCancelled.Task.IsCompleted.Should().BeTrue();
        first.RenewalCount.Should().Be(1);
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_skip_formation_renewal_for_infinite_ttl()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        await using var first = new CompositeTestLease("A");
        await using var second = new CompositeTestLease("B");
        var secondStarted = _Tcs();
        var secondResult = _Tcs<IDistributedLease?>();
        _StubAcquireAB(provider, first, _ => _BlockSecondAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = Timeout.InfiniteTimeSpan,
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromDays(1));
        await Task.Yield();
        first.RenewalCount.Should().Be(0);
        secondResult.SetResult(second);

        (await acquireTask).Should().NotBeNull();
        first.RenewalCount.Should().Be(0);
    }

    [Fact]
    public async Task should_cap_formation_renewal_cadence_at_one_minute()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        await using var first = new CompositeTestLease("A");
        await using var second = new CompositeTestLease("B");
        var secondStarted = _Tcs();
        var secondResult = _Tcs<IDistributedLease?>();
        _StubAcquireAB(provider, first, _ => _BlockSecondAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromMinutes(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromMinutes(1)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(59));
        await Task.Yield();
        first.RenewalCount.Should().Be(0);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await CompositeTestScheduler.DrainUntilAsync(() => first.RenewalCount == 1);
        secondResult.SetResult(second);

        (await acquireTask).Should().NotBeNull();
    }

    [Fact]
    public async Task should_capture_late_child_and_roll_back_in_reverse_when_held_child_is_lost()
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events, canObserveLoss: true);
        await using var second = new CompositeTestLease("B", events);
        var secondStarted = _Tcs();
        _StubAcquireAB(provider, first, ct => _ReturnLateAfterCancellationAsync(secondStarted, second, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
                Monitoring = LockMonitoringMode.AutoExtend,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        first.MarkLost();

        var act = async () => await acquireTask.Bounded();

        await act.Should().ThrowAsync<LockHandleLostException>().Where(exception => exception.Resource == "A");
        events.Should().Equal("release:B", "dispose:B", "release:A", "dispose:A");
    }

    [Fact]
    public async Task should_prefer_caller_cancellation_and_roll_back_a_late_child()
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events);
        await using var second = new CompositeTestLease("B", events);
        var secondStarted = _Tcs();
        using var callerSource = new CancellationTokenSource();
        _StubAcquireAB(provider, first, ct => _ReturnLateAfterCancellationAsync(secondStarted, second, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions { AcquireTimeout = Timeout.InfiniteTimeSpan },
            callerSource.Token
        );

        await secondStarted.Task.Bounded();
        await callerSource.CancelAsync();
        var act = async () => await acquireTask.Bounded();

        await act.Should().ThrowAsync<OperationCanceledException>();
        events.Should().Equal("release:B", "dispose:B", "release:A", "dispose:A");
    }

    [Fact]
    public async Task should_flatten_later_child_fault_after_caller_cancellation()
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events);
        var secondStarted = _Tcs();
        var providerError = new InvalidOperationException("acquire failed while draining");
        using var callerSource = new CancellationTokenSource();
        _StubAcquireAB(provider, first, ct => _ThrowAfterCancellationAsync(secondStarted, providerError, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions { AcquireTimeout = Timeout.InfiniteTimeSpan },
            callerSource.Token
        );

        await secondStarted.Task.Bounded();
        await callerSource.CancelAsync();

        await _AssertCancellationWithSecondaryFaultAsync(
            async () => await acquireTask.Bounded(),
            providerError,
            callerSource.Token
        );
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_abort_and_report_lost_handle_when_mid_flight_renewal_returns_false()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events, renewResult: false);
        var secondStarted = _Tcs();
        _StubAcquireAB(provider, first, ct => _ReturnNullAfterCancellationAsync(secondStarted, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(5)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var act = async () => await acquireTask.Bounded();

        await act.Should().ThrowAsync<LockHandleLostException>().Where(exception => exception.Resource == "A");
        first.RenewalCount.Should().Be(1);
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_renew_all_held_children_concurrently_and_report_failed_child_before_reverse_rollback()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
        var renewalsStarted = 0;
        var allRenewalsStarted = _Tcs();
        await using var first = new CompositeTestLease("A", events, renewal: (_, cancellationToken) =>
            RenewAfterAllStartedAsync(true, cancellationToken)
        );
        await using var second = new CompositeTestLease("B", events, renewal: (_, cancellationToken) =>
            RenewAfterAllStartedAsync(false, cancellationToken)
        );
        var thirdStarted = _Tcs();

        async Task<bool> RenewAfterAllStartedAsync(bool result, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref renewalsStarted) == 2)
            {
                allRenewalsStarted.TrySetResult();
            }

            await allRenewalsStarted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }

        _StubAcquire(provider, (resource, _, ct) =>
            resource switch
            {
                "A" => Task.FromResult<IDistributedLease?>(first),
                "B" => Task.FromResult<IDistributedLease?>(second),
                _ => _ReturnNullAfterCancellationAsync(thirdStarted, ct),
            }
        );

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B", "C"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await thirdStarted.Task.Bounded();
        // Acquiring B, with A held, already created and dropped a timer of the same length: C's is the second.
        await timeProvider.WhenTimersCreated(2).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await allRenewalsStarted.Task.Bounded();
        var act = async () => await acquireTask.Bounded();

        await act.Should().ThrowAsync<LockHandleLostException>().Where(exception => exception.Resource == "B");
        first.RenewalCount.Should().Be(1);
        second.RenewalCount.Should().Be(1);
        events.Should().Equal("release:B", "dispose:B", "release:A", "dispose:A");
    }

    [Fact]
    public async Task should_preserve_mid_flight_renewal_fault_after_rollback()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
        var renewalError = new InvalidOperationException("renew failed");
        await using var first = new CompositeTestLease("A", events, renewalException: renewalError);
        var secondStarted = _Tcs();
        _StubAcquireAB(provider, first, ct => _ReturnNullAfterCancellationAsync(secondStarted, ct));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        await timeProvider.WhenTimerCreated(TimeSpan.FromSeconds(5)).Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var act = async () => await acquireTask.Bounded();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(renewalError);
        events.Should().Equal("release:A", "dispose:A");
    }

    [Fact]
    public async Task should_surface_cleanup_failure_instead_of_returning_null()
    {
        var provider = _CreateProvider();
        var cleanupError = new InvalidOperationException("release failed");
        await using var first = new CompositeTestLease("A", releaseException: cleanupError);
        _StubAcquireAB(provider, first, second: (IDistributedLease?)null);

        var act = async () => await provider.TryAcquireAllAsync(["A", "B"], cancellationToken: AbortToken);

        // Cleanup failures carry LockCleanupFailedException so that catch (DistributedLockException) -- the catch-all
        // the package documents on its exception hierarchy -- sees them. The storage exception is preserved on
        // Failures and InnerException rather than being thrown raw, which would have escaped that catch.
        var assertion = await act.Should().ThrowAsync<LockCleanupFailedException>();
        assertion.Which.Failures.Should().ContainSingle().Which.Should().BeSameAs(cleanupError);
        assertion.Which.InnerException.Should().BeSameAs(cleanupError);
        assertion.Which.Should().BeAssignableTo<DistributedLockException>();
    }

    [Fact]
    public async Task should_aggregate_primary_acquire_fault_before_cleanup_fault()
    {
        var provider = _CreateProvider();
        var primary = new InvalidOperationException("acquire failed");
        var cleanup = new IOException("release failed");
        await using var first = new CompositeTestLease("A", releaseException: cleanup);
        _StubAcquireAB(provider, first, _ => Task.FromException<IDistributedLease?>(primary));

        var act = async () => await provider.TryAcquireAllAsync(["A", "B"], cancellationToken: AbortToken);

        var exception = (await act.Should().ThrowAsync<AggregateException>()).Which;
        exception.InnerExceptions.Should().Equal(primary, cleanup);
    }

    [Fact]
    public async Task should_roll_back_all_children_when_mixed_observability_prevents_composite_construction()
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events);
        await using var second = new CompositeTestLease("B", events, canObserveLoss: true);
        _StubAcquireAB(provider, first, second);

        var act = async () => await provider.TryAcquireAllAsync(["A", "B"], cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        events.Should().Equal("release:B", "dispose:B", "release:A", "dispose:A");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task should_not_return_composite_when_final_child_is_lost_before_or_while_linking_tokens(
        int? markLostOnTokenRead
    )
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("A", events, canObserveLoss: true);
        await using var second = new CompositeTestLease(
            "B",
            events,
            canObserveLoss: true,
            markLostOnTokenRead: markLostOnTokenRead
        );

        if (markLostOnTokenRead is null)
        {
            second.MarkLost();
        }

        _StubAcquireAB(provider, first, second);

        var act = async () => await provider.TryAcquireAllAsync(["A", "B"], cancellationToken: AbortToken);

        await act.Should().ThrowAsync<LockHandleLostException>().Where(exception => exception.Resource == "B");
        events.Should().Equal("release:B", "dispose:B", "release:A", "dispose:A");
    }

    [Fact]
    public async Task should_preserve_first_child_fault_after_caller_cancellation_as_secondary_error()
    {
        var provider = _CreateProvider();
        var providerCallStarted = _Tcs();
        var providerResult = _Tcs<IDistributedLease?>();
        var providerError = new InvalidOperationException("acquire failed");
        using var callerSource = new CancellationTokenSource();
        _StubAcquire(provider, (_, _, _) =>
        {
            providerCallStarted.TrySetResult();
            return providerResult.Task;
        });

        var acquireTask = provider.TryAcquireAllAsync(["A"], cancellationToken: callerSource.Token);
        await providerCallStarted.Task.Bounded();
        await callerSource.CancelAsync();
        providerResult.TrySetException(providerError);

        await _AssertCancellationWithSecondaryFaultAsync(
            async () => await acquireTask.Bounded(),
            providerError,
            callerSource.Token
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_canonical_resource_on_failure_when_acquire_all(bool tryOnce)
    {
        var provider = _CreateProvider();
        _StubAcquire(provider, (_, _, _) => Task.FromResult<IDistributedLease?>(null));
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = tryOnce ? TimeSpan.Zero : TimeSpan.FromSeconds(10),
        };

        var act = async () => await provider.AcquireAllAsync(["B", "A", "B"], options, AbortToken);

        var exception = (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which;
        exception.Resource.Should().Be("A+B");

        if (tryOnce)
        {
            exception.Message.Should().Contain("first attempt");
        }
    }

    [Fact]
    public async Task should_complete_formation_when_last_child_lands_while_a_renewal_is_in_flight()
    {
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        var renewalStarted = _Tcs();
        var renewalGate = _Tcs<bool>();

        // The held child's renewal is held in flight so the pending acquire can land inside the renewal window --
        // the exact interleaving where the composite must NOT mistake a successful child for an interruption.
        await using var first = new CompositeTestLease("A", renewal: async (_, token) =>
        {
            renewalStarted.TrySetResult();
            return await renewalGate.Task.WaitAsync(token).ConfigureAwait(false);
        });

        await using var second = new CompositeTestLease("B");
        var secondStarted = _Tcs();
        var secondResult = _Tcs<IDistributedLease?>();
        Task<IDistributedLease?>? pendingSecond = null;
        _StubAcquireAB(provider, first, _ => pendingSecond = _BlockSecondAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            ["A", "B"],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromMinutes(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();

        // Fire the renewal cadence, then let B be granted while A's renewal is still outstanding. Awaiting the child
        // and draining the scheduler before releasing the renewal pins the interleaving deterministically: the
        // coordinator observes a COMPLETED child while a renewal is in flight, which it must not mistake for an
        // interrupted wait.
        await timeProvider.WhenTimerCreated(TimeSpan.FromMinutes(1)).Bounded();
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        await renewalStarted.Task.Bounded();
        secondResult.SetResult(second);
        await pendingSecond!.WaitAsync(AbortToken).Bounded();
        await CompositeTestScheduler.DrainUntilAsync(() => first.RenewalCount == 1);
        renewalGate.TrySetResult(true);

        var handle = await acquireTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        handle.Should().NotBeNull();
        handle!.Resource.Should().Be("A+B");
    }

    private static IDistributedLock _CreateProvider(FakeTimeProvider? timeProvider = null)
    {
        var provider = Substitute.For<IDistributedLock>();
        provider.TimeProvider.Returns(timeProvider ?? new FakeTimeProvider());
        provider.DefaultAcquireTimeout.Returns(TimeSpan.FromSeconds(30));
        provider.DefaultTimeUntilExpires.Returns(TimeSpan.FromMinutes(20));
        return provider;
    }

    private static Task _AssertProviderNotCalledAsync(IDistributedLock provider) =>
        provider
            .DidNotReceive()
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());

    private static void _StubAcquire(
        IDistributedLock provider,
        Func<string, DistributedLockAcquireOptions, CancellationToken, Task<IDistributedLease?>> handler
    ) =>
        provider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                handler(
                    call.ArgAt<string>(0),
                    call.ArgAt<DistributedLockAcquireOptions>(1),
                    call.ArgAt<CancellationToken>(2)
                )
            );

    private static void _StubAcquireAB(IDistributedLock provider, IDistributedLease first, IDistributedLease? second) =>
        _StubAcquireAB(provider, first, _ => Task.FromResult(second));

    private static void _StubAcquireAB(
        IDistributedLock provider,
        IDistributedLease first,
        Func<CancellationToken, Task<IDistributedLease?>> second
    ) =>
        _StubAcquire(provider, (resource, _, ct) =>
            string.Equals(resource, "A", StringComparison.Ordinal)
                ? Task.FromResult<IDistributedLease?>(first)
                : second(ct)
        );

    private static async Task _AssertCancellationWithSecondaryFaultAsync(
        Func<Task<IDistributedLease?>> act,
        Exception expectedSecondary,
        CancellationToken expectedToken
    )
    {
        var exception = (await act.Should().ThrowAsync<AggregateException>()).Which;
        exception.InnerExceptions.Should().HaveCount(2);
        exception
            .InnerExceptions[0]
            .Should()
            .BeOfType<OperationCanceledException>()
            .Which.CancellationToken.Should()
            .Be(expectedToken);
        exception.InnerExceptions[1].Should().BeSameAs(expectedSecondary);
    }

    private static TaskCompletionSource _Tcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> _Tcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<IDistributedLease?> _BlockSecondAsync(
        TaskCompletionSource started,
        Task<IDistributedLease?> result
    )
    {
        await Task.Yield();
        started.SetResult();
        return await result.ConfigureAwait(false);
    }

    private static async Task _WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task<IDistributedLease?> _ReturnLateAfterCancellationAsync(
        TaskCompletionSource started,
        IDistributedLease lateChild,
        CancellationToken cancellationToken
    )
    {
        started.SetResult();
        await _WaitForCancellationAsync(cancellationToken).ConfigureAwait(false);
        return lateChild;
    }

    private static async Task<IDistributedLease?> _ReturnNullAfterCancellationAsync(
        TaskCompletionSource started,
        CancellationToken cancellationToken
    )
    {
        await Task.Yield();
        started.SetResult();
        await _WaitForCancellationAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static async Task<IDistributedLease?> _ThrowAfterCancellationAsync(
        TaskCompletionSource started,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        started.TrySetResult();
        await _WaitForCancellationAsync(cancellationToken).ConfigureAwait(false);
        throw exception;
    }

    private static async Task<bool> _BlockRenewalUntilCancellationAsync(
        TaskCompletionSource started,
        TaskCompletionSource cancelled,
        CancellationToken cancellationToken
    )
    {
        var cancellationObserved = _Tcs();
        await using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            cancellationObserved
        );
        started.TrySetResult();
        await cancellationObserved.Task.ConfigureAwait(false);
        cancelled.TrySetResult();
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }
}
