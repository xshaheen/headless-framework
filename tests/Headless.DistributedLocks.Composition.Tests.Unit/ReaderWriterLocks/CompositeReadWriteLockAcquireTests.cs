// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests.ReaderWriterLocks;

public sealed class CompositeReadWriteLockAcquireTests : TestBase
{
    [Theory]
    [InlineData("all")]
    [InlineData("read")]
    [InlineData("write")]
    public async Task should_reject_null_sequence_before_calling_provider(string overload)
    {
        var provider = _CreateProvider();

        var act = async () =>
            _ = overload switch
            {
                "all" => await provider.TryAcquireAllAsync(null!, cancellationToken: AbortToken),
                "read" => await provider.TryAcquireAllReadAsync(null!, cancellationToken: AbortToken),
                "write" => await provider.TryAcquireAllWriteAsync(null!, cancellationToken: AbortToken),
                _ => throw new ArgumentOutOfRangeException(nameof(overload)),
            };

        await act.Should().ThrowAsync<ArgumentNullException>();
        await _AssertNoAcquireAsync(provider);
    }

    [Fact]
    public async Task should_validate_complete_request_set_before_calling_provider()
    {
        var provider = _CreateProvider();
        IEnumerable<DistributedReadWriteLockRequest>[] invalidSets =
        [
            [],
            [null!],
            [new(null!, DistributedLockMode.Read)],
            [new("", DistributedLockMode.Read)],
            [new("  ", DistributedLockMode.Write)],
            [new("a", default)], // the None sentinel: default(DistributedLockMode) is never a valid request.
            [new("a", (DistributedLockMode)99)],
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.None)],
        ];

        foreach (var invalidSet in invalidSets)
        {
            var act = async () => await provider.TryAcquireAllAsync(invalidSet, cancellationToken: AbortToken);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        await _AssertNoAcquireAsync(provider);
    }

    [Fact]
    public async Task should_enumerate_once_and_acquire_distinct_resources_in_ordinal_order()
    {
        var provider = _CreateProvider();
        var calls = _RecordSuccessfulAcquires(provider);
        var enumerationCount = 0;

        IEnumerable<DistributedReadWriteLockRequest> Requests()
        {
            enumerationCount++;
            yield return new("B", DistributedLockMode.Write);
            yield return new("A", DistributedLockMode.Read);
            yield return new("B", DistributedLockMode.Write);
        }

        var result = await provider.TryAcquireAllAsync(Requests(), cancellationToken: AbortToken);

        result.Should().NotBeNull();
        enumerationCount.Should().Be(1);
        calls.Should().Equal("r:A", "w:B");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_collapse_mixed_read_and_write_requests_for_same_resource_into_single_write(bool writeFirst)
    {
        var provider = _CreateProvider();
        var calls = _RecordSuccessfulAcquires(provider);
        DistributedReadWriteLockRequest[] requests = writeFirst
            ?
            [
                new("a", DistributedLockMode.Write),
                new("a", DistributedLockMode.Read),
                new("a", DistributedLockMode.Write),
            ]
            :
            [
                new("a", DistributedLockMode.Read),
                new("b", DistributedLockMode.Read),
                new("a", DistributedLockMode.Write),
            ];
        string[] expected = writeFirst ? ["w:a"] : ["w:a", "r:b"];

        var result = await provider.TryAcquireAllAsync(requests, cancellationToken: AbortToken);

        result.Should().NotBeNull();
        calls.Should().Equal(expected);
        await provider
            .DidNotReceive()
            .TryAcquireReadLockAsync("a", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Deterministic deadlock-freedom guard (SC1): two composites disagreeing on order and mode must both start at "a".
    /// </summary>
    [Fact]
    public async Task should_start_opposite_order_opposite_mode_composites_at_the_ordinally_first_resource()
    {
        var provider = _CreateProvider();
        var calls = _RecordSuccessfulAcquires(provider);

        var firstResult = await provider.TryAcquireAllAsync(
            [new("b", DistributedLockMode.Read), new("a", DistributedLockMode.Write)],
            cancellationToken: AbortToken
        );
        string[] firstCalls = [.. calls];
        calls.Clear();

        var secondResult = await provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            cancellationToken: AbortToken
        );
        string[] secondCalls = [.. calls];

        firstResult.Should().NotBeNull();
        secondResult.Should().NotBeNull();
        firstCalls.Should().Equal("w:a", "r:b");
        secondCalls.Should().Equal("r:a", "w:b");
        firstCalls[0].Should().EndWith(":a");
        secondCalls[0].Should().EndWith(":a");
    }

    /// <summary>
    /// Interleaved deadlock-freedom guard (SC1): canonical ordering keeps the second caller blocked on "a" without touching "b".
    /// </summary>
    [Fact]
    public async Task should_make_the_interleaved_formation_deadlock_state_unreachable()
    {
        var provider = _CreateProvider();
        var calls = new ConcurrentQueue<string>();
        var firstWantsB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<IDistributedLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWantsA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<IDistributedLease?>(TaskCreationOptions.RunContinuationsAsynchronously);

        provider
            .TryAcquireWriteLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var resource = call.ArgAt<string>(0);
                calls.Enqueue("w:" + resource);
                return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
            });

        provider
            .TryAcquireReadLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var resource = call.ArgAt<string>(0);
                calls.Enqueue("r:" + resource);

                if (string.Equals(resource, "a", StringComparison.Ordinal))
                {
                    secondWantsA.TrySetResult();
                    return releaseA.Task;
                }

                firstWantsB.TrySetResult();
                return releaseB.Task;
            });

        var options = new DistributedLockAcquireOptions { AcquireTimeout = Timeout.InfiniteTimeSpan };
        var firstTask = provider.TryAcquireAllAsync(
            [new("b", DistributedLockMode.Read), new("a", DistributedLockMode.Write)],
            options,
            AbortToken
        );
        await firstWantsB.Task.Bounded();

        var secondTask = provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            options,
            AbortToken
        );
        await secondWantsA.Task.Bounded();

        await provider
            .DidNotReceive()
            .TryAcquireWriteLockAsync("b", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        calls.Should().Equal("w:a", "r:b", "r:a");

        await using var leaseB = new CompositeTestLease("b");
        releaseB.SetResult(leaseB);
        (await firstTask).Should().NotBeNull();
        await using var leaseA = new CompositeTestLease("a");
        releaseA.SetResult(leaseA);
        (await secondTask).Should().NotBeNull();
    }

    [Fact]
    public async Task should_dispatch_each_canonical_entry_to_the_provider_method_for_its_mode()
    {
        var provider = _CreateProvider();
        _RecordSuccessfulAcquires(provider);

        var result = await provider.TryAcquireAllAsync(
            [new("b", DistributedLockMode.Write), new("a", DistributedLockMode.Read)],
            cancellationToken: AbortToken
        );

        result.Should().NotBeNull();
        await provider
            .Received(1)
            .TryAcquireReadLockAsync("a", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        await provider
            .Received(1)
            .TryAcquireWriteLockAsync("b", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        await provider
            .DidNotReceive()
            .TryAcquireWriteLockAsync("a", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
        await provider
            .DidNotReceive()
            .TryAcquireReadLockAsync("b", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_return_original_child_for_single_canonical_request()
    {
        var provider = _CreateProvider();
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var child = new CompositeTestLease("a", fencingToken: new LockFencingToken(42));
#pragma warning restore CA2000
        _StubWrite(provider, "a", child);

        var result = await provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Write), new("a", DistributedLockMode.Read)],
            cancellationToken: AbortToken
        );

        result.Should().BeSameAs(child);
        result!.LeaseId.Should().Be(child.LeaseId);
        result.FencingToken.Should().Be(new LockFencingToken(42));
        result.Resource.Should().Be("a");
        await provider
            .Received(1)
            .TryAcquireWriteLockAsync("a", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_encode_each_mode_in_the_composite_identity()
    {
        var provider = _CreateProvider();
        _RecordSuccessfulAcquires(provider);

        var mixed = await provider.TryAcquireAllAsync(
            [new("b", DistributedLockMode.Write), new("a", DistributedLockMode.Read)],
            cancellationToken: AbortToken
        );
        var reads = await provider.TryAcquireAllReadAsync(["b", "a"], cancellationToken: AbortToken);

        // A read set and a write set over the same names must not render as the same composite identity.
        mixed.Should().NotBeNull();
        mixed!.Resource.Should().Be("r:a+w:b");
        mixed.FencingToken.Should().BeNull();
        reads.Should().NotBeNull();
        reads!.Resource.Should().Be("r:a+r:b");
    }

    [Fact]
    public async Task should_share_one_budget_across_child_acquisitions()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<TimeSpan?> observedTimeouts = [];

        _RecordSuccessfulAcquires(
            provider,
            (mode, _, options) =>
            {
                observedTimeouts.Add(options.AcquireTimeout);
                if (mode is DistributedLockMode.Read)
                {
                    timeProvider.Advance(TimeSpan.FromSeconds(3));
                }
            }
        );

        var result = await provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
            AbortToken
        );

        result.Should().NotBeNull();
        observedTimeouts.Should().Equal(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task should_give_every_canonical_child_one_zero_timeout_attempt()
    {
        var provider = _CreateProvider();
        List<TimeSpan?> timeouts = [];
        var calls = _RecordSuccessfulAcquires(provider, (_, _, options) => timeouts.Add(options.AcquireTimeout));

        var result = await provider.TryAcquireAllAsync(
            [
                new("b", DistributedLockMode.Write),
                new("a", DistributedLockMode.Read),
                new("b", DistributedLockMode.Write),
            ],
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );

        result.Should().NotBeNull();
        calls.Should().Equal("r:a", "w:b");
        timeouts.Should().OnlyContain(timeout => timeout == TimeSpan.Zero);
    }

    [Fact]
    public async Task should_release_and_dispose_held_children_in_reverse_when_later_acquire_fails()
    {
        var provider = _CreateProvider();
        List<string> events = [];
#pragma warning disable CA2000 // Ownership transfers to the composite, which releases and disposes it on failure.
        var first = new CompositeTestLease("a", events);
#pragma warning restore CA2000
        _StubRead(provider, "a", first);
        _StubWrite(provider, "b", null);

        var result = await provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            cancellationToken: AbortToken
        );

        result.Should().BeNull();
        events.Should().Equal("release:a", "dispose:a");
    }

    [Fact]
    public async Task should_surface_cleanup_failure_instead_of_returning_null()
    {
        var provider = _CreateProvider();
        var cleanupError = new InvalidOperationException("release failed");
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var first = new CompositeTestLease("a", releaseException: cleanupError);
#pragma warning restore CA2000
        _StubRead(provider, "a", first);
        _StubWrite(provider, "b", null);

        var act = async () =>
            await provider.TryAcquireAllAsync(
                [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
                cancellationToken: AbortToken
            );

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
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var first = new CompositeTestLease("a", releaseException: cleanup);
#pragma warning restore CA2000
        _StubRead(provider, "a", first);
        _StubWriteTask(provider, "b", Task.FromException<IDistributedLease?>(primary));

        var act = async () =>
            await provider.TryAcquireAllAsync(
                [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
                cancellationToken: AbortToken
            );

        var exception = (await act.Should().ThrowAsync<AggregateException>()).Which;
        exception.InnerExceptions.Should().Equal(primary, cleanup);
    }

    /// <summary>
    /// Verifies mid-formation renewal for both finite TTLs (half-TTL cadence) and infinite TTLs (clamped by the
    /// provider for read children to the 1-minute coordinator ceiling while forwarding the requested TTL).
    /// </summary>
    [Theory]
    [InlineData(10, 5)]
    [InlineData(-1, 60)]
    public async Task should_renew_held_read_child_while_later_write_acquire_is_pending(
        int leaseSeconds,
        int advanceSeconds
    )
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        var timeUntilExpires = leaseSeconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(leaseSeconds);
        var renewedWith = new ConcurrentQueue<TimeSpan?>();
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var first = new CompositeTestLease(
            "a",
            renewal: (ttl, _) =>
            {
                renewedWith.Enqueue(ttl);
                return Task.FromResult(true);
            }
        );
#pragma warning restore CA2000
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<IDistributedLease?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        _StubRead(provider, "a", first);
        provider
            .TryAcquireWriteLockAsync("b", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => _BlockUntilAsync(secondStarted, secondResult.Task));

        var acquireTask = provider.TryAcquireAllAsync(
            [new("b", DistributedLockMode.Write), new("a", DistributedLockMode.Read)],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = timeUntilExpires,
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(advanceSeconds));
        await CompositeTestScheduler.DrainUntilAsync(() => first.RenewalCount == 1);
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        secondResult.SetResult(new CompositeTestLease("b"));
#pragma warning restore CA2000

        (await acquireTask).Should().NotBeNull();
        first.RenewalCount.Should().Be(1);
        renewedWith.Should().Equal(timeUntilExpires);
    }

    [Fact]
    public async Task should_abort_and_report_lost_handle_when_mid_flight_renewal_returns_false()
    {
        var timeProvider = new FakeTimeProvider();
        var provider = _CreateProvider(timeProvider);
        List<string> events = [];
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var first = new CompositeTestLease("a", events, renewResult: false);
#pragma warning restore CA2000
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _StubRead(provider, "a", first);
        provider
            .TryAcquireWriteLockAsync("b", Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => _ReturnNullAfterCancellationAsync(secondStarted, call.ArgAt<CancellationToken>(2)));

        var acquireTask = provider.TryAcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(10),
                AcquireTimeout = Timeout.InfiniteTimeSpan,
            },
            AbortToken
        );

        await secondStarted.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var act = async () => await acquireTask.Bounded();

        await act.Should().ThrowAsync<LockHandleLostException>().Where(exception => exception.Resource == "a");
        first.RenewalCount.Should().Be(1);
        events.Should().Equal("release:a", "dispose:a");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_canonical_resource_on_failure_when_acquire_all(bool tryOnce)
    {
        var provider = _CreateProvider();
        provider
            .TryAcquireReadLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<IDistributedLease?>(null));
        provider
            .TryAcquireWriteLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<IDistributedLease?>(null));
        var options = new DistributedLockAcquireOptions
        {
            AcquireTimeout = tryOnce ? TimeSpan.Zero : TimeSpan.FromSeconds(10),
        };

        var act = async () =>
            await provider.AcquireAllAsync(
                [new("b", DistributedLockMode.Write), new("a", DistributedLockMode.Read)],
                options,
                AbortToken
            );

        var exception = (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which;
        exception.Resource.Should().Be("r:a+w:b");

        if (tryOnce)
        {
            exception.Message.Should().Contain("first attempt");
        }
    }

    [Fact]
    public async Task should_link_read_and_write_child_loss_tokens_into_one_composite_loss_signal()
    {
        var provider = _CreateProvider();
#pragma warning disable CA2000 // Ownership transfers to the composite returned by the acquisition.
        var readChild = new CompositeTestLease("a", canObserveLoss: true);
        var writeChild = new CompositeTestLease("b", canObserveLoss: true);
#pragma warning restore CA2000
        _StubRead(provider, "a", readChild);
        _StubWrite(provider, "b", writeChild);

        await using var handle = await provider.AcquireAllAsync(
            [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
            new DistributedLockAcquireOptions
            {
                Monitoring = LockMonitoringMode.Monitor,
                TimeUntilExpires = TimeSpan.FromSeconds(30),
            },
            AbortToken
        );

        handle.CanObserveLoss.Should().BeTrue();
        handle.IsLost.Should().BeFalse();

        // Losing either child loses the whole composite.
        writeChild.MarkLost();

        handle.IsLost.Should().BeTrue();
        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_read_and_write_children_that_disagree_on_loss_observability()
    {
        var provider = _CreateProvider();
#pragma warning disable CA2000 // Ownership transfers to the composite, including its rejection cleanup path.
        var readChild = new CompositeTestLease("a");
        var writeChild = new CompositeTestLease("b", canObserveLoss: true);
#pragma warning restore CA2000
        _StubRead(provider, "a", readChild);
        _StubWrite(provider, "b", writeChild);

        var act = async () =>
            await provider.TryAcquireAllAsync(
                [new("a", DistributedLockMode.Read), new("b", DistributedLockMode.Write)],
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_report_the_bare_resource_when_a_single_resource_set_fails_to_acquire()
    {
        // A canonical set of one is a passthrough and must report its bare name on failure, never "r:a".
        var provider = _CreateProvider();
        _StubRead(provider, "a", null);

        var act = async () =>
            await provider.AcquireAllAsync(
                [new("a", DistributedLockMode.Read)],
                new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                AbortToken
            );

        var exception = (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which;
        exception.Resource.Should().Be("a");
    }

    [Theory]
    [InlineData(DistributedLockMode.Read, "r")]
    [InlineData(DistributedLockMode.Write, "w")]
    public async Task should_match_canonical_order_and_identity_for_mode_sugar_overloads(
        DistributedLockMode mode,
        string prefix
    )
    {
        var provider = _CreateProvider();
        var calls = _RecordSuccessfulAcquires(provider);

        var sugar =
            mode is DistributedLockMode.Read
                ? await provider.AcquireAllReadAsync(["b", "a", "b"], cancellationToken: AbortToken)
                : await provider.AcquireAllWriteAsync(["b", "a", "b"], cancellationToken: AbortToken);
        string[] sugarCalls = [.. calls];
        calls.Clear();

        var mixed = await provider.AcquireAllAsync([new("b", mode), new("a", mode)], cancellationToken: AbortToken);

        sugarCalls.Should().Equal($"{prefix}:a", $"{prefix}:b");
        calls.Should().Equal(sugarCalls);
        sugar.Resource.Should().Be($"{prefix}:a+{prefix}:b");
        mixed.Resource.Should().Be(sugar.Resource);
    }

    private static IDistributedReadWriteLock _CreateProvider(FakeTimeProvider? timeProvider = null)
    {
        var provider = Substitute.For<IDistributedReadWriteLock>();
        provider.TimeProvider.Returns(timeProvider ?? new FakeTimeProvider());
        provider.DefaultAcquireTimeout.Returns(TimeSpan.FromSeconds(30));
        provider.DefaultTimeUntilExpires.Returns(TimeSpan.FromMinutes(20));
        return provider;
    }

    private static void _StubRead(IDistributedReadWriteLock provider, string resource, IDistributedLease? lease) =>
        provider
            .TryAcquireReadLockAsync(resource, Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(lease));

    private static void _StubWrite(IDistributedReadWriteLock provider, string resource, IDistributedLease? lease) =>
        _StubWriteTask(provider, resource, Task.FromResult(lease));

    private static void _StubWriteTask(
        IDistributedReadWriteLock provider,
        string resource,
        Task<IDistributedLease?> result
    ) =>
        provider
            .TryAcquireWriteLockAsync(resource, Arg.Any<DistributedLockAcquireOptions>(), Arg.Any<CancellationToken>())
            .Returns(result);

    private static List<string> _RecordSuccessfulAcquires(
        IDistributedReadWriteLock provider,
        Action<DistributedLockMode, string, DistributedLockAcquireOptions>? onAcquire = null
    )
    {
        List<string> calls = [];

        provider
            .TryAcquireReadLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var resource = call.ArgAt<string>(0);
                onAcquire?.Invoke(DistributedLockMode.Read, resource, call.ArgAt<DistributedLockAcquireOptions>(1));
                calls.Add("r:" + resource);
                return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
            });

        provider
            .TryAcquireWriteLockAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var resource = call.ArgAt<string>(0);
                onAcquire?.Invoke(DistributedLockMode.Write, resource, call.ArgAt<DistributedLockAcquireOptions>(1));
                calls.Add("w:" + resource);
                return Task.FromResult<IDistributedLease?>(new CompositeTestLease(resource));
            });

        return calls;
    }

    private static async Task _AssertNoAcquireAsync(IDistributedReadWriteLock provider)
    {
        await provider.DidNotReceiveWithAnyArgs().TryAcquireReadLockAsync(default!, default, AbortToken);
        await provider.DidNotReceiveWithAnyArgs().TryAcquireWriteLockAsync(default!, default, AbortToken);
    }

    private static async Task<IDistributedLease?> _BlockUntilAsync(
        TaskCompletionSource started,
        Task<IDistributedLease?> result
    )
    {
        await Task.Yield();
        started.SetResult();
        return await result.ConfigureAwait(false);
    }

    private static async Task<IDistributedLease?> _ReturnNullAfterCancellationAsync(
        TaskCompletionSource started,
        CancellationToken cancellationToken
    )
    {
        await Task.Yield();
        started.SetResult();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }

        return null;
    }
}
