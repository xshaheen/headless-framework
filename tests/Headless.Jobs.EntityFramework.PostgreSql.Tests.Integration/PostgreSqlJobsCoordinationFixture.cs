// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Storage.Internal;

namespace Tests;

/// <summary>
/// One Postgres database shared by every test in the collection, backing both the Jobs operational store (schema
/// <c>jobs</c>) and the Coordination Postgres provider (its own <c>coordination_*</c> tables in <see langword="public"/>).
/// Tests reset the whole database between runs, so the tests of one collection run one at a time. Every collection
/// gets its own instance of this fixture, and so its own database on the shared server, which lets the collections
/// below run beside each other.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public class PostgreSqlJobsCoordinationFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlJobsCoordinationFixture>,
        IJobsApplicationConfigurationFixture,
        IJobsStoreOutageFixture
{
    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public string QualifiedTimeJobsTable => "headless.time_jobs";

    public string QualifiedCronJobsTable => "headless.cron_jobs";

    public string QualifiedCronJobOccurrencesTable => "headless.cron_job_occurrences";

    public string QualifyTable(string schema, string table) => $"{schema}.\"{table}\"";

    public string UtcNowSqlExpression => "now()";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"(now() + interval '{seconds} seconds')");

    // Npgsql translates a bare DateTime.UtcNow inside an expression tree to the server's now().
    public string EfTranslatedDatabaseClockSql => "now()";

    public string LeaseDatabaseClockSql => "clock_timestamp()";

    public string ResetSql =>
        // Jobs, Messaging, and Coordination share this schema, so one drop resets all three.
        "DROP SCHEMA IF EXISTS headless CASCADE;"
        // The custom-schema conformance scenario maps the whole store here, so it must be dropped like any other.
        + $"DROP SCHEMA IF EXISTS {JobsCoordinationFixtureExtensions.CustomSchemaName} CASCADE;"
        + "DROP SCHEMA IF EXISTS consumer_jobs CASCADE;"
        + "DROP TABLE IF EXISTS jobs_probe;"
        + "DROP TABLE IF EXISTS coordination_liveness, coordination_descriptor, coordination_node_generation CASCADE;";

    public KeptJobsSchema KeptSchema { get; } = new();

    public string CreateProbeTableSql => "DROP TABLE IF EXISTS jobs_probe; CREATE TABLE jobs_probe (id integer);";

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup)
    {
        setup.UsePostgreSql(ConnectionString);
    }

    public virtual void ConfigureStore(DbContextOptionsBuilder db)
    {
        db.UseNpgsql(ConnectionString);
    }

    public void ConfigureJobsStore(DbContextOptionsBuilder db)
    {
        ConfigureStore(db);
#pragma warning disable EF1001 // EF exposes the strategy a provider runs by default only as this internal type.
        StrategyOwnedTransactions.Require(db, static dependencies => new NpgsqlExecutionStrategy(dependencies));
#pragma warning restore EF1001
    }

    public void ConfigureRetryingStore(DbContextOptionsBuilder db)
    {
        db.UseNpgsql(ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));
    }

    public ISqlDialect Dialect => PostgreSqlDialect.Instance;

    public void ConfigureClaims(JobsEfCoreOptionBuilder<TimeJobEntity, CronJobEntity> builder)
    {
        builder.UsePostgreSqlClaims();
    }

    public void ConfigureApplicationJobs<TContext>(
        JobsOptionsBuilder<TimeJobEntity, CronJobEntity> builder,
        Action<CoordinationOptions> configureCoordination
    )
        where TContext : DbContext
    {
        builder.UsePostgreSql<TContext>(coordination => coordination.Configure(configureCoordination));
    }

    public DbConnection CreateConnection()
    {
        return new NpgsqlConnection(ConnectionString);
    }

    public async Task SetStoreOnlineAsync(bool online, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var allow = connection.CreateCommand();
        allow.CommandText = $"ALTER DATABASE \"{DatabaseName}\" ALLOW_CONNECTIONS {(online ? "true" : "false")}";
        await allow.ExecuteNonQueryAsync(cancellationToken);
        if (online)
        {
            return;
        }

        // A separate command, so the refusal is committed before the open connections drop and none can come back.
        await using var terminate = connection.CreateCommand();
        terminate.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1";
        terminate.Parameters.Add(new NpgsqlParameter { Value = DatabaseName });
        await terminate.ExecuteNonQueryAsync(cancellationToken);
    }

    public void ConfigureUnitOfWork(IServiceCollection services)
    {
        services.AddUnitOfWork();
    }

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup)
    {
        setup.UsePostgreSql(ConnectionString);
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
        await using var connection = new NpgsqlConnection(ConnectionString);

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
public sealed class PostgreSqlJobsClaimsCollection : ICollectionFixture<PostgreSqlJobsCoordinationFixture>;

/// <summary>The scheduling and chain suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlJobsSchedulingCollection : ICollectionFixture<PostgreSqlJobsCoordinationFixture>;

/// <summary>The keyed-scheduling, schedule-position, seed, and claim-index suites, on a database of their own.</summary>
[CollectionDefinition]
public sealed class PostgreSqlJobsKeyedCollection : ICollectionFixture<PostgreSqlJobsCoordinationFixture>;

/// <summary>
/// The dashboard read suites and the short suites that even out the collections' run time, on a database of their own.
/// </summary>
[CollectionDefinition]
public sealed class PostgreSqlJobsReadsCollection : ICollectionFixture<PostgreSqlJobsCoordinationFixture>;
