// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Features;
using Headless.Hosting;
using Headless.Sql.Sqlite;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class SqliteFeaturesFixture
    : ICollectionFixture<SqliteFeaturesFixture>,
        IFeaturesStorageFixture,
        IAsyncLifetime
{
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
    private readonly SqliteTestDatabase _other = SqliteTestDatabase.Create();

    public string ConnectionString => _database.ConnectionString;

    public string OtherDatabaseConnectionString => _other.ConnectionString;

    public Type ProviderExceptionType => typeof(SqliteException);

    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public string QualifyTable(string schema, string tableName) => SqliteDialect.QualifiedName(schema, tableName);

    public bool SupportsConcurrentWriteBlocking => false;

    public bool SupportsInformationSchemaColumnLengths => false;

    public string BlockedSessionsSql => "SELECT 0";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        await _other.DisposeAsync();
    }

    public void UseStorage(HeadlessFeaturesSetupBuilder setup, string connectionString)
    {
        setup.UseSqlite(connectionString);
    }

    public async Task DropSchemaAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var prefix = schema + "_";
        var tables = new List<string>();

        await using (var select = connection.CreateCommand())
        {
            select.CommandText =
                "SELECT name FROM sqlite_schema WHERE type = 'table' AND substr(name, 1, length(@prefix)) = @prefix AND name <> @lockTable";
            select.Parameters.AddWithValue("prefix", prefix);
            select.Parameters.AddWithValue("lockTable", SqliteSchemaDialect.LockTableName);

            await using var reader = await select.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            await using var drop = connection.CreateCommand();
#pragma warning disable CA2100 // Test cleanup SQL over quoted sqlite_schema table names.
            drop.CommandText = $"DROP TABLE IF EXISTS {SqliteDialect.Instance.Quote(table)};";
#pragma warning restore CA2100
            await drop.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = @table COLLATE NOCASE)";
        command.Parameters.AddWithValue("table", SqliteDialect.QualifiedName(schema, tableName));

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqliteConnection(connectionString);
    }

    public Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqliteConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((SqliteConnection)connection, cancellationToken);
    }

    public async Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        return await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    }

    public IEnumerable<string> CountValueWritesSql(string schema, string counterTable)
    {
        var valuesTable = SqliteDialect.QualifiedName(schema, "feature_values");
        var quotedValues = SqliteDialect.Instance.Quote(valuesTable);
        var quotedCounter = SqliteDialect.Instance.Quote(counterTable);

        return
        [
            $"""
            CREATE TRIGGER {SqliteDialect.Instance.Quote(
                schema + "_count_value_inserts"
            )} AFTER INSERT ON {quotedValues}
            BEGIN INSERT INTO {quotedCounter} VALUES (1); END
            """,
            $"""
            CREATE TRIGGER {SqliteDialect.Instance.Quote(
                schema + "_count_value_updates"
            )} AFTER UPDATE ON {quotedValues}
            BEGIN INSERT INTO {quotedCounter} VALUES (1); END
            """,
            $"""
            CREATE TRIGGER {SqliteDialect.Instance.Quote(
                schema + "_count_value_deletes"
            )} AFTER DELETE ON {quotedValues}
            BEGIN INSERT INTO {quotedCounter} VALUES (1); END
            """,
        ];
    }

    public Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqliteConnection)connection, work, cancellationToken);
    }

    public Task RunReplayableUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync(
            _ => ValueTask.FromResult(new SqliteConnection(ConnectionString)),
            (unit, _, ct) => work(unit, ct),
            cancellationToken
        );
    }

    public IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqliteConnection)connection, (SqliteTransaction)transaction);
    }
}
