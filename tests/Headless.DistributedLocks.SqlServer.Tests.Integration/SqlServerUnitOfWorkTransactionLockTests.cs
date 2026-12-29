// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.DistributedLocks;
using Headless.DistributedLocks.SqlServer;
using Headless.Hosting;
using Headless.Sql;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

#pragma warning disable HF2003 // The tests take a session lock on purpose while a unit is open, to prove that it contends with the transaction lock.

[Collection<SqlServerDistributedLockFixture>]
public sealed class SqlServerUnitOfWorkTransactionLockTests(SqlServerDistributedLockFixture fixture) : TestBase
{
    private static readonly LockKey<Guid> _Wallet = new("wallet");

    [Fact]
    public async Task should_hold_the_lock_inside_the_unit_and_release_it_on_complete()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await using var unit = await factory.BeginAsync(connection, AbortToken);

        // when
        var handle = await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

        // then — a transaction lock on another connection contends while the unit holds it
        handle.Resource.Should().Be(resource);
        (await _TryContendAsync(resource)).Should().BeFalse();

        await unit.CompleteAsync(AbortToken);

        (await _TryContendAsync(resource)).Should().BeTrue();
    }

    [Fact]
    public async Task should_try_acquire_null_while_another_unit_holds_it_and_a_handle_after_it_completes()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);

        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

        // when / then
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);
        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();

        await holder.CompleteAsync(AbortToken);

        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(resource));
    }

    [Fact]
    public async Task should_time_out_a_bounded_acquire_and_leave_the_unit_usable()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);

        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        // when — the guard fails a wait that ignores the 300 ms bound, whatever longer limit ends it
        var act = async () =>
            await contender
                .TransactionLocks.AcquireAsync(resource, TimeSpan.FromMilliseconds(300), AbortToken)
                .Bounded(TimeSpan.FromSeconds(10));

        // then
        await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
        (await contender.TransactionLocks.TryAcquireAsync(_CreateResourceName(), cancellationToken: AbortToken))
            .Should()
            .NotBeNull();
    }

    [Fact]
    public async Task should_succeed_when_the_unit_already_holds_the_lock()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var connection = new SqlConnection(fixture.ConnectionString);

        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

                // when — the unit's transaction is the owner, so acquiring again is granted instead of reported as contention
                var bounded = await unit.TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(1), AbortToken);
                var unbounded = await unit.TransactionLocks.AcquireAsync(
                    resource,
                    Timeout.InfiniteTimeSpan,
                    AbortToken
                );
                var tryOnce = await unit.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken);

                // then
                bounded.Should().Be(new TransactionLockHandle(resource));
                unbounded.Should().Be(bounded);
                tryOnce.Should().Be(bounded);
            },
            AbortToken
        );

        (await _TryContendAsync(resource)).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_the_unit_usable_when_an_acquire_is_cancelled()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);

        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when
        var act = async () =>
            await contender.TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(30), cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await contender.TransactionLocks.TryAcquireAsync(_CreateResourceName(), cancellationToken: AbortToken))
            .Should()
            .NotBeNull();
        await contender.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_release_the_lock_when_the_unit_rolls_back()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var connection = new SqlConnection(fixture.ConnectionString);

        // when — dispose without complete is an implicit rollback
        await using (var unit = await factory.BeginAsync(connection, AbortToken))
        {
            await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);
            (await _TryContendAsync(resource)).Should().BeFalse();
        }

        // then
        (await _TryContendAsync(resource)).Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_a_unit_with_no_relational_resource()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        await factory.RunAsync(
            async (unit, _) =>
            {
                // when
                var act = async () =>
                    await unit.TransactionLocks.AcquireAsync(_CreateResourceName(), cancellationToken: AbortToken);

                // then
                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no relational resource*");
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_hold_every_resource_of_a_set_and_release_them_on_complete()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var connection = new SqlConnection(fixture.ConnectionString);

        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // when — unsorted, with a duplicate
                var handles = await unit.TransactionLocks.AcquireAllAsync(
                    [second, first, second],
                    cancellationToken: AbortToken
                );

                // then
                handles.Should().Equal(new TransactionLockHandle(first), new TransactionLockHandle(second));
                (await _TryContendAsync(first)).Should().BeFalse();
                (await _TryContendAsync(second)).Should().BeFalse();
            },
            AbortToken
        );

        (await _TryContendAsync(first)).Should().BeTrue();
        (await _TryContendAsync(second)).Should().BeTrue();
    }

    [Fact]
    public async Task should_take_nothing_from_a_contended_set_and_keep_what_the_unit_held_before()
    {
        // given — the contender already holds "earlier"; another unit holds "blocked", which sorts last
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var prefix = "uow-transaction-lock-set:" + Guid.NewGuid() + ":";
        var earlier = prefix + "a";
        var free = prefix + "b";
        var blocked = prefix + "c";

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(blocked, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);
        await contender.TransactionLocks.AcquireAsync(earlier, cancellationToken: AbortToken);

        // when
        var handles = await contender.TransactionLocks.TryAcquireAllAsync(
            [blocked, free, earlier],
            TimeSpan.FromMilliseconds(300),
            AbortToken
        );

        // then — refused as a whole: the free resource it took is released, the earlier hold survives
        handles.Should().BeNull();
        (await _TryContendAsync(free)).Should().BeTrue();
        (await _TryContendAsync(earlier)).Should().BeFalse();

        // and the unit's transaction is still usable, and its commit releases the earlier hold exactly once
        (await contender.TransactionLocks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
        await contender.CompleteAsync(AbortToken);
        (await _TryContendAsync(earlier)).Should().BeTrue();
    }

    [Fact]
    public async Task should_bound_the_whole_set_by_one_budget_and_name_the_joined_set_on_timeout()
    {
        // given — both resources are held elsewhere, so a per-resource budget would wait twice as long
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAllAsync([first, second], cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        // when — the guard fails a wait that ignores the 1 s budget, whatever longer limit ends it
        var act = async () =>
            await contender
                .TransactionLocks.AcquireAllAsync([second, first], TimeSpan.FromSeconds(1), AbortToken)
                .Bounded(TimeSpan.FromSeconds(10));

        // then
        (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>())
            .Which.Resource.Should()
            .Be(first + "+" + second);
    }

    [Fact]
    public async Task should_spend_one_budget_across_the_set_not_one_per_resource()
    {
        // given — one holder per resource; the first is released halfway through the contender's budget
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var firstHolderConnection = new SqlConnection(fixture.ConnectionString);
        await using var secondHolderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var firstHolder = await factory.BeginAsync(firstHolderConnection, AbortToken);
        await firstHolder.TransactionLocks.AcquireAsync(first, cancellationToken: AbortToken);
        await using var secondHolder = await factory.BeginAsync(secondHolderConnection, AbortToken);
        await secondHolder.TransactionLocks.AcquireAsync(second, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        var releaseFirst = Task.Run(
            async () =>
            {
                // Releasing the first holder 1 s into the contender's 2 s budget is what tells one shared budget
                // (2 s in all) from a fresh budget per resource (3 s).
                // real-wait: the budget is spent against SQL Server's lock wait, a server clock no fake moves
                await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
                await firstHolder.CompleteAsync(AbortToken);
            },
            AbortToken
        );

        // when
        // wall-clock: the database server times the lock wait, so only real time shows that it waited
        var stopwatch = Stopwatch.StartNew();
        var handles = await contender.TransactionLocks.TryAcquireAllAsync(
            [first, second],
            TimeSpan.FromSeconds(2),
            AbortToken
        );
        var elapsed = stopwatch.Elapsed;
        await releaseFirst;

        // then — the second resource waited only for the second left over (about 2 s in all), not a fresh 2 s (3 s)
        handles.Should().BeNull();
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.8));
        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.7));
        (await _TryContendAsync(first)).Should().BeTrue();
    }

    [Fact]
    public async Task should_acquire_a_set_in_ordinal_order_whatever_order_the_caller_lists_it()
    {
        // given — a holder takes only the first resource
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(first, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        // when — the contender lists the free resource first; it must still wait on the first one before the second
        var acquire = contender
            .TransactionLocks.AcquireAllAsync([second, first], Timeout.InfiniteTimeSpan, AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnApplicationLockAsync(contenderConnection);

        // then — while it waits on the first, it has not taken the second
        (await _TryContendAsync(second)).Should().BeTrue();

        await holder.CompleteAsync(AbortToken);
        var handles = await acquire;

        handles.Select(h => h.Resource).Should().Equal(first, second);
        await contender.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_release_what_a_cancelled_set_took_and_leave_the_unit_usable()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(second, cancellationToken: AbortToken);
        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when — the first resource is granted, then the wait on the second is cancelled
        var act = async () =>
            await contender.TransactionLocks.AcquireAllAsync(
                [first, second],
                TimeSpan.FromSeconds(30),
                cancellation.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _TryContendAsync(first)).Should().BeTrue();
        (await contender.TransactionLocks.TryAcquireAsync(first, cancellationToken: AbortToken)).Should().NotBeNull();
        await contender.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_acquire_synchronously_with_the_same_wait_shapes()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();
        var contended = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(contended, cancellationToken: AbortToken);
        await using var unit = await factory.BeginAsync(connection, AbortToken);
        var locks = unit.TransactionLocks;

        // when
        var single = locks.Acquire(first);
        var set = locks.AcquireAll([second, first], TimeSpan.FromSeconds(5));
        var bounded = locks.TryAcquire(contended, TimeSpan.FromMilliseconds(300));
        var throwing = () => locks.AcquireAll([first, contended], TimeSpan.FromMilliseconds(300));

        // then
        single.Should().Be(new TransactionLockHandle(first));
        set.Select(h => h.Resource).Should().Equal(first, second);
        bounded.Should().BeNull();
        throwing.Should().Throw<LockAcquisitionTimeoutException>();
        (await _TryContendAsync(first)).Should().BeFalse();

        await unit.CompleteAsync(AbortToken);
        (await _TryContendAsync(first)).Should().BeTrue();
        (await _TryContendAsync(second)).Should().BeTrue();
    }

    [Fact]
    public async Task should_contend_with_a_session_lock_on_a_typed_key()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var lockProvider = provider.GetRequiredService<IDistributedLock>();
        var id = Guid.NewGuid();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // when
                var handle = await unit.TransactionLocks.AcquireAsync(_Wallet, id, cancellationToken: AbortToken);

                // then
                handle.Resource.Should().Be($"wallet:{id}");

                // the session provider encodes the same typed name onto the same @Resource
                var lease = await lockProvider.TryAcquireAsync(
                    _Wallet,
                    id,
                    new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
                    AbortToken
                );
                lease.Should().BeNull();
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_allow_concurrent_units_to_hold_the_same_resource_shared_and_release_when_they_end()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var firstConnection = new SqlConnection(fixture.ConnectionString);
        await using var secondConnection = new SqlConnection(fixture.ConnectionString);

        // when — two concurrent units acquire the same resource shared
        await using (var first = await factory.BeginAsync(firstConnection, AbortToken))
        await using (var second = await factory.BeginAsync(secondConnection, AbortToken))
        {
            var firstHandle = await first.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
            var secondHandle = await second.TransactionLocks.TryAcquireSharedAsync(
                resource,
                cancellationToken: AbortToken
            );

            // then — both hold it at once, blocking an exclusive contender
            firstHandle.Should().Be(new TransactionLockHandle(resource));
            secondHandle.Should().Be(new TransactionLockHandle(resource));
            (await _TryContendAsync(resource)).Should().BeFalse();

            await first.CompleteAsync(AbortToken);
            // second still holds shared, so exclusive still contends
            (await _TryContendAsync(resource)).Should().BeFalse();
            // second disposes without complete (implicit rollback)
        }

        (await _TryContendAsync(resource)).Should().BeTrue();
    }

    [Fact]
    public async Task should_make_exclusive_wait_for_every_shared_holder_and_shared_wait_for_exclusive()
    {
        // given — two shared holders on one resource
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var readerOneConnection = new SqlConnection(fixture.ConnectionString);
        await using var readerTwoConnection = new SqlConnection(fixture.ConnectionString);
        await using var writerConnection = new SqlConnection(fixture.ConnectionString);
        await using var waitingReaderConnection = new SqlConnection(fixture.ConnectionString);

        await using var readerOne = await factory.BeginAsync(readerOneConnection, AbortToken);
        await using var readerTwo = await factory.BeginAsync(readerTwoConnection, AbortToken);
        await readerOne.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
        await readerTwo.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var writer = await factory.BeginAsync(writerConnection, AbortToken);

        // when — exclusive waits while both readers hold it
        var writerAcquire = writer
            .TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(10), AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnApplicationLockAsync(writerConnection);

        // releasing only the first reader leaves the writer waiting on the second
        await readerOne.CompleteAsync(AbortToken);
        (await _TryContendAsync(resource)).Should().BeFalse();
        writerAcquire.IsCompleted.Should().BeFalse();

        // releasing the last reader grants the writer
        await readerTwo.RollbackAsync();
        var writerHandle = await writerAcquire;
        writerHandle.Should().Be(new TransactionLockHandle(resource));

        // now a shared acquirer waits while the exclusive holder holds it
        await using var waitingReader = await factory.BeginAsync(waitingReaderConnection, AbortToken);
        var readerAcquire = waitingReader
            .TransactionLocks.AcquireSharedAsync(resource, TimeSpan.FromSeconds(10), AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnApplicationLockAsync(waitingReaderConnection);
        readerAcquire.IsCompleted.Should().BeFalse();

        await writer.CompleteAsync(AbortToken);
        var readerHandle = await readerAcquire;
        readerHandle.Should().Be(new TransactionLockHandle(resource));
        await waitingReader.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_make_shared_and_exclusive_acquires_contend_on_the_same_resource()
    {
        // given — a unit holds a shared transaction lock
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var lockProvider = provider.GetRequiredService<IDistributedLock>();
        var readWriteLockProvider = provider.GetRequiredService<IDistributedReadWriteLock>();
        var resource = _Wallet.GetResource(Guid.NewGuid());

        await using var sharedConnection = new SqlConnection(fixture.ConnectionString);
        await using var exclusiveConnection = new SqlConnection(fixture.ConnectionString);
        await using var sharedContenderConnection = new SqlConnection(fixture.ConnectionString);

        await using var sharedHolder = await factory.BeginAsync(sharedConnection, AbortToken);
        await sharedHolder.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var exclusiveContender = await factory.BeginAsync(exclusiveConnection, AbortToken);

        // then — exclusive transaction lock and session mutex both contend; session read lock coexists
        (await exclusiveContender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken))
            .Should()
            .BeNull();

        var sessionExclusive = await lockProvider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        sessionExclusive.Should().BeNull();

        await using var sessionRead = await readWriteLockProvider.TryAcquireReadLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        sessionRead.Should().NotBeNull();
        await sessionRead!.ReleaseAsync();

        await sharedHolder.CompleteAsync(AbortToken);

        // and once an exclusive holder takes it, a shared acquirer contends
        await exclusiveContender.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var sharedContender = await factory.BeginAsync(sharedContenderConnection, AbortToken);
        (await sharedContender.TransactionLocks.TryAcquireSharedAsync(resource, cancellationToken: AbortToken))
            .Should()
            .BeNull();
        await exclusiveContender.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_take_nothing_from_a_contended_mixed_set_and_keep_prior_holds_and_usability()
    {
        // given — contender already holds a shared lock and an exclusive lock; another unit holds "blocked" shared
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var prefix = "uow-transaction-lock-mixed:" + Guid.NewGuid() + ":";
        var earlierShared = prefix + "a";
        var earlierExclusive = prefix + "b";
        var freeShared = prefix + "c";
        var freeExclusive = prefix + "d";
        var blocked = prefix + "e";

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireSharedAsync(blocked, cancellationToken: AbortToken);

        await using var contender = await factory.BeginAsync(contenderConnection, AbortToken);
        await contender.TransactionLocks.AcquireSharedAsync(earlierShared, cancellationToken: AbortToken);
        await contender.TransactionLocks.AcquireAsync(earlierExclusive, cancellationToken: AbortToken);

        // when — mixed set requests blocked exclusively (conflicts with holder's shared lock)
        DistributedReadWriteLockRequest[] requests =
        [
            new(blocked, DistributedLockMode.Write),
            new(freeExclusive, DistributedLockMode.Write),
            new(freeShared, DistributedLockMode.Read),
            new(earlierShared, DistributedLockMode.Read),
            new(earlierExclusive, DistributedLockMode.Write),
        ];

        var handles = await contender.TransactionLocks.TryAcquireAllAsync(
            requests,
            TimeSpan.FromMilliseconds(300),
            AbortToken
        );

        // then — refused all-or-nothing: neither new lock remains held, prior holds survive in their original modes,
        // and the unit stays usable
        handles.Should().BeNull();
        (await _TryContendAsync(freeShared)).Should().BeTrue();
        (await _TryContendAsync(freeExclusive)).Should().BeTrue();
        (await _TryContendAsync(earlierShared)).Should().BeFalse();
        (await _TryContendAsync(earlierExclusive)).Should().BeFalse();

        await using (var probeConnection = new SqlConnection(fixture.ConnectionString))
        await using (var probe = await factory.BeginAsync(probeConnection, AbortToken))
        {
            (await probe.TransactionLocks.TryAcquireAsync(earlierShared, cancellationToken: AbortToken))
                .Should()
                .BeNull();
            (await probe.TransactionLocks.TryAcquireSharedAsync(earlierShared, cancellationToken: AbortToken))
                .Should()
                .NotBeNull();
            (await probe.TransactionLocks.TryAcquireSharedAsync(earlierExclusive, cancellationToken: AbortToken))
                .Should()
                .BeNull();
            await probe.CompleteAsync(AbortToken);
        }

        // throwing AcquireAllAsync also rolls back new locks and leaves the transaction usable
        var act = async () =>
            await contender.TransactionLocks.AcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest(freeShared, DistributedLockMode.Read),
                    new DistributedReadWriteLockRequest(blocked, DistributedLockMode.Write),
                ],
                TimeSpan.FromMilliseconds(300),
                AbortToken
            );

        (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>())
            .Which.Resource.Should()
            .Be($"r:{freeShared}+w:{blocked}");
        (await _TryContendAsync(freeShared)).Should().BeTrue();
        (await contender.TransactionLocks.TryAcquireSharedAsync(freeShared, cancellationToken: AbortToken))
            .Should()
            .NotBeNull();
        await contender.CompleteAsync(AbortToken);
        (await _TryContendAsync(earlierShared)).Should().BeTrue();
        (await _TryContendAsync(earlierExclusive)).Should().BeTrue();
    }

    [Fact]
    public async Task should_deduplicate_mixed_set_with_exclusive_winning_over_shared()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (first, second) = _CreateOrderedPair();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var otherConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);

        // when — first appears as both Read and Write; Write must win
        var handles = await holder.TransactionLocks.AcquireAllAsync(
            [
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
            ],
            cancellationToken: AbortToken
        );

        // then — first is held exclusively (blocks another reader), second is held shared (admits another reader)
        handles.Select(h => h.Resource).Should().Equal(first, second);
        await using var other = await factory.BeginAsync(otherConnection, AbortToken);
        (await other.TransactionLocks.TryAcquireSharedAsync(first, cancellationToken: AbortToken)).Should().BeNull();
        (await other.TransactionLocks.TryAcquireSharedAsync(second, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(second));
        await other.CompleteAsync(AbortToken);
        await holder.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_allow_same_or_weaker_reentry_and_refuse_shared_to_exclusive_upgrade()
    {
        // given — a unit holds one resource shared and another exclusive
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var (heldShared, free) = _CreateOrderedPair();
        var heldExclusive = _CreateResourceName();

        await using var unitConnection = new SqlConnection(fixture.ConnectionString);
        await using var unit = await factory.BeginAsync(unitConnection, AbortToken);
        await unit.TransactionLocks.AcquireSharedAsync(heldShared, cancellationToken: AbortToken);
        await unit.TransactionLocks.AcquireAsync(heldExclusive, cancellationToken: AbortToken);

        // same-mode and weaker-mode re-entry succeed immediately
        (await unit.TransactionLocks.TryAcquireSharedAsync(heldShared, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldShared));
        (await unit.TransactionLocks.TryAcquireSharedAsync(heldExclusive, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldExclusive));
        (await unit.TransactionLocks.TryAcquireAsync(heldExclusive, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldExclusive));

        // when — attempting to upgrade heldShared from shared to exclusive (single or in a mixed set, async or sync)
        var singleUpgrade = async () =>
            await unit.TransactionLocks.AcquireAsync(heldShared, cancellationToken: AbortToken);
        var setUpgrade = async () =>
            await unit.TransactionLocks.TryAcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest(free, DistributedLockMode.Write),
                    new DistributedReadWriteLockRequest(heldShared, DistributedLockMode.Write),
                ],
                cancellationToken: AbortToken
            );
        var syncUpgrade = () => unit.TransactionLocks.TryAcquire(heldShared);
        var unitTransaction = UnitOfWorkTransactions.RequireTransaction<SqlTransaction>(unit, "static-sync-upgrade");
        var staticSyncUpgrade = () =>
            SqlServerDistributedLock.TryAcquireWithTransaction(
                heldShared,
                unitTransaction,
                keyPrefix: DistributedLockOptions.DefaultKeyPrefix
            );

        // then — refused before acquiring anything; free is untouched and heldShared remains Shared (not Exclusive)
        await singleUpgrade.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{heldShared}*");
        await setUpgrade.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{heldShared}*");
        syncUpgrade.Should().Throw<InvalidOperationException>().WithMessage($"*{heldShared}*");
        staticSyncUpgrade
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*'{heldShared}'*")
            .And.Message.Should()
            .NotContain(DistributedLockOptions.DefaultKeyPrefix);
        (await _TryContendAsync(free)).Should().BeTrue();

        await using (var otherConnection = new SqlConnection(fixture.ConnectionString))
        await using (var other = await factory.BeginAsync(otherConnection, AbortToken))
        {
            (await other.TransactionLocks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
            (await other.TransactionLocks.TryAcquireAsync(heldShared, cancellationToken: AbortToken)).Should().BeNull();
            (await other.TransactionLocks.TryAcquireSharedAsync(heldShared, cancellationToken: AbortToken))
                .Should()
                .NotBeNull();
            await other.CompleteAsync(AbortToken);
        }

        // transaction remains usable and releases its locks on complete
        (await unit.TransactionLocks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
        await unit.CompleteAsync(AbortToken);
        (await _TryContendAsync(heldShared)).Should().BeTrue();
    }

    [Fact]
    public async Task should_acquire_shared_and_mixed_sets_synchronously()
    {
        // given
        await using var provider = _BuildProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var prefix = "uow-transaction-lock-sync-mixed:" + Guid.NewGuid() + ":";
        var first = prefix + "a";
        var second = prefix + "b";
        var third = prefix + "c";
        var contended = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await factory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireAsync(contended, cancellationToken: AbortToken);
        await using var unit = await factory.BeginAsync(connection, AbortToken);
        var locks = unit.TransactionLocks;

        // when
        var singleShared = locks.AcquireShared(first);
        var sharedSet = locks.AcquireAllShared([second, first], TimeSpan.FromSeconds(5));
        var mixedSet = locks.AcquireAll(
            [
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(third, DistributedLockMode.Write),
            ],
            TimeSpan.FromSeconds(5)
        );
        var contendedShared = locks.TryAcquireShared(contended, TimeSpan.FromMilliseconds(200));
        var contendedSharedSet = locks.TryAcquireAllShared([first, contended], TimeSpan.FromMilliseconds(200));
        var contendedMixed = locks.TryAcquireAll(
            [
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(contended, DistributedLockMode.Read),
            ],
            TimeSpan.FromMilliseconds(200)
        );

        // then
        singleShared.Should().Be(new TransactionLockHandle(first));
        sharedSet.Select(h => h.Resource).Should().Equal(first, second);
        mixedSet.Select(h => h.Resource).Should().Equal(first, third);
        contendedShared.Should().BeNull();
        contendedSharedSet.Should().BeNull();
        contendedMixed.Should().BeNull();

        await unit.CompleteAsync(AbortToken);
        (await _TryContendAsync(first)).Should().BeTrue();
        (await _TryContendAsync(second)).Should().BeTrue();
        (await _TryContendAsync(third)).Should().BeTrue();
    }

    [Fact]
    public async Task should_enforce_transaction_locks_when_registered_standalone_alongside_in_memory_lease_provider()
    {
        // given — InMemory owns IDistributedLock; SQL Server provides only unit.TransactionLocks
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        services.AddHeadlessSqlServerTransactionLocks();
        services.AddUnitOfWork();

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var leaseLock = provider.GetRequiredService<IDistributedLock>();
        var resource = _CreateResourceName();

        // IDistributedLock still resolves to the InMemory provider, not SQL Server's connection-scoped provider
        leaseLock.Should().BeOfType<DistributedLock>();

        await using var readerConnection = new SqlConnection(fixture.ConnectionString);
        await using var writerConnection = new SqlConnection(fixture.ConnectionString);
        await using var reader = await factory.BeginAsync(readerConnection, AbortToken);
        await using var writer = await factory.BeginAsync(writerConnection, AbortToken);

        // when — a Read holder in one unit blocks a Write acquirer in a second unit until the first commits
        await reader.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
        var writerAcquire = writer
            .TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(10), AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnApplicationLockAsync(writerConnection);

        // then
        writerAcquire.IsCompleted.Should().BeFalse();

        await reader.CompleteAsync(AbortToken);
        var writerHandle = await writerAcquire;
        writerHandle.Should().Be(new TransactionLockHandle(resource));
        await writer.CompleteAsync(AbortToken);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("rolling:", true)]
    [InlineData("rolling:", false)]
    public async Task should_interoperate_between_use_sql_server_host_and_standalone_transaction_locks_host(
        string? keyPrefix,
        bool besideLeaseProvider
    )
    {
        // Only the full provider needs a connection string. Both hosts must derive the same key.
        using var configuration = new ConfigurationManager();
        if (keyPrefix is not null)
        {
            configuration[$"{DistributedLockOptions.SectionPath}:KeyPrefix"] = keyPrefix;
        }

        // The lease below needs no token, and only a schema run creates the prefix's fence sequence.
        configuration[$"{SqlServerDistributedLockOptions.SectionPath}:EnableFencing"] = "false";

        var fullServices = new ServiceCollection();
        fullServices.AddLogging();
        fullServices.AddSingleton<IConfiguration>(configuration);
        fullServices.AddSqlServerSql(fixture.ConnectionString);
        fullServices.AddHeadlessDistributedLocks(setup => setup.ConfigureOptions().UseSqlServer());
        fullServices.AddUnitOfWork();
        await using var fullProvider = fullServices.BuildServiceProvider();
        var fullFactory = fullProvider.GetRequiredService<IUnitOfWorkFactory>();
        fullProvider
            .GetRequiredService<IOptions<DistributedLockOptions>>()
            .Value.KeyPrefix.Should()
            .Be(keyPrefix ?? DistributedLockOptions.DefaultKeyPrefix);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);

        // Beside a lease provider only ConfigureOptions() binds the shared section; alone, the transaction locks do.
        if (besideLeaseProvider)
        {
            services.AddHeadlessDistributedLocks(setup => setup.ConfigureOptions().UseInMemory());
        }

        services.AddHeadlessSqlServerTransactionLocks();
        services.AddUnitOfWork();

        await using var standaloneProvider = services.BuildServiceProvider();
        var standaloneFactory = standaloneProvider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var holderConnection = new SqlConnection(fixture.ConnectionString);
        await using var holder = await fullFactory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var contenderConnection = new SqlConnection(fixture.ConnectionString);
        await using var contender = await standaloneFactory.BeginAsync(contenderConnection, AbortToken);

        // when / then — standalone host contends on the exact same key until the UseSqlServer host rolls back
        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();

        await holder.RollbackAsync();

        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(resource));

        // and the name carries the shared prefix
        (await _TryContendAsync(resource, keyPrefix)).Should().BeFalse();

        // and the full host's lease shares the name with the standalone host's transaction lock
        var leases = fullProvider.GetRequiredService<IDistributedLock>();
        var noWait = new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero };
        (await leases.TryAcquireAsync(resource, noWait, AbortToken)).Should().BeNull();
        await contender.CompleteAsync(AbortToken);
        await using var lease = await leases.TryAcquireAsync(resource, noWait, AbortToken);
        lease.Should().NotBeNull();
    }

    [Fact]
    public async Task should_ignore_the_host_prefix_in_transaction_lock_names_beside_another_lease_provider()
    {
        // given: the host prefix names the leases of the other provider only
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHeadlessPrefix("env-one");
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        services.AddHeadlessSqlServerTransactionLocks();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        var resource = _CreateResourceName();

        // when
        await using var connection = new SqlConnection(fixture.ConnectionString);

        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                connection,
                async (unit, _) =>
                {
                    await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

                    // then
                    (await _TryContendAsync(resource)).Should().BeFalse();
                },
                AbortToken
            );
    }

    private static (string First, string Second) _CreateOrderedPair()
    {
        var prefix = "uow-transaction-lock-set:" + Guid.NewGuid() + ":";

        return (prefix + "a", prefix + "b");
    }

    private async Task _WaitUntilWaitingOnApplicationLockAsync(SqlConnection waitingConnection)
    {
        var sessionId = waitingConnection.ServerProcessId;

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // Not sys.dm_tran_locks: the server ends a session that reads it (error 596) when another test module on this
        // shared server drops its database at that moment.
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sys.dm_exec_requests
            WHERE session_id = @sessionId AND wait_type LIKE N'LCK[_]M[_]%' AND wait_resource LIKE N'APPLICATION:%'
            """;
        command.Parameters.AddWithValue("sessionId", sessionId);

        // 200 probes 25 ms apart was the old bound; the contender must start waiting on an application lock within it.
        await Eventually.UntilAsync(
            async cancellationToken =>
                Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture),
            waitingApplicationLocks => waitingApplicationLocks > 0,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(25)
        );
    }

    private ServiceProvider _BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.UseSqlServer(fixture.ConnectionString));
        services.AddUnitOfWork();

        return services.BuildServiceProvider();
    }

    private static string _CreateResourceName()
    {
        return "uow-transaction-lock-tests:" + Guid.NewGuid();
    }

    private async Task<bool> _TryContendAsync(string resource, string? keyPrefix = null)
    {
        // The static helper encodes KeyPrefix + resource exactly as the feature does, so both address one app lock.
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);

        var acquired = await SqlServerDistributedLock.TryAcquireWithTransactionAsync(
            resource,
            transaction,
            TimeSpan.Zero,
            keyPrefix: keyPrefix ?? DistributedLockOptions.DefaultKeyPrefix,
            cancellationToken: AbortToken
        );

        await transaction.RollbackAsync(AbortToken);

        return acquired;
    }
}
