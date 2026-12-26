// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Settings;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerSettingsFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerSettingsFixture>,
        ISettingsStorageFixture
{
    public Type ProviderExceptionType => typeof(SqlException);

    public void UseStorage(HeadlessSettingsSetupBuilder setup, string connectionString)
    {
        setup.UseSqlServer(connectionString);
    }

    public async Task DropSchemaAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        // Every table goes before the schema: SQL Server refuses to drop a schema that still owns objects. The schema
        // runner's history goes too: the runner trusts it, so a history that outlived the tables would stop them being
        // recreated.
        await using var command = new SqlCommand(
            $"""
            DECLARE @drop nvarchar(max) = N'';
            SELECT @drop += N'DROP TABLE [{schema}].' + QUOTENAME(name) + N';'
            FROM sys.tables WHERE schema_id = SCHEMA_ID(N'{schema}');
            EXEC sp_executesql @drop;
            IF EXISTS (SELECT * FROM sys.schemas WHERE name = N'{schema}') EXEC(N'DROP SCHEMA [{schema}]');
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TableExistsAsync(string schema, string tableName, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = @schema AND table_name = @table
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            """,
            connection
        );
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", tableName);

        return (bool)await command.ExecuteScalarAsync(cancellationToken);
    }

    public StorageNamingStyle NamingStyle => StorageNamingStyle.PascalCase;

    public void UseEntityFrameworkProvider(DbContextOptionsBuilder builder, string connectionString)
    {
        builder.UseSqlServer(connectionString);
    }

    public async Task<SettingsStoreObjects> ReadStoreObjectsAsync(string schema, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var columns = await _ReadPairsAsync(
            connection,
            "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME <> 'headless_schema_history'",
            schema,
            cancellationToken
        );
        var indexes = await _ReadPairsAsync(
            connection,
            """
            SELECT t.name, i.name
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @schema AND i.name IS NOT NULL AND t.name <> 'headless_schema_history'
            """,
            schema,
            cancellationToken
        );

        return new SettingsStoreObjects(columns, indexes);
    }

    private static async Task<HashSet<string>> _ReadPairsAsync(
        SqlConnection connection,
        string sql,
        string schema,
        CancellationToken cancellationToken
    )
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pairs = new HashSet<string>(StringComparer.Ordinal);

        while (await reader.ReadAsync(cancellationToken))
        {
            pairs.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return pairs;
    }

    public string OtherDatabaseConnectionString =>
        new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "tempdb" }.ConnectionString;

    public string BlockedSessionsSql =>
        "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0";

    public DbConnection CreateConnection(string connectionString)
    {
        return new SqlConnection(connectionString);
    }

    public Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqlConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((SqlConnection)connection, cancellationToken);
    }

    public async Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "IF DB_ID() > 4 ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return await connection.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
    }

    public IEnumerable<string> CountValueWritesSql(string schema, string counterTable)
    {
        return
        [
            $"""
            CREATE TRIGGER {schema}.CountValueWrites ON {schema}.SettingValues AFTER INSERT, UPDATE, DELETE AS
            INSERT INTO {counterTable} SELECT 1 FROM inserted UNION ALL SELECT 1 FROM deleted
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
        return factory.RunAsync((SqlConnection)connection, work, cancellationToken);
    }

    public IUnitOfWork EnlistUnitOfWork(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqlConnection)connection, (SqlTransaction)transaction);
    }
}
