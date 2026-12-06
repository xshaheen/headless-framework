// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
{
    protected override async Task SetPublishedLeaseAsync(
        Guid storageId,
        TimeSpan liveFor,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "UPDATE headless.MessagingPublished SET LeaseGeneration=LeaseGeneration+1, LeaseState=1, LeaseExpiresAt=TODATETIMEOFFSET(DATEADD(second,@LiveForSeconds,SYSUTCDATETIME()),0), LeaseHolder='another-node' WHERE Id=@Id;",
                new { Id = storageId, LiveForSeconds = (int)liveFor.TotalSeconds },
                cancellationToken: cancellationToken
            )
        );
    }
}
