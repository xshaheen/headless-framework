// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Provider-portable acceptance scenarios for the unit-of-work contract against a real relational transaction
/// (PostgreSQL, SQL Server): owned commit/rollback, observed (caller-owned) commit/rollback, independent units,
/// the connection binding's join through <c>RunAsync</c>, and the refusal of a second begin on a bound connection. Every scenario proves its
/// outcome through <see cref="IUnitOfWorkResourceFixture.CountProbeRowsAsync" /> on an independent connection, not
/// through manager state alone. Scenarios that depend on scripted commit/rollback faults
/// (<see cref="FakeUnitOfWorkResource" />) stay in the in-memory <see cref="UnitOfWorkConformanceTests{TFixture}" />
/// suite — a real driver cannot be scripted to fault deterministically the same way.
/// </summary>
public abstract class UnitOfWorkResourceConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IUnitOfWorkResourceFixture
{
    private const string _FactoryCategory = "Headless.UnitOfWork.UnitOfWorkFactory";
    private static readonly Error _Refused = new ConflictError("test:refused", "The joined block refused.");

    [Fact]
    public virtual async Task should_commit_probe_row_and_drain_on_completed_in_order_when_owned_unit_completes()
    {
        await fixture.ResetAsync(AbortToken);
        using var logs = new CapturingLoggerProvider();
        await using var session = fixture.CreateSession(logs);
        await using var handle = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        List<int> order = [];

        handle.UnitOfWork.OnCompleted(() =>
        {
            order.Add(1);

            return ValueTask.CompletedTask;
        });
        handle.UnitOfWork.OnCompleted(() =>
        {
            order.Add(2);

            return ValueTask.CompletedTask;
        });

        await fixture.InsertProbeRowAsync(handle.UnitOfWork, "owned-complete", AbortToken);
        await handle.UnitOfWork.CompleteAsync(AbortToken);

        handle.UnitOfWork.State.Should().Be(UnitOfWorkState.Completed);
        await handle.DisposeUnitOfWorkAsync();

        order.Should().Equal(1, 2);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1, "the committed probe row must be durable");
        handle.Connection.State.Should().Be(ConnectionState.Closed, "the provider closes a connection it opened");
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public virtual async Task should_roll_back_probe_row_and_run_on_failed_abandoned_when_owned_unit_disposed_without_completing()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        UnitOfWorkFailure? failure = null;

        await using (var handle = await fixture.BeginOwnedAsync(session.Factory, AbortToken))
        {
            handle.UnitOfWork.OnFailed(f =>
            {
                failure = f;

                return ValueTask.CompletedTask;
            });

            await fixture.InsertProbeRowAsync(handle.UnitOfWork, "owned-abandon", AbortToken);
            // Disposed without a completion verb at the end of this block.
        }

        failure.Should().NotBeNull();
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.Abandoned);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0, "the abandoned probe row must not be durable");
    }

    [Fact]
    public virtual async Task should_roll_back_probe_row_and_run_on_failed_rolled_back_when_owned_unit_is_rolled_back()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var handle = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        UnitOfWorkFailure? failure = null;
        handle.UnitOfWork.OnFailed(f =>
        {
            failure = f;

            return ValueTask.CompletedTask;
        });

        await fixture.InsertProbeRowAsync(handle.UnitOfWork, "owned-rollback", AbortToken);
        await handle.UnitOfWork.RollbackAsync();

        failure.Should().NotBeNull();
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0, "the rolled-back probe row must not be durable");
    }

    [Fact]
    public virtual async Task should_be_idempotent_when_owned_unit_rollback_is_called_twice()
    {
        await using var session = fixture.CreateSession();
        await using var handle = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        var failedCalls = 0;
        handle.UnitOfWork.OnFailed(_ =>
        {
            failedCalls++;

            return ValueTask.CompletedTask;
        });

        // A second RollbackAsync must not re-invoke the real driver's rollback on an already-completed
        // transaction — the driver would throw if it did.
        await handle.UnitOfWork.RollbackAsync();
        await handle.UnitOfWork.RollbackAsync();

        failedCalls.Should().Be(1);
        handle.UnitOfWork.State.Should().Be(UnitOfWorkState.Failed);
    }

    [Fact]
    public virtual async Task should_keep_two_owned_units_independent_when_each_commits_its_own_row()
    {
        // Two owned begins are two connections and two transactions: each commits its own row, and neither
        // sees the other's registrations or outcome. Nothing joins here because each began on its own connection.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var first = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        await using var second = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        var order = new List<string>();
        first.UnitOfWork.OnCompleted(() =>
        {
            order.Add("first");

            return ValueTask.CompletedTask;
        });
        second.UnitOfWork.OnCompleted(() =>
        {
            order.Add("second");

            return ValueTask.CompletedTask;
        });

        await fixture.InsertProbeRowAsync(first.UnitOfWork, "first-row", AbortToken);
        await fixture.InsertProbeRowAsync(second.UnitOfWork, "second-row", AbortToken);
        await second.UnitOfWork.CompleteAsync(AbortToken);

        order.Should().Equal("second");
        first.UnitOfWork.State.Should().Be(UnitOfWorkState.Active);

        await first.UnitOfWork.RollbackAsync();

        order.Should().Equal(["second"], "the rolled-back unit never drains its completions");
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1, "only the completed unit's row is durable");
    }

    [Fact]
    public virtual async Task should_require_ownership_and_allow_rollback_with_a_result_after_the_owner_finishes()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        var runs = 0;

        var run = async () =>
            await fixture.RunOnAsync(
                session.Factory,
                owner.Connection,
                async (unit, ct) =>
                {
                    runs++;
                    await fixture.InsertProbeRowAsync(unit, "tentative", ct);
                    await unit.RollbackAsync();

                    return 42;
                },
                UnitOfWorkScopeOption.RejectAmbient,
                AbortToken
            );

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*RejectAmbient*");
        runs.Should().Be(0);
        owner.Connection.UnitOfWork().Should().BeSameAs(owner.UnitOfWork);
        await fixture.InsertProbeRowAsync(owner.UnitOfWork, "durable", AbortToken);
        await owner.UnitOfWork.CompleteAsync(AbortToken);

        (await run()).Should().Be(42);
        runs.Should().Be(1);
        owner.Connection.UnitOfWork().Should().BeNull();
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1, "only the owner's row should remain");
    }

    [Fact]
    public virtual async Task should_join_the_owners_unit_when_run_async_runs_on_a_bound_connection()
    {
        // A callee that wraps its own work in RunAsync(connection, …) under a caller that already began on that
        // connection joins the caller's unit: same handle, same transaction, and the commit stays with the owner.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        IUnitOfWork? joined = null;

        await fixture.RunOnAsync(
            session.Factory,
            owner.Connection,
            async (unit, ct) =>
            {
                joined = unit;
                await fixture.InsertProbeRowAsync(unit, "joined-row", ct);
            },
            AbortToken
        );

        joined.Should().BeSameAs(owner.UnitOfWork);
        owner.Connection.UnitOfWork().Should().BeSameAs(owner.UnitOfWork);
        // No mid-transaction count here: the owner's uncommitted row would block an independent SQL Server
        // reader until timeout. The fault scenario below proves nothing is durable until the owner decides.
        owner
            .UnitOfWork.State.Should()
            .Be(UnitOfWorkState.Active, "the joined block must not complete the owner's unit");

        await owner.UnitOfWork.CompleteAsync(AbortToken);

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
        owner.Connection.UnitOfWork().Should().BeNull("a terminal unit is evicted from the connection binding");
    }

    [Fact]
    public virtual async Task should_propagate_a_joined_blocks_fault_to_the_owner_and_leave_the_unit_to_it()
    {
        // The joined block owns nothing: its fault reaches the owner's block unchanged, and the unit is still the
        // owner's to roll back — which discards the joined block's row with everything else.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);

        var act = () =>
            fixture.RunOnAsync(
                session.Factory,
                owner.Connection,
                async (unit, ct) =>
                {
                    await fixture.InsertProbeRowAsync(unit, "doomed", ct);
                    throw new InvalidOperationException("joined block failed");
                },
                AbortToken
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("joined block failed");
        owner.UnitOfWork.State.Should().Be(UnitOfWorkState.Active, "only the owner decides the outcome");

        await owner.UnitOfWork.RollbackAsync();

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_commit_the_rows_of_a_static_block_that_takes_its_state()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var free = await _BeginAndCompleteAsync(session.Factory);

        await fixture.RunWithStateOnAsync(
            session.Factory,
            free.Connection,
            (Fixture: fixture, Name: "first"),
            static (unit, state, ct) => state.Fixture.InsertProbeRowAsync(unit, state.Name, ct),
            AbortToken
        );
        var length = await fixture.RunWithStateOnAsync(
            session.Factory,
            free.Connection,
            (Fixture: fixture, Name: "second"),
            static async (unit, state, ct) =>
            {
                await state.Fixture.InsertProbeRowAsync(unit, state.Name, ct);

                return state.Name.Length;
            },
            AbortToken
        );

        length.Should().Be(6);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(2);
    }

    [Fact]
    public virtual async Task should_roll_back_a_static_block_that_throws_or_returns_an_error()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var free = await _BeginAndCompleteAsync(session.Factory);

        var act = () =>
            fixture.RunWithStateOnAsync(
                session.Factory,
                free.Connection,
                fixture,
                static async (unit, fixture, ct) =>
                {
                    await fixture.InsertProbeRowAsync(unit, "thrown", ct);

                    throw new InvalidOperationException("state block failed");
                },
                AbortToken
            );
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("state block failed");

        var refused = await fixture.RunWithStateOnAsync(
            session.Factory,
            free.Connection,
            fixture,
            static async (unit, fixture, ct) =>
            {
                await fixture.InsertProbeRowAsync(unit, "refused", ct);

                return Result.Failure(_Refused);
            },
            AbortToken
        );

        refused.IsSuccess.Should().BeFalse("the block's own answer reaches the caller");
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_join_the_owners_unit_when_the_block_takes_its_state()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);

        var joined = await fixture.RunWithStateOnAsync(
            session.Factory,
            owner.Connection,
            fixture,
            static async (unit, fixture, ct) =>
            {
                await fixture.InsertProbeRowAsync(unit, "joined-row", ct);

                return unit;
            },
            AbortToken
        );

        joined.Should().BeSameAs(owner.UnitOfWork);
        owner.UnitOfWork.State.Should().Be(UnitOfWorkState.Active, "the commit stays with the owner");
        await owner.UnitOfWork.CompleteAsync(AbortToken);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_refuse_a_second_begin_on_a_connection_that_already_carries_a_live_unit()
    {
        // Two owning units cannot share one transaction; the refusal names the join and the hand-over.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);

        var act = () => fixture.BeginOwnedOnAsync(session.Factory, owner.Connection, AbortToken).AsTask();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*already carries an active unit of work*RunAsync(connection*connection.UnitOfWork()*"
        );
        owner.UnitOfWork.State.Should().Be(UnitOfWorkState.Active, "a refused begin must not disturb the owner");
        owner.Connection.UnitOfWork().Should().BeSameAs(owner.UnitOfWork);
    }

    [Fact]
    public virtual async Task should_refuse_a_second_enlist_on_a_connection_that_already_carries_a_live_unit()
    {
        // Observing the owner's own transaction from a second unit is the same misuse as a second begin: two
        // units over one transaction. The enlist is refused before it registers anything.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var owner = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        var transaction = ((IRelationalUnitOfWorkResource)owner.UnitOfWork.Resource!).Transaction;

        var act = () => fixture.EnlistOn(session.Factory, owner.Connection, transaction);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*already carries an active unit of work*RunAsync(connection*connection.UnitOfWork()*");
        owner.UnitOfWork.State.Should().Be(UnitOfWorkState.Active, "a refused enlist must not disturb the owner");
        owner.Connection.UnitOfWork().Should().BeSameAs(owner.UnitOfWork);
    }

    [Fact]
    public virtual async Task should_evict_an_owned_unit_whose_transaction_ended_without_it()
    {
        // The transaction under an owned unit can end without the unit knowing (disposed by hand here). The
        // stale binding must not hand that unit to a later RunAsync, which would run its writes outside any
        // transaction and report success: the binding abandons the unit, and the next begin starts fresh.
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var stale = await fixture.BeginOwnedAsync(session.Factory, AbortToken);

        await ((IRelationalUnitOfWorkResource)stale.UnitOfWork.Resource!).Transaction.DisposeAsync();

        stale.Connection.UnitOfWork().Should().BeNull("an owned unit whose transaction ended is evicted");
        stale.UnitOfWork.State.Should().Be(UnitOfWorkState.Failed, "the eviction abandons the unit");

        IUnitOfWork? fresh = null;
        await fixture.RunOnAsync(
            session.Factory,
            stale.Connection,
            async (unit, ct) =>
            {
                fresh = unit;
                await fixture.InsertProbeRowAsync(unit, "fresh", ct);
            },
            AbortToken
        );

        fresh.Should().NotBeSameAs(stale.UnitOfWork, "RunAsync begins a new unit instead of joining the stale one");
        (await fixture.CountProbeRowsAsync(AbortToken))
            .Should()
            .Be(1, "the fresh unit's own commit made the row durable");
    }

    [Fact]
    public virtual async Task should_drain_without_committing_when_an_observed_unit_completes_after_the_callers_commit()
    {
        await fixture.ResetAsync(AbortToken);
        using var logs = new CapturingLoggerProvider();
        await using var session = fixture.CreateSession(logs);
        await using var handle = await fixture.EnlistObservedAsync(session.Factory, AbortToken);
        var calls = 0;
        handle.UnitOfWork.OnCompleted(() =>
        {
            calls++;

            return ValueTask.CompletedTask;
        });

        await fixture.InsertProbeRowAsync(handle.UnitOfWork, "observed-complete", AbortToken);
        await handle.CommitTransactionAsync(AbortToken);
        await handle.UnitOfWork.CompleteAsync(AbortToken);

        calls.Should().Be(1);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1, "the caller's own commit made the row durable");
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public virtual async Task should_log_the_forgotten_completion_warning_when_an_observed_unit_is_disposed_without_a_verb_after_the_callers_commit()
    {
        await fixture.ResetAsync(AbortToken);
        using var logs = new CapturingLoggerProvider();
        await using var session = fixture.CreateSession(logs);
        var calls = 0;
        IUnitOfWork unit;

        await using (var handle = await fixture.EnlistObservedAsync(session.Factory, AbortToken))
        {
            unit = handle.UnitOfWork;
            handle.UnitOfWork.OnCompleted(() =>
            {
                calls++;

                return ValueTask.CompletedTask;
            });
            await fixture.InsertProbeRowAsync(handle.UnitOfWork, "observed-forgotten", AbortToken);
            await handle.CommitTransactionAsync(AbortToken);
            // Forgotten completion: disposed without CompleteAsync or RollbackAsync after the caller's own commit.
        }

        calls.Should().Be(0);
        unit.State.Should().Be(UnitOfWorkState.Failed);
        (await fixture.CountProbeRowsAsync(AbortToken))
            .Should()
            .Be(1, "the caller's own commit already made the row durable");

        logs.Entries.Should()
            .ContainSingle(e =>
                e.Level == LogLevel.Warning && string.Equals(e.Category, _FactoryCategory, StringComparison.Ordinal)
            )
            .Which.Message.Should()
            .Contain("disposed without CompleteAsync or RollbackAsync");
    }

    [Fact]
    public virtual async Task should_not_log_the_forgotten_completion_warning_when_the_callers_rollback_is_followed_by_an_explicit_rollback()
    {
        await fixture.ResetAsync(AbortToken);
        using var logs = new CapturingLoggerProvider();
        await using var session = fixture.CreateSession(logs);
        await using var handle = await fixture.EnlistObservedAsync(session.Factory, AbortToken);
        UnitOfWorkFailure? failure = null;
        handle.UnitOfWork.OnFailed(f =>
        {
            failure = f;

            return ValueTask.CompletedTask;
        });

        await fixture.InsertProbeRowAsync(handle.UnitOfWork, "observed-rollback", AbortToken);
        await handle.RollbackTransactionAsync(AbortToken);
        await handle.UnitOfWork.RollbackAsync();

        failure.Should().NotBeNull();
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0, "the caller's own rollback discarded the row");
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public virtual async Task should_not_warn_when_an_observed_unit_is_disposed_before_the_transaction_completes()
    {
        await fixture.ResetAsync(AbortToken);
        using var logs = new CapturingLoggerProvider();
        await using var session = fixture.CreateSession(logs);
        await using var handle = await fixture.EnlistObservedAsync(session.Factory, AbortToken);

        await fixture.InsertProbeRowAsync(handle.UnitOfWork, "observed-open-dispose", AbortToken);
        // The operation failed: the unit is disposed while the transaction is still open.
        await handle.DisposeUnitOfWorkAsync();
        await handle.RollbackTransactionAsync(AbortToken);

        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public virtual async Task should_roll_back_and_throw_when_a_marked_owned_unit_completes()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var handle = await fixture.BeginOwnedAsync(session.Factory, AbortToken);
        var completions = 0;
        UnitOfWorkFailure? failure = null;
        handle.UnitOfWork.OnCompleted(() =>
        {
            completions++;

            return ValueTask.CompletedTask;
        });
        handle.UnitOfWork.OnFailed(f =>
        {
            failure = f;

            return ValueTask.CompletedTask;
        });

        await _RunRefusedJoinAsync(session.Factory, handle.Connection);
        var act = () => handle.UnitOfWork.CompleteAsync(AbortToken).AsTask();

        var thrown = (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which;
        thrown.Error.Should().BeSameAs(_Refused);
        completions.Should().Be(0);
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        failure.Exception.Should().BeSameAs(thrown);
        handle.UnitOfWork.State.Should().Be(UnitOfWorkState.Failed);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_leave_the_callers_transaction_open_and_marked_when_a_joined_block_fails_on_an_observed_unit()
    {
        await fixture.ResetAsync(AbortToken);
        await using var session = fixture.CreateSession();
        await using var handle = await fixture.EnlistObservedAsync(session.Factory, AbortToken);
        var completions = 0;
        UnitOfWorkFailure? failure = null;
        handle.UnitOfWork.OnCompleted(() =>
        {
            completions++;

            return ValueTask.CompletedTask;
        });
        handle.UnitOfWork.OnFailed(f =>
        {
            failure = f;

            return ValueTask.CompletedTask;
        });

        await _RunRefusedJoinAsync(
            session.Factory,
            ((IRelationalUnitOfWorkResource)handle.UnitOfWork.Resource!).Connection
        );

        handle.UnitOfWork.State.Should().Be(UnitOfWorkState.Active, "the transaction belongs to the caller");
        handle.UnitOfWork.RollbackOnlyError.Should().BeSameAs(_Refused);

        // The caller read the mark, so it rolls its own transaction back and settles the unit.
        await handle.RollbackTransactionAsync(AbortToken);
        var act = () => handle.UnitOfWork.CompleteAsync(AbortToken).AsTask();

        (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which.Error.Should().BeSameAs(_Refused);
        completions.Should().Be(0);
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
    }

    /// <summary>A handle whose connection carries no unit any more, so the next call on it begins its own.</summary>
    private async Task<UnitOfWorkResourceHandle> _BeginAndCompleteAsync(IUnitOfWorkFactory factory)
    {
        var handle = await fixture.BeginOwnedAsync(factory, AbortToken);
        await handle.UnitOfWork.CompleteAsync(AbortToken);

        return handle;
    }

    private async Task _RunRefusedJoinAsync(IUnitOfWorkFactory factory, DbConnection connection)
    {
        var joined = await fixture.RunOnAsync<Result>(
            factory,
            connection,
            async (unit, ct) =>
            {
                await fixture.InsertProbeRowAsync(unit, "refused", ct);

                return _Refused;
            },
            UnitOfWorkScopeOption.JoinIfActive,
            AbortToken
        );

        joined.IsSuccess.Should().BeFalse();
    }
}

/// <summary>
/// The mixed-stack join: EF Core owns the unit of work, and a raw-ADO helper handed the context's connection —
/// a Dapper repository, a bulk insert — wraps its own work in the provider's <c>RunAsync(connection, …)</c> and
/// joins that unit through the connection binding. The reverse (an EF begin or <c>RunAsync(db, …)</c> over a
/// connection an ADO unit already owns) is refused rather than joined.
/// </summary>
public abstract class UnitOfWorkCrossProviderJoinConformanceTests<TFixture>(
    TFixture fixture,
    Action<DbContextOptionsBuilder> useProvider
) : TestBase
    where TFixture : IUnitOfWorkResourceFixture
{
    /// <summary>
    /// Whether an independent connection can count uncommitted rows without blocking on the active transaction's lock.
    /// </summary>
    protected virtual bool SupportsMidTransactionCount => false;

    [Fact]
    public virtual async Task should_join_an_ef_owned_unit_from_the_ado_run_async_on_the_contexts_connection()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var db = scope.ServiceProvider.GetRequiredService<ReplayProbeDbContext>();
        var connection = db.Database.GetDbConnection();
        IUnitOfWork? joined = null;

        await factory.RunAsync(
            db,
            async (owner, _) =>
            {
                await fixture.RunOnAsync(
                    factory,
                    connection,
                    async (unit, ct) =>
                    {
                        joined = unit;
                        await fixture.InsertProbeRowAsync(unit, "dapper-row", ct);
                    },
                    AbortToken
                );

                joined.Should().BeSameAs(owner);
                owner.State.Should().Be(UnitOfWorkState.Active, "the ADO block commits nothing on its own");

                if (SupportsMidTransactionCount)
                {
                    (await fixture.CountProbeRowsAsync(AbortToken))
                        .Should()
                        .Be(0, "the ADO block commits nothing on its own");
                }
            },
            AbortToken
        );

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(1);
        connection.UnitOfWork().Should().BeNull();
    }

    [Fact]
    public virtual async Task should_refuse_an_ef_begin_over_a_connection_an_ado_unit_already_owns()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var db = scope.ServiceProvider.GetRequiredService<ReplayProbeDbContext>();
        var connection = db.Database.GetDbConnection();

        await using var adoOwner = await fixture.BeginOwnedOnAsync(factory, connection, AbortToken);

        var act = () => factory.BeginAsync(db, AbortToken).AsTask();

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "*connection beneath this DbContext already carries an active unit of work*Begin the EF unit of work first*RunAsync(connection*"
            );
        adoOwner.State.Should().Be(UnitOfWorkState.Active, "the refused begin leaves the owner untouched");
    }

    [Fact]
    public virtual async Task should_refuse_an_ef_run_async_over_a_connection_an_ado_unit_already_owns()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var db = scope.ServiceProvider.GetRequiredService<ReplayProbeDbContext>();
        var connection = db.Database.GetDbConnection();
        var ran = false;

        await using var adoOwner = await fixture.BeginOwnedOnAsync(factory, connection, AbortToken);

        var act = async () =>
            await factory.RunAsync(
                db,
                (_, _) =>
                {
                    ran = true;

                    return Task.CompletedTask;
                },
                cancellationToken: AbortToken
            );

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "*connection beneath this DbContext already carries an active unit of work*Begin the EF unit of work first*RunAsync(connection*"
            );
        ran.Should().BeFalse("the block never runs over a transaction it cannot join");
        adoOwner.State.Should().Be(UnitOfWorkState.Active);
        connection.UnitOfWork().Should().BeSameAs(adoOwner);
        db.Database.CurrentTransaction.Should().BeNull("the refused run begins no EF transaction");
    }

    private ServiceProvider _BuildProvider()
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(configure: services =>
        {
            services.AddEntityFrameworkUnitOfWork();
            services.AddDbContext<ReplayProbeDbContext>(useProvider);
        });
    }
}

/// <summary>
/// Two <see cref="DbContext" /> types over one relational database, the second built over the first one's
/// connection: the second joins the first one's unit by adopting its transaction, so both contexts' writes commit
/// or roll back together.
/// </summary>
public abstract class UnitOfWorkSharedConnectionJoinConformanceTests<TFixture>(
    TFixture fixture,
    Action<DbContextOptionsBuilder> useProvider,
    Action<DbContextOptionsBuilder, DbConnection> useConnection
) : TestBase
    where TFixture : IUnitOfWorkResourceFixture
{
    /// <summary>
    /// Whether an independent connection can count uncommitted rows without blocking on the active transaction's lock.
    /// </summary>
    protected virtual bool SupportsMidTransactionCount => false;

    [Fact]
    public virtual async Task should_commit_both_contexts_writes_in_one_transaction_when_the_sibling_joins()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var owner = scope.ServiceProvider.GetRequiredService<ReplayProbeDbContext>();
        await using var sibling = _CreateSibling(owner.Database.GetDbConnection());

        await factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                owner.Probes.Add(new ReplayProbeRow { Name = "owner" });
                await owner.SaveChangesAsync(AbortToken);

                await factory.RunAsync(
                    sibling,
                    async (joined, ct) =>
                    {
                        joined.Should().BeSameAs(unit);
                        sibling.Rows.Add(new SiblingProbeRow { Name = "sibling" });
                        await sibling.SaveChangesAsync(ct);
                    },
                    cancellationToken: AbortToken
                );

                sibling
                    .Database.CurrentTransaction!.GetDbTransaction()
                    .Should()
                    .BeSameAs(owner.Database.CurrentTransaction!.GetDbTransaction());
                unit.State.Should().Be(UnitOfWorkState.Active, "the joined block commits nothing on its own");

                if (SupportsMidTransactionCount)
                {
                    (await fixture.CountProbeRowsAsync(AbortToken))
                        .Should()
                        .Be(0, "nothing is visible before the commit");
                }
            },
            AbortToken
        );

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(2);
        sibling.Database.CurrentTransaction.Should().BeNull("the unit released the adopted transaction");
    }

    [Fact]
    public virtual async Task should_roll_back_the_sibling_writes_with_the_owner()
    {
        await fixture.ResetAsync(AbortToken);
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var owner = scope.ServiceProvider.GetRequiredService<ReplayProbeDbContext>();
        await using var sibling = _CreateSibling(owner.Database.GetDbConnection());

        await factory.RunAsync(
            owner,
            async (unit, _) =>
            {
                // A plain save on the sibling, after reading the unit the way a repository would.
                sibling.UnitOfWork().Should().BeSameAs(unit);
                sibling.Rows.Add(new SiblingProbeRow { Name = "sibling" });
                await sibling.SaveChangesAsync(AbortToken);

                await unit.RollbackAsync();
            },
            AbortToken
        );

        (await fixture.CountProbeRowsAsync(AbortToken)).Should().Be(0);
        sibling.Database.CurrentTransaction.Should().BeNull();
    }

    private ServiceProvider _BuildProvider()
    {
        return RelationalUnitOfWorkFixtureSupport.BuildProvider(configure: services =>
        {
            services.AddEntityFrameworkUnitOfWork();
            services.AddDbContext<ReplayProbeDbContext>(useProvider);
        });
    }

    private SiblingProbeDbContext _CreateSibling(DbConnection connection)
    {
        var builder = new DbContextOptionsBuilder<SiblingProbeDbContext>();
        useConnection(builder, connection);

        return new SiblingProbeDbContext(builder.Options);
    }

    /// <summary>A second context type over the same table, standing in for another module's context.</summary>
    private sealed class SiblingProbeDbContext(DbContextOptions<SiblingProbeDbContext> options) : DbContext(options)
    {
        public DbSet<SiblingProbeRow> Rows => Set<SiblingProbeRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SiblingProbeRow>(entity =>
            {
                entity.ToTable("probe_rows");
                entity.HasKey(row => row.Id);
                entity.Property(row => row.Id).HasColumnName("id");
                entity.Property(row => row.Name).HasColumnName("name");
            });
        }
    }

    private sealed class SiblingProbeRow
    {
        public int Id { get; init; }

        public string? Name { get; init; }
    }
}
