// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Sequences;
using Headless.Sequences.SqlServer;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// SQL Server leaf fixture for the sequences conformance suite: the fixture's own database holds the counters, and a
/// second, empty database derived from it proves that a unit on another database is refused. The tests of one
/// collection run one at a time, because the blocking scenarios hold key-range locks on the counter table that a test
/// beside them in the same database would wait on. Every collection gets its own instance of this fixture, and so its
/// own pair of databases on the shared server, which lets the collections in this file run beside each other.
/// </summary>
[UsedImplicitly]
[CollectionDefinition]
public sealed class SqlServerSequencesFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerSequencesFixture>,
        ISequencesFixture
{
    /// <summary>Connection string of the database that holds the counters: the fixture's own database.</summary>
    public string CountersConnectionString => ConnectionString;

    public string OtherDatabaseConnectionString => ConnectionStringFor(DerivedDatabaseName("other"));

    // The database can only be created once the container accepts logins.
    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await CreateDatabaseAsync(DerivedDatabaseName("other"), CancellationToken.None);
    }

    public void ConfigureUnitOfWork(IServiceCollection services)
    {
        services.AddUnitOfWork();
    }

    public void ConfigureProvider(HeadlessSequencesSetupBuilder setup)
    {
        setup.UseSqlServer(CountersConnectionString);
    }

    public DbConnection CreateConnection()
    {
        return new SqlConnection(CountersConnectionString);
    }

    public DbConnection CreateOtherDatabaseConnection()
    {
        return new SqlConnection(OtherDatabaseConnectionString);
    }

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        return factory.RunAsync((SqlConnection)connection, (unit, _) => operation(unit), cancellationToken);
    }

    public ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((SqlConnection)connection, cancellationToken);
    }

    public IUnitOfWork Enlist(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((SqlConnection)connection, (SqlTransaction)transaction);
    }

    public Task<long?> ReadValueAsync(SequenceKey key, CancellationToken cancellationToken)
    {
        return ReadValueAsync(
            key,
            HeadlessStorageDefaults.Schema,
            SqlServerSequencesOptions.DefaultTableName,
            cancellationToken
        );
    }

    public async Task<long?> ReadValueAsync(
        SequenceKey key,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(CountersConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SELECT [Value] FROM [{schema}].[{table}]
            WHERE [TenantId] = @tenant AND [Name] = @name AND [Partition] = @partition
            """,
            connection
        );
        command.Parameters.AddWithValue("tenant", key.TenantId);
        command.Parameters.AddWithValue("name", key.Name);
        command.Parameters.AddWithValue("partition", key.Partition);

        return await command.ExecuteScalarAsync(cancellationToken) is long value ? value : null;
    }

    public async Task<int> ScalarAsync(
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters
    )
    {
        await using var connection = new SqlConnection(CountersConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(CountersConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Type CommandCancelledExceptionType => typeof(SqlException);

    public Task WaitUntilBlockedAsync(SequencesUnit waiter, SequencesUnit holder, CancellationToken cancellationToken)
    {
        return WaitUntilBlockedAsync(
            ((SqlConnection)waiter.Connection).ServerProcessId,
            ((SqlConnection)holder.Connection).ServerProcessId,
            cancellationToken
        );
    }

    /// <summary>
    /// Returns once the server shows a request of session <paramref name="waitingSession" />, or of any session when it
    /// is <see langword="null" />, blocked by session <paramref name="blockingSession" />. The loop runs on the server,
    /// so the wait is one command; its timeout fails the test when nothing ever blocks.
    /// </summary>
    public async Task WaitUntilBlockedAsync(
        int? waitingSession,
        int blockingSession,
        CancellationToken cancellationToken
    )
    {
        await using var monitor = new SqlConnection(CountersConnectionString);
        await monitor.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            WHILE NOT EXISTS (
                SELECT 1 FROM sys.dm_exec_requests
                WHERE blocking_session_id = @blocking AND (@waiting IS NULL OR session_id = @waiting)
            )
                WAITFOR DELAY '00:00:00.010';
            """,
            monitor
        );
        command.CommandTimeout = 30;
        command.Parameters.Add("blocking", SqlDbType.Int).Value = blockingSession;
        command.Parameters.Add("waiting", SqlDbType.Int).Value = (object?)waitingSession ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Drops <paramref name="table" />, the schema runner's history, and then the schema, when they exist. The history
    /// goes too: the runner trusts it, so a history that outlived its table would stop the table being recreated.
    /// </summary>
    public static string DropSchemaSql(string schema, string table)
    {
        return $"""
            IF OBJECT_ID(N'{schema}.{table}', N'U') IS NOT NULL DROP TABLE [{schema}].[{table}];
            IF OBJECT_ID(N'{schema}.headless_schema_history', N'U') IS NOT NULL DROP TABLE [{schema}].[headless_schema_history];
            IF SCHEMA_ID(N'{schema}') IS NOT NULL EXEC(N'DROP SCHEMA [{schema}]');
            """;
    }
}

/// <summary>The differential oracle, the longest suite here, on databases of its own.</summary>
[CollectionDefinition]
public sealed class SqlServerSequencesOracleCollection : ICollectionFixture<SqlServerSequencesFixture>;
