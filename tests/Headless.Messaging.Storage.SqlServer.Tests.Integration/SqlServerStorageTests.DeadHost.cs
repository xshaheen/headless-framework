// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
{
    protected override async Task BackdateDueTimeAsync(
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var moved = await connection.ExecuteAsync(
            new CommandDefinition(
                "UPDATE headless.MessagingPublished SET ExpiresAt=DATEADD(millisecond,-@Milliseconds,ExpiresAt) WHERE Id IN @Ids;",
                new { Ids = storageIds, Milliseconds = (int)elapsed.TotalMilliseconds },
                cancellationToken: cancellationToken
            )
        );

        // A row the statement missed would keep its due time, and the test would go on as if time had passed for it.
        moved.Should().Be(storageIds.Count);
    }
}
