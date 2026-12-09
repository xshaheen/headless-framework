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
public sealed class PostgreSqlMessageStateTest(PostgreSqlTestFixture fixture) : TestBase
{
    private RelationalDataStorage _storage = null!;

    public override async ValueTask InitializeAsync()
    {
        var messagingOptions = Options.Create(new MessagingOptions { Version = "v1" });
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

    [Theory]
    [InlineData(true, null, StatusName.Scheduled)]
    [InlineData(true, StatusName.Succeeded, StatusName.Succeeded)]
    [InlineData(true, StatusName.Failed, StatusName.Failed)]
    [InlineData(false, null, StatusName.Scheduled)]
    [InlineData(false, StatusName.Succeeded, StatusName.Succeeded)]
    [InlineData(false, StatusName.Failed, StatusName.Failed)]
    public async Task should_persist_message_status_transitions(
        bool published,
        StatusName? transitionTo,
        StatusName expected
    )
    {
        // given & when
        MediumMessage stored;
        if (published)
        {
            stored = await _StorePublishedAsync();
            if (transitionTo is { } next)
            {
                await _storage.ChangePublishStateAsync(stored, next, cancellationToken: AbortToken);
            }
        }
        else
        {
            stored = await _StoreReceivedAsync();
            if (transitionTo is { } next)
            {
                await _storage.ChangeReceiveStateAsync(stored, next, cancellationToken: AbortToken);
            }
        }

        // then
        var table = published ? "headless.messaging_published" : "headless.messaging_received";
        var status = await _QueryFirstAsync<string>(
            $"""SELECT "status_name" FROM {table} WHERE "id"=@Id""",
            new { Id = stored.StorageId }
        );
        status.Should().Be(expected.ToString());
    }

    [Fact]
    public async Task should_update_retries_on_state_change()
    {
        // given
        var stored = await _StorePublishedAsync();
        stored.Retries = 3;

        // when
        await _storage.ChangePublishStateAsync(stored, StatusName.Scheduled, cancellationToken: AbortToken);

        // then
        var retries = await _QueryFirstAsync<int>(
            """SELECT "retries" FROM headless.messaging_published WHERE "id"=@Id""",
            new { Id = stored.StorageId }
        );
        retries.Should().Be(3);
    }

    [Fact]
    public async Task should_update_expires_at_on_state_change()
    {
        // given
        var stored = await _StorePublishedAsync();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        stored.ExpiresAt = expiresAt;

        // when
        await _storage.ChangePublishStateAsync(stored, StatusName.Succeeded, cancellationToken: AbortToken);

        // then - Npgsql maps timestamptz to a UTC DateTime by default, so read it as one and compare instants.
        var dbExpiresAt = await _QueryFirstAsync<DateTime?>(
            """SELECT "expires_at" FROM headless.messaging_published WHERE "id"=@Id""",
            new { Id = stored.StorageId }
        );
        dbExpiresAt.Should().NotBeNull();
        dbExpiresAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
        new DateTimeOffset(dbExpiresAt.Value).Should().BeCloseTo(expiresAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task should_change_multiple_messages_to_delayed_state()
    {
        // given
        List<MediumMessage> storedMessages = [];
        for (var i = 0; i < 5; i++)
        {
            storedMessages.Add(await _StorePublishedAsync($"test{i}"));
        }

        // when
        await _storage.ChangePublishStateToDelayedAsync(storedMessages, AbortToken);

        // then
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        Guid[] ids = [.. storedMessages.Select(m => m.StorageId)];
        var statuses = await connection.QueryAsync<string>(
            new CommandDefinition(
                """SELECT "status_name" FROM headless.messaging_published WHERE "id" = ANY(@Ids)""",
                new { Ids = ids },
                cancellationToken: AbortToken
            )
        );
        statuses.Should().AllBe(nameof(StatusName.Delayed));
    }

    [Fact]
    public async Task should_not_fail_when_changing_empty_array_to_delayed()
    {
        // when
        var act = async () => await _storage.ChangePublishStateToDelayedAsync([], AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private ValueTask<MediumMessage> _StorePublishedAsync(string data = "test")
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
        };
        return _storage.StoreMessageAsync(
            "test.topic",
            new Message(headers, new { Data = data }),
            cancellationToken: AbortToken
        );
    }

    private ValueTask<MediumMessage> _StoreReceivedAsync()
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "test.topic",
        };
        return _storage.StoreReceivedMessageAsync(
            "test.topic",
            "test.group",
            new Message(headers, new { Data = "test" }),
            AbortToken
        );
    }

    private async Task<T> _QueryFirstAsync<T>(string sql, object param)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        return await connection.QueryFirstAsync<T>(new CommandDefinition(sql, param, cancellationToken: AbortToken));
    }
}
