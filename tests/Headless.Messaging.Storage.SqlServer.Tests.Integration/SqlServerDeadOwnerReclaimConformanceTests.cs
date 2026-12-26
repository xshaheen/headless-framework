// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Dapper;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// SQL Server binding of the cross-provider <see cref="DeadOwnerReclaimConformanceTests"/>. A second concurrent
/// bridge host shares the same database through the connection string, so it uses its own storage instance.
/// </summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerDeadOwnerReclaimConformanceTests(SqlServerTestFixture fixture)
    : DeadOwnerReclaimConformanceTests
{
    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.UseSqlServer(fixture.ConnectionString);
    }

    protected override Action<HeadlessCoordinationSetupBuilder> CoordinationProvider =>
        setup => setup.UseSqlServer(fixture.ConnectionString);

    protected override DbConnection CreateStorageConnection() => new SqlConnection(fixture.ConnectionString);

    protected override async Task ResetStorageAsync(IDataStorage storage)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "TRUNCATE TABLE headless.MessagingPublished; TRUNCATE TABLE headless.MessagingReceived;",
                cancellationToken: AbortToken
            )
        );
    }
}
