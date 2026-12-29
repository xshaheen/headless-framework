// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Features;
using Headless.Hosting;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Npgsql;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlFeaturesFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlFeaturesFixture>,
        IFeaturesStorageFixture
{
    public Type ProviderExceptionType => typeof(PostgresException);

    public void UseStorage(HeadlessFeaturesSetupBuilder setup, string connectionString)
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
            CREATE TRIGGER count_value_writes AFTER INSERT OR UPDATE OR DELETE ON {schema}.feature_values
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

    public async Task RunReplayableUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, CancellationToken, Task> work,
        CancellationToken cancellationToken
    )
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await factory.RunAsync(dataSource, (unit, _, ct) => work(unit, ct), cancellationToken);
    }

    public IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
    }
}
