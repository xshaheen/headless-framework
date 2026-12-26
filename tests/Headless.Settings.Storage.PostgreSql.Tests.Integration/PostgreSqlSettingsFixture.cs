// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Settings;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlSettingsFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlSettingsFixture>,
        ISettingsStorageFixture
{
    public Type ProviderExceptionType => typeof(PostgresException);

    public void UseStorage(HeadlessSettingsSetupBuilder setup, string connectionString)
    {
        setup.UsePostgreSql(connectionString);
    }

    public async Task DropSchemaAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{schema}" CASCADE;""", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema AND table_name = @table
            )
            """,
            connection
        );
        command.Parameters.AddWithValue(nameof(schema), schema);
        command.Parameters.AddWithValue("table", tableName);

        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public StorageNamingStyle NamingStyle => StorageNamingStyle.SnakeCase;

    public void UseEntityFrameworkProvider(DbContextOptionsBuilder builder, string connectionString)
    {
        builder.UseNpgsql(connectionString);
    }

    public async Task<SettingsStoreObjects> ReadStoreObjectsAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var columns = await _ReadPairsAsync(
            connection,
            "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = @schema AND table_name <> 'headless_schema_history'",
            schema,
            cancellationToken
        );
        var indexes = await _ReadPairsAsync(
            connection,
            "SELECT tablename, indexname FROM pg_indexes WHERE schemaname = @schema AND tablename <> 'headless_schema_history'",
            schema,
            cancellationToken
        );

        return new SettingsStoreObjects(columns, indexes);
    }

    private static async Task<HashSet<string>> _ReadPairsAsync(
        NpgsqlConnection connection,
        string sql,
        string schema,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(nameof(schema), schema);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pairs = new HashSet<string>(StringComparer.Ordinal);

        while (await reader.ReadAsync(cancellationToken))
        {
            pairs.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return pairs;
    }

    // The refusal tests only need a second database on the same server; a derived one keeps them off the shared
    // server's admin database.
    public string OtherDatabaseConnectionString => ConnectionStringFor(DerivedDatabaseName("other"));

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await CreateDatabaseAsync(DerivedDatabaseName("other"), CancellationToken.None);
    }

    public string BlockedSessionsSql =>
        "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0";

    public DbConnection CreateConnection(string connectionString)
    {
        return new NpgsqlConnection(connectionString);
    }

    public Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((NpgsqlConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((NpgsqlConnection)connection, cancellationToken);
    }

    public async Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        return await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
    }

    public IEnumerable<string> CountValueWritesSql(string schema, string counterTable)
    {
        return
        [
            $"""
            CREATE FUNCTION {schema}.count_value_writes() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN INSERT INTO {counterTable} VALUES (1); RETURN NULL; END $$
            """,
            $"""
            CREATE TRIGGER count_value_writes AFTER INSERT OR UPDATE OR DELETE ON {schema}.setting_values
            FOR EACH ROW EXECUTE FUNCTION {schema}.count_value_writes()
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
        return factory.RunAsync((NpgsqlConnection)connection, work, cancellationToken);
    }

    public IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
    }
}
