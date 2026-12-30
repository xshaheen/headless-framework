// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Messaging;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The Jobs store on a SQLite database file. Coordination keeps its tables in a second file, because SQLite allows one
/// writer per file and a heartbeat would otherwise wait for the test's writes. Tests reset both files between runs, so
/// the tests of one collection run one at a time.
/// </summary>
[CollectionDefinition]
public sealed class SqliteJobsCoordinationFixture
    : ICollectionFixture<SqliteJobsCoordinationFixture>,
        IJobsCoordinationFixture,
        IAsyncLifetime
{
    private static readonly JobsRelationalTables _Tables = new(SqliteDialect.Instance, HeadlessStorageDefaults.Schema);

    private readonly SqliteTestDatabase _jobs = SqliteTestDatabase.Create();
    private readonly SqliteTestDatabase _membership = SqliteTestDatabase.Create();
    private readonly SqliteTestDatabase _other = SqliteTestDatabase.Create();

    public string ConnectionString => _jobs.ConnectionString;

    public ISqlDialect Dialect => SqliteDialect.Instance;

    public string QualifiedTimeJobsTable => _Tables.TimeJobs.Sql;

    public string QualifiedCronJobsTable => _Tables.CronJobs.Sql;

    public string QualifiedCronJobOccurrencesTable => _Tables.CronJobOccurrences.Sql;

    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public bool SupportsKeyedAndIdempotency => false;

    public bool SupportsClusterConcurrency => false;

    public string CountTablesSql =>
        "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @schema || '_' || @table;";

    public string UtcNowSqlExpression => _InstantText("'now'");

    public string UtcNowOffsetSqlExpression(int seconds) =>
        _InstantText(string.Create(CultureInfo.InvariantCulture, $"'now', '{seconds} seconds'"));

    // SQLite reads its clock once per statement and has no clock of a transaction's own.
    public string LeaseDatabaseClockSql => UtcNowSqlExpression;

    public string TransactionClockSql => UtcNowSqlExpression;

    public string SeedRowsSql(string rows) =>
        $"(SELECT column1 AS new_id, column2 AS due FROM (VALUES {rows})) AS seed";

    public object InstantParameter(DateTimeOffset instant) => _Instant(instant);

    public object? ParameterValue(object? value) =>
        value switch
        {
            Guid id => id.ToString("D").ToUpperInvariant(),
            DateTimeOffset instant => _Instant(instant),
            _ => value,
        };

    public string ResetSql
    {
        get
        {
            var sql = new StringBuilder("PRAGMA foreign_keys = OFF;");
            var membership = new SqliteConnectionStringBuilder(_membership.ConnectionString).DataSource;
            sql.Append(CultureInfo.InvariantCulture, $"ATTACH DATABASE '{membership}' AS membership;");

            foreach (var table in _ReadTables(_membership.ConnectionString))
            {
                sql.Append(CultureInfo.InvariantCulture, $"DROP TABLE IF EXISTS membership.\"{table}\";");
            }

            sql.Append("DETACH DATABASE membership;");

            foreach (var table in _ReadTables(ConnectionString))
            {
                sql.Append(CultureInfo.InvariantCulture, $"DROP TABLE IF EXISTS main.\"{table}\";");
            }

            // The connection goes back to the pool, which keeps the pragma.
            sql.Append("PRAGMA foreign_keys = ON;");

            return sql.ToString();
        }
    }

    public string CreateProbeTableSql => "DROP TABLE IF EXISTS jobs_probe; CREATE TABLE jobs_probe (id INTEGER);";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _jobs.DisposeAsync();
        await _membership.DisposeAsync();
        await _other.DisposeAsync();
    }

    public void ConfigureCoordination(HeadlessCoordinationSetupBuilder setup) =>
        setup.UseSqlite(_membership.ConnectionString);

    public void ConfigureJobsStore(JobsOptionsBuilder builder, JobsCommandInterceptor? interceptor = null)
    {
        if (interceptor is not null)
        {
            throw new NotSupportedException("Microsoft.Data.Sqlite publishes no command events.");
        }

        builder.UseSqlite(ConnectionString);
    }

    // Unpooled: a pooled connection can hold a schema read before a table was created, and SQLite then answers "no such
    // table" at once, without waiting, when a writer is committing and the schema cannot be read again.
    public DbConnection CreateConnection() =>
        new SqliteConnection(new SqliteConnectionStringBuilder(ConnectionString) { Pooling = false }.ToString());

    public DbConnection CreateOtherDatabaseConnection() => new SqliteConnection(_other.ConnectionString);

    public Task<TResult> RunUnitAsync<TResult>(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> operation,
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    ) => factory.RunAsync((SqliteConnection)connection, operation, isolationLevel, cancellationToken);

    public Task RunReplayableUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> operation,
        CancellationToken cancellationToken
    ) =>
        factory.RunAsync(
            _ => ValueTask.FromResult(new SqliteConnection(ConnectionString)),
            (unit, _, ct) => operation(unit, ct),
            cancellationToken
        );

    public void ConfigureUnitOfWork(IServiceCollection services) => services.AddSqliteSql(ConnectionString);

    public void ConfigureMessagingStorage(MessagingSetupBuilder setup) =>
        throw new NotSupportedException("Messaging has no SQLite storage.");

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
        await using var connection = new SqliteConnection(ConnectionString);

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

    // The text the store keeps an instant in.
    private static string _Instant(DateTimeOffset instant) =>
        instant.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff+00:00", CultureInfo.InvariantCulture);

    private static string _InstantText(string arguments) =>
        $"(strftime('%Y-%m-%d %H:%M:%f', {arguments}) || '000+00:00')";

    private static List<string> _ReadTables(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\';";
        using var reader = command.ExecuteReader();
        var tables = new List<string>();

        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }
}
