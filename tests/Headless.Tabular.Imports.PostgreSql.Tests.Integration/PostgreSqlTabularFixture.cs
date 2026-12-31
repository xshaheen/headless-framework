// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Tabular;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlTabularFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlTabularFixture>,
        IEntityFrameworkTabularImportFixture
{
    private const string _Table = $"\"{HeadlessStorageDefaults.Schema}\".tabular_import_runs";
    private const string _RowResultsTable = $"\"{HeadlessStorageDefaults.Schema}\".tabular_import_row_results";

    private string PooledConnectionString =>
        new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    public bool IsRelational => true;

    public void ConfigureTabular(HeadlessTabularImportsSetupBuilder setup)
    {
        setup.UsePostgreSql(PooledConnectionString);
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"TRUNCATE TABLE {_RowResultsTable}, {_Table};", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AdvanceStoreClockAsync(
        string tenantId,
        string importId,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE {_Table}
            SET expires_at = expires_at - @age,
                lease_expires_at = CASE WHEN lease_expires_at IS NOT NULL THEN lease_expires_at - @age ELSE NULL END
            WHERE tenant_id = @tenant AND import_id = @importId;
            """,
            connection
        );
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("importId", importId);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AgeRunsUpdatedAtAsync(
        IReadOnlyCollection<(string TenantId, string ImportId)> runs,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);

        foreach (var (tenantId, importId) in runs)
        {
            await using var command = new NpgsqlCommand(
                $"UPDATE {_Table} SET updated_at = updated_at - @age WHERE tenant_id = @tenant AND import_id = @importId;",
                connection
            );
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("importId", importId);
            command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public void ConfigureDbContext(DbContextOptionsBuilder options, bool retryOnFailure)
    {
        options.UseNpgsql(ConnectionString, npgsql =>
        {
            if (retryOnFailure)
            {
                npgsql.EnableRetryOnFailure();
            }
        });
    }

    public DbConnection CreateConnection() => new NpgsqlConnection(ConnectionString);

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection? connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    ) => factory.RunAsync((NpgsqlConnection)connection!, (unit, _) => operation(unit), cancellationToken);
}
