// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
{
    protected override async Task<PersistedFailure?> ReadPersistedFailureAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        var sql = published
            ? "SELECT CAST(NULL AS nvarchar(200)) AS ConsumerIdentity,ExceptionInfo,FailureFingerprint,StatusName FROM headless.MessagingPublished WHERE Id=@Id;"
            : "SELECT ConsumerIdentity,ExceptionInfo,FailureFingerprint,StatusName FROM headless.MessagingReceived WHERE Id=@Id;";
        await using var connection = new SqlConnection(fixture.ConnectionString);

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
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var rows = await connection.QueryAsync<PersistedFailure>(
            new CommandDefinition(
                "SELECT ConsumerIdentity,ExceptionInfo,FailureFingerprint,StatusName FROM headless.MessagingReceived WHERE MessageId=@MessageId;",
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
        var table = published ? "MessagingPublished" : "MessagingReceived";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"UPDATE headless.{table} SET Content=@Content WHERE Id=@Id;",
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
