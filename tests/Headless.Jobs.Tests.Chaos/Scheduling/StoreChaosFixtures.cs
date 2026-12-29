// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests.Scheduling;

/// <summary>
/// The store-level chaos scenarios (cron race, claim race, fallback sweep at scale) run their Jobs hosts straight on the
/// database, with no network fault between them, so they need only a Jobs-and-Coordination fixture: the same shape the
/// relational conformance suite's leaves have, on a container no other run shares. The scenarios reset the database
/// between runs, so the collection runs them one at a time.
/// </summary>
public interface IStoreChaosFixture : IJobsCoordinationFixture
{
    /// <summary>The store's name in the chaos report.</summary>
    string Store { get; }
}

public sealed class StoreChaosPostgreSqlFixture : HeadlessPostgreSqlFixture, IStoreChaosFixture
{
    // A chaos run loads its server for minutes and reads its log, so it keeps a server no other run shares.
    protected override bool ShareContainer => false;

    public string Store => "PostgreSQL";

    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public string UtcNowSqlExpression => "now()";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"(now() + interval '{seconds} seconds')");

    public string TransactionClockSql => "now()";

    public string LeaseDatabaseClockSql => "clock_timestamp()";

    // Jobs and Coordination share the headless schema, so one drop resets both.
    public string ResetSql =>
        "DROP SCHEMA IF EXISTS headless CASCADE;"
        + "DROP TABLE IF EXISTS coordination_liveness, coordination_descriptor, coordination_node_generation CASCADE;";

    public string CreateProbeTableSql => throw new NotSupportedException("The chaos scenarios use no probe table.");

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) => setup.UsePostgreSql(ConnectionString);

    public void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null) =>
        builder.UsePostgreSql(ConnectionString);

    public ISqlDialect Dialect => PostgreSqlDialect.Instance;

    public DbConnection CreateConnection() => new NpgsqlConnection(ConnectionString);

    public DbConnection CreateOtherDatabaseConnection() =>
        throw new NotSupportedException("The chaos scenarios open no second database.");

    public Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public void ConfigureUnitOfWork(IServiceCollection services) =>
        throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) =>
        throw new NotSupportedException("The chaos scenarios wire no messaging storage.");

    public Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");
}

public sealed class StoreChaosSqlServerFixture : HeadlessSqlServerFixture, IStoreChaosFixture
{
    // A chaos run loads its server for minutes, so it keeps a server no other run shares.
    protected override bool ShareContainer => false;

    public string Store => "SQL Server";

    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public string UtcNowSqlExpression => "SYSUTCDATETIME()";

    public string UtcNowOffsetSqlExpression(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"DATEADD(second, {seconds}, SYSUTCDATETIME())");

    public string TransactionClockSql => "GETUTCDATE()";

    public string LeaseDatabaseClockSql => "SYSUTCDATETIME()";

    // SQL Server has no DROP SCHEMA CASCADE and refuses to drop a table a foreign key still references, so the reset
    // drops every foreign key of the schema first, then its tables. The schema history goes with them, so the next
    // scenario's deploy step recreates all of them.
    public string ResetSql => """
        DECLARE @drop nvarchar(max) = N'';
        SELECT @drop += N'ALTER TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N' DROP CONSTRAINT ' + QUOTENAME(f.name) + N';'
        FROM sys.foreign_keys AS f
        INNER JOIN sys.tables AS t ON t.object_id = f.parent_object_id
        INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
        WHERE s.name = N'headless';
        SELECT @drop += N'DROP TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
        FROM sys.tables AS t
        INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
        WHERE s.name = N'headless';
        EXEC sys.sp_executesql @drop;
        """;

    public string CreateProbeTableSql => throw new NotSupportedException("The chaos scenarios use no probe table.");

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) => setup.UseSqlServer(ConnectionString);

    public void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null) =>
        builder.UseSqlServer(ConnectionString);

    public ISqlDialect Dialect => SqlServerDialect.Instance;

    public DbConnection CreateConnection() => new SqlConnection(ConnectionString);

    public DbConnection CreateOtherDatabaseConnection() =>
        throw new NotSupportedException("The chaos scenarios open no second database.");

    public Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public void ConfigureUnitOfWork(IServiceCollection services) =>
        throw new NotSupportedException("The chaos scenarios enlist no unit of work.");

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) =>
        throw new NotSupportedException("The chaos scenarios wire no messaging storage.");

    public Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("The chaos scenarios enlist no unit of work.");
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StoreChaosPostgreSqlCollection : ICollectionFixture<StoreChaosPostgreSqlFixture>
{
    public const string Name = "store-chaos-postgresql";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StoreChaosSqlServerCollection : ICollectionFixture<StoreChaosSqlServerFixture>
{
    public const string Name = "store-chaos-sqlserver";
}
