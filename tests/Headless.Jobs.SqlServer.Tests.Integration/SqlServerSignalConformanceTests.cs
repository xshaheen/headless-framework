// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSignalsCollection>]
public sealed class SqlServerSignalConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    /// <summary>
    /// The pool keeps a session's isolation level, and SQL Server refuses to skip locked rows under a serializable one, so
    /// a cleanup that names no level of its own would fail on such a connection.
    /// </summary>
    [Fact]
    public async Task signal_cleanup_runs_on_a_pooled_connection_an_earlier_transaction_left_serializable()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "signals-serializable",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            runBackgroundServices: false,
            // An interceptor gives the store a connection pool of its own, so the cleanup gets the connection back.
            interceptor: new JobsCommandRecorder(),
            cancellationToken: ct
        );
        var occurrence = Faker.Random.AlphaNumeric(20);
        var expiredAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var factory = host.Services.GetRequiredService<JobsTestDbFactory>();
        await using var db = await factory.CreateDbContextAsync(ct);
        db.AddRange(
            _DetachedKey(JobSignalKeyState.Unmatched, $"reply-{occurrence}", expiredAt),
            _DetachedKey(JobSignalKeyState.Closed, $"tombstone-{occurrence}", expiredAt)
        );
        await db.SaveChangesAsync(ct);

        var storage = host.Services.GetRequiredService<RelationalJobsStorage>();

        try
        {
            await using (var connection = (SqlConnection)storage.CreateConnection())
            {
                await connection.OpenAsync(ct);

                await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct))
                {
                    await transaction.CommitAsync(ct);
                }

                // The pool hands the connection it got back last to the next caller, which is the cleanup after this read.
                await using var level = connection.CreateCommand();
                level.CommandText =
                    "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
                Convert
                    .ToInt32(await level.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)
                    .Should()
                    .Be(4, "the cleanup must get a connection whose session is still serializable");
            }

            await host.Persistence.SweepExpiredSignalKeysAsync(maxBatchSize: 100, ct);
        }
        finally
        {
            // A later host must not inherit the serializable connection.
            await using var pooled = (SqlConnection)storage.CreateConnection();
            SqlConnection.ClearPool(pooled);
        }

        var left = await db.Set<JobSignalKeyEntity>()
            .CountAsync(x => x.Occurrence.EndsWith(occurrence, StringComparison.Ordinal), ct);
        left.Should().Be(0);
    }

    [Fact]
    public async Task sqlserver_snapshot_fences_stale_snapshot_unmatched_quota()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-snapshot-quota",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 1);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );
        await Fixture.ExecuteSqlAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;", ct);

        var corr = Guid.NewGuid().ToString("N");
        var key = JobsSignalScenarios.PaymentKeyV1;
        var receipt = new PaymentReceipt("snapshot", 10m);

        await using var scope = host.Services.CreateAsyncScope();
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        var uowFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await uowFactory.RunAsync(
            connection,
            async (unit, _) =>
            {
                // The first read fixes the snapshot at no unmatched replies and no quota row.
                var resource = (IRelationalUnitOfWorkResource)unit.Resource!;
                await using var count = connection.CreateCommand();
                count.Transaction = (SqlTransaction)resource.Transaction;
                count.CommandText = "SELECT COUNT(*) FROM headless.JobSignalKeys;";
                (await count.ExecuteScalarAsync(ct)).Should().Be(0);

#pragma warning disable HF2002 // The rival signal commits on its own on purpose, to make the snapshot of the unit stale.
                (await host.Scheduler.SignalAsync(key, $"snapshot-1-{corr}", receipt, ct))
                    .Should()
                    .Be(JobSignalOutcome.Stored);
#pragma warning restore HF2002

                // A duplicate key (2627) would read as a permanent fault; the caller must get a transient conflict
                // that unit-of-work replay policies automatically retry.
                var staleSend = () => unit.Jobs.SignalAsync(key, $"snapshot-2-{corr}", receipt, ct);
                var error = (await staleSend.Should().ThrowAsync<Exception>()).Which;
                RelationalTransientFaults
                    .IsTransient(error, ct)
                    .Should()
                    .BeTrue($"a stale snapshot must raise a transient retryable conflict, not {error}");

                await unit.RollbackAsync();
            },
            IsolationLevel.Snapshot,
            ct
        );

        (await host.Persistence.GetUnmatchedSignalRepliesAsync(10, ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task wait_enqueue_and_signal_work_through_a_consumer_unit_that_maps_no_jobs_entities()
    {
        var ct = AbortToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<_ConsumerDbContext>(db => db.UseSqlServer(Fixture.ConnectionString));
        services.AddEntityFrameworkUnitOfWork();
        services.AddHeadlessCoordination(Fixture.ConfigureCoordination);
        services.AddHeadlessJobs(jobs =>
        {
            jobs.AddModule<SignalTestModule>();
            jobs.DisableBackgroundServices();
            jobs.UseSqlServer(Fixture.ConnectionString);
        });

        await using var provider = services.BuildServiceProvider();
        await Fixture.ExecuteSqlAsync(Fixture.ResetSql, ct);
        await new SchemaRunner(provider.GetServices<SchemaContribution>()).ApplyAsync(ct);

        var corr = Guid.NewGuid().ToString("N");
        var occ = $"consumer-uow-{corr}";
        var uowFactory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = provider.GetRequiredService<IDbContextFactory<_ConsumerDbContext>>();
        var store = provider.GetRequiredService<IJobPersistenceProvider>();

        var workflowId = Guid.Empty;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    var builder = JobWorkflow.Named("consumer-wait").Start(new SignalStepArgs(corr, "start"));
                    builder
                        .Root.Named("start")
                        .WaitFor(JobsSignalScenarios.PaymentKeyV1, occ, TimeSpan.FromMinutes(10))
                        .Named("wait");
                    workflowId = await unit.Jobs.EnqueueAsync(builder.Build(), innerCt);
                },
                cancellationToken: ct
            );
        }

        workflowId.Should().NotBe(Guid.Empty);

        JobSignalOutcome? outcome = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    outcome = await unit.Jobs.SignalAsync(
                        JobsSignalScenarios.PaymentKeyV1,
                        occ,
                        new PaymentReceipt("consumer", 15m),
                        innerCt
                    );
                },
                cancellationToken: ct
            );
        }

        outcome.Should().Be(JobSignalOutcome.Stored);
    }

    private sealed class _ConsumerDbContext(DbContextOptions<_ConsumerDbContext> options) : DbContext(options);

    private static JobSignalKeyEntity _DetachedKey(
        JobSignalKeyState state,
        string occurrence,
        DateTimeOffset expiredAt
    ) =>
        new()
        {
            ScopeKey = "S",
            SignalName = "sqlserver.cleanup",
            Occurrence = occurrence,
            State = state,
            ReceivedAt = state is JobSignalKeyState.Unmatched ? expiredAt : null,
            EarlyReplyExpiresAt = state is JobSignalKeyState.Unmatched ? expiredAt : null,
            PayloadVersion = state is JobSignalKeyState.Unmatched ? "v1" : null,
            PayloadDigest = state is JobSignalKeyState.Unmatched ? new string('a', 64) : null,
            ClosedAt = state is JobSignalKeyState.Closed ? expiredAt : null,
            WorkflowDeletedAt = state is JobSignalKeyState.Closed ? expiredAt : null,
            TombstoneExpiresAt = state is JobSignalKeyState.Closed ? expiredAt : null,
        };
}
