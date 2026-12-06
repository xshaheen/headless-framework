// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    protected override async Task<PersistedFailure?> ReadPersistedFailureAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        var sql = published
            ? """SELECT NULL::text AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint" FROM headless.messaging_published WHERE "id"=@Id;"""
            : """SELECT "consumer_identity" AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint" FROM headless.messaging_received WHERE "id"=@Id;""";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);

        var rows = await connection.QueryAsync<PersistedFailure>(
            new CommandDefinition(sql, new { Id = storageId }, cancellationToken: cancellationToken)
        );

        return rows.Select(static row => (PersistedFailure?)row).SingleOrDefault();
    }

    protected override async Task<IReadOnlyList<PersistedFailure>> ReadReceivedFailuresAsync(
        string messageId,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var rows = await connection.QueryAsync<PersistedFailure>(
            new CommandDefinition(
                """SELECT "consumer_identity" AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint" FROM headless.messaging_received WHERE "message_id"=@MessageId;""",
                new { MessageId = messageId },
                cancellationToken: cancellationToken
            )
        );

        return rows.ToList();
    }

    protected override async Task CorruptStoredContentAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        var table = published ? "messaging_published" : "messaging_received";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""UPDATE headless.{table} SET "content"='not-json' WHERE "id"=@Id;""",
                new { Id = storageId },
                cancellationToken: cancellationToken
            )
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public override Task should_store_the_poison_cause_when_a_claim_cannot_read_a_stored_row(bool published) =>
        base.should_store_the_poison_cause_when_a_claim_cannot_read_a_stored_row(published);
}
