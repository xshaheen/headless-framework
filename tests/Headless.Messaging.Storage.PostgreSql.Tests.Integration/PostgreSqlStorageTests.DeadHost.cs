// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override async Task BackdateDueTimeAsync(
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var moved = await connection.ExecuteAsync(
            new CommandDefinition(
                """UPDATE headless.messaging_published SET "expires_at"="expires_at"-@Milliseconds*INTERVAL '1 millisecond' WHERE "id"=ANY(@Ids);""",
                new { Ids = storageIds.ToArray(), Milliseconds = (int)elapsed.TotalMilliseconds },
                cancellationToken: cancellationToken
            )
        );

        // A row the statement missed would keep its due time, and the test would go on as if time had passed for it.
        moved.Should().Be(storageIds.Count);
    }
}
