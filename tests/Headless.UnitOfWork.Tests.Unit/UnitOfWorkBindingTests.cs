// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// The resource → unit binding's eviction rules, and in particular that the asynchronous lookup a begin uses has
/// finished abandoning a stale unit (its rollback, and the connection close that rides on it) before it returns.
/// </summary>
public sealed class UnitOfWorkBindingTests : TestBase
{
    [Fact]
    public async Task should_hand_back_a_live_unit_and_evict_a_terminal_one()
    {
        var binding = new UnitOfWorkBinding<object>();
        var key = new object();
        var factory = new UnitOfWorkFactory();
        var unit = factory.Enlist(new FakeUnitOfWorkResource());
        binding.Bind(key, unit);

        (await binding.TryGetAsync(key)).Should().BeSameAs(unit);
        binding.TryGet(key, out var found).Should().BeTrue();
        found.Should().BeSameAs(unit);

        await unit.CompleteAsync(AbortToken);

        (await binding.TryGetAsync(key)).Should().BeNull("a terminal unit is evicted");
        binding.TryGet(key, out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_reserve_the_connection_and_refuse_new_work_until_commit_finishes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = Substitute.For<IUnitOfWorkResource>();
        resource.IsOwned.Returns(true);
        resource.CommitAsync(AbortToken).Returns(new ValueTask(commitGate.Task));
        var driver = new DbConnectionUnitOfWorkDriver<SqliteConnection>();
        var factory = new UnitOfWorkFactory();
        await using var unit = factory.Enlist(resource);
        DbConnectionUnitOfWorkBinding.Bind(connection, unit);
        UnitOfWorkState? callbackState = null;
        using var registration = unit.OnCompleted(() =>
        {
            callbackState = unit.State;

            return ValueTask.CompletedTask;
        });

        var complete = unit.CompleteAsync(AbortToken).AsTask();

        try
        {
            unit.State.Should().Be(UnitOfWorkState.Completing);
            unit.Failure.Should().BeNull();
            callbackState.Should().BeNull();

            var read = () => connection.UnitOfWork();
            var begin = () => driver.BeginAsync(factory, connection, IsolationLevel.Unspecified, AbortToken).AsTask();
            var run = async () =>
                await driver.RunAsync<ResultBlock<bool>, bool>(
                    factory,
                    connection,
                    new ResultBlock<bool>((_, _) => Task.FromResult(true)),
                    UnitOfWorkScopeOption.JoinIfActive,
                    IsolationLevel.Unspecified,
                    AbortToken
                );
            var register = () => unit.OnCompleted(static () => ValueTask.CompletedTask);
            var completeAgain = () => unit.CompleteAsync(AbortToken).AsTask();

            read.Should().Throw<InvalidOperationException>().WithMessage("*completing*");
            await begin.Should().ThrowAsync<InvalidOperationException>().WithMessage("*completing*");
            await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*completing*");
            register.Should().Throw<InvalidOperationException>().WithMessage("*Completing*");
            await completeAgain.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already completing*");
            await unit.RollbackAsync();
            await resource.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            commitGate.SetResult();
            await complete;
        }

        unit.State.Should().Be(UnitOfWorkState.Completed);
        callbackState.Should().Be(UnitOfWorkState.Completed);
        connection.UnitOfWork().Should().BeNull();
    }

    [Fact]
    public async Task should_abandon_a_stale_owned_unit_before_the_async_lookup_returns()
    {
        var binding = new UnitOfWorkBinding<object>();
        var key = new object();
        var factory = new UnitOfWorkFactory();
        var resource = new GatedResource();
        var unit = factory.Enlist(resource);
        UnitOfWorkFailure? failure = null;
        unit.OnFailed(f =>
        {
            failure = f;

            return ValueTask.CompletedTask;
        });
        binding.Bind(key, unit);

        // The transaction ended behind the unit's back (disposed by hand, a pooled reset).
        resource.TransactionCompleted = true;

        var lookup = binding.TryGetAsync(key);

        lookup
            .IsCompleted.Should()
            .BeFalse("the lookup waits for the stale unit's rollback instead of leaving it to the background");
        resource.RollbackStarted.Task.IsCompleted.Should().BeTrue();

        resource.RollbackGate.SetResult();

        (await lookup).Should().BeNull("a stale unit is never handed back");
        unit.State.Should().Be(UnitOfWorkState.Failed);
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.Abandoned);
        (await binding.TryGetAsync(key)).Should().BeNull("the stale entry is gone");
    }

    [Fact]
    public async Task should_still_evict_a_stale_owned_unit_through_the_synchronous_lookup()
    {
        var binding = new UnitOfWorkBinding<object>();
        var key = new object();
        var factory = new UnitOfWorkFactory();
        var resource = new FakeUnitOfWorkResource();
        var unit = factory.Enlist(resource);
        binding.Bind(key, unit);
        resource.TransactionCompleted = true;

        binding.TryGet(key, out _).Should().BeFalse();

        unit.State.Should().Be(UnitOfWorkState.Failed, "the synchronous lookup abandons the stale unit as before");
    }

    [Fact]
    public async Task should_guard_connection_resource_against_superseded_binding_and_preserve_pre_commit_rollback()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        // 1. Pre-commit fault on live binding still rolls back and disposes once (atomic _finished).
        var failingTx = new SpyDbTransaction(connection, throwOnCommit: new InvalidOperationException("commit failed"));
        var liveResource = new DbConnectionUnitOfWorkResource(
            connection,
            failingTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var factory = new UnitOfWorkFactory();
        await using (var unit = factory.Enlist(liveResource))
        {
            DbConnectionUnitOfWorkBinding.Bind(connection, unit);
            var complete = () => unit.CompleteAsync(AbortToken).AsTask();
            await complete.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit failed");
        }

        failingTx.RollbackCalls.Should().Be(1, "pre-commit fault must still roll back the live transaction");
        failingTx.DisposeCalls.Should().Be(1, "atomic finished guard must dispose the transaction exactly once");

        // 2. Superseded binding neutralizes stale resource so late rollback, cleanup, and commit never touch reused tx.
        var reusedTx = new SpyDbTransaction(connection, throwOnCommit: null);
        var staleResource = new DbConnectionUnitOfWorkResource(
            connection,
            reusedTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var staleUnit = factory.Enlist(staleResource);
        DbConnectionUnitOfWorkBinding.Bind(connection, staleUnit);

        var activeUnit = factory.Enlist(new FakeUnitOfWorkResource());
        DbConnectionUnitOfWorkBinding.Bind(connection, activeUnit);

        staleResource.IsTransactionCompleted.Should().BeTrue();
        await staleResource.RollbackAsync(AbortToken);
        await staleResource.ReleaseAfterCommitAsync();
        reusedTx.RollbackCalls.Should().Be(0);
        reusedTx.DisposeCalls.Should().Be(0);

        var stalePrepare = () => staleResource.PrepareCommitAsync(AbortToken).AsTask();
        await stalePrepare
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        var staleCommit = () => staleResource.CommitAsync(AbortToken).AsTask();
        await staleCommit
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        reusedTx.CommitCalls.Should().Be(0);

        await staleUnit.DisposeAsync();
        await activeUnit.CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_invalidate_connection_resource_immediately_on_unbind_and_across_recycled_transaction_connections()
    {
        await using var conn1 = new SqliteConnection("Data Source=:memory:");
        await using var conn2 = new SqliteConnection("Data Source=:memory:");
        await conn1.OpenAsync(AbortToken);
        await conn2.OpenAsync(AbortToken);

        var factory = new UnitOfWorkFactory();

        // 1. Unbind immediately invalidates the detached resource before any successor binds the connection.
        var unboundTx = new SpyDbTransaction(conn1, throwOnCommit: null);
        var unboundResource = new DbConnectionUnitOfWorkResource(
            conn1,
            unboundTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var unboundUnit = factory.Enlist(unboundResource);
        DbConnectionUnitOfWorkBinding.Bind(conn1, unboundUnit);
        DbConnectionUnitOfWorkBinding.Unbind(conn1, unboundUnit);

        unboundResource
            .IsTransactionCompleted.Should()
            .BeTrue("Unbind must advance the binding generation immediately");
        await unboundResource.RollbackAsync(AbortToken);
        await unboundResource.ReleaseAfterCommitAsync();
        unboundTx.RollbackCalls.Should().Be(0);
        unboundTx.DisposeCalls.Should().Be(0);

        var unboundPrepare = () => unboundResource.PrepareCommitAsync(AbortToken).AsTask();
        await unboundPrepare
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        var unboundCommit = () => unboundResource.CommitAsync(AbortToken).AsTask();
        await unboundCommit
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        unboundTx.CommitCalls.Should().Be(0);
        await unboundUnit.DisposeAsync();

        // 2. Pooled connector recycling the same DbTransaction instance onto a distinct DbConnection wrapper (conn2)
        // must neutralize conn1's leaked resource even when conn1's own connection generation never changed.
        var recycledTx = new SpyDbTransaction(conn1, throwOnCommit: null);
        var conn1Resource = new DbConnectionUnitOfWorkResource(
            conn1,
            recycledTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var unit1 = factory.Enlist(conn1Resource);
        DbConnectionUnitOfWorkBinding.Bind(conn1, unit1);

        // Simulate Npgsql returning the physical connector to the pool and conn2 starting a new transaction on the
        // recycled NpgsqlTransaction object without Unbind(conn1, unit1) having run.
        recycledTx.RebindConnection(conn2);
        var conn2Resource = new DbConnectionUnitOfWorkResource(
            conn2,
            recycledTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var unit2 = factory.Enlist(conn2Resource);
        DbConnectionUnitOfWorkBinding.Bind(conn2, unit2);

        conn1Resource
            .IsTransactionCompleted.Should()
            .BeTrue("a recycled transaction rebound to another connection must neutralize the earlier unit");
        await conn1Resource.RollbackAsync(AbortToken);
        await conn1Resource.ReleaseAfterCommitAsync();
        recycledTx.RollbackCalls.Should().Be(0);
        recycledTx.DisposeCalls.Should().Be(0);

        var conn1Prepare = () => conn1Resource.PrepareCommitAsync(AbortToken).AsTask();
        await conn1Prepare
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        var conn1Commit = () => conn1Resource.CommitAsync(AbortToken).AsTask();
        await conn1Commit
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer the active binding*");
        recycledTx.CommitCalls.Should().Be(0);

        await unit1.DisposeAsync();
        conn2Resource.IsTransactionCompleted.Should().BeFalse();
        await unit2.CompleteAsync(AbortToken);
        recycledTx.CommitCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_invalidate_active_recycled_transaction_unit_when_earlier_connection_unbinds()
    {
        await using var conn1 = new SqliteConnection("Data Source=:memory:");
        await using var conn2 = new SqliteConnection("Data Source=:memory:");
        await conn1.OpenAsync(AbortToken);
        await conn2.OpenAsync(AbortToken);

        var factory = new UnitOfWorkFactory();
        var recycledTx = new SpyDbTransaction(conn1, throwOnCommit: null);

        var conn1Resource = new DbConnectionUnitOfWorkResource(
            conn1,
            recycledTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        var unit1 = factory.Enlist(conn1Resource);
        DbConnectionUnitOfWorkBinding.Bind(conn1, unit1);

        // Simulate conn1's transaction completing and Npgsql recycling the same DbTransaction instance onto conn2
        // while conn1 still holds its stale binding (the exact shape when HeadlessDbContext.DisposeAsync runs later).
        recycledTx.RebindConnection(conn2);
        var conn2Resource = new DbConnectionUnitOfWorkResource(
            conn2,
            recycledTx,
            static tx => ((SpyDbTransaction)tx).IsCompleted,
            owned: true
        );
        await using var unit2 = factory.Enlist(conn2Resource);
        DbConnectionUnitOfWorkBinding.Bind(conn2, unit2);

        // when — earlier scope disposes conn1 and unbinds unit1 while unit2 is actively using recycledTx.
        DbConnectionUnitOfWorkBinding.Unbind(conn1, unit1);

        // then — unit1 stays detached, and unit2 remains active and commits cleanly.
        conn1Resource.IsTransactionCompleted.Should().BeTrue();
        conn2Resource
            .IsTransactionCompleted.Should()
            .BeFalse("unbinding an earlier connection must not clobber a newer unit's recycled transaction generation");
        await unit2.CompleteAsync(AbortToken);
        recycledTx.CommitCalls.Should().Be(1);
        await unit1.DisposeAsync();
    }

    private sealed class SpyDbTransaction(DbConnection connection, Exception? throwOnCommit) : DbTransaction
    {
        private DbConnection _connection = connection;

        public bool IsCompleted { get; private set; }
        public int CommitCalls { get; private set; }
        public int RollbackCalls { get; private set; }
        public int DisposeCalls { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => _connection;

        public void RebindConnection(DbConnection nextConnection) => _connection = nextConnection;

        public override void Commit()
        {
            CommitCalls++;
            if (throwOnCommit is not null)
            {
                throw throwOnCommit;
            }

            IsCompleted = true;
        }

        public override void Rollback()
        {
            RollbackCalls++;
            IsCompleted = true;
        }

        protected override void Dispose(bool disposing)
        {
            DisposeCalls++;
            IsCompleted = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>An owned resource whose rollback blocks until the test releases it.</summary>
    private sealed class GatedResource : IRelationalUnitOfWorkResource
    {
        public TaskCompletionSource RollbackGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RollbackStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TransactionCompleted { get; set; }

        public bool IsOwned => true;

        public bool IsTransactionCompleted => TransactionCompleted;

        public DbConnection Connection => null!;

        public DbTransaction Transaction => null!;

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask RollbackAsync(CancellationToken cancellationToken)
        {
            RollbackStarted.TrySetResult();
            await RollbackGate.Task.Bounded();
        }
    }
}
