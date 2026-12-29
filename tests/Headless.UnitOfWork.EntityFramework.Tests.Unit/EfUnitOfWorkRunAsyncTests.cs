// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// <c>RunAsync(db, …)</c> under a retrying execution strategy against SQLite in-memory: a transient failure
/// before commit replays with a fresh unit of work; a failure after commit started (or after
/// <c>PreventRetry()</c>) is rethrown outside the strategy so EF cannot replay a possibly-committed block.
/// Ported from the coordinated-transaction ambiguous-commit suite.
/// </summary>
public sealed class EfUnitOfWorkRunAsyncTests : TestBase
{
    [Fact]
    public async Task should_return_a_validation_result_after_rolling_back_saved_changes_and_release_the_context()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();
        var rejected = new { Accepted = false, Reason = "Out of stock" };

        var result = await session.Factory.RunAsync(
            session.Db,
            async (unit, ct) =>
            {
                await session.Db.Probes.AddAsync(new ProbeRow { Name = "tentative" }, ct);
                await session.Db.SaveChangesAsync(ct);
                await unit.RollbackAsync();

                return rejected;
            },
            UnitOfWorkScopeOption.RejectAmbient,
            System.Data.IsolationLevel.Serializable,
            EntityFrameworkConflictRetry.Create(),
            AbortToken
        );

        result.Should().BeSameAs(rejected);
        session.Db.Database.CurrentTransaction.Should().BeNull();
        session.Db.UnitOfWork().Should().BeNull();
        (await host.CountProbeRowsAsync()).Should().Be(0);

        // The database can reuse the rolled-back key. Discard this attempt's tracked copy before reusing the context.
        session.Db.ChangeTracker.Clear();
        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                await session.Db.Probes.AddAsync(new ProbeRow { Name = "accepted" }, ct);
                await session.Db.SaveChangesAsync(ct);
            },
            UnitOfWorkScopeOption.RejectAmbient,
            AbortToken
        );

        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_replay_the_block_when_a_transient_failure_occurs_before_commit()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        var operationCalls = 0;
        var drains = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (unitOfWork, ct) =>
            {
                operationCalls++;

                // Each attempt enlists on its own unit; only the attempt that completes may drain.
                unitOfWork.OnCompleted(() =>
                {
                    drains++;

                    return ValueTask.CompletedTask;
                });

                if (operationCalls == 1)
                {
                    // A failure BEFORE commit starts must reach the execution strategy and replay with a
                    // fresh transaction and a fresh unit of work — the pre-commit half of the contract.
                    throw new TransientMarkerException();
                }

                await session.Db.Probes.AddAsync(new ProbeRow { Name = "committed-after-retry" }, ct);
                await session.Db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        operationCalls.Should().Be(2, "the strategy replayed the block once");
        drains.Should().Be(1, "the abandoned attempt's registrations were dropped with it");
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_in_doubt_when_a_commit_notification_throws(bool databaseFault)
    {
        Exception commitFault = databaseFault
            ? new SqliteException("Database error in a commit notification.", 19)
            : new TransientMarkerException();
        await using var host = await EfUnitOfWorkHost.CreateAsync(
            configureServices: services =>
                services.AddSingleton<IInterceptor>(new CommitFailureInterceptor(commitFault)),
            configureOptions: options =>
                options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        var commitFailure = host
            .Root.GetRequiredService<IEnumerable<IInterceptor>>()
            .OfType<CommitFailureInterceptor>()
            .Single();
        commitFailure.Arm();
        var operationCalls = 0;
        UnitOfWorkFailure? failure = null;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                async (unitOfWork, ct) =>
                {
                    operationCalls++;
                    unitOfWork.OnFailed(outcome =>
                    {
                        failure = outcome;
                        return ValueTask.CompletedTask;
                    });
                    await session.Db.Probes.AddAsync(new ProbeRow { Name = "committed-once" }, ct);
                    await session.Db.SaveChangesAsync(ct);
                },
                cancellationToken: AbortToken
            );

        var thrown = await act.Should().ThrowAsync<UnitOfWorkInDoubtException>();
        thrown.Which.InnerException.Should().BeSameAs(commitFault);
        (failure?.Reason).Should().Be(UnitOfWorkFailureReason.InDoubt);
        operationCalls.Should().Be(1, "the block must not be replayed after commit started");
        (await host.CountProbeRowsAsync()).Should().Be(1, "the row was committed before the fault");
    }

    [Fact]
    public async Task should_report_definite_fault_when_provider_rejects_commit_and_ends_transaction()
    {
        var serverRejection = new ServerCommitRejectionException("40001");
        var interceptor = new ServerRejectedCommitInterceptor(serverRejection);
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureServices: services =>
            services.AddSingleton<IInterceptor>(interceptor)
        );
        await using var session = host.CreateSession();
        UnitOfWorkFailure? failure = null;

        interceptor.Arm();

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                async (unitOfWork, ct) =>
                {
                    unitOfWork.OnFailed(outcome =>
                    {
                        failure = outcome;
                        return ValueTask.CompletedTask;
                    });
                    await session.Db.Probes.AddAsync(new ProbeRow { Name = "rejected-commit" }, ct);
                    await session.Db.SaveChangesAsync(ct);
                },
                cancellationToken: AbortToken
            );

        (await act.Should().ThrowExactlyAsync<ServerCommitRejectionException>())
            .Which.Should()
            .BeSameAs(serverRejection);
        (failure?.Reason).Should().Be(UnitOfWorkFailureReason.Faulted);
        (await host.CountProbeRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_not_replay_the_block_after_prevent_retry_was_called()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        var operationCalls = 0;
        var observed = false;

        try
        {
            await session.Factory.RunAsync(
                session.Db,
                (unitOfWork, ct) =>
                {
                    operationCalls++;
                    unitOfWork.PreventRetry();

                    return Task.FromException(new TransientMarkerException());
                },
                cancellationToken: AbortToken
            );
        }
        catch (TransientMarkerException)
        {
            observed = true;
        }

        observed.Should().BeTrue();
        operationCalls.Should().Be(1, "IsRetryPrevented routes the failure out of the strategy's replay loop");
        (await host.CountProbeRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_replay_a_relative_update_once_when_a_save_succeeded_before_the_transient_fault()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        var operationCalls = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                operationCalls++;
                var row = await session.Db.Probes.SingleAsync(x => x.Id == id, ct);
                row.Counter -= 10;
                await session.Db.SaveChangesAsync(ct);

                if (operationCalls == 1)
                {
                    // The save above succeeded inside the transaction the fault now rolls back.
                    throw new TransientMarkerException();
                }
            },
            cancellationToken: AbortToken
        );

        operationCalls.Should().Be(2);
        (await _ReadCounterAsync(host, id))
            .Should()
            .Be(90, "the replay must start from the rolled-back row, not the accepted tracker");
    }

    [Fact]
    public async Task should_write_an_idempotent_update_again_when_the_block_replays()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        var operationCalls = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                operationCalls++;
                var row = await session.Db.Probes.SingleAsync(x => x.Id == id, ct);
                row.Counter = 5;
                await session.Db.SaveChangesAsync(ct);

                if (operationCalls == 1)
                {
                    throw new TransientMarkerException();
                }
            },
            cancellationToken: AbortToken
        );

        operationCalls.Should().Be(2);
        (await _ReadCounterAsync(host, id)).Should().Be(5, "the replayed save must not be skipped as already applied");
    }

    public static TheoryData<EntityState, bool> UnsavedStates =>
        new MatrixTheoryData<EntityState, bool>(
            [EntityState.Added, EntityState.Modified, EntityState.Deleted],
            [false, true]
        );

    [Theory]
    [MemberData(nameof(UnsavedStates))]
    public async Task should_refuse_an_unsaved_change_and_say_to_move_it_into_the_block(
        EntityState state,
        bool strategyRetries
    )
    {
        // The begin would fault, so a refusal that came after it would surface that fault instead.
        var beginFailure = new BeginFailureInterceptor();
        await using var host = await EfUnitOfWorkHost.CreateAsync(
            configureServices: services => services.AddSingleton<IInterceptor>(beginFailure),
            configureOptions: options => _ConfigureRetries(options, strategyRetries)
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        var row = await _TrackAsync(session.Db, state, id);
        beginFailure.Arm();

        var message = await _RefusalAsync(session);

        message.Should().StartWith("ProbeDbContext tracks unsaved changes to 1 entity (ProbeRow)");
        message.Should().Contain("Move the write into the block");
        message.Should().NotContainEquivalentOf("clear", "following that advice would drop the unsaved write");
        beginFailure.Thrown.Should().Be(0, "the refusal comes before the transaction begins");
        session.Db.Entry(row).State.Should().Be(state, "the refusal leaves the caller's change alone");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_refuse_an_unchanged_entity_and_offer_to_clear_the_tracker(bool strategyRetries)
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            _ConfigureRetries(options, strategyRetries)
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        await session.Db.Probes.SingleAsync(x => x.Id == id, AbortToken);

        var message = await _RefusalAsync(session);

        message.Should().StartWith("ProbeDbContext already tracks 1 entity (ProbeRow)");
        message.Should().Contain("ChangeTracker.Clear()").And.Contain("AsNoTracking()");
    }

    [Fact]
    public async Task should_not_offer_to_clear_an_edit_that_change_detection_has_not_seen()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        session.Db.ChangeTracker.AutoDetectChangesEnabled = false;
        var row = await session.Db.Probes.SingleAsync(x => x.Id == id, AbortToken);
        row.Counter = 5;

        var message = await _RefusalAsync(session);

        message.Should().Contain("unsaved changes to 1 entity (ProbeRow)").And.NotContainEquivalentOf("clear");
    }

    [Fact]
    public async Task should_name_only_the_unsaved_entities_when_unchanged_ones_are_tracked_too()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        await session.Db.Probes.SingleAsync(x => x.Id == id, AbortToken);
        session.Db.Counters.Add(new VersionedRow());

        var message = await _RefusalAsync(session);

        message.Should().Contain("unsaved changes to 1 entity (VersionedRow)").And.NotContainEquivalentOf("clear");
    }

    [Fact]
    public async Task should_refuse_a_second_block_on_the_same_context_until_the_tracker_is_cleared()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        Task addAsync(string name) =>
            session.Factory.RunAsync(
                session.Db,
                async (_, ct) =>
                {
                    session.Db.Probes.Add(new ProbeRow { Name = name });
                    await session.Db.SaveChangesAsync(ct);
                },
                AbortToken
            );

        await addAsync("first");

        (await _RefusalAsync(session)).Should().Contain("ChangeTracker.Clear()");
        session.Db.ChangeTracker.Entries().Should().ContainSingle("a refusal never detaches the caller's entities");

        session.Db.ChangeTracker.Clear();
        await addAsync("second");
        (await host.CountProbeRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task should_run_a_joined_block_on_a_context_that_tracks_entities()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                session.Db.Probes.Add(new ProbeRow { Name = "tracked-by-the-owner" });
                await session.Factory.RunAsync(
                    session.Db,
                    async (_, inner) => await session.Db.SaveChangesAsync(inner),
                    ct
                );
            },
            AbortToken
        );

        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_name_the_open_transaction_before_the_tracked_entities(bool added, bool strategyRetries)
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            _ConfigureRetries(options, strategyRetries)
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        // Tracked first, because EF refuses a query inside a hand-opened transaction under a retrying strategy.
        await _TrackBeforeTheBlockAsync(session.Db, added, id);
        await using var transaction = await session.Db.Database.BeginTransactionAsync(AbortToken);
        var ran = false;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                (_, _) =>
                {
                    ran = true;

                    return Task.CompletedTask;
                },
                AbortToken
            );

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("The DbContext already has an active transaction.")
            .And.Contain("call IUnitOfWorkFactory.Enlist(db, transaction)")
            .And.NotContain("Clear()");
        ran.Should().BeFalse();
        session.Db.Database.CurrentTransaction.Should().BeSameAs(transaction, "the refusal leaves it to its owner");
        session.Db.ChangeTracker.Entries().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_join_and_keep_the_tracked_entity_once_the_open_transaction_is_enlisted(bool added)
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        await using var transaction = await session.Db.Database.BeginTransactionAsync(AbortToken);
        var row = await _TrackBeforeTheBlockAsync(session.Db, added, id);
        await using var enlisted = session.Factory.Enlist(session.Db, transaction);

        await session.Factory.RunAsync(
            session.Db,
            async (unit, ct) =>
            {
                unit.Should().BeSameAs(enlisted);
                session.Db.Entry(row).State.Should().Be(added ? EntityState.Added : EntityState.Unchanged);
                row.Counter = 7;
                await session.Db.SaveChangesAsync(ct);
            },
            AbortToken
        );
        await transaction.CommitAsync(AbortToken);
        await enlisted.CompleteAsync(AbortToken);

        (await _ReadCounterAsync(host, row.Id)).Should().Be(7);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_report_the_transaction_of_a_stale_unit_the_lookup_abandoned(bool throughSibling)
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var owner = host.CreateSession();
        await using var sibling = host.CreateSession();
        var session = throughSibling ? sibling : owner;
        var stale = await owner.Factory.BeginAsync(owner.Db, AbortToken);
        sibling.Db.UnitOfWork().Should().BeSameAs(stale);
        session.Db.Probes.Add(new ProbeRow { Name = "tracked-under-the-stale-unit" });

        // The sibling still holds the ended transaction it adopted until the lookup abandons the unit.
        await owner.Db.Database.CurrentTransaction!.DisposeAsync();
        sibling.Db.Database.CurrentTransaction.Should().NotBeNull();

        var message = await _RefusalAsync(session);

        message.Should().Contain("unsaved changes to 1 entity (ProbeRow)");
        stale.State.Should().Be(UnitOfWorkState.Failed);
    }

    [Fact]
    public async Task should_run_the_block_after_a_no_tracking_read()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        await session.Db.Probes.AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);

        var result = await session.Factory.RunAsync(session.Db, (_, _) => Task.FromResult(42), AbortToken);

        result.Should().Be(42);
    }

    [Fact]
    public async Task should_run_the_block_once_when_the_begin_faults_transiently()
    {
        var beginFailure = new BeginFailureInterceptor();
        await using var host = await EfUnitOfWorkHost.CreateAsync(
            configureServices: services => services.AddSingleton<IInterceptor>(beginFailure),
            configureOptions: options => _ConfigureRetries(options, strategyRetries: true)
        );
        await using var session = host.CreateSession();
        beginFailure.Arm();
        var operationCalls = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                operationCalls++;
                session.Db.Probes.Add(new ProbeRow { Name = "saved-after-the-second-begin" });
                await session.Db.SaveChangesAsync(ct);
            },
            AbortToken
        );

        beginFailure.Thrown.Should().Be(1, "the first begin faulted and the strategy retried it");
        operationCalls.Should().Be(1, "only the attempt whose begin succeeded ran the block");
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_roll_back_the_attempt_and_replay_it_when_the_factory_cannot_enlist()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            _ConfigureRetries(options, strategyRetries: true)
        );
        await using var session = host.CreateSession();
        var enlistCalls = 0;
        var factory = Substitute.For<IUnitOfWorkFactory>();
        factory
            .Enlist(Arg.Any<IUnitOfWorkResource>())
            .Returns(call =>
                ++enlistCalls == 1
                    ? throw new TransientMarkerException()
                    : session.Factory.Enlist(call.Arg<IUnitOfWorkResource>())
            );

        await factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                session.Db.Probes.Add(new ProbeRow { Name = "saved-after-the-second-enlist" });
                await session.Db.SaveChangesAsync(ct);
            },
            AbortToken
        );

        enlistCalls.Should().Be(2, "a transaction left open by the first attempt would refuse the second");
        session.Db.Database.CurrentTransaction.Should().BeNull();
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_refuse_a_missing_factory_before_it_begins_a_transaction()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();
        IUnitOfWorkFactory factory = null!;

        var act = () => factory.RunAsync(session.Db, (_, _) => Task.CompletedTask, AbortToken);

        await act.Should().ThrowExactlyAsync<ArgumentNullException>().WithParameterName("factory");
        session.Db.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task should_warn_that_a_second_context_stopped_the_replay_when_it_still_tracks_an_entity()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            _ConfigureRetries(options, strategyRetries: true)
        );
        await using var session = host.CreateSession();
        await using var sibling = host.CreateSession();
        var operationCalls = 0;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                (_, _) =>
                {
                    operationCalls++;
                    sibling.Db.UnitOfWork().Should().NotBeNull("reading the unit joins the second context");
                    sibling.Db.Probes.Add(new ProbeRow { Name = "tracked-by-the-sibling" });

                    throw new TransientDatabaseException();
                },
                AbortToken
            );

        await act.Should().ThrowAsync<TransientDatabaseException>();
        operationCalls.Should().Be(1);
        session
            .Logs.Should()
            .ContainSingle(entry => entry.EventId.Id == 14)
            .Which.Should()
            .Match<LogEntry>(entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("A second DbContext that joined", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_return_the_result_of_the_block()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        var count = await session.Factory.RunAsync(
            session.Db,
            async (unitOfWork, ct) =>
            {
                await session.Db.Probes.AddAsync(new ProbeRow { Name = "result" }, ct);
                await session.Db.SaveChangesAsync(ct);

                return 42;
            },
            cancellationToken: AbortToken
        );

        count.Should().Be(42);
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_log_and_return_the_result_when_the_drain_faults_after_a_durable_commit()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync();
        await using var session = host.CreateSession();

        var count = await session.Factory.RunAsync(
            session.Db,
            async (unitOfWork, ct) =>
            {
                unitOfWork.OnCompleted(() => throw new InvalidOperationException("drain down"));
                await session.Db.Probes.AddAsync(new ProbeRow { Name = "durable" }, ct);
                await session.Db.SaveChangesAsync(ct);

                return 7;
            },
            cancellationToken: AbortToken
        );

        // The commit landed; surfacing the drain fault would invite a retry that double-applies the block — the
        // same policy as the Npgsql/SqlClient RunAsync.
        count.Should().Be(7);
        (await host.CountProbeRowsAsync()).Should().Be(1);
        session.Logs.Should().Contain(e => e.Message.Contains("Post-commit drain faulted", StringComparison.Ordinal));
    }

    /// <summary>Runs a block that must never start, and returns the refusal's message.</summary>
    private static async Task<string> _RefusalAsync(EfUnitOfWorkSession session)
    {
        var ran = false;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                (_, _) =>
                {
                    ran = true;

                    return Task.CompletedTask;
                },
                AbortToken
            );

        var refusal = await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        ran.Should().BeFalse("the refusal comes before the block runs");
        session.Db.Database.CurrentTransaction.Should().BeNull();

        return refusal.Which.Message;
    }

    private static async Task<ProbeRow> _TrackBeforeTheBlockAsync(ProbeDbContext db, bool added, int id)
    {
        return added
            ? await _TrackAsync(db, EntityState.Added, id)
            : await db.Probes.SingleAsync(x => x.Id == id, AbortToken);
    }

    private static async Task<ProbeRow> _TrackAsync(ProbeDbContext db, EntityState state, int id)
    {
        if (state is EntityState.Added)
        {
            return db.Probes.Add(new ProbeRow { Name = "added-before-the-block" }).Entity;
        }

        var row = await db.Probes.SingleAsync(x => x.Id == id, AbortToken);

        if (state is EntityState.Deleted)
        {
            db.Probes.Remove(row);
        }
        else
        {
            row.Counter = 5;
        }

        return row;
    }

    private static void _ConfigureRetries(DbContextOptionsBuilder options, bool strategyRetries)
    {
        if (strategyRetries)
        {
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>();
        }
    }

    private static async Task<int> _SeedProbeAsync(EfUnitOfWorkHost host, int counter)
    {
        await using var scope = host.Root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();
        var row = new ProbeRow { Name = "seed", Counter = counter };
        db.Probes.Add(row);
        await db.SaveChangesAsync(AbortToken);

        return row.Id;
    }

    private static async Task<int> _ReadCounterAsync(EfUnitOfWorkHost host, int id)
    {
        await using var scope = host.Root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProbeDbContext>();

        return await db.Probes.AsNoTracking().Where(x => x.Id == id).Select(x => x.Counter).SingleAsync(AbortToken);
    }

    /// <summary>
    /// Throws after the provider's commit finished, so EF's commit call cannot establish the outcome.
    /// </summary>
    private sealed class CommitFailureInterceptor(Exception fault) : DbTransactionInterceptor
    {
        private int _armed;
        private int _thrown;

        public void Arm()
        {
            Volatile.Write(ref _armed, 1);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (Volatile.Read(ref _armed) != 0 && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw fault;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Throws a retryable marker from the first armed transaction begin, before any block ran.</summary>
    private sealed class BeginFailureInterceptor : DbTransactionInterceptor
    {
        private int _armed;
        private int _thrown;

        public int Thrown => Volatile.Read(ref _thrown);

        public void Arm()
        {
            Volatile.Write(ref _armed, 1);
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Volatile.Read(ref _armed) != 0 && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new TransientMarkerException();
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Simulates a database server rejecting COMMIT with a definite SQLSTATE (such as PostgreSQL 40001 or a deferred
    /// constraint violation): the provider ends the transaction before throwing, and TransactionCommitted never fires.
    /// </summary>
    private sealed class ServerRejectedCommitInterceptor(DbException serverFault) : DbTransactionInterceptor
    {
        private int _armed;

        public void Arm()
        {
            Volatile.Write(ref _armed, 1);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw serverFault;
            }

            return result;
        }
    }

    private sealed class ServerCommitRejectionException(string sqlState)
        : DbException($"Server rejected commit ({sqlState}).")
    {
        public override string SqlState => sqlState;

        public override bool IsTransient => false;
    }
}
