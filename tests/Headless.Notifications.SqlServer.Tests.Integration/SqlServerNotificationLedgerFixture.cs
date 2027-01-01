// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Hosting;
using Headless.Notifications;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerNotificationLedgerFixture
    : HeadlessSqlServerFixture,
        ICollectionFixture<SqlServerNotificationLedgerFixture>,
        INotificationLedgerFixture
{
    private const string _Table = $"[{HeadlessStorageDefaults.Schema}].[NotificationSends]";

    public bool IsRelational => true;

    public string PooledConnectionString =>
        new SqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    public void ConfigureNotifications(HeadlessNotificationsSetupBuilder setup)
    {
        setup.UseSqlServer(PooledConnectionString);
    }

    public DbConnection? CreateConnection() => new SqlConnection(ConnectionString);

    public async Task RunEnlistableAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await factory.RunAsync(connection, (unit, _) => operation(unit), cancellationToken);
    }

    public async Task ShiftLeaseIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"UPDATE {_Table} SET [LeaseExpiresAt] = DATEADD(second, -@seconds, [LeaseExpiresAt]) WHERE [Id] = @id AND [LeaseState] = 1;",
            connection
        );
        command.Parameters.Add(new SqlParameter("id", SqlDbType.UniqueIdentifier) { Value = sendId });
        command.Parameters.Add(new SqlParameter("seconds", SqlDbType.Int) { Value = (int)by.TotalSeconds });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    public async Task ShiftUpdatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"UPDATE {_Table} SET [UpdatedAt] = DATEADD(second, -@seconds, [UpdatedAt]) WHERE [Id] = @id;",
            connection
        );
        command.Parameters.Add(new SqlParameter("id", SqlDbType.UniqueIdentifier) { Value = sendId });
        command.Parameters.Add(new SqlParameter("seconds", SqlDbType.Int) { Value = (int)by.TotalSeconds });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    public async Task ShiftCreatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"UPDATE {_Table} SET [CreatedAt] = DATEADD(second, -@seconds, [CreatedAt]) WHERE [Id] = @id;",
            connection
        );
        command.Parameters.Add(new SqlParameter("id", SqlDbType.UniqueIdentifier) { Value = sendId });
        command.Parameters.Add(new SqlParameter("seconds", SqlDbType.Int) { Value = (int)by.TotalSeconds });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }
}
