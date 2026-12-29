// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.Hosting;
using Headless.Sql;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

#pragma warning disable HF2003 // The tests take a session lock on purpose while a unit is open, to prove that it contends with the transaction lock.

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresUnitOfWorkTransactionLockTests : TestBase
{
    private static readonly LockKey<Guid> _Wallet = new("wallet");
    private readonly string _connectionString;
    private readonly ServiceProvider _services;
    private readonly IUnitOfWorkFactory _factory;
    private readonly IDistributedLock _lockProvider;
    private readonly IDistributedReadWriteLock _readWriteLockProvider;

    public PostgresUnitOfWorkTransactionLockTests(PostgreSqlDistributedLockFixture fixture)
    {
        _connectionString = fixture.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.UsePostgreSql(_connectionString));
        services.AddUnitOfWork();

        _services = services.BuildServiceProvider();
        _factory = _services.GetRequiredService<IUnitOfWorkFactory>();
        _lockProvider = _services.GetRequiredService<IDistributedLock>();
        _readWriteLockProvider = _services.GetRequiredService<IDistributedReadWriteLock>();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_hold_the_lock_inside_the_unit_and_release_it_when_unit_ends(bool complete)
    {
        // given
        var resource = _CreateResourceName();
        var key = _KeyFor(resource);

        // when — complete commits; dispose without complete is an implicit rollback
        await using (var scope = await _BeginUnitAsync())
        {
            var handle = await scope.Locks.AcquireAsync(resource, cancellationToken: AbortToken);

            handle.Resource.Should().Be(resource);
            (await _CountAdvisoryLocksAsync(key)).Should().BePositive();
            (await _TrySessionLockAsync(key)).Should().BeFalse();

            if (complete)
            {
                await scope.Unit.CompleteAsync(AbortToken);
            }
        }

        // then
        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
        (await _TrySessionLockAsync(key)).Should().BeTrue();
    }

    [Fact]
    public async Task should_try_acquire_null_while_another_unit_holds_it_and_a_handle_after_it_completes()
    {
        // given
        var resource = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        // when / then
        (await contender.Locks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();

        await holder.Unit.CompleteAsync(AbortToken);

        (await contender.Locks.TryAcquireAsync(resource, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(resource));
    }

    [Fact]
    public async Task should_time_out_a_bounded_acquire_and_leave_the_unit_usable()
    {
        // given
        var resource = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        // when
        var act = () =>
            contender
                .Locks.AcquireAsync(resource, TimeSpan.FromMilliseconds(300), AbortToken)
                .AsTask()
                .Bounded(TimeSpan.FromSeconds(10));

        // then — the wait is server-bounded, not unbounded, and the timeout did not abort the transaction
        await act.Should().ThrowAsync<LockAcquisitionTimeoutException>();
        (await contender.Locks.TryAcquireAsync(_CreateResourceName(), cancellationToken: AbortToken))
            .Should()
            .NotBeNull();

        // and the lock_timeout did not leak past the acquire: a later statement in the same unit is unbounded
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");
    }

    [Fact]
    public async Task should_not_leak_the_lock_timeout_after_a_bounded_acquire_succeeds()
    {
        // given
        await using var connection = new NpgsqlConnection(_connectionString);

        await _factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // when
                await unit.TransactionLocks.AcquireAsync(_CreateResourceName(), TimeSpan.FromSeconds(5), AbortToken);

                // then — a later statement in the unit runs under the unit's own lock_timeout, not the acquire's
                (await _CurrentLockTimeoutAsync(connection, unit)).Should().Be("0");
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_leave_the_unit_usable_when_a_bounded_acquire_is_cancelled()
    {
        // given
        var resource = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when
        var act = async () =>
            await contender.Locks.AcquireAsync(resource, TimeSpan.FromSeconds(30), cancellation.Token);

        // then — the cancelled wait neither aborted the unit's transaction nor left the acquire's timeout behind
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await contender.Locks.TryAcquireAsync(_CreateResourceName(), cancellationToken: AbortToken))
            .Should()
            .NotBeNull();
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");
        await contender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_succeed_when_the_unit_already_holds_the_lock()
    {
        // given
        var resource = _CreateResourceName();
        var key = _KeyFor(resource);

        await using var connection = new NpgsqlConnection(_connectionString);
        await _factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

                // when — the unit's transaction is the owner, so acquiring again is granted on every wait shape
                var bounded = await unit.TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(5), AbortToken);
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

        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
    }

    [Fact]
    public async Task should_try_acquire_with_a_bounded_wait_and_succeed_once_released()
    {
        // given
        var resource = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        // when — release the holder once the contender is inside its bounded wait
        var acquire = contender.Locks.TryAcquireAsync(resource, TimeSpan.FromSeconds(10), AbortToken);
        await _WaitUntilWaitingOnAdvisoryLockAsync(contender.Connection);
        await holder.Unit.CompleteAsync(AbortToken);
        var handle = await acquire;

        // then
        handle.Should().Be(new TransactionLockHandle(resource));
    }

    [Fact]
    public async Task should_run_inside_run_async_and_release_after_the_block()
    {
        // given
        var resource = _CreateResourceName();
        var key = _KeyFor(resource);
        await using var connection = new NpgsqlConnection(_connectionString);

        // when
        await _factory.RunAsync(
            connection,
            async (unit, ct) =>
            {
                await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: ct);
                (await _CountAdvisoryLocksAsync(key)).Should().BePositive();
            },
            cancellationToken: AbortToken
        );

        // then
        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
    }

    [Fact]
    public async Task should_refuse_a_unit_with_no_relational_resource()
    {
        // given

        await _factory.RunAsync(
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_refuse_transaction_locks_on_a_completed_unit(bool bindBeforeComplete)
    {
        // given
        await using var scope = await _BeginUnitAsync();
        var binding = bindBeforeComplete ? scope.Locks : null;
        await scope.Unit.CompleteAsync(AbortToken);

        // when / then
        if (binding is not null)
        {
            var acquire = async () => await binding.AcquireAsync(_CreateResourceName(), cancellationToken: AbortToken);
            await acquire.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Completed*");
        }
        else
        {
            var access = () => scope.Locks;
            access.Should().Throw<InvalidOperationException>();
        }
    }

    [Fact]
    public async Task should_hold_every_resource_of_a_set_and_release_them_on_complete()
    {
        // given
        var (first, second) = _CreateOrderedPair();

        await using var connection = new NpgsqlConnection(_connectionString);
        await _factory.RunAsync(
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
                (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().BePositive();
                (await _CountAdvisoryLocksAsync(_KeyFor(second))).Should().BePositive();
            },
            AbortToken
        );

        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(second))).Should().Be(0);
    }

    [Fact]
    public async Task should_take_nothing_from_a_contended_set_and_keep_what_the_unit_held_before()
    {
        // given — the contender already holds "earlier"; another unit holds "blocked", which sorts last
        var prefix = "uow-transaction-lock-set:" + Guid.NewGuid() + ":";
        var earlier = prefix + "a";
        var free = prefix + "b";
        var blocked = prefix + "c";

        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(blocked, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();
        await contender.Locks.AcquireAsync(earlier, cancellationToken: AbortToken);

        // when
        var handles = await contender.Locks.TryAcquireAllAsync(
            [blocked, free, earlier],
            TimeSpan.FromMilliseconds(300),
            AbortToken
        );

        // then — refused as a whole: the free resource it took is released, the earlier hold survives
        handles.Should().BeNull();
        (await _CountAdvisoryLocksAsync(_KeyFor(free))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(earlier))).Should().BePositive();
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");

        // and the unit's transaction is still usable
        (await contender.Locks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
        await contender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_bound_the_whole_set_by_one_budget_and_name_the_joined_set_on_timeout()
    {
        // given — both resources are held elsewhere, so a per-resource budget would wait twice as long
        var (first, second) = _CreateOrderedPair();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAllAsync([first, second], cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        // when
        var act = () =>
            contender
                .Locks.AcquireAllAsync([second, first], TimeSpan.FromSeconds(1), AbortToken)
                .AsTask()
                .Bounded(TimeSpan.FromSeconds(10));

        // then
        (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>())
            .Which.Resource.Should()
            .Be(first + "+" + second);
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");
    }

    [Fact]
    public async Task should_spend_one_budget_across_the_set_not_one_per_resource()
    {
        // given — one holder per resource; the first is released halfway through the contender's budget
        var (first, second) = _CreateOrderedPair();
        await using var firstHolder = await _BeginUnitAsync();
        await firstHolder.Locks.AcquireAsync(first, cancellationToken: AbortToken);
        await using var secondHolder = await _BeginUnitAsync();
        await secondHolder.Locks.AcquireAsync(second, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        var releaseFirst = Task.Run(
            async () =>
            {
                // Releasing the first holder 1 s into the contender's 2 s budget is what tells one shared budget
                // (2 s in all) from a fresh budget per resource (3 s).
                // real-wait: the budget is spent against PostgreSQL's lock_timeout, a server clock no fake moves
                await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);
                await firstHolder.Unit.CompleteAsync(AbortToken);
            },
            AbortToken
        );

        // when
        // wall-clock: the database server times the lock wait, so only real time shows that it waited
        var stopwatch = Stopwatch.StartNew();
        var handles = await contender.Locks.TryAcquireAllAsync([first, second], TimeSpan.FromSeconds(2), AbortToken);
        var elapsed = stopwatch.Elapsed;
        await releaseFirst;

        // then — the second resource waited only for the second left over (about 2 s in all), not a fresh 2 s (3 s)
        handles.Should().BeNull();
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.8));
        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.7));
        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().Be(0);
    }

    [Fact]
    public async Task should_acquire_a_set_in_ordinal_order_whatever_order_the_caller_lists_it()
    {
        // given — a holder takes only the first resource
        var (first, second) = _CreateOrderedPair();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(first, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        // when — the contender lists the free resource first; it must still wait on the first one before the second
        var acquire = contender.Locks.AcquireAllAsync([second, first], Timeout.InfiniteTimeSpan, AbortToken).AsTask();
        await _WaitUntilWaitingOnAdvisoryLockAsync(contender.Connection);

        // then — while it waits on the first, it has not taken the second
        (await _CountAdvisoryLocksAsync(_KeyFor(second))).Should().Be(0);

        await holder.Unit.CompleteAsync(AbortToken);
        var handles = await acquire;

        handles.Select(h => h.Resource).Should().Equal(first, second);
        await contender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_release_what_a_cancelled_set_took_and_leave_the_unit_usable()
    {
        // given
        var (first, second) = _CreateOrderedPair();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(second, cancellationToken: AbortToken);
        await using var contender = await _BeginUnitAsync();

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));

        // when — the first resource is granted, then the wait on the second is cancelled
        var act = async () =>
            await contender.Locks.AcquireAllAsync([first, second], TimeSpan.FromSeconds(30), cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().Be(0);
        (await contender.Locks.TryAcquireAsync(first, cancellationToken: AbortToken)).Should().NotBeNull();
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");
        await contender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_acquire_synchronously_with_the_same_wait_shapes()
    {
        // given
        var (first, second) = _CreateOrderedPair();
        var contended = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(contended, cancellationToken: AbortToken);
        await using var scope = await _BeginUnitAsync();
        var locks = scope.Locks;

        // when
        var single = locks.Acquire(first);
        var set = locks.AcquireAll([second, first], TimeSpan.FromSeconds(5));
        // wall-clock: the database server times the lock wait, so only real time shows that it waited
        var stopwatch = Stopwatch.StartNew();
        var bounded = locks.TryAcquire(contended, TimeSpan.FromMilliseconds(300));
        var elapsed = stopwatch.Elapsed;
        var throwing = () => locks.AcquireAll([first, contended], TimeSpan.FromMilliseconds(300));

        // then — a bounded synchronous wait expires into null, not an exception, and leaves the unit usable
        single.Should().Be(new TransactionLockHandle(first));
        set.Select(h => h.Resource).Should().Equal(first, second);
        bounded.Should().BeNull();
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        throwing.Should().Throw<LockAcquisitionTimeoutException>();
        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().BePositive();
        (await _CurrentLockTimeoutAsync(scope.Connection, scope.Unit)).Should().Be("0");

        await scope.Unit.CompleteAsync(AbortToken);
        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(second))).Should().Be(0);
    }

    [Fact]
    public async Task should_contend_with_a_session_lock_on_a_typed_key()
    {
        // given
        var id = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(_connectionString);
        await _factory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // when
                var handle = await unit.TransactionLocks.AcquireAsync(_Wallet, id, cancellationToken: AbortToken);

                // then
                handle.Resource.Should().Be($"wallet:{id}");

                // the session provider derives the same advisory key from the same typed name
                var lease = await _lockProvider.TryAcquireAsync(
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
        var resource = _CreateResourceName();
        var key = _KeyFor(resource);

        // when — two concurrent units acquire the same resource shared
        await using (var first = await _BeginUnitAsync())
        await using (var second = await _BeginUnitAsync())
        {
            var firstHandle = await first.Locks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
            var secondHandle = await second.Locks.TryAcquireSharedAsync(resource, cancellationToken: AbortToken);

            // then — both hold it at once
            firstHandle.Should().Be(new TransactionLockHandle(resource));
            secondHandle.Should().Be(new TransactionLockHandle(resource));
            (await _CountAdvisoryLocksAsync(key)).Should().Be(2);

            await first.Unit.CompleteAsync(AbortToken);
            (await _CountAdvisoryLocksAsync(key)).Should().Be(1);
            // second disposes without complete (implicit rollback)
        }

        (await _CountAdvisoryLocksAsync(key)).Should().Be(0);
        (await _TrySessionLockAsync(key)).Should().BeTrue();
    }

    [Fact]
    public async Task should_make_exclusive_wait_for_every_shared_holder_and_shared_wait_for_exclusive()
    {
        // given — two shared holders on one resource
        var resource = _CreateResourceName();
        await using var readerOne = await _BeginUnitAsync();
        await using var readerTwo = await _BeginUnitAsync();
        await readerOne.Locks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
        await readerTwo.Locks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var writer = await _BeginUnitAsync();

        // when — exclusive waits while both readers hold it
        var writerAcquire = writer.Locks.AcquireAsync(resource, TimeSpan.FromSeconds(10), AbortToken).AsTask();
        await _WaitUntilWaitingOnAdvisoryLockAsync(writer.Connection);

        // releasing only the first reader leaves the writer waiting on the second
        await readerOne.Unit.CompleteAsync(AbortToken);
        await using (var probe = await _BeginUnitAsync())
        {
            (await probe.Locks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();
        }
        writerAcquire.IsCompleted.Should().BeFalse();

        // releasing the last reader grants the writer
        await readerTwo.Unit.RollbackAsync();
        var writerHandle = await writerAcquire;
        writerHandle.Should().Be(new TransactionLockHandle(resource));

        // now a shared acquirer waits while the exclusive holder holds it
        await using var waitingReader = await _BeginUnitAsync();
        var readerAcquire = waitingReader
            .Locks.AcquireSharedAsync(resource, TimeSpan.FromSeconds(10), AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnAdvisoryLockAsync(waitingReader.Connection);
        readerAcquire.IsCompleted.Should().BeFalse();

        await writer.Unit.CompleteAsync(AbortToken);
        var readerHandle = await readerAcquire;
        readerHandle.Should().Be(new TransactionLockHandle(resource));
        await waitingReader.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_make_shared_and_exclusive_acquires_contend_on_the_same_resource()
    {
        // given — a unit holds a shared transaction lock
        var resource = _Wallet.GetResource(Guid.NewGuid());
        await using var sharedHolder = await _BeginUnitAsync();
        await sharedHolder.Locks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var exclusiveContender = await _BeginUnitAsync();

        // then — exclusive transaction lock and session mutex both contend; session read lock coexists
        (await exclusiveContender.Locks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();

        var sessionExclusive = await _lockProvider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        sessionExclusive.Should().BeNull();

        await using var sessionRead = await _readWriteLockProvider.TryAcquireReadLockAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.Zero },
            AbortToken
        );
        sessionRead.Should().NotBeNull();
        await sessionRead!.ReleaseAsync();

        await sharedHolder.Unit.CompleteAsync(AbortToken);

        // and once an exclusive holder takes it, a shared acquirer contends
        await exclusiveContender.Locks.AcquireAsync(resource, cancellationToken: AbortToken);
        await using var sharedContender = await _BeginUnitAsync();
        (await sharedContender.Locks.TryAcquireSharedAsync(resource, cancellationToken: AbortToken)).Should().BeNull();
        await exclusiveContender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_take_nothing_from_a_contended_mixed_set_and_keep_prior_holds_and_usability()
    {
        // given — contender already holds a shared lock and an exclusive lock; another unit holds "blocked" shared
        var prefix = "uow-transaction-lock-mixed:" + Guid.NewGuid() + ":";
        var earlierShared = prefix + "a";
        var earlierExclusive = prefix + "b";
        var freeShared = prefix + "c";
        var freeExclusive = prefix + "d";
        var blocked = prefix + "e";

        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireSharedAsync(blocked, cancellationToken: AbortToken);

        await using var contender = await _BeginUnitAsync();
        await contender.Locks.AcquireSharedAsync(earlierShared, cancellationToken: AbortToken);
        await contender.Locks.AcquireAsync(earlierExclusive, cancellationToken: AbortToken);

        // when — mixed set requests blocked exclusively (conflicts with holder's shared lock)
        DistributedReadWriteLockRequest[] requests =
        [
            new(blocked, DistributedLockMode.Write),
            new(freeExclusive, DistributedLockMode.Write),
            new(freeShared, DistributedLockMode.Read),
            new(earlierShared, DistributedLockMode.Read),
            new(earlierExclusive, DistributedLockMode.Write),
        ];

        var handles = await contender.Locks.TryAcquireAllAsync(requests, TimeSpan.FromMilliseconds(300), AbortToken);

        // then — refused all-or-nothing: neither new lock remains held, prior holds survive in their original modes,
        // and the unit stays usable
        handles.Should().BeNull();
        (await _CountAdvisoryLocksAsync(_KeyFor(freeShared))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(freeExclusive))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(earlierShared))).Should().Be(1);
        (await _CountAdvisoryLocksAsync(_KeyFor(earlierExclusive))).Should().Be(1);
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");

        await using (var probe = await _BeginUnitAsync())
        {
            (await probe.Locks.TryAcquireAsync(earlierShared, cancellationToken: AbortToken)).Should().BeNull();
            (await probe.Locks.TryAcquireSharedAsync(earlierShared, cancellationToken: AbortToken))
                .Should()
                .NotBeNull();
            (await probe.Locks.TryAcquireSharedAsync(earlierExclusive, cancellationToken: AbortToken))
                .Should()
                .BeNull();
            await probe.Unit.CompleteAsync(AbortToken);
        }

        // throwing AcquireAllAsync also rolls back new locks and leaves the transaction usable
        var act = () =>
            contender
                .Locks.AcquireAllAsync(
                    [
                        new DistributedReadWriteLockRequest(freeShared, DistributedLockMode.Read),
                        new DistributedReadWriteLockRequest(blocked, DistributedLockMode.Write),
                    ],
                    TimeSpan.FromMilliseconds(300),
                    AbortToken
                )
                .AsTask()
                .Bounded(TimeSpan.FromSeconds(10));

        (await act.Should().ThrowAsync<LockAcquisitionTimeoutException>())
            .Which.Resource.Should()
            .Be($"r:{freeShared}+w:{blocked}");
        (await _CountAdvisoryLocksAsync(_KeyFor(freeShared))).Should().Be(0);
        (await _CurrentLockTimeoutAsync(contender.Connection, contender.Unit)).Should().Be("0");
        (await contender.Locks.TryAcquireSharedAsync(freeShared, cancellationToken: AbortToken)).Should().NotBeNull();
        await contender.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_deduplicate_mixed_set_with_exclusive_winning_over_shared()
    {
        // given
        var (first, second) = _CreateOrderedPair();
        await using var holder = await _BeginUnitAsync();

        // when — first appears as both Read and Write; Write must win
        var handles = await holder.Locks.AcquireAllAsync(
            [
                new DistributedReadWriteLockRequest(second, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Read),
                new DistributedReadWriteLockRequest(first, DistributedLockMode.Write),
            ],
            cancellationToken: AbortToken
        );

        // then — first is held exclusively (blocks another reader), second is held shared (admits another reader)
        handles.Select(h => h.Resource).Should().Equal(first, second);
        await using var other = await _BeginUnitAsync();
        (await other.Locks.TryAcquireSharedAsync(first, cancellationToken: AbortToken)).Should().BeNull();
        (await other.Locks.TryAcquireSharedAsync(second, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(second));
        await other.Unit.CompleteAsync(AbortToken);
        await holder.Unit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_allow_same_or_weaker_reentry_and_refuse_shared_to_exclusive_upgrade()
    {
        // given — a unit holds one resource shared and another exclusive
        var (heldShared, free) = _CreateOrderedPair();
        var heldExclusive = _CreateResourceName();
        await using var unit = await _BeginUnitAsync();
        await unit.Locks.AcquireSharedAsync(heldShared, cancellationToken: AbortToken);
        await unit.Locks.AcquireAsync(heldExclusive, cancellationToken: AbortToken);

        // same-mode and weaker-mode re-entry succeed immediately
        (await unit.Locks.TryAcquireSharedAsync(heldShared, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldShared));
        (await unit.Locks.TryAcquireSharedAsync(heldExclusive, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldExclusive));
        (await unit.Locks.TryAcquireAsync(heldExclusive, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(heldExclusive));

        // when — attempting to upgrade heldShared from shared to exclusive (single or in a mixed set, async or sync)
        var singleUpgrade = async () => await unit.Locks.AcquireAsync(heldShared, cancellationToken: AbortToken);
        var setUpgrade = async () =>
            await unit.Locks.TryAcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest(free, DistributedLockMode.Write),
                    new DistributedReadWriteLockRequest(heldShared, DistributedLockMode.Write),
                ],
                cancellationToken: AbortToken
            );
        var syncUpgrade = () => unit.Locks.TryAcquire(heldShared);

        // then — refused before acquiring anything; free is untouched and heldShared remains Shared
        await singleUpgrade.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{heldShared}*");
        await setUpgrade.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{heldShared}*");
        syncUpgrade.Should().Throw<InvalidOperationException>().WithMessage($"*{heldShared}*");
        (await _CountAdvisoryLocksAsync(_KeyFor(free))).Should().Be(0);

        await using (var other = await _BeginUnitAsync())
        {
            (await other.Locks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
            (await other.Locks.TryAcquireAsync(heldShared, cancellationToken: AbortToken)).Should().BeNull();
            (await other.Locks.TryAcquireSharedAsync(heldShared, cancellationToken: AbortToken)).Should().NotBeNull();
            await other.Unit.CompleteAsync(AbortToken);
        }

        // transaction remains usable and releases its locks on complete
        (await unit.Locks.TryAcquireAsync(free, cancellationToken: AbortToken)).Should().NotBeNull();
        await unit.Unit.CompleteAsync(AbortToken);
        (await _CountAdvisoryLocksAsync(_KeyFor(heldShared))).Should().Be(0);
    }

    [Fact]
    public async Task should_acquire_shared_and_mixed_sets_synchronously()
    {
        // given
        var prefix = "uow-transaction-lock-sync-mixed:" + Guid.NewGuid() + ":";
        var first = prefix + "a";
        var second = prefix + "b";
        var third = prefix + "c";
        var contended = _CreateResourceName();
        await using var holder = await _BeginUnitAsync();
        await holder.Locks.AcquireAsync(contended, cancellationToken: AbortToken);
        await using var scope = await _BeginUnitAsync();
        var locks = scope.Locks;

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
        (await _CurrentLockTimeoutAsync(scope.Connection, scope.Unit)).Should().Be("0");

        await scope.Unit.CompleteAsync(AbortToken);
        (await _CountAdvisoryLocksAsync(_KeyFor(first))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(second))).Should().Be(0);
        (await _CountAdvisoryLocksAsync(_KeyFor(third))).Should().Be(0);
    }

    [Fact]
    public async Task should_enforce_transaction_locks_when_registered_standalone_alongside_in_memory_lease_provider()
    {
        // given — InMemory owns IDistributedLock; PostgreSQL provides only unit.TransactionLocks
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        services.AddHeadlessPostgreSqlTransactionLocks();
        services.AddUnitOfWork();

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var leaseLock = provider.GetRequiredService<IDistributedLock>();
        var resource = _CreateResourceName();

        // IDistributedLock still resolves to the InMemory provider, not PostgreSQL's connection-scoped provider
        leaseLock.Should().BeOfType<DistributedLock>();

        await using var readerConnection = new NpgsqlConnection(_connectionString);
        await using var writerConnection = new NpgsqlConnection(_connectionString);
        await using var reader = await factory.BeginAsync(readerConnection, AbortToken);
        await using var writer = await factory.BeginAsync(writerConnection, AbortToken);

        // when — a Read holder in one unit blocks a Write acquirer in a second unit until the first commits
        await reader.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);
        var writerAcquire = writer
            .TransactionLocks.AcquireAsync(resource, TimeSpan.FromSeconds(10), AbortToken)
            .AsTask();
        await _WaitUntilWaitingOnAdvisoryLockAsync(writerConnection);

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
    public async Task should_interoperate_between_use_postgresql_host_and_standalone_transaction_locks_host(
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

        var fullServices = new ServiceCollection();
        fullServices.AddLogging();
        fullServices.AddSingleton<IConfiguration>(configuration);
        fullServices.AddPostgreSqlSql(_connectionString);
        fullServices.AddHeadlessDistributedLocks(setup => setup.ConfigureOptions().UsePostgreSql());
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

        services.AddHeadlessPostgreSqlTransactionLocks();
        services.AddUnitOfWork();

        await using var standaloneProvider = services.BuildServiceProvider();
        var standaloneFactory = standaloneProvider.GetRequiredService<IUnitOfWorkFactory>();
        var resource = _CreateResourceName();

        await using var holderConnection = new NpgsqlConnection(_connectionString);
        await using var holder = await fullFactory.BeginAsync(holderConnection, AbortToken);
        await holder.TransactionLocks.AcquireSharedAsync(resource, cancellationToken: AbortToken);

        await using var contenderConnection = new NpgsqlConnection(_connectionString);
        await using var contender = await standaloneFactory.BeginAsync(contenderConnection, AbortToken);

        // when / then — standalone host contends on the exact same key until the UsePostgreSql host rolls back
        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken)).Should().BeNull();

        await holder.RollbackAsync();

        (await contender.TransactionLocks.TryAcquireAsync(resource, cancellationToken: AbortToken))
            .Should()
            .Be(new TransactionLockHandle(resource));

        // and the name carries the shared prefix
        (await _TrySessionLockAsync(_KeyFor(resource, keyPrefix))).Should().BeFalse();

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
        services.AddHeadlessPostgreSqlTransactionLocks();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        var resource = _CreateResourceName();

        // when
        await using var connection = new NpgsqlConnection(_connectionString);

        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                connection,
                async (unit, _) =>
                {
                    await unit.TransactionLocks.AcquireAsync(resource, cancellationToken: AbortToken);

                    // then
                    (await _CountAdvisoryLocksAsync(_KeyFor(resource))).Should().BePositive();
                },
                AbortToken
            );
    }

    private async Task<UnitScope> _BeginUnitAsync()
    {
        var connection = new NpgsqlConnection(_connectionString);

        try
        {
            var unit = await _factory.BeginAsync(connection, AbortToken);

            return new UnitScope(connection, unit);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static (string First, string Second) _CreateOrderedPair()
    {
        var prefix = "uow-transaction-lock-set:" + Guid.NewGuid() + ":";

        return (prefix + "a", prefix + "b");
    }

    private async Task _WaitUntilWaitingOnAdvisoryLockAsync(NpgsqlConnection waitingConnection)
    {
        var pid = waitingConnection.ProcessID;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pg_catalog.pg_locks WHERE locktype = 'advisory' AND NOT granted AND pid = @pid";
        command.Parameters.AddWithValue(nameof(pid), pid);

        // 200 probes 25 ms apart was the old bound; the contender must start waiting on an advisory lock within it.
        await Eventually.UntilAsync(
            async cancellationToken => (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L),
            ungrantedAdvisoryLocks => ungrantedAdvisoryLocks > 0,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(25)
        );
    }

    private static string _CreateResourceName() => "uow-transaction-lock-tests:" + Guid.NewGuid();

    private static PostgreSqlAdvisoryLockKey _KeyFor(string resource, string? keyPrefix = null) =>
        // The feature encodes KeyPrefix + resource exactly as the session provider does.
        PostgreSqlAdvisoryLockKey.FromString(
            (keyPrefix ?? DistributedLockOptions.DefaultKeyPrefix) + resource,
            allowHashing: true
        );

    private async Task<string?> _CurrentLockTimeoutAsync(NpgsqlConnection connection, IUnitOfWork unit)
    {
        var transaction = (NpgsqlTransaction)((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT current_setting('lock_timeout')";

        return (string?)await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task<bool> _TrySessionLockAsync(PostgreSqlAdvisoryLockKey key)
    {
        // A session-scoped advisory lock bound in the key's own form (bigint or int pair; PostgreSQL treats the
        // two as separate lock spaces): false while a transaction-scoped holder exists. The connection closes at
        // the end of this method, which releases a session lock this probe did take.
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT pg_catalog.pg_try_advisory_lock({key.AddKeyParameters(command)})";

        return (bool)(await command.ExecuteScalarAsync(AbortToken) ?? false);
    }

    private async Task<long> _CountAdvisoryLocksAsync(PostgreSqlAdvisoryLockKey key)
    {
        var (key1, key2) = key.Keys;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pg_catalog.pg_locks l
            JOIN pg_catalog.pg_database d ON d.oid = l.database
            WHERE l.locktype = 'advisory'
              AND l.granted
              AND d.datname = pg_catalog.current_database()
              AND l.classid = @k1
              AND l.objid = @k2
            """;
        command.Parameters.AddWithValue("k1", key1);
        command.Parameters.AddWithValue("k2", key2);

        return (long)(await command.ExecuteScalarAsync(AbortToken) ?? 0L);
    }

    private sealed class UnitScope(NpgsqlConnection connection, IUnitOfWork unit) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = connection;
        public IUnitOfWork Unit { get; } = unit;
        public UnitOfWorkTransactionLocks Locks => Unit.TransactionLocks;

        public async ValueTask DisposeAsync()
        {
            await Unit.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
