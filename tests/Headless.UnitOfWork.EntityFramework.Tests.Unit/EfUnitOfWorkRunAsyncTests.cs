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

    [Fact]
    public async Task should_warn_naming_the_tracked_entities_when_a_pre_tracked_context_surfaces_a_transient_database_fault()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        var row = await session.Db.Probes.SingleAsync(x => x.Id == id, AbortToken);
        var operationCalls = 0;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                async (_, ct) =>
                {
                    operationCalls++;
                    row.Counter -= 10;
                    await session.Db.SaveChangesAsync(ct);

                    throw new TransientDatabaseException();
                },
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<TransientDatabaseException>();
        operationCalls.Should().Be(1);
        session
            .Logs.Should()
            .ContainSingle(entry => entry.EventId.Id == 14)
            .Which.Should()
            .Match<LogEntry>(entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains("ProbeDbContext tracked 1 entity (ProbeRow)", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_not_warn_when_a_pre_tracked_context_surfaces_a_fault_the_strategy_would_not_replay()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        session.Db.Probes.Add(new ProbeRow { Name = "tracked-before-the-block" });

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                (_, _) => throw new InvalidOperationException("A business rule refused the request."),
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
        session.Logs.Should().NotContain(entry => entry.EventId.Id == 14);
    }

    [Fact]
    public async Task should_surface_the_transient_fault_without_replay_when_the_context_tracked_entities_before_the_block()
    {
        await using var host = await EfUnitOfWorkHost.CreateAsync(configureOptions: options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        var id = await _SeedProbeAsync(host, counter: 100);
        await using var session = host.CreateSession();
        var row = await session.Db.Probes.SingleAsync(x => x.Id == id, AbortToken);
        var operationCalls = 0;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                async (_, ct) =>
                {
                    operationCalls++;
                    row.Counter -= 10;
                    await session.Db.SaveChangesAsync(ct);

                    throw new TransientMarkerException();
                },
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<TransientMarkerException>();
        operationCalls.Should().Be(1, "a replay cannot restore entities the caller tracked before the block");
        (await _ReadCounterAsync(host, id)).Should().Be(100);
    }

    [Fact]
    public async Task should_keep_entities_tracked_before_the_block_when_the_begin_faults_transiently()
    {
        var beginFailure = new BeginFailureInterceptor();
        await using var host = await EfUnitOfWorkHost.CreateAsync(
            configureServices: services => services.AddSingleton<IInterceptor>(beginFailure),
            configureOptions: options =>
                options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        var pending = new ProbeRow { Name = "tracked-before-the-block" };
        session.Db.Probes.Add(pending);
        beginFailure.Arm();
        var operationCalls = 0;

        await session.Factory.RunAsync(
            session.Db,
            async (_, ct) =>
            {
                operationCalls++;
                await session.Db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        // The block never ran in the faulted attempt, so the tracker is still exactly what the caller handed over.
        beginFailure.Thrown.Should().Be(1, "the first begin faulted and the strategy retried it");
        operationCalls.Should().Be(1, "only the attempt whose begin succeeded ran the block");
        session
            .Db.Entry(pending)
            .State.Should()
            .Be(EntityState.Unchanged, "the caller's entity was saved, not dropped");
        (await host.CountProbeRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_not_replay_a_block_fault_on_a_tracker_that_survived_a_faulted_begin()
    {
        var beginFailure = new BeginFailureInterceptor();
        await using var host = await EfUnitOfWorkHost.CreateAsync(
            configureServices: services => services.AddSingleton<IInterceptor>(beginFailure),
            configureOptions: options =>
                options.ReplaceService<IExecutionStrategyFactory, RetryExecutionStrategyFactory>()
        );
        await using var session = host.CreateSession();
        session.Db.Probes.Add(new ProbeRow { Name = "tracked-before-the-block" });
        beginFailure.Arm();
        var operationCalls = 0;

        var act = () =>
            session.Factory.RunAsync(
                session.Db,
                async (_, ct) =>
                {
                    operationCalls++;
                    await session.Db.SaveChangesAsync(ct);

                    throw new TransientMarkerException();
                },
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<TransientMarkerException>();
        operationCalls.Should().Be(1, "the tracker held the caller's entity before the block, so it cannot replay");
        (await host.CountProbeRowsAsync()).Should().Be(0);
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
}
