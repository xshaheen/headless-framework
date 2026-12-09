// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.Core;
using Tests.Fakes;

namespace Tests.RegularLocks;

public sealed class CompositeSemaphoreAcquireTests : TestBase
{
    /// <summary>Bounds every gate in the interleaved-formation test, so an ordering regression fails instead of hanging.</summary>
    private static readonly TimeSpan _GateTimeout = TimeSpan.FromSeconds(30);

    private static DistributedSemaphoreRequest[] _DefaultRequests => [new("a", 5), new("b", 2)];

    [Fact]
    public async Task should_reject_null_request_sequence_before_creating_any_semaphore()
    {
        var provider = _CreateProvider();

        var act = async () => await provider.TryAcquireAllAsync(null!, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
        _AssertNoSemaphoreCreated(provider);
    }

    [Fact]
    public async Task should_validate_complete_request_set_before_creating_any_semaphore()
    {
        var provider = _CreateProvider();
        IEnumerable<DistributedSemaphoreRequest>[] invalidSets =
        [
            [],
            [null!],
            [new(null!, 1)],
            [new("", 1)],
            [new("  ", 1)],
            [new("a", 5), new("  ", 1)],
        ];

        foreach (var invalidSet in invalidSets)
        {
            var act = async () => await provider.TryAcquireAllAsync(invalidSet, cancellationToken: AbortToken);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        _AssertNoSemaphoreCreated(provider);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_reject_non_positive_max_count_before_creating_any_semaphore(int invalidCount)
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAllAsync([new("a", 5), new("b", invalidCount)], cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _AssertNoSemaphoreCreated(provider);
    }

    [Fact]
    public async Task should_reject_conflicting_max_count_for_one_resource_before_creating_any_semaphore()
    {
        var provider = _CreateProvider();

        var act = async () =>
            await provider.TryAcquireAllAsync([new("a", 5), new("a", 3)], cancellationToken: AbortToken);

        // maxCount is a property of the semaphore, not of the acquisition: (a, 5) and (a, 3) name two different
        // semaphores that cannot both exist. That is a caller bug, so it fails eagerly -- nothing is created and no
        // slot is taken, which is what makes the failure free of compensating cleanup.
        var exception = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        exception.Message.Should().Contain("'a'");
        _AssertNoSemaphoreCreated(provider);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task should_return_original_slot_lease_and_dedupe_single_canonical_resource(int requestCount)
    {
        var provider = _CreateProvider();
        await using var slot = new CompositeTestLease("a", fencingToken: new LockFencingToken(42));
        var semaphore = _StubSemaphore(provider, "a", 5, slot);
        var requests = Enumerable.Repeat(new DistributedSemaphoreRequest("a", 5), requestCount);

        var result = await provider.TryAcquireAllAsync(requests, cancellationToken: AbortToken);

        // One canonical child means the single-item passthrough path: CompositeDistributedLease requires two or more
        // children, so a composite could not have been constructed here at all.
        result.Should().BeSameAs(slot);
        result!.LeaseId.Should().Be(slot.LeaseId);
        result.Resource.Should().Be("a");
        result.FencingToken.Should().Be(new LockFencingToken(42));
        provider.Received(1).CreateSemaphore("a", 5);
        await semaphore
            .Received(1)
            .TryAcquireAsync(Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_create_differently_sized_semaphores_acquire_in_ordinal_order_and_expose_composite_identity()
    {
        var provider = _CreateProvider();
        List<string> calls = [];
        var enumerationCount = 0;

        IEnumerable<DistributedSemaphoreRequest> Requests()
        {
            enumerationCount++;
            yield return new("b", 2);
            yield return new("a", 5);
        }

        _StubSemaphore(
            provider,
            "a",
            5,
            _ =>
            {
                calls.Add("a");
                return Task.FromResult<IDistributedLease?>(
                    new CompositeTestLease("a", fencingToken: new LockFencingToken(7))
                );
            }
        );
        _StubSemaphore(
            provider,
            "b",
            2,
            _ =>
            {
                calls.Add("b");
                return Task.FromResult<IDistributedLease?>(
                    new CompositeTestLease("b", fencingToken: new LockFencingToken(9))
                );
            }
        );

        var result = await provider.TryAcquireAllAsync(Requests(), cancellationToken: AbortToken);

        result.Should().NotBeNull();
        enumerationCount.Should().Be(1);
        provider.Received(1).CreateSemaphore("a", 5);
        provider.Received(1).CreateSemaphore("b", 2);
        calls.Should().Equal("a", "b");

        // Capacity is not identity: the composite name is the plain ordinal resource join. It exists in no backend --
        // and neither does a fencing token for a set, even though each individual slot carries one.
        result!.Resource.Should().Be("a+b");
        result.FencingToken.Should().BeNull();
    }

    /// <summary>
    /// The deterministic deadlock-freedom guard for semaphore composites (SC1), and the interleaved counterpart of the
    /// ordering test above. Both semaphores have capacity 1, so a slot is mutually exclusive. Both composites are held
    /// mid-formation: the deadlock state — each holding the slot the other needs next — would be reachable if either
    /// caller could take "b" before "a". Canonical ordering makes it unreachable: the second caller blocks on "a"
    /// without ever asking for "b".
    /// </summary>
    /// <remarks>
    /// Strip the ordinal sort at <c>_MaterializeCanonicalRequests</c> and the first caller starts at "b" (its input
    /// order), the second starts at "a" and wins that slot, and the two hold-and-wait against each other — the state
    /// this asserts is unreachable.
    /// </remarks>
    [Fact]
    public async Task should_make_the_interleaved_formation_deadlock_state_unreachable()
    {
        var provider = _CreateProvider();
        var calls = new ConcurrentQueue<string>();
        var slotsTakenOfA = 0;
        var firstWantsB = _Tcs();
        var releaseB = _Tcs<IDistributedLease?>();
        var secondWantsA = _Tcs();
        var releaseA = _Tcs<IDistributedLease?>();

        var semaphoreA = _StubSemaphore(
            provider,
            "a",
            1,
            _ =>
            {
                calls.Enqueue("a");

                // Capacity 1: the sole slot goes to whoever asks first, and the next caller contends for it.
                if (Interlocked.Increment(ref slotsTakenOfA) == 1)
                {
                    return Task.FromResult<IDistributedLease?>(new CompositeTestLease("a"));
                }

                secondWantsA.TrySetResult();

                return releaseA.Task;
            }
        );

        var semaphoreB = _StubSemaphore(
            provider,
            "b",
            1,
            _ =>
            {
                calls.Enqueue("b");
                firstWantsB.TrySetResult();

                return releaseB.Task;
            }
        );

        var options = new DistributedLockAcquireOptions { AcquireTimeout = Timeout.InfiniteTimeSpan };
        var firstTask = provider.TryAcquireAllAsync([new("b", 1), new("a", 1)], options, AbortToken);
        await firstWantsB.Task.WaitAsync(_GateTimeout, AbortToken);

        var secondTask = provider.TryAcquireAllAsync([new("a", 1), new("b", 1)], options, AbortToken);
        await secondWantsA.Task.WaitAsync(_GateTimeout, AbortToken);

        // The second caller is blocked on "a" and has never asked for "b" — so it cannot be holding the slot the first
        // caller is waiting for. That is the whole guarantee.
        await semaphoreB
            .Received(1)
            .TryAcquireAsync(Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        await semaphoreA
            .Received(2)
            .TryAcquireAsync(Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        calls.Should().Equal("a", "b", "a");

        await using var leaseB = new CompositeTestLease("b");
        releaseB.SetResult(leaseB);
        (await firstTask.WaitAsync(_GateTimeout, AbortToken)).Should().NotBeNull();
        await using var leaseA = new CompositeTestLease("a");
        releaseA.SetResult(leaseA);
        (await secondTask.WaitAsync(_GateTimeout, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_share_one_budget_across_slot_acquisitions()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<TimeSpan?> observedTimeouts = [];

        _StubSemaphore(
            provider,
            "a",
            5,
            call =>
            {
                observedTimeouts.Add(call.ArgAt<DistributedLockAcquireOptions>(0).AcquireTimeout);
                timeProvider.Advance(TimeSpan.FromSeconds(3));
                return Task.FromResult<IDistributedLease?>(new CompositeTestLease("a"));
            }
        );
        _StubSemaphore(
            provider,
            "b",
            2,
            call =>
            {
                observedTimeouts.Add(call.ArgAt<DistributedLockAcquireOptions>(0).AcquireTimeout);
                return Task.FromResult<IDistributedLease?>(new CompositeTestLease("b"));
            }
        );

        var result = await provider.TryAcquireAllAsync(
            _DefaultRequests,
            new DistributedLockAcquireOptions
            {
                AcquireTimeout = TimeSpan.FromSeconds(10),
                TimeUntilExpires = TimeSpan.FromSeconds(30),
            },
            AbortToken
        );

        result.Should().NotBeNull();
        observedTimeouts.Should().Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task should_give_every_canonical_slot_one_zero_timeout_attempt()
    {
        var provider = _CreateProvider();
        List<(string Resource, TimeSpan? Timeout)> attempts = [];

        foreach (var request in _DefaultRequests)
        {
            _StubSemaphore(
                provider,
                request.Resource,
                request.MaxCount,
                call =>
                {
                    attempts.Add((request.Resource, call.ArgAt<DistributedLockAcquireOptions>(0).AcquireTimeout));
                    return Task.FromResult<IDistributedLease?>(new CompositeTestLease(request.Resource));
                }
            );
        }

        var result = await provider.TryAcquireAllAsync(
            [new("b", 2), new("a", 5), new("b", 2)],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().NotBeNull();
        attempts.Select(static attempt => attempt.Resource).Should().Equal("a", "b");
        attempts.Select(static attempt => attempt.Timeout).Should().OnlyContain(timeout => timeout == TimeSpan.Zero);
    }

    [Fact]
    public async Task should_release_and_dispose_held_slot_when_later_slot_is_unavailable()
    {
        var provider = _CreateProvider();
        List<string> events = [];
        await using var first = new CompositeTestLease("a", events);
        _StubPair(provider, first, second: null);

        var result = await provider.TryAcquireAllAsync(_DefaultRequests, cancellationToken: AbortToken);

        result.Should().BeNull();
        events.Should().Equal("release:a", "dispose:a");
    }

    [Fact]
    public async Task should_surface_rollback_cleanup_failure_instead_of_returning_null()
    {
        var provider = _CreateProvider();
        var cleanupError = new InvalidOperationException("release failed");
        await using var first = new CompositeTestLease("a", releaseException: cleanupError);
        _StubPair(provider, first, second: null);

        var act = async () => await provider.TryAcquireAllAsync(_DefaultRequests, cancellationToken: AbortToken);

        // Rollback after a failed acquisition surfaces cleanup errors; only DisposeAsync of a successfully returned
        // composite swallows and logs.
        var assertion = await act.Should().ThrowAsync<LockCleanupFailedException>();
        assertion.Which.Failures.Should().ContainSingle().Which.Should().BeSameAs(cleanupError);
        assertion.Which.Should().BeAssignableTo<DistributedLockException>();
    }

    [Fact]
    public async Task should_aggregate_primary_acquire_fault_before_cleanup_fault()
    {
        var provider = _CreateProvider();
        var primary = new InvalidOperationException("acquire failed");
        var cleanup = new IOException("release failed");
        await using var first = new CompositeTestLease("a", releaseException: cleanup);
        _StubSemaphore(provider, "a", 5, first);
        _StubSemaphore(provider, "b", 2, _ => Task.FromException<IDistributedLease?>(primary));

        var act = async () => await provider.TryAcquireAllAsync(_DefaultRequests, cancellationToken: AbortToken);

        var exception = (await act.Should().ThrowAsync<AggregateException>()).Which;
        exception.InnerExceptions.Should().Equal(primary, cleanup);
    }

    [Fact]
    public async Task should_renew_held_slot_at_half_ttl_while_later_slot_is_pending()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        await using var first = new CompositeTestLease("a");
        await using var second = new CompositeTestLease("b");
        var secondStarted = _Tcs();
        var secondResult = _Tcs<IDistributedLease?>();

        _StubSemaphore(provider, "a", 5, first);
        _StubSemaphore(provider, "b", 2, _ => _BlockSecondAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            _DefaultRequests,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await CompositeTestScheduler.DrainUntilAsync(() => first.RenewalCount == 1);
        secondResult.SetResult(second);

        (await acquireTask).Should().NotBeNull();
        first.RenewalCount.Should().Be(1);
    }

    [Fact]
    public async Task should_surface_semaphore_rejection_of_infinite_ttl_so_formation_renewal_always_applies()
    {
        var provider = _CreateProvider();

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
        var rejection = new ArgumentException("a slot is stored with a finite expiry score");
#pragma warning restore MA0015

        _StubSemaphore(
            provider,
            "a",
            5,
            call =>
                call.ArgAt<DistributedLockAcquireOptions>(0).TimeUntilExpires == Timeout.InfiniteTimeSpan
                    ? Task.FromException<IDistributedLease?>(rejection)
                    : Task.FromResult<IDistributedLease?>(new CompositeTestLease("a"))
        );

        var act = async () =>
            await provider.TryAcquireAllAsync(
                [new("a", 5)],
                new DistributedLockAcquireOptions { TimeUntilExpires = Timeout.InfiniteTimeSpan },
                AbortToken
            );

        // A semaphore slot carries a finite expiry score, so an infinite TTL never reaches a held slot. The
        // coordinator's infinite-TTL "skip renewal" branch is therefore unreachable for semaphore composites: held
        // slots always have a finite TTL and are always renewed during formation (see the half-TTL test above).
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.Should()
            .BeSameAs(rejection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_canonical_resource_on_failure_when_acquire_all(bool tryOnce)
    {
        var provider = _CreateProvider();
        _StubPair(provider, first: null, second: null);
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = tryOnce ? TimeSpan.Zero : TimeSpan.FromSeconds(10),
        };

        var act = async () => await provider.AcquireAllAsync([new("b", 2), new("a", 5)], options, AbortToken);

        var exception = (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which;
        exception.Resource.Should().Be("a+b");

        if (tryOnce)
        {
            exception.Message.Should().Contain("first attempt");
        }
    }

    [Fact]
    public async Task should_link_slot_loss_tokens_into_one_composite_loss_signal()
    {
        // Loss linking carries over from the mutex composite; nothing exercised it for semaphore slots.
        var provider = _CreateProvider();
        await using var firstSlot = new CompositeTestLease("a", canObserveLoss: true);
        await using var secondSlot = new CompositeTestLease("b", canObserveLoss: true);
        _StubPair(provider, firstSlot, secondSlot);

        await using var handle = await provider.AcquireAllAsync(
            _DefaultRequests,
            new DistributedLockAcquireOptions
            {
                Monitoring = LockMonitoringMode.Monitor,
                TimeUntilExpires = TimeSpan.FromSeconds(30),
            },
            AbortToken
        );

        handle.CanObserveLoss.Should().BeTrue();
        handle.IsLost.Should().BeFalse();

        // Losing either slot loses the whole set — a partially-held set of slots is not a composite.
        secondSlot.MarkLost();

        handle.IsLost.Should().BeTrue();
        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_slots_that_disagree_on_loss_observability()
    {
        var provider = _CreateProvider();
        await using var first = new CompositeTestLease("a");
        await using var second = new CompositeTestLease("b", canObserveLoss: true);
        _StubPair(provider, first, second);

        var act = async () => await provider.TryAcquireAllAsync(_DefaultRequests, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static IDistributedSemaphoreProvider _CreateProvider(FakeTimeProvider? timeProvider = null)
    {
        var provider = Substitute.For<IDistributedSemaphoreProvider>();
        provider.TimeProvider.Returns(timeProvider ?? new FakeTimeProvider());
        provider.DefaultAcquireTimeout.Returns(TimeSpan.FromSeconds(30));
        provider.DefaultTimeUntilExpires.Returns(TimeSpan.FromMinutes(20));
        return provider;
    }

    private static void _AssertNoSemaphoreCreated(IDistributedSemaphoreProvider provider) =>
        provider.DidNotReceiveWithAnyArgs().CreateSemaphore(default!, default);

    private static void _StubPair(
        IDistributedSemaphoreProvider provider,
        IDistributedLease? first,
        IDistributedLease? second
    )
    {
        _StubSemaphore(provider, "a", 5, first);
        _StubSemaphore(provider, "b", 2, second);
    }

    private static IDistributedSemaphore _StubSemaphore(
        IDistributedSemaphoreProvider provider,
        string resource,
        int maxCount,
        IDistributedLease? lease
    ) => _StubSemaphore(provider, resource, maxCount, _ => Task.FromResult(lease));

    private static IDistributedSemaphore _StubSemaphore(
        IDistributedSemaphoreProvider provider,
        string resource,
        int maxCount,
        Func<CallInfo, Task<IDistributedLease?>> tryAcquire
    )
    {
        var semaphore = Substitute.For<IDistributedSemaphore>();
        semaphore.Resource.Returns(resource);
        semaphore.MaxCount.Returns(maxCount);
        semaphore
            .TryAcquireAsync(Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(tryAcquire);
        provider.CreateSemaphore(resource, maxCount).Returns(semaphore);
        return semaphore;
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
}
