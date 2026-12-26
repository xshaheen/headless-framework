// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Dapper;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Npgsql;

namespace Tests;

/// <summary>
/// PostgreSQL binding of the cross-provider <see cref="DeadOwnerReclaimConformanceTests"/>. A second concurrent
/// bridge host shares the same database through the connection string, so it uses its own storage instance.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlDeadOwnerReclaimConformanceTests(PostgreSqlTestFixture fixture)
    : DeadOwnerReclaimConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.UsePostgreSql(fixture.ConnectionString);
    }

    protected override Action<HeadlessCoordinationSetupBuilder> CoordinationProvider =>
        setup => setup.UsePostgreSql(fixture.ConnectionString);

    protected override DbConnection CreateStorageConnection() => new NpgsqlConnection(fixture.ConnectionString);

    protected override async Task ResetStorageAsync(IDataStorage storage)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                TRUNCATE TABLE headless.messaging_published;
                TRUNCATE TABLE headless.messaging_received;
                """,
                cancellationToken: AbortToken
            )
        );
    }
}
