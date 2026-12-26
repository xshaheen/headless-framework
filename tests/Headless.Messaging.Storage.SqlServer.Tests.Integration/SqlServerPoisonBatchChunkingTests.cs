// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Verifies that marking a large batch of unreadable rows as terminal poison stays within SQL Server's 2,100-parameter
/// limit instead of failing and rolling back the savepoint.
/// </summary>
[Collection<SqlServerTestFixture>]
public sealed class SqlServerPoisonBatchChunkingTests(SqlServerTestFixture fixture) : TestBase
{
    private const int _PoisonRowCount = 1100;
    private readonly string _schema = $"poison_{Guid.NewGuid():N}";
    private IDataStorage _storage = null!;
    private IStorageTableNames _tableNames = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var messagingOptions = Options.Create(new MessagingOptions { RetryBatchSize = 1500 });
        var options = new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString };
        _tableNames = TestStorageOptions.TableNames(_schema);
        await TestMessagingSchema.ApplyAsync(options, _schema, AbortToken);
        _storage = new RelationalDataStorage(
            Options.Create(options).Value.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(_schema),
            _tableNames,
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(TestMessagingSchema.DropSql(_schema));
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_mark_more_than_1048_poison_rows_failed_in_one_retry_pickup()
    {
        // given
        var seedMessage = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.MessageId] = Guid.NewGuid().ToString() },
            new { Data = "seed" }
        );
        var seed = await _storage.StoreMessageAsync("poison.topic", seedMessage, cancellationToken: AbortToken);
        var publishedTable = _tableNames.GetPublishedTableName();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                WITH digits(d) AS (
                    SELECT 0 UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                    UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9
                ),
                numbers(n) AS (
                    SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
                    FROM digits a
                    CROSS JOIN digits b
                    CROSS JOIN digits c
                    CROSS JOIN digits d
                )
                INSERT INTO {publishedTable} (
                    [Id], [Version], [Name], [Content], [IntentType], [Retries], [InlineAttempts],
                    [Added], [ExpiresAt], [NextRetryAt], [LeaseGeneration], [LeaseState], [LeaseExpiresAt],
                    [LeaseHolder], [LeaseTakeoverCount], [StatusName], [MessageId], [ExceptionInfo],
                    [FailureFingerprint], [Transport], [ChangedAt]
                )
                SELECT
                    NEWID(),
                    s.[Version],
                    s.[Name],
                    N'not-json',
                    s.[IntentType],
                    s.[Retries],
                    s.[InlineAttempts],
                    DATEADD(minute, -2, TODATETIMEOFFSET(SYSUTCDATETIME(), 0)),
                    NULL,
                    DATEADD(minute, -1, TODATETIMEOFFSET(SYSUTCDATETIME(), 0)),
                    0,
                    0,
                    NULL,
                    NULL,
                    0,
                    s.[StatusName],
                    CONCAT(N'poison-', numbers.n),
                    NULL,
                    NULL,
                    s.[Transport],
                    TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
                FROM {publishedTable} s
                CROSS JOIN numbers
                WHERE s.[Id] = @SeedId;

                DELETE FROM {publishedTable} WHERE [Id] = @SeedId;
                """,
                new { Count = _PoisonRowCount, SeedId = seed.StorageId },
                cancellationToken: AbortToken
            )
        );

        // when
        var claimed = (await _storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();

        // then
        claimed.Should().BeEmpty();

        var failedCount = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                $"""
                SELECT COUNT(*)
                FROM {publishedTable}
                WHERE [StatusName] = N'Failed'
                  AND [NextRetryAt] IS NULL
                  AND [FailureFingerprint] = @Fingerprint;
                """,
                new { Fingerprint = MessagingFailureFingerprints.Poison },
                cancellationToken: AbortToken
            )
        );
        failedCount.Should().Be(_PoisonRowCount);
    }
}
