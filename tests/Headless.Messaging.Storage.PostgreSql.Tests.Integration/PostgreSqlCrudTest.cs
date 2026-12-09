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

[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlCrudTest(PostgreSqlTestFixture fixture) : TestBase
{
    private RelationalDataStorage _storage = null!;

    public override async ValueTask InitializeAsync()
    {
        var messaging = new MessagingOptions { Version = "v1", FailedMessageExpiredAfter = 3600 };
        messaging.RetryPolicy.MaxPersistedRetries = 4;
        var messagingOptions = Options.Create(messaging);

        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: AbortToken);
        _storage = new RelationalDataStorage(
            new PostgreSqlOptions { ConnectionString = fixture.ConnectionString }.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(),
            TestStorageOptions.TableNames(),
            new JsonUtf8Serializer(messagingOptions),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );

        await base.InitializeAsync();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "TRUNCATE TABLE headless.messaging_published; TRUNCATE TABLE headless.messaging_received;"
            );
        }
        catch (PostgresException)
        {
            // Schema may not exist if test failed before initialization
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_store_published_message_with_maximum_supported_message_id_length()
    {
        // given
        var msgId = new string('m', MessageOptions.MessageIdMaxLength);

        // when
        var stored = await _storage.StoreMessageAsync(
            "test.topic",
            _CreateMessage(msgId),
            cancellationToken: AbortToken
        );

        // then
        stored.Origin.Headers[Headers.MessageId].Should().Be(msgId);
        stored.Origin.Headers[Headers.MessageId].Should().HaveLength(MessageOptions.MessageIdMaxLength);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_return_zero_when_deleting_nonexistent_message(bool published)
    {
        // given
        var nonExistentId = Guid.NewGuid();

        // when
        var deleted = published
            ? await _storage.DeletePublishedMessageAsync(nonExistentId, AbortToken)
            : await _storage.DeleteReceivedMessageAsync(nonExistentId, AbortToken);

        // then
        deleted.Should().Be(0);
    }

    [Fact]
    public async Task should_delete_expired_messages()
    {
        // given
        var now = DateTimeOffset.UtcNow;
        var expired = now.AddDays(-1);
        await _InsertPublishedAsync(Guid.NewGuid(), "Succeeded", retries: 0, expired, expired, nextRetryAt: null);

        // when
        var deleted = await _storage.DeleteExpiresAsync(
            TestStorageOptions.TableNames().GetPublishedTableName(),
            now,
            cancellationToken: AbortToken
        );

        // then
        deleted.Should().Be(1);
    }

    [Fact]
    public async Task should_not_delete_non_expired_messages()
    {
        // given
        var now = DateTimeOffset.UtcNow;
        var stored = await _storage.StoreMessageAsync("test.topic", _CreateMessage(), cancellationToken: AbortToken);
        stored.ExpiresAt = now.AddDays(1);
        await _storage.ChangePublishStateAsync(stored, StatusName.Succeeded, cancellationToken: AbortToken);

        // when
        var deleted = await _storage.DeleteExpiresAsync(
            TestStorageOptions.TableNames().GetPublishedTableName(),
            now,
            cancellationToken: AbortToken
        );

        // then
        deleted.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task should_get_published_messages_needing_retry(int retries)
    {
        // given - includes messages past MaxPersistedRetries; the sender, not the claim, ends them as exhausted
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var messageId = $"msg-{id}";
        await _InsertPublishedAsync(
            id,
            "Failed",
            retries,
            now.AddMinutes(-5),
            expiresAt: null,
            now.AddSeconds(-1),
            _EnvelopeJson(messageId),
            messageId
        );

        // when
        var messages = await _storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);

        // then
        messages.Should().Contain(m => m.StorageId == id && m.Retries == retries);
    }

    [Fact]
    public async Task should_get_received_messages_needing_retry()
    {
        // given
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var msgId = Guid.NewGuid().ToString("D");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO headless.messaging_received ("id","version","name","consumer_identity","content","intent_type","retries","added","expires_at","next_retry_at","status_name","message_id","consumer_identity_hash")
                VALUES (@Id,'v1','test.topic','test.group',@Content,0,0,@Added,NULL,@NextRetryAt,'Failed',@MessageId,@ConsumerIdentityHash)
                """,
                new
                {
                    Id = id,
                    Content = _EnvelopeJson(msgId),
                    Added = now.AddMinutes(-5),
                    NextRetryAt = now.AddSeconds(-1),
                    MessageId = msgId,
                    ConsumerIdentityHash = RelationalDataStorage.CreateConsumerIdentityHash(
                        "v1",
                        msgId,
                        0,
                        "test.group"
                    ),
                },
                cancellationToken: AbortToken
            )
        );

        // when
        var messages = await _storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);

        // then
        messages.Should().Contain(m => m.StorageId == id);
    }

    [Fact]
    public async Task should_store_received_exception_message_with_failed_status()
    {
        // given
        var msgId = Guid.NewGuid().ToString("D");

        // when
        await _storage.StoreReceivedExceptionMessageAsync(
            "test.topic",
            "test.group",
            _EnvelopeJson(msgId),
            cancellationToken: AbortToken
        );

        // then
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        var status = await connection.QueryFirstOrDefaultAsync<string>(
            new CommandDefinition(
                """SELECT "status_name" FROM headless.messaging_received WHERE "message_id"=@MessageId""",
                new { MessageId = msgId },
                cancellationToken: AbortToken
            )
        );

        status.Should().Be(nameof(StatusName.Failed));
    }

    private async Task _InsertPublishedAsync(
        Guid id,
        string status,
        int retries,
        DateTimeOffset added,
        DateTimeOffset? expiresAt,
        DateTimeOffset? nextRetryAt,
        string content = "{}",
        string? messageId = null
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO headless.messaging_published ("id","version","name","content","intent_type","retries","added","expires_at","next_retry_at","status_name","message_id")
                VALUES (@Id,'v1','test.topic',@Content,0,@Retries,@Added,@ExpiresAt,@NextRetryAt,@StatusName,@MessageId)
                """,
                new
                {
                    Id = id,
                    Content = content,
                    Retries = retries,
                    Added = added,
                    ExpiresAt = expiresAt,
                    NextRetryAt = nextRetryAt,
                    StatusName = status,
                    MessageId = messageId ?? $"msg-{id}",
                },
                cancellationToken: AbortToken
            )
        );
    }

    private static Message _CreateMessage(string? messageId = null) =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = messageId ?? Guid.NewGuid().ToString("D"),
            },
            new { Data = "test" }
        );

    private static string _EnvelopeJson(string messageId) =>
        "{\"Headers\":{\"headless-msg-id\":\"" + messageId + "\"},\"Value\":null}";
}
