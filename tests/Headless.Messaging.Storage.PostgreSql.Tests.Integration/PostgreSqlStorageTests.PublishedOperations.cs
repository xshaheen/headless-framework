// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override async Task SetPublishedLeaseAsync(
        Guid storageId,
        TimeSpan liveFor,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """UPDATE headless.messaging_published SET "lease_generation"="lease_generation"+1, "lease_state"=1, "lease_expires_at"=clock_timestamp()+@LiveFor, "lease_holder"='another-node' WHERE "id"=@Id;""",
                new { Id = storageId, LiveFor = liveFor },
                cancellationToken: cancellationToken
            )
        );
    }
}
