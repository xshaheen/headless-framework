// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Tabular;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Tests;

[CollectionDefinition]
public sealed class SqlServerTabularFixture : SqlServerTabularFixtureBase, ICollectionFixture<SqlServerTabularFixture>
{
    public override bool ReadCommittedSnapshot => false;
}

[CollectionDefinition]
public sealed class SqlServerRcsiTabularFixture
    : SqlServerTabularFixtureBase,
        ICollectionFixture<SqlServerRcsiTabularFixture>
{
    public override bool ReadCommittedSnapshot => true;
}

public abstract class SqlServerTabularFixtureBase : HeadlessSqlServerFixture, IEntityFrameworkTabularImportFixture
{
    private const string _Table = $"[{HeadlessStorageDefaults.Schema}].[TabularImportRuns]";
    private const string _RowResultsTable = $"[{HeadlessStorageDefaults.Schema}].[TabularImportRowResults]";

    public abstract bool ReadCommittedSnapshot { get; }

    public bool IsRelational => true;

    private string PooledConnectionString =>
        new SqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        await using var master = new SqlConnection(AdminConnectionString);
        await master.OpenAsync(CancellationToken.None);
        var snapshot = ReadCommittedSnapshot ? "ON" : "OFF";
        await using var alter = new SqlCommand(
            $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT {snapshot} WITH ROLLBACK IMMEDIATE;",
            master
        );
        await alter.ExecuteNonQueryAsync(CancellationToken.None);
    }

    public void ConfigureTabular(HeadlessTabularImportsSetupBuilder setup)
    {
        setup.UseSqlServer(PooledConnectionString);
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"DELETE FROM {_RowResultsTable}; DELETE FROM {_Table};", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AdvanceStoreClockAsync(
        string tenantId,
        string importId,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            UPDATE {_Table}
            SET [ExpiresAt] = {_Shifted("[ExpiresAt]")},
                [LeaseExpiresAt] = CASE WHEN [LeaseExpiresAt] IS NOT NULL THEN {_Shifted(
                "[LeaseExpiresAt]"
            )} ELSE NULL END
            WHERE [TenantId] = @tenant AND [ImportId] = @importId;
            """,
            connection
        );
        command.Parameters.Add(new SqlParameter("tenant", SqlDbType.NVarChar, 128) { Value = tenantId });
        command.Parameters.Add(new SqlParameter("importId", SqlDbType.NVarChar, 128) { Value = importId });
        _AddShift(command, by);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AgeRunsUpdatedAtAsync(
        IReadOnlyCollection<(string TenantId, string ImportId)> runs,
        TimeSpan by,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);

        foreach (var (tenantId, importId) in runs)
        {
            await using var command = new SqlCommand(
                $"UPDATE {_Table} SET [UpdatedAt] = {_Shifted("[UpdatedAt]")} WHERE [TenantId] = @tenant AND [ImportId] = @importId;",
                connection
            );
            command.Parameters.Add(new SqlParameter("tenant", SqlDbType.NVarChar, 128) { Value = tenantId });
            command.Parameters.Add(new SqlParameter("importId", SqlDbType.NVarChar, 128) { Value = importId });
            _AddShift(command, by);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public void ConfigureDbContext(DbContextOptionsBuilder options, bool retryOnFailure)
    {
        options.UseSqlServer(ConnectionString, sqlServer =>
        {
            if (retryOnFailure)
            {
                sqlServer.EnableRetryOnFailure();
            }
        });
    }

    public DbConnection CreateConnection() => new SqlConnection(ConnectionString);

    public Task RunOwnedAsync(
        IUnitOfWorkFactory factory,
        DbConnection? connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    ) => factory.RunAsync((SqlConnection)connection!, (unit, _) => operation(unit), cancellationToken);

    private static string _Shifted(string column) =>
        $"DATEADD(nanosecond, -@ns, DATEADD(second, -@s, DATEADD(day, -@d, {column})))";

    private static void _AddShift(SqlCommand command, TimeSpan by)
    {
        var ticksWithinDay = by.Ticks % TimeSpan.TicksPerDay;
        command.Parameters.Add(new SqlParameter("d", SqlDbType.Int) { Value = (int)(by.Ticks / TimeSpan.TicksPerDay) });
        command.Parameters.Add(
            new SqlParameter("s", SqlDbType.Int) { Value = (int)(ticksWithinDay / TimeSpan.TicksPerSecond) }
        );
        command.Parameters.Add(
            new SqlParameter("ns", SqlDbType.Int) { Value = (int)(ticksWithinDay % TimeSpan.TicksPerSecond * 100) }
        );
    }
}
