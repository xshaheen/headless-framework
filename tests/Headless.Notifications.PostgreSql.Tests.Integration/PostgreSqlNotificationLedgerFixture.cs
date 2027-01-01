// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Notifications;
using Headless.Testing.Testcontainers;
using Headless.UnitOfWork;
using Npgsql;
using NpgsqlTypes;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlNotificationLedgerFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlNotificationLedgerFixture>,
        INotificationLedgerFixture
{
    private const string _Table = $"\"{HeadlessStorageDefaults.Schema}\".notification_sends";

    public bool IsRelational => true;

    public string PooledConnectionString =>
        new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 30 }.ToString();

    public void ConfigureNotifications(HeadlessNotificationsSetupBuilder setup)
    {
        setup.UsePostgreSql(PooledConnectionString);
    }

    public DbConnection? CreateConnection() => new NpgsqlConnection(ConnectionString);

    public async Task RunEnlistableAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await factory.RunAsync(connection, (unit, _) => operation(unit), cancellationToken);
    }

    public async Task ShiftLeaseIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_Table} SET lease_expires_at = lease_expires_at - @age WHERE id = @id AND lease_state = 1;",
            connection
        );
        command.Parameters.AddWithValue("id", sendId);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    public async Task ShiftUpdatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_Table} SET updated_at = updated_at - @age WHERE id = @id;",
            connection
        );
        command.Parameters.AddWithValue("id", sendId);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    public async Task ShiftCreatedAtIntoPastAsync(Guid sendId, TimeSpan by, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE {_Table} SET created_at = created_at - @age WHERE id = @id;",
            connection
        );
        command.Parameters.AddWithValue("id", sendId);
        command.Parameters.Add(new NpgsqlParameter<TimeSpan>("age", NpgsqlDbType.Interval) { TypedValue = by });

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }
}
