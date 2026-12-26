// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.SqlServer.Storage.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// One Testcontainers SQL Server instance shared by every test, backing the Jobs operational store, the Coordination
/// SQL Server provider, and Messaging storage, all in the shared <c>headless</c> schema of the fixture's own database.
/// Tests reset the whole database between runs, so the tests of one collection run one at a time. Every collection
/// gets its own instance of this fixture, and so its own database on the shared server, which lets the collections
/// below run beside each other.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public class SqlServerJobsCoordinationFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerJobsCoordinationFixture>,
        IJobsApplicationConfigurationFixture,
        IJobsStoreOutageFixture
{
    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public string QualifiedTimeJobsTable => "[headless].[TimeJobs]";

    public string QualifiedCronJobsTable => "[headless].[CronJobs]";

    public string QualifiedCronJobOccurrencesTable => "[headless].[CronJobOccurrences]";

    public string QualifyTable(string schema, string table) => $"[{schema}].[{table}]";

    public string UtcNowSqlExpression => "SYSUTCDATETIME()";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"DATEADD(second, {seconds}, SYSUTCDATETIME())");

    // The SQL Server EF provider translates a bare DateTime.UtcNow inside an expression tree to GETUTCDATE(), not
    // SYSUTCDATETIME(). Its datetime precision (~3.33 ms) is immaterial against minute-scale leases, and unlike
    // PostgreSQL's now() it is evaluated per statement, so it carries no transaction-anchoring hazard.
    public string EfTranslatedDatabaseClockSql => "GETUTCDATE()";

    public string LeaseDatabaseClockSql => "SYSUTCDATETIME()";

    // SQL Server has no DROP SCHEMA CASCADE. Drop child tables before parents (CronJobOccurrences -> CronJobs).
    // The shared headless schema itself stays, and the schema runner creates it when missing anyway. DROP TABLE IF EXISTS is a no-op when the table is absent.
    public string ResetSql =>
        // Attempt history references the run tables, so it goes first.
        "DROP TABLE IF EXISTS [headless].[TimeJobAttempts];"
        + "DROP TABLE IF EXISTS [headless].[CronJobOccurrenceAttempts];"
        + "DROP TABLE IF EXISTS [headless].[CronJobOccurrences];"
        + "DROP TABLE IF EXISTS [consumer_jobs].[consumer_time_jobs];"
        + "IF EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'consumer_jobs') DROP SCHEMA [consumer_jobs];"
        + "DROP TABLE IF EXISTS [headless].[TimeJobIdempotencyReservations];"
        + "DROP TABLE IF EXISTS [headless].[WorkflowInstances];"
        + "DROP TABLE IF EXISTS [headless].[JobValues];"
        + "DROP TABLE IF EXISTS [headless].[JobSignalKeys];"
        + "DROP TABLE IF EXISTS [headless].[JobSignalQuotaBuckets];"
        + "DROP TABLE IF EXISTS [headless].[JobCompensationDescriptors];"
        + "DROP TABLE IF EXISTS [headless].[JobWorkflowEvents];"
        + "DROP TABLE IF EXISTS [headless].[TimeJobs];"
        + "DROP TABLE IF EXISTS [headless].[CronJobs];"
        + "DROP TABLE IF EXISTS [headless].[ApplicationProbe];"
        // The custom-schema conformance scenario maps the whole store into its own schema. SQL Server refuses to drop
        // a schema that still owns objects, so the tables go first, children before parents, exactly as above.
        + _CustomSchemaResetSql
        + _MappedSchemaResetSql
        + "DROP TABLE IF EXISTS [headless].[MessagingInboxAudit];"
        + "DROP TABLE IF EXISTS [headless].[MessagingInboxOperationReceipts];"
        + "DROP TABLE IF EXISTS [headless].[MessagingPublished];"
        + "DROP TABLE IF EXISTS [headless].[MessagingReceived];"
        + "DROP TABLE IF EXISTS [headless].[CoordinationLiveness];"
        + "DROP TABLE IF EXISTS [headless].[CoordinationDescriptor];"
        + "DROP TABLE IF EXISTS [headless].[CoordinationNodeGeneration];"
        // The history goes with every table its steps created, so the next test's host recreates all of them.
        + "DROP TABLE IF EXISTS [headless].[headless_schema_history];"
        + "DROP TABLE IF EXISTS [jobs_probe];";

    private static string _CustomSchemaResetSql
    {
        get
        {
            const string schema = JobsCoordinationFixtureExtensions.CustomSchemaName;

            return $"DROP TABLE IF EXISTS [{schema}].[TimeJobAttempts];"
                + $"DROP TABLE IF EXISTS [{schema}].[CronJobOccurrenceAttempts];"
                + $"DROP TABLE IF EXISTS [{schema}].[CronJobOccurrences];"
                + $"DROP TABLE IF EXISTS [{schema}].[TimeJobIdempotencyReservations];"
                + $"DROP TABLE IF EXISTS [{schema}].[WorkflowInstances];"
                + $"DROP TABLE IF EXISTS [{schema}].[JobValues];"
                + $"DROP TABLE IF EXISTS [{schema}].[JobSignalKeys];"
                + $"DROP TABLE IF EXISTS [{schema}].[JobSignalQuotaBuckets];"
                + $"DROP TABLE IF EXISTS [{schema}].[JobCompensationDescriptors];"
                + $"DROP TABLE IF EXISTS [{schema}].[JobWorkflowEvents];"
                + $"DROP TABLE IF EXISTS [{schema}].[TimeJobs];"
                + $"DROP TABLE IF EXISTS [{schema}].[CronJobs];"
                + $"IF EXISTS (SELECT 1 FROM sys.schemas WHERE name = '{schema}') DROP SCHEMA [{schema}];";
        }
    }

    // The renamed-mapping claim test owns its own mapped_jobs cleanup, but the collection shares one database: if that
    // test's teardown is cut short, the leftovers wedge every later test at CREATE TABLE, so drop them here too.
    private const string _MappedSchemaResetSql =
        "DROP TABLE IF EXISTS [mapped_jobs].[TimeJobAttempts];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[CronJobOccurrenceAttempts];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[native_cron_occurrences];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[native_time_jobs];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[TimeJobIdempotencyReservations];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[WorkflowInstances];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[JobValues];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[JobSignalKeys];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[JobSignalQuotaBuckets];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[JobCompensationDescriptors];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[JobWorkflowEvents];"
        + "DROP TABLE IF EXISTS [mapped_jobs].[CronJobs];"
        + "IF EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'mapped_jobs') DROP SCHEMA [mapped_jobs];";

    public KeptJobsSchema KeptSchema { get; } = new();

    public string CreateProbeTableSql => "DROP TABLE IF EXISTS jobs_probe; CREATE TABLE jobs_probe (id int);";

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup)
    {
        setup.UseSqlServer(ConnectionString);
    }

    public virtual void ConfigureStore(DbContextOptionsBuilder db)
    {
        db.UseSqlServer(ConnectionString);
    }

    public void ConfigureJobsStore(DbContextOptionsBuilder db)
    {
        ConfigureStore(db);
#pragma warning disable EF1001 // EF exposes the strategy a provider runs by default only as this internal type.
        StrategyOwnedTransactions.Require(db, static dependencies => new SqlServerExecutionStrategy(dependencies));
#pragma warning restore EF1001
    }

    public void ConfigureRetryingStore(DbContextOptionsBuilder db)
    {
        db.UseSqlServer(ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));
    }

    public ISqlDialect Dialect => SqlServerDialect.Instance;

    public void ConfigureClaims(JobsEfCoreOptionBuilder<TimeJobEntity, CronJobEntity> builder)
    {
        builder.UseSqlServerClaims();
    }

    public void ConfigureApplicationJobs<TContext>(
        JobsOptionsBuilder<TimeJobEntity, CronJobEntity> builder,
        Action<CoordinationOptions> configureCoordination
    )
        where TContext : DbContext
    {
        builder.UseSqlServer<TContext>(coordination => coordination.ConfigureOptions(configureCoordination));
    }

    public DbConnection CreateConnection()
    {
        return new SqlConnection(ConnectionString);
    }

    public async Task SetStoreOnlineAsync(bool online, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"ALTER DATABASE [{DatabaseName}] SET {(online ? "ONLINE" : "OFFLINE WITH ROLLBACK IMMEDIATE")}";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void ConfigureUnitOfWork(IServiceCollection services)
    {
        services.AddUnitOfWork();
    }

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup)
    {
        setup.UseSqlServer(ConnectionString);
    }

    public async Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        // A fresh scope for the scoped services the operation may resolve; the unit itself comes from the
        // singleton factory and is handed to the operation, which enlists through its receivers.
        await using var scope = services.CreateAsyncScope();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqlConnection(ConnectionString);

        await factory.RunAsync(
            connection,
            async (unitOfWork, ct) =>
            {
                var resource =
                    unitOfWork.Resource as IRelationalUnitOfWorkResource
                    ?? throw new InvalidOperationException("The begun unit of work exposed no relational resource.");

                await operation(scope.ServiceProvider, unitOfWork, resource.Connection, resource.Transaction, ct);
            },
            cancellationToken: cancellationToken
        );
    }
}

/// <summary>The claim, lease, and recovery suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerJobsClaimsCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;

/// <summary>The scheduling and chain suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerJobsSchedulingCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;

/// <summary>The signal and compensation suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerJobsSignalsCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;

/// <summary>The keyed-scheduling, schedule-position, seed, and claim-index suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerJobsKeyedCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;

/// <summary>
/// The dashboard read suites and the short suites that even out the collections' run time, on a database of their own.
/// </summary>
[CollectionDefinition]
public sealed class SqlServerJobsReadsCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;
