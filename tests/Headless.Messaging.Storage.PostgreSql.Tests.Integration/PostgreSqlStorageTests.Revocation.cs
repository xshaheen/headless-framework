// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override (IDataStorage Storage, MessagingOptions Options) CreateSchedulingTestStorage(TimeProvider clock)
    {
        _EnsureInitialized();
        return (_CreateStorage(clock), _messagingOptions!.Value);
    }

    protected override async Task MakeScheduledMessagesDueAsync(
        IReadOnlyCollection<Guid> storageIds,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """UPDATE headless.messaging_published SET "expires_at"=clock_timestamp()-INTERVAL '1 second' WHERE "id"=ANY(@Ids);""",
                new { Ids = storageIds.ToArray() },
                cancellationToken: cancellationToken
            )
        );
    }
}
