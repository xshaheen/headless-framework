// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Coordination;
using Headless.Hosting;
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
            cancellationToken: ct
        );
        var occurrence = Faker.Random.AlphaNumeric(20);
        var expiredAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        db.AddRange(
            _DetachedKey(JobSignalKeyState.Unmatched, $"reply-{occurrence}", expiredAt),
            _DetachedKey(JobSignalKeyState.Closed, $"tombstone-{occurrence}", expiredAt)
        );
        await db.SaveChangesAsync(ct);

        try
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                await transaction.CommitAsync(ct);
            }

            // The pool hands the connection it got back last to the next caller, which is the cleanup after this read.
            var level = await db
                .Database.SqlQueryRaw<short>(
                    "SELECT transaction_isolation_level AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID"
                )
                .SingleAsync(ct);
            level.Should().Be(4, "the cleanup must get a connection whose session is still serializable");

            await host.Persistence.SweepExpiredSignalKeysAsync(maxBatchSize: 100, ct);
        }
        finally
        {
            // Every host of this collection shares the pool, so no later test may get the serializable connection.
            SqlConnection.ClearPool((SqlConnection)db.Database.GetDbConnection());
        }

        var left = await db.Set<JobSignalKeyEntity>().CountAsync(x => x.Occurrence.EndsWith(occurrence), ct);
        left.Should().Be(0);
    }

    [Fact]
    public async Task coordinated_wait_enqueue_and_signal_work_on_non_keyed_consumer_model()
    {
        var ct = AbortToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContext<_NonKeyedSignalAppDbContext>(db => db.UseSqlServer(Fixture.ConnectionString));
        services.AddEntityFrameworkUnitOfWork();
        services.AddHeadlessCoordination(Fixture.ConfigureCoordination);
        services.AddHeadlessJobs(jobs =>
        {
            jobs.AddModule<SignalTestModule>();
            jobs.DisableBackgroundServices();
            jobs.UseEntityFramework(ef =>
            {
                ef.UseApplicationDbContext<_NonKeyedSignalAppDbContext>(ConfigurationType.IgnoreModelCustomizer);
                ef.UseSqlServerClaims();
            });
        });

        await using var provider = services.BuildServiceProvider();
        await Fixture.ExecuteSqlAsync(Fixture.ResetSql, ct);
        await using (
            var initDb = await provider
                .GetRequiredService<IDbContextFactory<_NonKeyedSignalAppDbContext>>()
                .CreateDbContextAsync(ct)
        )
        {
            await initDb.Database.EnsureCreatedAsync(ct);
        }

        var corr = Guid.NewGuid().ToString("N");
        var occ = $"nonkeyed-uow-{corr}";
        var uowFactory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var dbFactory = provider.GetRequiredService<IDbContextFactory<_NonKeyedSignalAppDbContext>>();
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        var workflowId = Guid.Empty;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await uowFactory.RunAsync(
                db,
                async (unit, innerCt) =>
                {
                    var builder = JobWorkflow.Named("nonkeyed-wait").Start(new SignalStepArgs(corr, "start"));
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
                        new PaymentReceipt("nonkeyed", 15m),
                        innerCt
                    );
                },
                cancellationToken: ct
            );
        }

        outcome.Should().Be(JobSignalOutcome.Stored);
    }

    private sealed class _NonKeyedSignalAppDbContext(DbContextOptions<_NonKeyedSignalAppDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var style = HeadlessStorageNaming.ForProvider(Database.ProviderName);
            // Deliberately omit contractCollation on TimeJobConfigurations (non-keyed consumer model);
            // FinalizeJobsModel still configures the signal-key table with ordinal collation.
            modelBuilder.ApplyConfiguration(new TimeJobConfigurations<TimeJobEntity>("headless", style));
            modelBuilder.ApplyConfiguration(new CronJobConfigurations<CronJobEntity>("headless", style));
            modelBuilder.ApplyConfiguration(new CronJobOccurrenceConfigurations<CronJobEntity>("headless", style));
            modelBuilder.FinalizeJobsModel<TimeJobEntity>(this);
        }
    }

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
