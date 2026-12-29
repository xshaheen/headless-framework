// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// One Postgres database shared by every test in the collection, backing both the Jobs store and the Coordination
/// provider. Tests reset the whole database between runs, so the tests of one collection run one at a time. Every
/// collection gets its own instance of this fixture, and so its own database on the shared server, which lets the
/// collections below run beside each other.
/// </summary>
[CollectionDefinition]
public class PostgreSqlJobsCoordinationFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlJobsCoordinationFixture>,
        IJobsApplicationConfigurationFixture,
        IJobsStoreOutageFixture
{
    private const string _FaultSequence = "public.jobs_commit_fault";
    private const string _FaultFunction = "public.jobs_fail_commit";
    private const string _FaultTrigger = "jobs_commit_fault";

    private static readonly string[] _FaultTables =
    [
        "headless.time_jobs",
        "headless.cron_jobs",
        "headless.cron_job_occurrences",
    ];

    private readonly ConcurrentDictionary<JobsCommandInterceptor, NpgsqlDataSource> _tracedSources = new();

    private static readonly JobsRelationalTables _Tables = new(
        PostgreSqlDialect.Instance,
        HeadlessStorageDefaults.Schema
    );

    public string QualifiedTimeJobsTable => _Tables.TimeJobs.Sql;

    public string QualifiedCronJobsTable => _Tables.CronJobs.Sql;

    public string QualifiedCronJobOccurrencesTable => _Tables.CronJobOccurrences.Sql;

    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public ISqlDialect Dialect => PostgreSqlDialect.Instance;

    public string UtcNowSqlExpression => "now()";

    public string CreateFailingDescendantClaimSql =>
        "CREATE OR REPLACE FUNCTION headless.fail_descendant_claim() RETURNS trigger LANGUAGE plpgsql AS $$ "
        + "BEGIN IF NEW.function = 'fail-child' AND NEW.lease_holder IS NOT NULL THEN "
        + "RAISE EXCEPTION 'forced descendant failure'; END IF; RETURN NEW; END $$; "
        + $"CREATE TRIGGER fail_descendant_claim BEFORE UPDATE ON {QualifiedTimeJobsTable} "
        + "FOR EACH ROW EXECUTE FUNCTION headless.fail_descendant_claim();";

    public string DropFailingDescendantClaimSql =>
        $"DROP TRIGGER IF EXISTS fail_descendant_claim ON {QualifiedTimeJobsTable}; "
        + "DROP FUNCTION IF EXISTS headless.fail_descendant_claim();";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"(now() + interval '{seconds} seconds')");

    public string LeaseDatabaseClockSql => "clock_timestamp()";

    public string TransactionClockSql => "now()";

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

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) => setup.UsePostgreSql(ConnectionString);

    public void ConfigureStore(DbContextOptionsBuilder db) => db.UseNpgsql(ConnectionString);

    public void ConfigureRetryingStore(DbContextOptionsBuilder db) =>
        db.UseNpgsql(ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));

    public void ConfigureSharedConnection(IServiceCollection services) => services.AddPostgreSqlSql(ConnectionString);

    public void ConfigureSharedJobsStore(JobsOptionsBuilder jobs) => jobs.UsePostgreSql();

    public virtual void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null)
    {
        if (interceptor is null)
        {
            builder.UsePostgreSql(ConnectionString);

            return;
        }

        var dataSource = _TracedSource(interceptor);
        builder.UsePostgreSql((options, _) => options.DataSource = dataSource);
    }

    private NpgsqlDataSource _TracedSource(JobsCommandInterceptor interceptor) =>
        _tracedSources.GetOrAdd(
            interceptor,
            static (traced, connectionString) => PostgreSqlCommandTracing.CreateDataSource(connectionString, traced),
            ConnectionString
        );

    /// <summary>
    /// Arms a fault. Npgsql publishes no event before a commit, so a commit that must fail there is refused by the
    /// server: a deferred trigger raises as the transaction commits.
    /// </summary>
    public async Task ArmCommitFaultAsync(JobsCommitFault fault, CancellationToken cancellationToken)
    {
        fault.Armed = true;

        if (fault.AfterCommit)
        {
            return;
        }

        // Class 08 leaves the client unable to tell the outcome; 40001 is a definite refusal.
        var state = fault.LosesReply ? "08006" : "40001";
        var triggers = string.Concat(
            _FaultTables.Select(table => $"""
                CREATE CONSTRAINT TRIGGER {_FaultTrigger} AFTER INSERT OR UPDATE ON {table}
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {_FaultFunction}();
                """
            )
        );

        await _ExecuteAsync(
            $"""
            DROP SEQUENCE IF EXISTS {_FaultSequence};
            CREATE SEQUENCE {_FaultSequence};
            CREATE OR REPLACE FUNCTION {_FaultFunction}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('{_FaultSequence}');
                RAISE EXCEPTION 'injected commit fault' USING ERRCODE = '{state}';
            END $$;
            {triggers}
            """,
            cancellationToken
        );
    }

    public async Task<int> DisarmCommitFaultAsync(JobsCommitFault fault, CancellationToken cancellationToken)
    {
        fault.Armed = false;

        if (fault.AfterCommit)
        {
            return fault.Attempts;
        }

        // A sequence keeps the count of commits the rolled-back transactions reached.
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var count = new NpgsqlCommand(
            $"SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM {_FaultSequence};",
            connection
        );
        var attempts = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        await _ExecuteAsync(
            string.Concat(_FaultTables.Select(table => $"DROP TRIGGER IF EXISTS {_FaultTrigger} ON {table};"))
                + $"DROP FUNCTION IF EXISTS {_FaultFunction}(); DROP SEQUENCE IF EXISTS {_FaultSequence};",
            cancellationToken
        );

        return attempts;
    }

    public DbConnection CreateConnection() => new NpgsqlConnection(ConnectionString);

    public Exception CreateDeadlockFailure() =>
        new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    public DbConnection CreateOtherDatabaseConnection() => new NpgsqlConnection(AdminConnectionString);

    public Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    ) => factory.RunAsync((NpgsqlConnection)connection, operation, isolationLevel, cancellationToken);

    public async Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await factory.RunAsync(dataSource, (unit, _, ct) => operation(unit, ct), cancellationToken);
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

    public void ConfigureUnitOfWork(IServiceCollection services) => services.AddUnitOfWork();

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) => setup.UsePostgreSql(ConnectionString);

    public async Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    )
    {
        // A fresh scope for the scoped services the operation may resolve; the unit itself comes from the singleton
        // factory and is handed to the operation, which enlists through its receivers.
        await using var scope = services.CreateAsyncScope();
        var factory = services.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = services.GetService<JobsCommandInterceptor>() is { } interceptor
            ? _TracedSource(interceptor).CreateConnection()
            : new NpgsqlConnection(ConnectionString);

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

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var dataSource in _tracedSources.Values)
        {
            await dataSource.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    private async Task _ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
#pragma warning disable CA2100 // The statements are built from this fixture's own constants.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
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
