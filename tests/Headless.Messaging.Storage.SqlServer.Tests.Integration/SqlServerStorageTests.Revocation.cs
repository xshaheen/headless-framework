// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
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
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "UPDATE headless.MessagingPublished SET ExpiresAt=DATEADD(second,-1,SYSUTCDATETIME()) WHERE Id IN @Ids;",
                new { Ids = storageIds },
                cancellationToken: cancellationToken
            )
        );
    }
}
