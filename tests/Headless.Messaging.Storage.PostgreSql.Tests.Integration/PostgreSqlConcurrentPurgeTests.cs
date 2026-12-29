// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

/// <summary>
/// Verifies PostgreSQL conflict-resolution paths when a conflicting row in the received table is concurrently purged
/// between the initial <c>ON CONFLICT DO NOTHING</c> insert and the follow-up read.
/// </summary>
[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlConcurrentPurgeTests(PostgreSqlTestFixture fixture) : TestBase
{
    private readonly string _schema = $"purge_{Guid.NewGuid():N}";
    private IDataStorage _storage = null!;
    private IStorageTableNames _tableNames = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var messagingOptions = Options.Create(new MessagingOptions());
        var options = new PostgreSqlMessagingOptions { ConnectionString = fixture.ConnectionString };
        _tableNames = TestStorageOptions.TableNames(_schema);
        await TestMessagingSchema.ApplyAsync(options, _schema, AbortToken);
        _storage = new RelationalDataStorage(
            Options.Create(options).Value.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(_schema),
            _tableNames,
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync($"""DROP SCHEMA IF EXISTS "{_schema}" CASCADE;""");
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_retry_inbox_admission_when_conflicting_row_is_purged_before_read_back()
    {
        // given
        var messageId = Guid.NewGuid().ToString("N");
        var first = await _storage.AdmitReceivedMessageAsync(
            "orders.placed",
            "orders-consumer",
            "1.0",
            _CreateMediumMessage(messageId),
            cancellationToken: AbortToken
        );
        first.Disposition.Should().Be(InboxAdmissionDisposition.Winner);

        var receivedTable = _tableNames.GetReceivedTableName();
        var functionName = $""" "{_schema}"."purge_first_inbox_row" """.Trim();
        const string triggerName = "trg_purge_first_inbox_row";

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                CREATE FUNCTION {functionName}() RETURNS trigger AS $$
                BEGIN
                    DELETE FROM {receivedTable} WHERE "id" = '{first.Message.StorageId:D}'::uuid;
                    RETURN NULL;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER {triggerName}
                AFTER INSERT ON {receivedTable}
                FOR EACH STATEMENT
                EXECUTE FUNCTION {functionName}();
                """,
                cancellationToken: AbortToken
            )
        );

        try
        {
            // when
            var second = await _storage.AdmitReceivedMessageAsync(
                "orders.placed",
                "orders-consumer",
                "1.0",
                _CreateMediumMessage(messageId),
                cancellationToken: AbortToken
            );

            // then
            second.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            second.Message.StorageId.Should().NotBe(first.Message.StorageId);

            var storedIds = (
                await connection.QueryAsync<Guid>(
                    new CommandDefinition($"""SELECT "id" FROM {receivedTable};""", cancellationToken: AbortToken)
                )
            ).ToList();
            storedIds.Should().ContainSingle().Which.Should().Be(second.Message.StorageId);
        }
        finally
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    $"""
                    DROP TRIGGER IF EXISTS {triggerName} ON {receivedTable};
                    DROP FUNCTION IF EXISTS {functionName}();
                    """,
                    cancellationToken: AbortToken
                )
            );
        }
    }

    [Fact]
    public async Task should_throw_when_conflicting_received_row_disappears_on_every_store_attempt()
    {
        // given
        var messageId = Guid.NewGuid().ToString("N");
        var message = _CreateMediumMessage(messageId);
        var seedOutcome = await _storage.StoreReceivedExceptionMessageAsync(
            "orders.failed",
            "orders-consumer",
            message,
            "initial failure",
            AbortToken
        );
        seedOutcome.Should().Be(ReceivedExceptionStoreOutcome.Stored);

        var receivedTable = _tableNames.GetReceivedTableName();
        var sideTable = $""" "{_schema}"."planted_received_row" """.Trim();
        var plantFunction = $""" "{_schema}"."plant_conflicting_received_row" """.Trim();
        var purgeFunction = $""" "{_schema}"."purge_conflicting_received_row" """.Trim();
        const string beforeTrigger = "trg_plant_conflicting_received_row";
        const string afterTrigger = "trg_purge_conflicting_received_row";

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                CREATE TABLE {sideTable} AS SELECT * FROM {receivedTable};
                DELETE FROM {receivedTable};

                CREATE FUNCTION {plantFunction}() RETURNS trigger AS $$
                BEGIN
                    IF pg_trigger_depth() > 1 THEN
                        RETURN NULL;
                    END IF;
                    INSERT INTO {receivedTable} OVERRIDING SYSTEM VALUE SELECT * FROM {sideTable};
                    RETURN NULL;
                END;
                $$ LANGUAGE plpgsql;

                CREATE FUNCTION {purgeFunction}() RETURNS trigger AS $$
                BEGIN
                    IF pg_trigger_depth() > 1 THEN
                        RETURN NULL;
                    END IF;
                    DELETE FROM {receivedTable} WHERE "id" IN (SELECT "id" FROM {sideTable});
                    RETURN NULL;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER {beforeTrigger}
                BEFORE INSERT ON {receivedTable}
                FOR EACH STATEMENT
                EXECUTE FUNCTION {plantFunction}();

                CREATE TRIGGER {afterTrigger}
                AFTER INSERT ON {receivedTable}
                FOR EACH STATEMENT
                EXECUTE FUNCTION {purgeFunction}();
                """,
                cancellationToken: AbortToken
            )
        );

        try
        {
            // when
            var act = async () =>
                await _storage.StoreReceivedExceptionMessageAsync(
                    "orders.failed",
                    "orders-consumer",
                    _CreateMediumMessage(messageId),
                    "second failure",
                    AbortToken
                );

            // then
            await act.Should().ThrowAsync<InvalidOperationException>();

            var count = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition($"""SELECT COUNT(*) FROM {receivedTable};""", cancellationToken: AbortToken)
            );
            count.Should().Be(0);
        }
        finally
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    $"""
                    DROP TRIGGER IF EXISTS {beforeTrigger} ON {receivedTable};
                    DROP TRIGGER IF EXISTS {afterTrigger} ON {receivedTable};
                    DROP FUNCTION IF EXISTS {plantFunction}();
                    DROP FUNCTION IF EXISTS {purgeFunction}();
                    DROP TABLE IF EXISTS {sideTable};
                    """,
                    cancellationToken: AbortToken
                )
            );
        }
    }

    private static MediumMessage _CreateMediumMessage(string messageId)
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.MessageId] = messageId },
            new { OrderId = 42 }
        );

        return new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = origin,
            Content = string.Empty,
            Lane = MessageLane.Bus,
        };
    }
}
