// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The Jobs store on a SQLite database file, with the portable claims SQLite runs on. Coordination keeps its tables in
/// a second file, because SQLite allows one writer per file and a heartbeat would otherwise wait for the test's writes.
/// Tests reset both files between runs, so the tests of one collection run one at a time.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqliteJobsCoordinationFixture
    : ICollectionFixture<SqliteJobsCoordinationFixture>,
        IJobsCoordinationFixture,
        IAsyncLifetime
{
    private readonly SqliteTestDatabase _jobs = SqliteTestDatabase.Create();
    private readonly SqliteTestDatabase _membership = SqliteTestDatabase.Create();

    public string ConnectionString => _jobs.ConnectionString;

    public ISqlDialect Dialect => SqliteDialect.Instance;

    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public string QualifiedTimeJobsTable => "\"TimeJobs\"";

    public string QualifiedCronJobsTable => "\"CronJobs\"";

    public string QualifiedCronJobOccurrencesTable => "\"CronJobOccurrences\"";

    // SQLite has no schemas, so the model's schema is dropped from every name.
    public string QualifyTable(string schema, string table) => $"\"{table}\"";

    public string UtcNowSqlExpression => _InstantText("'now'");

    public string UtcNowOffsetSqlExpression(int seconds) =>
        _InstantText(string.Create(CultureInfo.InvariantCulture, $"'now', '{seconds} seconds'"));

    public string SeedRowsSql(string rows) =>
        $"(SELECT column1 AS new_id, column2 AS due FROM (VALUES {rows})) AS seed";

    public object InstantParameter(DateTimeOffset instant) => instant.UtcDateTime;

    public string EfTranslatedDatabaseClockSql => UtcNowSqlExpression;

    public string LeaseDatabaseClockSql => "(strftime('%Y-%m-%d %H:%M:%f', 'now') || '000+00:00')";

    // The batch attaches the second file for as long as it drops the coordination tables and their schema history.
    // Children before parents: SQLite deletes a table's rows before it drops the table, and checks their foreign keys.
    public string ResetSql => $"""
        ATTACH DATABASE '{new SqliteConnectionStringBuilder(_membership.ConnectionString).DataSource}' AS membership;
        DROP TABLE IF EXISTS membership."headless_coordination_liveness";
        DROP TABLE IF EXISTS membership."headless_coordination_descriptor";
        DROP TABLE IF EXISTS membership."headless_coordination_node_generation";
        DROP TABLE IF EXISTS membership."headless_headless_schema_history";
        DETACH DATABASE membership;
        DROP TABLE IF EXISTS "TimeJobAttempts";
        DROP TABLE IF EXISTS "CronJobOccurrenceAttempts";
        DROP TABLE IF EXISTS "CronJobOccurrences";
        DROP TABLE IF EXISTS "TimeJobIdempotencyReservations";
        DROP TABLE IF EXISTS "WorkflowInstances";
        DROP TABLE IF EXISTS "JobValues";
        DROP TABLE IF EXISTS "JobSignalKeys";
        DROP TABLE IF EXISTS "JobSignalQuotaBuckets";
        DROP TABLE IF EXISTS "JobCompensationDescriptors";
        DROP TABLE IF EXISTS "JobWorkflowEvents";
        DROP TABLE IF EXISTS "TimeJobs";
        DROP TABLE IF EXISTS "CronJobs";
        DROP TABLE IF EXISTS jobs_probe;
        """;

    public string CreateProbeTableSql => "DROP TABLE IF EXISTS jobs_probe; CREATE TABLE jobs_probe (id INTEGER);";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _jobs.DisposeAsync();
        await _membership.DisposeAsync();
    }

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) =>
        setup.UseSqlite(_membership.ConnectionString);

    public void ConfigureStore(DbContextOptionsBuilder db) => db.UseSqlite(ConnectionString);

    public void ConfigureJobsStore(DbContextOptionsBuilder db)
    {
        ConfigureStore(db);
        // The SQLite provider has no default strategy of its own, so EF Core's runs.
        StrategyOwnedTransactions.Require(db, static dependencies => new NonRetryingExecutionStrategy(dependencies));
    }

    public void ConfigureClaims(JobsEfCoreOptionBuilder<TimeJobEntity, CronJobEntity> builder) =>
        builder.UsePortableClaims(Dialect);

    public DbConnection CreateConnection() => new SqliteConnection(ConnectionString);

    public void ConfigureUnitOfWork(IServiceCollection services) => services.AddUnitOfWork();

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) =>
        throw new NotSupportedException("Messaging has no SQLite storage.");

    public Task RunCoordinatedTransactionAsync(
        IServiceProvider services,
        Func<IServiceProvider, IUnitOfWork, DbConnection, DbTransaction, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("No suite on this fixture writes jobs inside a caller's transaction.");

    // The text the store keeps an instant in: UTC, without an offset and without trailing zeros.
    private static string _InstantText(string arguments) =>
        $"rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', {arguments}), '0'), '.')";
}
