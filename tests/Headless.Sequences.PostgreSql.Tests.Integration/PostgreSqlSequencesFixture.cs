// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Sequences;
using Headless.Sequences.PostgreSql;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// PostgreSQL leaf fixture for the sequences conformance suite: one container holding the counter database and a
/// second, empty database used to prove that a unit on another database is refused. Tests run serially because the
/// blocking scenarios measure how long a call waits.
/// </summary>
[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlSequencesFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlSequencesFixture>,
        ISequencesFixture
{
    public string OtherDatabaseConnectionString => ConnectionStringFor(DerivedDatabaseName("other"));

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
        // Each host gets its own pool, and the contention tests run several hosts at once; the default pool of 100
        // per host would let them exceed the container's max_connections and fail with 53300 instead of contending.
        setup.UsePostgreSql(new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString());
    }

    public DbConnection CreateConnection()
    {
        return new NpgsqlConnection(ConnectionString);
    }

    public DbConnection CreateOtherDatabaseConnection()
    {
        return new NpgsqlConnection(OtherDatabaseConnectionString);
    }

    public ValueTask<IUnitOfWork> BeginOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        return factory.BeginAsync((NpgsqlConnection)connection, cancellationToken);
    }

    public IUnitOfWork Enlist(IUnitOfWorkFactory factory, DbConnection connection, DbTransaction transaction)
    {
        return factory.Enlist((NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
    }

    public Task<long?> ReadValueAsync(SequenceKey key, CancellationToken cancellationToken)
    {
        return ReadValueAsync(
            key,
            HeadlessStorageDefaults.Schema,
            PostgreSqlSequencesOptions.DefaultTableName,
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
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT value FROM "{schema}"."{table}"
            WHERE tenant_id = @tenant AND name = @name AND "partition" = @partition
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
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Type CommandCancelledExceptionType => typeof(PostgresException);

    public Task WaitUntilBlockedByAsync(SequencesUnit holder, CancellationToken cancellationToken)
    {
        return WaitUntilBlockedByAsync(((NpgsqlConnection)holder.Connection).ProcessID, cancellationToken);
    }

    /// <summary>
    /// Returns once the server shows a backend waiting on a lock that backend <paramref name="blockingProcessId" />
    /// holds. The loop runs on the server, so the wait is one command; its timeout fails the test when nothing ever
    /// blocks.
    /// </summary>
    public async Task WaitUntilBlockedByAsync(int blockingProcessId, CancellationToken cancellationToken)
    {
        await using var monitor = new NpgsqlConnection(ConnectionString);
        await monitor.OpenAsync(cancellationToken);
        // A DO block takes no parameters, so the process id, an integer, is written into the text.
        var holder = blockingProcessId.ToString(CultureInfo.InvariantCulture);
        await using var command = new NpgsqlCommand(
            $"""
            DO $$
            BEGIN
                WHILE NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_locks
                    WHERE NOT granted
                        AND {holder} = ANY (pg_catalog.pg_blocking_pids(pid))
                ) LOOP
                    PERFORM pg_catalog.pg_sleep(0.01);
                END LOOP;
            END $$;
            """,
            monitor
        );
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
