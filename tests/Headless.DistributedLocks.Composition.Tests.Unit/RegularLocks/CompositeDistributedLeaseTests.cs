// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RegularLocks;

public sealed class CompositeDistributedLeaseTests : TestBase
{
    private static readonly DateTimeOffset _AcquiredAt = new(2026, 7, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _Waited = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task should_project_composite_metadata()
    {
        await using var first = new TestLease("a", "lease-a") { RenewalCount = 4 };
        await using var second = new TestLease("b", "lease-b") { RenewalCount = 2 };

        await using var sut = _Create([first, second], releaseOnDispose: false);

        sut.Resource.Should().Be("a+b");
        sut.LeaseId.Should().NotBe(first.LeaseId).And.NotBe(second.LeaseId);
        Guid.TryParseExact(sut.LeaseId, "N", out _).Should().BeTrue();
        sut.FencingToken.Should().BeNull();
        sut.AcquiredAt.Should().Be(_AcquiredAt);
        sut.TimeWaitedForLock.Should().Be(_Waited);
        sut.RenewalCount.Should().Be(2);
        sut.CanObserveLoss.Should().BeFalse();
        sut.LostToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task should_link_loss_from_every_child()
    {
        using var firstLost = new CancellationTokenSource();
        using var secondLost = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", firstLost.Token);
        await using var second = new TestLease("b", "lease-b", secondLost.Token);
        await using var sut = _Create([first, second], releaseOnDispose: false);

        sut.CanObserveLoss.Should().BeTrue();
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        await secondLost.CancelAsync();

        sut.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void should_reject_mixed_loss_observability()
    {
        using var lost = new CancellationTokenSource();
        var children = new IDistributedLease[]
        {
            new TestLease("a", "lease-a", lost.Token),
            new TestLease("b", "lease-b"),
        };

        var act = () => _Create(children);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task should_renew_all_children_and_throw_naming_the_lost_child()
    {
        // Renewals fan out concurrently, so when "b" reports loss, "a" has already been extended by a full lease
        // duration and is still held. Reporting `false` would mean "already lost -- nothing to release" under the
        // IDistributedLease contract, and a caller acting on that would orphan "a" until its TTL expired. Throwing
        // names the lost child and cannot be silently ignored.
        await using var first = new TestLease("a", "lease-a");
        await using var second = new TestLease("b", "lease-b") { Renew = static (_, _) => Task.FromResult(false) };
        await using var sut = _Create([first, second], releaseOnDispose: false);
        var ttl = TimeSpan.FromMinutes(5);

        var act = async () => await sut.RenewAsync(ttl, AbortToken);

        var assertion = await act.Should().ThrowAsync<LockHandleLostException>();
        assertion.Which.Resource.Should().Be("b");
        assertion.Which.LeaseId.Should().Be("lease-b");
        first.RenewCalls.Should().Be(1);
        second.RenewCalls.Should().Be(1);
        first.LastRenewalTtl.Should().Be(ttl);
        second.LastRenewalToken.Should().Be(AbortToken);
    }

    [Fact]
    public async Task should_aggregate_concurrent_renewal_faults()
    {
        var firstError = new InvalidOperationException("first");
        var secondError = new ApplicationException("second");
        await using var first = new TestLease("a", "lease-a")
        {
            Renew = (_, _) => Task.FromException<bool>(firstError),
        };
        await using var second = new TestLease("b", "lease-b")
        {
            Renew = (_, _) => Task.FromException<bool>(secondError),
        };
        await using var sut = _Create([first, second], releaseOnDispose: false);

        var act = async () => await sut.RenewAsync(cancellationToken: AbortToken);

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion.Which.InnerExceptions.Should().ContainInOrder(firstError, secondError);
    }

    [Fact]
    public async Task should_surface_cancellation_without_aggregating_child_cancellations()
    {
        using var cancellation = new CancellationTokenSource();
        var renewalsStarted = 0;
        var allRenewalsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<TimeSpan?, CancellationToken, Task<bool>> renew = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref renewalsStarted) == 2)
            {
                allRenewalsStarted.TrySetResult();
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return true;
        };
        await using var first = new TestLease("a", "lease-a") { Renew = renew };
        await using var second = new TestLease("b", "lease-b") { Renew = renew };
        await using var sut = _Create([first, second], releaseOnDispose: false);

        var renewal = sut.RenewAsync(cancellationToken: cancellation.Token);
        await allRenewalsStarted.Task.Bounded();
        await cancellation.CancelAsync();

        var act = async () => await renewal.Bounded();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_release_in_reverse_and_retry_after_failure()
    {
        var calls = new List<string>();
        var firstAttempt = true;
        var firstError = new InvalidOperationException("release-a");

        await using var first = new TestLease("a", "lease-a")
        {
            Release = () =>
            {
                calls.Add("release:a");

                if (firstAttempt)
                {
                    firstAttempt = false;
                    return Task.FromException(firstError);
                }

                return Task.CompletedTask;
            },
        };

        await using var second = new TestLease("b", "lease-b")
        {
            Release = () =>
            {
                calls.Add("release:b");
                return Task.CompletedTask;
            },
        };

        await using var sut = _Create([first, second], releaseOnDispose: false);

        var firstRelease = async () => await sut.ReleaseAsync();
        var assertion = await firstRelease.Should().ThrowAsync<LockCleanupFailedException>();
        assertion.Which.Failures.Should().ContainSingle().Which.Should().BeSameAs(firstError);
        assertion.Which.InnerException.Should().BeSameAs(firstError);

        await sut.ReleaseAsync();

        calls.Should().ContainInOrder("release:b", "release:a", "release:b", "release:a");
    }

    [Fact]
    public async Task should_release_then_dispose_every_child_in_reverse_order()
    {
        var calls = new List<string>();
        var first = _CreateOrderedLease("a", calls);
        var second = _CreateOrderedLease("b", calls);
        var sut = _Create([first, second], releaseOnDispose: true);

        await sut.DisposeAsync();

        calls.Should().ContainInOrder("release:b", "release:a", "dispose:b", "dispose:a");
    }

    [Fact]
    public async Task should_not_throw_but_still_attempt_every_child_when_dispose_cleanup_fails()
    {
        // Disposal must never throw, matching every other IDistributedLease. `await using` lowers to try/finally,
        // and an exception from a finally block REPLACES the one already in flight — so throwing here would destroy
        // the caller's real exception whenever a release happened to fail. The failure is logged instead, and
        // explicit ReleaseAsync() (covered above) still throws LockCleanupFailedException for callers who need it.
        var releaseError = new InvalidOperationException("release-b");
        var disposeError = new ApplicationException("dispose-a");
        var first = new TestLease("a", "lease-a") { Dispose = () => ValueTask.FromException(disposeError) };
        await using var second = new TestLease("b", "lease-b") { Release = () => Task.FromException(releaseError) };
        var sut = _Create([first, second], releaseOnDispose: true);

        var act = async () => await sut.DisposeAsync();

        await act.Should().NotThrowAsync();
        first.ReleaseCalls.Should().Be(1);
        second.ReleaseCalls.Should().Be(1);
        first.DisposeCalls.Should().Be(1);
        second.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_the_callers_exception_when_await_using_cleanup_fails()
    {
        // The regression this guards: a caller whose body throws a domain exception, whose lock release then hits a
        // storage blip, must still see their own exception — not the storage one. `await using` puts DisposeAsync in
        // a finally block, and a throw from there silently replaces the in-flight exception, so any compensation
        // keyed on the domain exception would never run.
        var callerError = new InvalidOperationException("insufficient funds");
        var releaseError = new ApplicationException("redis timed out");

        await using var first = new TestLease("a", "lease-a");
        await using var second = new TestLease("b", "lease-b") { Release = () => Task.FromException(releaseError) };

        var act = async () =>
        {
            await using var sut = _Create([first, second], releaseOnDispose: true);

            throw callerError;
        };

        var assertion = await act.Should().ThrowAsync<InvalidOperationException>();
        assertion.Which.Should().BeSameAs(callerError);
        second.ReleaseCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_serialize_renewal_and_release()
    {
        var renewalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRenewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCalls = 0;

        await using var first = new TestLease("a", "lease-a")
        {
            Renew = async (_, _) =>
            {
                renewalStarted.TrySetResult();
                await allowRenewal.Task.ConfigureAwait(false);
                return true;
            },
            Release = () =>
            {
                Interlocked.Increment(ref releaseCalls);
                return Task.CompletedTask;
            },
        };

        await using var second = new TestLease("b", "lease-b");
        await using var sut = _Create([first, second], releaseOnDispose: false);

        var renewal = sut.RenewAsync(cancellationToken: AbortToken);
        await renewalStarted.Task.Bounded();
        var release = sut.ReleaseAsync();
        await Task.Yield();

        Volatile.Read(ref releaseCalls).Should().Be(0);
        allowRenewal.TrySetResult();
        (await renewal).Should().BeTrue();
        await release.Bounded();
        releaseCalls.Should().Be(1);
        (await sut.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_share_one_idempotent_dispose_operation_across_callers()
    {
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var first = new TestLease("a", "lease-a");

        await using var second = new TestLease("b", "lease-b")
        {
            Dispose = async () =>
            {
                disposeStarted.TrySetResult();
                await allowDispose.Task.ConfigureAwait(false);
            },
        };

        var sut = _Create([first, second], releaseOnDispose: false);

        var firstDispose = sut.DisposeAsync().AsTask();
        await disposeStarted.Task.Bounded();
        var secondDispose = sut.DisposeAsync().AsTask();
        allowDispose.TrySetResult();
        await Task.WhenAll(firstDispose, secondDispose);

        first.DisposeCalls.Should().Be(1);
        second.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_stop_loss_observation_and_allow_lifecycle_after_no_release_disposal()
    {
        using var firstLostSource = new CancellationTokenSource();
        using var secondLostSource = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", firstLostSource.Token);
        await using var second = new TestLease("b", "lease-b", secondLostSource.Token);
        var sut = _Create([first, second], releaseOnDispose: false);
        var lostToken = sut.LostToken;

        sut.CanObserveLoss.Should().BeTrue();
        lostToken.CanBeCanceled.Should().BeTrue();

        await sut.DisposeAsync();

        sut.CanObserveLoss.Should().BeFalse();
        sut.LostToken.Should().Be(CancellationToken.None);
        await secondLostSource.CancelAsync();
        lostToken.IsCancellationRequested.Should().BeFalse();
        (await sut.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
        await sut.ReleaseAsync();
        first.ReleaseCalls.Should().Be(1);
        second.ReleaseCalls.Should().Be(1);
        (await sut.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task should_not_deadlock_when_lost_callback_disposes_composite(int lostChild)
    {
        // given - a store that answers a release asynchronously, as every networked store does
        var provider = Substitute.For<IDistributedLock>();
        provider
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ => await Task.Yield());

        FakeTimeProvider[] clocks = [new(), new()];
        var children = clocks.Select((clock, i) => _CreateMonitored($"r{i}", provider, clock)).ToArray();
        var sut = _Create(children);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.LostToken.Register(() =>
        {
            sut.DisposeAsync().AsTask().GetAwaiter().GetResult();
            completed.TrySetResult();
        });

        // when - only this child's loss deadline passes
        clocks[lostChild].Advance(TimeSpan.FromSeconds(9));

        // then
        await completed.Task.Bounded();
        await provider.Received(1).ReleaseAsync("r0", "lease-r0", Arg.Any<CancellationToken>());
        await provider.Received(1).ReleaseAsync("r1", "lease-r1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_wait_for_a_running_lost_callback_when_disposed_from_outside_it()
    {
        // given
        using var lost = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", lost.Token);
        await using var second = new TestLease("b", "lease-b", lost.Token);
        var sut = _Create([first, second]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowReturn = new ManualResetEventSlim();
        sut.LostToken.Register(() =>
        {
            started.TrySetResult();
            allowReturn.Wait(AbortToken);
        });
        await lost.CancelAsync();
        await started.Task.Bounded();

        // when
        var dispose = sut.DisposeAsync().AsTask();

        // then - everything else the dispose does here completes synchronously, so only the callback holds it
        first.DisposeCalls.Should().Be(1);
        dispose.IsCompleted.Should().BeFalse();

        allowReturn.Set();
        await dispose.Bounded();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_deadlock_when_lost_callback_cleans_up_during_an_outside_dispose(bool callbackDisposes)
    {
        // given - the callback is running and has not cleaned up yet
        using var lost = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", lost.Token);
        await using var second = new TestLease("b", "lease-b", lost.Token);
        var sut = _Create([first, second]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCleanup = new ManualResetEventSlim();
        sut.LostToken.Register(() =>
        {
            started.TrySetResult();
            allowCleanup.Wait(AbortToken);
            var cleanup = callbackDisposes ? sut.DisposeAsync().AsTask() : sut.ReleaseAsync();
            cleanup.GetAwaiter().GetResult();
        });
        await lost.CancelAsync();
        await started.Task.Bounded();
        var dispose = sut.DisposeAsync().AsTask();

        // when - the outside dispose already waits for the callback
        allowCleanup.Set();

        // then
        await dispose.Bounded();
        first.ReleaseCalls.Should().Be(1);
        second.ReleaseCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_wait_for_loss_callback_even_when_callback_started_dispose_first()
    {
        // given — callback calls DisposeAsync first, then continues running post-dispose work
        using var lost = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", lost.Token);
        await using var second = new TestLease("b", "lease-b", lost.Token);
        var sut = _Create([first, second]);
        var callbackDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCallbackExit = new ManualResetEventSlim();
        var callbackFinished = false;

        sut.LostToken.Register(() =>
        {
            sut.DisposeAsync().AsTask().GetAwaiter().GetResult();
            callbackDisposed.TrySetResult();
            allowCallbackExit.Wait(AbortToken);
            Volatile.Write(ref callbackFinished, true);
        });

        await lost.CancelAsync();
        await callbackDisposed.Task.Bounded();

        // when — external caller now disposes while the callback is still running
        var outsideDispose = sut.DisposeAsync().AsTask();
        await DistributedLockTestSupport.DrainUntilAsync(() => outsideDispose.IsCompleted, AbortToken);

        // then — outside dispose must not complete until the callback has returned
        outsideDispose.IsCompleted.Should().BeFalse();

        allowCallbackExit.Set();
        await outsideDispose.Bounded();
        Volatile.Read(ref callbackFinished).Should().BeTrue();
    }

    [Fact]
    public async Task should_log_a_faulted_lost_callback_and_still_dispose()
    {
        // given
        using var lost = new CancellationTokenSource();
        await using var first = new TestLease("a", "lease-a", lost.Token);
        await using var second = new TestLease("b", "lease-b", lost.Token);
        using var logs = new RecordingLoggerProvider();
        var sut = _Create([first, second], logger: logs.CreateLogger("locks"));
        var error = new InvalidOperationException("callback");
        sut.LostToken.Register(() => throw error);

        // when
        await lost.CancelAsync();
        await sut.DisposeAsync().AsTask().Bounded();

        // then
        var entry = await logs.WaitForEntryAsync(
            static entry => entry.Exception is not null,
            TimeSpan.FromSeconds(30),
            AbortToken
        );
        entry.Exception.Should().BeOfType<AggregateException>().Which.Flatten().InnerExceptions.Should().Equal(error);
        first.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_fan_out_without_touching_composite_lifecycle_when_provider_extensions()
    {
        var provider = Substitute.For<IDistributedLock>();
        await using var first = new TestLease("a", "lease-a");
        await using var second = new TestLease("b", "lease-b");
        await using var sut = _Create([first, second], releaseOnDispose: false);
        var ttl = TimeSpan.FromMinutes(7);
        provider.RenewAsync("a", "lease-a", ttl, AbortToken).Returns(true);
        provider.RenewAsync("b", "lease-b", ttl, AbortToken).Returns(true);
        provider.ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), AbortToken).Returns(Task.CompletedTask);

        var renewed = await provider.RenewAsync(sut, ttl, AbortToken);
        await provider.ReleaseAsync(sut, AbortToken);

        renewed.Should().BeTrue();
        first.RenewCalls.Should().Be(0);
        second.RenewCalls.Should().Be(0);
        first.ReleaseCalls.Should().Be(0);
        second.ReleaseCalls.Should().Be(0);
        await provider.Received(1).RenewAsync("a", "lease-a", ttl, AbortToken);
        await provider.Received(1).RenewAsync("b", "lease-b", ttl, AbortToken);
        await provider.Received(1).ReleaseAsync("b", "lease-b", AbortToken);
        await provider.Received(1).ReleaseAsync("a", "lease-a", AbortToken);
        await provider.DidNotReceive().ReleaseAsync(sut.Resource, sut.LeaseId, Arg.Any<CancellationToken>());

        (await sut.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_surface_pre_cancelled_caller_token_when_provider_release_all_children_cancel()
    {
        var provider = Substitute.For<IDistributedLock>();
        await using var first = new TestLease("a", "lease-a");
        await using var second = new TestLease("b", "lease-b");
        await using var sut = _Create([first, second], releaseOnDispose: false);
        using var callerSource = new CancellationTokenSource();
        await callerSource.CancelAsync();
        var callerToken = callerSource.Token;
        provider
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), callerToken)
            .Returns(call => Task.FromException(new OperationCanceledException(call.ArgAt<CancellationToken>(2))));

        var act = async () => await provider.ReleaseAsync(sut, callerToken);

        var exception = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        exception.Should().NotBeOfType<AggregateException>();
        exception.CancellationToken.Should().Be(callerToken);
        await provider.Received(1).ReleaseAsync("b", "lease-b", callerToken);
        await provider.Received(1).ReleaseAsync("a", "lease-a", callerToken);
    }

    [Fact]
    public async Task should_surface_mid_flight_caller_cancellation_when_provider_release_all_children_cancel()
    {
        var provider = Substitute.For<IDistributedLock>();
        await using var first = new TestLease("a", "lease-a");
        await using var second = new TestLease("b", "lease-b");
        await using var sut = _Create([first, second], releaseOnDispose: false);
        using var callerSource = new CancellationTokenSource();
        var callerToken = callerSource.Token;
        var calls = new List<string>();

        async Task ReleaseChildAsync(string resource, CancellationToken cancellationToken)
        {
            calls.Add(resource);

            if (string.Equals(resource, "b", StringComparison.Ordinal))
            {
                await callerSource.CancelAsync();
            }

            throw new OperationCanceledException(cancellationToken);
        }

        provider
            .ReleaseAsync(Arg.Any<string>(), Arg.Any<string>(), callerToken)
            .Returns(call => ReleaseChildAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(2)));

        var act = async () => await provider.ReleaseAsync(sut, callerToken);

        var exception = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        exception.Should().NotBeOfType<AggregateException>();
        exception.CancellationToken.Should().Be(callerToken);
        calls.Should().Equal("b", "a");
    }

    private static CompositeDistributedLease _Create(
        IReadOnlyList<IDistributedLease> children,
        bool releaseOnDispose = true,
        ILogger? logger = null
    )
    {
        return new CompositeDistributedLease(
            children,
            string.Join('+', children.Select(static child => child.Resource)),
            _AcquiredAt,
            _Waited,
            releaseOnDispose,
            logger ?? NullLogger.Instance
        );
    }

    private static DisposableDistributedLock _CreateMonitored(
        string resource,
        IDistributedLock provider,
        TimeProvider clock
    )
    {
        var lease = new DisposableDistributedLock(
            resource,
            $"lease-{resource}",
            fencingToken: null,
            TimeSpan.FromSeconds(10),
            TimeSpan.Zero,
            clock.GetTimestamp(),
            provider,
            releaseOnDispose: true,
            autoExtend: false,
            new DistributedLockOptions(),
            clock,
            deregisterMonitor: null,
            NullLogger.Instance
        );
        lease.AttachMonitor(new LeaseMonitor(lease, clock, NullLogger.Instance));

        return lease;
    }

    private static TestLease _CreateOrderedLease(string resource, List<string> calls)
    {
        return new TestLease(resource, $"lease-{resource}")
        {
            Release = () =>
            {
                calls.Add($"release:{resource}");
                return Task.CompletedTask;
            },
            Dispose = () =>
            {
                calls.Add($"dispose:{resource}");
                return ValueTask.CompletedTask;
            },
        };
    }

    private sealed class TestLease(string resource, string leaseId, CancellationToken lostToken = default)
        : IDistributedLease
    {
        public Func<TimeSpan?, CancellationToken, Task<bool>> Renew { get; init; } =
            static (_, _) => Task.FromResult(true);

        public Func<Task> Release { get; init; } = static () => Task.CompletedTask;

        public Func<ValueTask> Dispose { get; init; } = static () => ValueTask.CompletedTask;

        public string LeaseId { get; } = leaseId;

        public LockFencingToken? FencingToken { get; init; }

        public string Resource { get; } = resource;

        public int RenewalCount { get; set; }

        public DateTimeOffset AcquiredAt { get; init; } = _AcquiredAt;

        public TimeSpan TimeWaitedForLock { get; init; }

        public CancellationToken LostToken { get; } = lostToken;

        public bool CanObserveLoss => LostToken.CanBeCanceled;

        public int RenewCalls { get; private set; }

        public int ReleaseCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        public TimeSpan? LastRenewalTtl { get; private set; }

        public CancellationToken LastRenewalToken { get; private set; }

        public async Task<bool> RenewAsync(
            TimeSpan? timeUntilExpires = null,
            CancellationToken cancellationToken = default
        )
        {
            RenewCalls++;
            LastRenewalTtl = timeUntilExpires;
            LastRenewalToken = cancellationToken;

            return await Renew(timeUntilExpires, cancellationToken).ConfigureAwait(false);
        }

        public async Task ReleaseAsync()
        {
            ReleaseCalls++;
            await Release().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            await Dispose().ConfigureAwait(false);
        }
    }
}
