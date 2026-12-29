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
            ? """SELECT NULL::text AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint","status_name" AS "StatusName" FROM headless.messaging_published WHERE "id"=@Id;"""
            : """SELECT "consumer_identity" AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint","status_name" AS "StatusName" FROM headless.messaging_received WHERE "id"=@Id;""";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);

        var rows = await connection.QueryAsync<PersistedFailure>(
            new CommandDefinition(sql, new { Id = storageId }, cancellationToken: cancellationToken)
        );

        return rows.Cast<PersistedFailure?>().SingleOrDefault();
    }

    protected override async Task<IReadOnlyList<PersistedFailure>> ReadReceivedFailuresAsync(
        string messageId,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var rows = await connection.QueryAsync<PersistedFailure>(
            new CommandDefinition(
                """SELECT "consumer_identity" AS "ConsumerIdentity","exception_info" AS "ExceptionInfo","failure_fingerprint" AS "FailureFingerprint","status_name" AS "StatusName" FROM headless.messaging_received WHERE "message_id"=@MessageId;""",
                new { MessageId = messageId },
                cancellationToken: cancellationToken
            )
        );

        return rows.ToList();
    }

    protected override async Task CorruptStoredContentAsync(
        bool published,
        Guid storageId,
        string content,
        CancellationToken cancellationToken
    )
    {
        var table = published ? "messaging_published" : "messaging_received";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""UPDATE headless.{table} SET "content"=@Content WHERE "id"=@Id;""",
                new { Id = storageId, Content = content },
                cancellationToken: cancellationToken
            )
        );
    }

    [Theory]
    [InlineData(true, "not-json")]
    [InlineData(false, "not-json")]
    [InlineData(true, "null")]
    [InlineData(false, "null")]
    public override Task should_store_the_poison_cause_when_a_claim_cannot_read_a_stored_row(
        bool published,
        string corruptedContent
    ) => base.should_store_the_poison_cause_when_a_claim_cannot_read_a_stored_row(published, corruptedContent);

    [Fact]
    public override Task should_mark_null_envelope_as_poison_and_return_healthy_row_on_delayed_claim() =>
        base.should_mark_null_envelope_as_poison_and_return_healthy_row_on_delayed_claim();
}
