// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests;

public abstract class DistributedReadWriteLockTestsBase : TestBase
{
    private static readonly TimeSpan _WaitBound = TimeSpan.FromSeconds(30);
    private static readonly DistributedLockAcquireOptions _NoWait = new() { AcquireTimeout = TimeSpan.Zero };
    private static readonly LockKey<Guid> _Catalog = new("typed:catalog");

    protected abstract IDistributedReadWriteLock GetReaderWriterLockProvider(DistributedLockOptions? options = null);
    protected abstract TimeProvider TimeProvider { get; }
    protected abstract Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken);

    /// <summary>
    /// Waits on the wall clock until <paramref name="condition"/> holds, so a test can assert that background work
    /// happened. Throws <see cref="TimeoutException"/> when it still does not hold after the wait bound.
    /// </summary>
    /// <remarks>
    /// Use this, not <see cref="DrainUntilAsync"/>, before asserting that something happened. Advancing a fake clock
    /// only queues the monitor's continuation on the thread pool; on a loaded machine that continuation can stay
    /// undispatched for longer than any fixed number of yields, and a wait that gave up then fails an assertion the
    /// code was about to meet.
    /// </remarks>
    protected static Task WaitUntilAsync(
        Func<bool> condition,
        CancellationToken cancellationToken = default,
        [CallerArgumentExpression(nameof(condition))] string? conditionExpression = null
    ) =>
        Eventually.UntilAsync(
            condition,
            _WaitBound,
            TimeSpan.FromMilliseconds(1),
            cancellationToken: cancellationToken,
            conditionExpression: conditionExpression
        );

    /// <summary>
    /// Waits on the wall clock until <paramref name="condition"/> returns <see langword="true"/>, calling it every
    /// millisecond, so a condition can also drive time forward between checks. Throws
    /// <see cref="TimeoutException"/> when it still does not hold after the wait bound.
    /// </summary>
    protected static Task WaitUntilAsync(
        Func<Task<bool>> condition,
        CancellationToken cancellationToken = default,
        [CallerArgumentExpression(nameof(condition))] string? conditionExpression = null
    ) =>
        Eventually.UntilAsync(
            _ => condition(),
            _WaitBound,
            TimeSpan.FromMilliseconds(1),
            cancellationToken: cancellationToken,
            conditionExpression: conditionExpression
        );

    /// <summary>Advances time one second at a time until <paramref name="lostToken"/> fires.</summary>
    /// <remarks>
    /// One advance is not enough on a fake clock: the monitor re-arms its poll delay only once its continuation runs,
    /// so an advance that lands before it re-arms leaves the poll parked. Each round advances again until the loss is
    /// observed, within the wall-clock wait bound.
    /// </remarks>
    private Task _AdvanceUntilLostAsync(CancellationToken lostToken)
    {
        return WaitUntilAsync(
            async () =>
            {
                if (lostToken.IsCancellationRequested)
                {
                    return true;
                }

                await AdvanceTimeAsync(TimeSpan.FromSeconds(1), AbortToken);

                return lostToken.IsCancellationRequested;
            },
            AbortToken
        );
    }

    /// <summary>
    /// Gives queued background work a short, bounded chance to run, stopping early once <paramref name="condition"/>
    /// holds. Use it only to let work settle or before asserting that something did <em>not</em> happen; the budget is
    /// a fixed number of scheduler turns, so it can end before slow work finishes. To wait for something that must
    /// happen, use <see cref="WaitUntilAsync(Func{bool}, CancellationToken, string?)"/>.
    /// </summary>
    protected static async Task DrainUntilAsync(Func<bool> condition, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < 2000 && !condition(); i++)
        {
            if (i % 100 is 0)
            {
                // real-wait: lets timer callbacks run before a negative check; absent work raises no signal
                await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(1), cancellationToken);
            }
            else
            {
                await Task.Yield();
            }
        }
    }

    protected virtual Task WaitForWriterQueuedAsync(string resource, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    [Fact]
    public virtual async Task should_allow_multiple_readers_and_release_on_dispose()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        await using (var first = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken))
        await using (var second = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken))
        {
            first.LeaseId.Should().NotBe(second.LeaseId);
            (await provider.GetReaderCountAsync(resource, AbortToken)).Should().Be(2);
        }

        (await provider.IsReadLockedAsync(resource, AbortToken)).Should().BeFalse();
    }

    /// <summary>
    /// Read and write handles honour the renew contract: they renew while held and report <see langword="false"/>
    /// once released, on every backend.
    /// </summary>
    [Fact]
    public virtual async Task should_not_renew_read_and_write_handles_after_release()
    {
        var provider = GetReaderWriterLockProvider();

        await using var reader = await provider.AcquireReadLockAsync(
            Faker.Random.AlphaNumeric(10),
            cancellationToken: AbortToken
        );
        await using var writer = await provider.AcquireWriteLockAsync(
            Faker.Random.AlphaNumeric(10),
            cancellationToken: AbortToken
        );

        (await reader.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();
        (await writer.RenewAsync(cancellationToken: AbortToken)).Should().BeTrue();

        await reader.ReleaseAsync();
        await writer.ReleaseAsync();

        (await reader.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
        (await writer.RenewAsync(cancellationToken: AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_acquire_write_lock_exclusively()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        await using var writer1 = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        (await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken)).Should().BeNull();
        (await provider.TryAcquireReadLockAsync(resource, _NoWait, AbortToken)).Should().BeNull();

        await writer1.ReleaseAsync();

        await using var writer2 = await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken);
        writer2.Should().NotBeNull();
    }

    [Fact]
    public virtual async Task should_hold_the_same_read_and_write_lock_by_its_typed_key_and_its_string()
    {
        var provider = GetReaderWriterLockProvider();
        var id = Guid.NewGuid();
        var resource = $"typed:catalog:{id}";

        await using (var reader = await provider.AcquireReadLockAsync(_Catalog, id, cancellationToken: AbortToken))
        {
            reader.Resource.Should().Be(resource);
            (await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken)).Should().BeNull();
            (await provider.TryAcquireWriteLockAsync(_Catalog, id, _NoWait, AbortToken)).Should().BeNull();
        }

        await using var writer = await provider.AcquireWriteLockAsync(_Catalog, id, cancellationToken: AbortToken);

        writer.Resource.Should().Be(resource);
        (await provider.TryAcquireReadLockAsync(resource, _NoWait, AbortToken)).Should().BeNull();
        (await provider.TryAcquireReadLockAsync(_Catalog, id, _NoWait, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_release_read_lock_and_allow_writer()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);

        await using var reader = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);
        (await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken)).Should().BeNull();

        await reader.ReleaseAsync();

        await using var writer = await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken);
        writer.Should().NotBeNull();
    }

    [Fact]
    public virtual async Task should_queue_second_writer_and_unblock_after_first_releases()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var firstWriter = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);

        var secondWriterTask = provider.AcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(5) },
            AbortToken
        );
        await WaitForWriterQueuedAsync(resource, AbortToken);

        // A zero-timeout probe fails only while the first writer still holds the lock, so it proves the contention the
        // queued writer waits behind without a quiet window; a lock that let a second writer in would hand it a lease.
        (await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken))
            .Should()
            .BeNull("the first writer still holds the lock");
        secondWriterTask.IsCompleted.Should().BeFalse();

        await firstWriter.ReleaseAsync();
        await _AdvanceUntilCompletedAsync(secondWriterTask, TimeSpan.FromMilliseconds(200));

        await using var secondWriter = await secondWriterTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        secondWriter.Should().NotBeNull();
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_leave_lock_held_when_release_on_dispose_is_false()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var handle = await provider.AcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { ReleaseOnDispose = false },
            AbortToken
        );

        await handle.DisposeAsync();

        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();

        await handle.ReleaseAsync();
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_be_idempotent_for_stale_release()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var handle = await provider.AcquireWriteLockAsync(resource, cancellationToken: AbortToken);
        await handle.ReleaseAsync();

        var act = async () => await handle.ReleaseAsync();

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(DistributedLockMode.Write, DistributedLockMode.Read, 200)]
    [InlineData(DistributedLockMode.Read, DistributedLockMode.Write, 500)]
    public virtual async Task should_throw_when_acquire_is_blocked_by_incompatible_holder(
        DistributedLockMode holderMode,
        DistributedLockMode contenderMode,
        int timeoutMs
    )
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        var acquireTimeout = TimeSpan.FromMilliseconds(timeoutMs);

        await using var holder = await _AcquireAsync(provider, resource, holderMode);

        // The acquire-timeout is driven by the provider's TimeProvider, so the fake-clock world must be advanced
        // past it for the timeout to fire; the wall-clock world fires on its own and absorbs the extra advance.
        var acquireTask = _AcquireAsync(
            provider,
            resource,
            contenderMode,
            new DistributedLockAcquireOptions { AcquireTimeout = acquireTimeout }
        );

        var act = async () =>
        {
            await _AdvanceUntilCompletedAsync(acquireTask, acquireTimeout);
            await acquireTask.Bounded();
        };

        await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
    }

    public virtual async Task should_prefer_queued_writer_over_new_reader()
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var reader = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);

        var writerTask = provider.TryAcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(20) },
            AbortToken
        );

        await WaitForWriterQueuedAsync(resource, AbortToken);

        var blockedReader = await provider.TryAcquireReadLockAsync(resource, _NoWait, AbortToken);
        await reader.ReleaseAsync();

        await _AdvanceUntilCompletedAsync(writerTask, TimeSpan.FromSeconds(1));

        await using var writer = await writerTask;

        blockedReader.Should().BeNull();
        writer.Should().NotBeNull();
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_clear_writer_waiting_marker_when_try_acquire_write_aborts(bool cancel)
    {
        var provider = GetReaderWriterLockProvider();
        var resource = Faker.Random.AlphaNumeric(10);
        await using var reader = await provider.AcquireReadLockAsync(resource, cancellationToken: AbortToken);

        if (cancel)
        {
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));

            var act = async () =>
                await provider.TryAcquireWriteLockAsync(
                    resource,
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromSeconds(5) },
                    cts.Token
                );

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            var result = await provider.TryAcquireWriteLockAsync(resource, _NoWait, AbortToken);

            result.Should().BeNull();
            (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeFalse();
            (await provider.GetReaderCountAsync(resource, AbortToken)).Should().Be(1);
        }

        await using var secondReader = await provider.TryAcquireReadLockAsync(resource, _NoWait, AbortToken);
        secondReader.Should().NotBeNull();
    }

    public virtual Task should_fire_handle_lost_token_when_read_lock_ttl_expires()
    {
        return _AssertHandleLostOnTtlExpiryAsync(DistributedLockMode.Read);
    }

    public virtual Task should_fire_handle_lost_token_when_write_lock_ttl_expires()
    {
        return _AssertHandleLostOnTtlExpiryAsync(DistributedLockMode.Write);
    }

    public virtual async Task should_auto_extend_write_lock()
    {
        var provider = GetReaderWriterLockProvider(
            new DistributedLockOptions { AutoExtensionCadenceFraction = 0.1, PollingCadenceFraction = 0.1 }
        );
        var resource = Faker.Random.AlphaNumeric(10);

        await using var writer = await provider.AcquireWriteLockAsync(
            resource,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(1),
                Monitoring = LockMonitoringMode.AutoExtend,
            },
            AbortToken
        );

        await AdvanceTimeAsync(TimeSpan.FromSeconds(3), AbortToken);
        await WaitUntilAsync(() => writer.RenewalCount > 0, AbortToken);

        writer.RenewalCount.Should().BePositive();
        (await provider.IsWriteLockedAsync(resource, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_acquire_composite_read_write_set_in_canonical_order_and_collapse_modes()
    {
        var provider = GetReaderWriterLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();

        // Supplied out of order, and `first` is asked for in both modes. Canonicalization sorts by resource and
        // collapses the pair to a single Write child, because a write lock subsumes a read lock.
        await using (
            var handle = await provider.AcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest(second, DistributedLockMode.Read),
                    new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
                    new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                ],
                cancellationToken: AbortToken
            )
        )
        {
            handle.Resource.Should().Be($"w:{first}+r:{second}");
            (await provider.IsWriteLockedAsync(first, AbortToken)).Should().BeTrue();
            (await provider.IsReadLockedAsync(second, AbortToken)).Should().BeTrue();
        }

        (await provider.IsWriteLockedAsync(first, AbortToken)).Should().BeFalse();
        (await provider.IsReadLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    /// <summary>
    /// The end-to-end SC1 proof, and the reason the mixed <c>(resource, mode)</c> set exists at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This test only means something because both composites are launched <em>concurrently</em> and each releases as
    /// soon as it is whole. A test where one caller acquires its entire set before the other starts proves nothing —
    /// the second caller simply blocks on the first resource, which happens with or without canonical ordering.
    /// </para>
    /// <para>
    /// X asks for <c>{read first, write second}</c>; Y asks for <c>{read second, write first}</c>. Y's input order is
    /// the reverse of canonical. Strip the ordinal sort and Y acquires <c>read(second)</c> first, so the interleave
    /// where X holds <c>read(first)</c> waiting on <c>write(second)</c> while Y holds <c>read(second)</c> waiting on
    /// <c>write(first)</c> becomes reachable — a circular wait, and both callers time out to <see langword="null"/>.
    /// With canonical ordering both sort to first → second, one wins the contended resource, finishes, releases, and
    /// the other follows. Every iteration must therefore see BOTH composites succeed.
    /// </para>
    /// <para>
    /// This is a probabilistic guard — a lucky scheduler could serialize the two callers and hide a regression in any
    /// single run, which is why the race repeats. The <em>deterministic</em> ordering guard lives in the unit tests,
    /// where acquire-call order is directly observable against a mock. Both are required; neither suffices alone.
    /// </para>
    /// </remarks>
    [Fact]
    public virtual async Task should_not_deadlock_when_two_callers_request_opposite_mixed_orders_concurrently()
    {
        var provider = GetReaderWriterLockProvider();

        for (var iteration = 0; iteration < 20; iteration++)
        {
            var (first, second) = CompositeTestResources.CreatePair();
            // No run reaches this limit. A short one fails on a busy machine without any deadlock: the clock passes it
            // while the first caller still compiles its first acquire and release.
            var options = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromHours(1) };

            // Both callers are released from one barrier onto separate pool threads. Without this the composites do
            // not actually race: an in-process provider's acquire can complete without ever yielding, so simply
            // calling the async method would run caller X to completion before caller Y was even constructed — and a
            // serialized pair cannot form a circular wait, which would make this test pass with the ordinal sort
            // deleted. It has to genuinely interleave to have any teeth.
            using var startLine = new SemaphoreSlim(0, 2);
            using var callerSource = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            var callerToken = callerSource.Token;

            Task<bool> RunContenderAsync(IReadOnlyList<DistributedReadWriteLockRequest> requests) =>
                Task.Run(
                    async () =>
                    {
                        await startLine.WaitAsync(callerToken);

                        await using var handle = await provider.TryAcquireAllAsync(requests, options, callerToken);

                        return handle is not null;
                    },
                    callerToken
                );

            var callerX = RunContenderAsync([
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Write),
            ]);

            var callerY = RunContenderAsync([
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
            ]);

            startLine.Release(2);

            var race = Task.WhenAll(callerX, callerY);
            bool acquiredX;
            bool acquiredY;

            try
            {
                await WaitUntilAsync(
                    async () =>
                    {
                        if (!race.IsCompleted)
                        {
                            await AdvanceTimeAsync(TimeSpan.FromMilliseconds(200), AbortToken);
                        }

                        return race.IsCompleted;
                    },
                    AbortToken
                );

                acquiredX = await callerX;
                acquiredY = await callerY;
            }
            finally
            {
                // On a genuine ordering regression the two callers deadlock and the wait above throws while they
                // are still running against a real backend. Cancel and drain them: an abandoned caller would go on to
                // acquire and hold real locks past the end of this test, turning one honest failure into a cascade of
                // unrelated ones, and its fault would surface later as an unobserved task exception.
                await callerSource.CancelAsync();
                await _DrainCancelledRaceAsync(race);
            }

            acquiredX.Should().BeTrue($"caller X must form its composite on iteration {iteration}");
            acquiredY.Should().BeTrue($"caller Y must form its composite on iteration {iteration}");
        }
    }

    [Fact]
    public virtual async Task should_release_earlier_composite_children_when_later_resource_is_contended()
    {
        var provider = GetReaderWriterLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();

        // A blocker holds the ordinally-LATER resource, so the composite acquires `first` and then fails on `second`.
        await using var blocker = await provider.AcquireWriteLockAsync(second, cancellationToken: AbortToken);

        var handle = await provider.TryAcquireAllAsync(
            [
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Write),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
            ],
            _NoWait,
            AbortToken
        );

        // Rollback proved by observable effect: `first` was genuinely acquired, then released again.
        handle.Should().BeNull();
        (await provider.IsWriteLockedAsync(first, AbortToken)).Should().BeFalse();
        (await provider.IsWriteLockedAsync(second, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_renew_and_release_composite_read_write_lease()
    {
        var provider = GetReaderWriterLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();

        await using var handle = await provider.AcquireAllAsync(
            [
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Write),
            ],
            cancellationToken: AbortToken
        );

        (await handle.RenewAsync(TimeSpan.FromSeconds(30), AbortToken)).Should().BeTrue();
        await handle.ReleaseAsync();

        (await provider.IsReadLockedAsync(first, AbortToken)).Should().BeFalse();
        (await provider.IsWriteLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_keep_composite_read_write_resources_when_disposed_without_release()
    {
        var provider = GetReaderWriterLockProvider();
        var (first, second) = CompositeTestResources.CreatePair();

        var handle = await provider.AcquireAllAsync(
            [
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Write),
            ],
            new DistributedLockAcquireOptions { ReleaseOnDispose = false },
            AbortToken
        );

        await handle.DisposeAsync();

        (await provider.IsReadLockedAsync(first, AbortToken)).Should().BeTrue();
        (await provider.IsWriteLockedAsync(second, AbortToken)).Should().BeTrue();

        await handle.ReleaseAsync();

        (await provider.IsReadLockedAsync(first, AbortToken)).Should().BeFalse();
        (await provider.IsWriteLockedAsync(second, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_return_child_lease_for_single_canonical_read_write_resource()
    {
        var provider = GetReaderWriterLockProvider();
        var (first, _) = CompositeTestResources.CreatePair();

        // Both entries name one resource, so the canonical set has a single item and there is no composite to build:
        // the provider's own lease is returned, keeping its real LeaseId and its bare resource name.
        await using (
            var handle = await provider.AcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                    new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
                ],
                cancellationToken: AbortToken
            )
        )
        {
            handle.Resource.Should().Be(first);
            handle.LeaseId.Should().NotBeNullOrEmpty();
            (await provider.IsWriteLockedAsync(first, AbortToken)).Should().BeTrue();
        }

        (await provider.IsWriteLockedAsync(first, AbortToken)).Should().BeFalse();
    }

    private Task<IDistributedLease> _AcquireAsync(
        IDistributedReadWriteLock provider,
        string resource,
        DistributedLockMode mode,
        DistributedLockAcquireOptions? options = null
    )
    {
        return mode == DistributedLockMode.Read
            ? provider.AcquireReadLockAsync(resource, options, AbortToken)
            : provider.AcquireWriteLockAsync(resource, options, AbortToken);
    }

    private async Task _AssertHandleLostOnTtlExpiryAsync(DistributedLockMode mode)
    {
        var provider = GetReaderWriterLockProvider(new DistributedLockOptions { PollingCadenceFraction = 0.1 });
        var resource = Faker.Random.AlphaNumeric(10);
        await using var handle = await _AcquireAsync(
            provider,
            resource,
            mode,
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromSeconds(1),
                Monitoring = LockMonitoringMode.Monitor,
            }
        );

        await _AdvanceUntilLostAsync(handle.LostToken);

        handle.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    private async Task _AdvanceUntilCompletedAsync(Task task, TimeSpan step)
    {
        for (var i = 0; i < 20 && !task.IsCompleted; i++)
        {
            await AdvanceTimeAsync(step, AbortToken);
            await Task.Yield();
        }
    }

    /// <summary>
    /// Awaits the cancelled race so both callers are settled before the test leaves the iteration, swallowing the
    /// cancellation and any acquire fault they report on the way down. Only reached when the race has already failed,
    /// so there is no outcome left to assert — the point is to leave no caller running.
    /// </summary>
#pragma warning disable ERP022 // The race has already failed; draining it must not mask that failure with a new one.
    private static async Task _DrainCancelledRaceAsync(Task race)
    {
        try
        {
            await race;
        }
        catch (Exception)
        {
            // ignored
        }
    }
#pragma warning restore ERP022
}
