// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override async Task BackdateStoredRowAsync(
        bool published,
        Guid storageId,
        TimeSpan addedAgo,
        TimeSpan? expiresAgo,
        CancellationToken cancellationToken
    )
    {
        var table = published ? "headless.messaging_published" : "headless.messaging_received";
        var expires = expiresAgo is null ? "" : """, "expires_at"=clock_timestamp()-@ExpiresAgo""";

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""UPDATE {table} SET "added"=clock_timestamp()-@AddedAgo{expires} WHERE "id"=@Id;""",
                new
                {
                    Id = storageId,
                    AddedAgo = addedAgo,
                    ExpiresAgo = expiresAgo ?? TimeSpan.Zero,
                },
                cancellationToken: cancellationToken
            )
        );
    }
}
