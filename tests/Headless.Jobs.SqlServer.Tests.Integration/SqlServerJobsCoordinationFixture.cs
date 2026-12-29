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
using Headless.Sql.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// One SQL Server database shared by every test in the collection, backing both the Jobs store and the Coordination
/// provider. Tests reset the whole database between runs, so the tests of one collection run one at a time. Every
/// collection gets its own instance of this fixture, and so its own database on the shared server.
/// </summary>
[CollectionDefinition]
public class SqlServerJobsCoordinationFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerJobsCoordinationFixture>,
        IJobsApplicationConfigurationFixture,
        IJobsStoreOutageFixture
{
    private readonly SqlServerCommandTracing _tracing = new();
    private readonly ConcurrentDictionary<JobsCommandInterceptor, string> _tracedStrings = new();

    private static readonly JobsRelationalTables _Tables = new(
        SqlServerDialect.Instance,
        HeadlessStorageDefaults.Schema
    );

    public string QualifiedTimeJobsTable => _Tables.TimeJobs.Sql;

    public string QualifiedCronJobsTable => _Tables.CronJobs.Sql;

    public string QualifiedCronJobOccurrencesTable => _Tables.CronJobOccurrences.Sql;

    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public ISqlDialect Dialect => SqlServerDialect.Instance;

    public string UtcNowSqlExpression => "SYSUTCDATETIME()";

    // A constraint rather than a trigger: SQL Server refuses the store's OUTPUT clause on a table with triggers. The
    // server's refusal names the constraint.
    public string CreateFailingDescendantClaimSql =>
        $"ALTER TABLE {QualifiedTimeJobsTable} WITH NOCHECK ADD CONSTRAINT [forced descendant failure] "
        + "CHECK (NOT ([Function] = 'fail-child' AND [LeaseHolder] IS NOT NULL));";

    public string DropFailingDescendantClaimSql =>
        $"ALTER TABLE {QualifiedTimeJobsTable} DROP CONSTRAINT IF EXISTS [forced descendant failure];";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"DATEADD(second, {seconds}, SYSUTCDATETIME())");

    public string LeaseDatabaseClockSql => "SYSUTCDATETIME()";

    public string TransactionClockSql => "GETUTCDATE()";

    // SQL Server has no DROP SCHEMA CASCADE and refuses to drop a table a foreign key still references, so the reset
    // drops every foreign key of the test schemas first, then their tables, the schema history among them.
    public string ResetSql => $"""
        DECLARE @schemas TABLE (name sysname);
        INSERT INTO @schemas VALUES (N'headless'), (N'{JobsCoordinationFixtureExtensions.CustomSchemaName}'), (N'consumer_jobs');
        DECLARE @drop nvarchar(max) = N'';
        SELECT @drop += N'ALTER TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N' DROP CONSTRAINT ' + QUOTENAME(f.name) + N';'
        FROM sys.foreign_keys AS f
        INNER JOIN sys.tables AS t ON t.object_id = f.parent_object_id
        INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
        WHERE s.name IN (SELECT name FROM @schemas);
        SELECT @drop += N'DROP TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
        FROM sys.tables AS t
        INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
        WHERE s.name IN (SELECT name FROM @schemas);
        EXEC sys.sp_executesql @drop;
        DROP SCHEMA IF EXISTS [{JobsCoordinationFixtureExtensions.CustomSchemaName}];
        DROP SCHEMA IF EXISTS [consumer_jobs];
        DROP TABLE IF EXISTS [jobs_probe];
        """;

    public KeptJobsSchema KeptSchema { get; } = new();

    public string CreateProbeTableSql => "DROP TABLE IF EXISTS jobs_probe; CREATE TABLE jobs_probe (id int);";

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) => setup.UseSqlServer(ConnectionString);

    public void ConfigureStore(DbContextOptionsBuilder db) => db.UseSqlServer(ConnectionString);

    public void ConfigureRetryingStore(DbContextOptionsBuilder db) =>
        db.UseSqlServer(ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));

    public void ConfigureSharedConnection(IServiceCollection services) => services.AddSqlServerSql(ConnectionString);

    public void ConfigureSharedJobsStore(JobsOptionsBuilder jobs) => jobs.UseSqlServer();

    public void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null) =>
        builder.UseSqlServer(interceptor is null ? ConnectionString : _TracedString(interceptor));

    private string _TracedString(JobsCommandInterceptor interceptor) =>
        _tracedStrings.GetOrAdd(
            interceptor,
            static (traced, fixture) => fixture._tracing.Trace(fixture.ConnectionString, traced),
            this
        );

    public DbConnection CreateConnection() => new SqlConnection(ConnectionString);

    public Exception CreateDeadlockFailure() => SqlDeadlockVictim.CreateException();

    public DbConnection CreateOtherDatabaseConnection() => new SqlConnection(AdminConnectionString);

    public Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    ) => factory.RunAsync((SqlConnection)connection, operation, isolationLevel, cancellationToken);

    public Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) =>
        factory.RunAsync(
            _ => ValueTask.FromResult(new SqlConnection(ConnectionString)),
            (unit, _, ct) => operation(unit, ct),
            cancellationToken
        );

    public async Task SetStoreOnlineAsync(bool online, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"ALTER DATABASE [{DatabaseName}] SET {(online ? "ONLINE" : "OFFLINE WITH ROLLBACK IMMEDIATE")}";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void ConfigureUnitOfWork(IServiceCollection services) => services.AddUnitOfWork();

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) => setup.UseSqlServer(ConnectionString);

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
        await using var connection = new SqlConnection(
            services.GetService<JobsCommandInterceptor>() is { } interceptor
                ? _TracedString(interceptor)
                : ConnectionString
        );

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
        _tracing.Dispose();
        await base.DisposeAsyncCore();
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
