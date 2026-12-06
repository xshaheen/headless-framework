// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
{
    protected override async Task<bool> TryBackdateDeadlinesAsync(
        bool published,
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    )
    {
        // Each deadline moves from the value SQL Server's own clock stamped, so the test's clock never enters it.
        var tableName = published ? "MessagingPublished" : "MessagingReceived";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var moved = await connection.ExecuteAsync(
            new CommandDefinition(
                $"UPDATE headless.{tableName} SET LeaseExpiresAt=DATEADD(millisecond,-@Milliseconds,LeaseExpiresAt), NextRetryAt=DATEADD(millisecond,-@Milliseconds,NextRetryAt) WHERE Id IN @Ids;",
                new { Ids = storageIds, Milliseconds = (int)elapsed.TotalMilliseconds },
                cancellationToken: cancellationToken
            )
        );

        // A row the statement missed would keep its deadlines, and the test would go on as if time had passed for it.
        moved.Should().Be(storageIds.Count);

        return true;
    }
}
