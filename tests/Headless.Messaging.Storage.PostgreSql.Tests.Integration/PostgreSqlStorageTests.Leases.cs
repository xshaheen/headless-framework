// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override async Task<bool> TryBackdateDeadlinesAsync(
        bool published,
        IReadOnlyCollection<Guid> storageIds,
        TimeSpan elapsed,
        CancellationToken cancellationToken
    )
    {
        // Each deadline moves from the value PostgreSQL's own clock stamped, so the test's clock never enters it.
        var tableName = published ? "messaging_published" : "messaging_received";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var moved = await connection.ExecuteAsync(
            new CommandDefinition(
                $"""UPDATE headless.{tableName} SET "lease_expires_at"="lease_expires_at"-@Milliseconds*INTERVAL '1 millisecond', "next_retry_at"="next_retry_at"-@Milliseconds*INTERVAL '1 millisecond' WHERE "id"=ANY(@Ids);""",
                new { Ids = storageIds.ToArray(), Milliseconds = (int)elapsed.TotalMilliseconds },
                cancellationToken: cancellationToken
            )
        );

        // A row the statement missed would keep its deadlines, and the test would go on as if time had passed for it.
        moved.Should().Be(storageIds.Count);

        return true;
    }
}
