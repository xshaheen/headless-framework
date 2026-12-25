// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Primitives;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlTestFixture>]
public sealed class PostgreSqlMonitoringTest(PostgreSqlTestFixture fixture) : TestBase
{
    private IDataStorage? _storage;
    private IStorageTableNames? _tableNames;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _EnsureInitialized();
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: AbortToken);

        // Clean tables before each test
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            """
            TRUNCATE TABLE headless.messaging_published;
            TRUNCATE TABLE headless.messaging_received;
            """
        );
    }

    [Fact]
    public async Task should_return_correct_statistics()
    {
        var storage = _storage!;
        await _SeedPublishedAsync("stats-test", StatusName.Succeeded);
        await _SeedPublishedAsync("stats-test", StatusName.Failed);
        await _SeedPublishedAsync("stats-test");

        var stats = await storage.GetMonitoringApi().GetStatisticsAsync(AbortToken);

        stats.PublishedSucceeded.Should().Be(1);
        stats.PublishedFailed.Should().Be(1);
        stats.ReceivedSucceeded.Should().Be(0);
        stats.ReceivedFailed.Should().Be(0);
        stats.PublishedDelayed.Should().Be(0);
    }

    [Fact]
    public async Task should_return_correct_count_methods()
    {
        var storage = _storage!;
        await _SeedPublishedAsync("count-test", StatusName.Succeeded);
        await _SeedPublishedAsync("count-test", StatusName.Failed);

        var monitoringApi = storage.GetMonitoringApi();
        (await monitoringApi.GetPublishedSucceededCountAsync(AbortToken)).Should().Be(1);
        (await monitoringApi.GetPublishedFailedCountAsync(AbortToken)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_repeat_a_read_that_ran_past_its_command_timeout(bool count)
    {
        // given
        const string sql = "SELECT 1 FROM pg_sleep(30);";
        var operation = count ? "messaging.test_timeout_count" : "messaging.test_timeout_read";
        using var recorder = new TelemetryRecorder(SqlDiagnostics.SourceName);
        var attempts = 0;
        var storage = new RelationalMessagingStorage(
            PostgreSqlDialect.Instance,
            "PostgreSql",
            () =>
            {
                attempts++;
                return new NpgsqlConnection(fixture.ConnectionString);
            },
            leaseHolderMaxLength: DataStorageConstants.MinimumLeaseHolderMaxLength
        );

        // when
        var act = async () =>
        {
            if (count)
            {
                await storage.CountAsync(operation, sql, timeoutSeconds: 1, bind: null, AbortToken);
            }
            else
            {
                await storage.ReadAsync(
                    operation,
                    sql,
                    timeoutSeconds: 1,
                    bind: null,
                    static (reader, ct) => reader.ReadAsync(ct),
                    AbortToken
                );
            }
        };

        // then: a replay would hold the caller, and load the database, for the whole timeout again
        (await act.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        attempts.Should().Be(1);
        var span = recorder
            .Activities.Should()
            .ContainSingle(activity => operation.Equals(activity.GetTagItem("headless.sql.operation")))
            .Which;
        span.GetTagItem("error.type").Should().Be(typeof(NpgsqlException).FullName);
        span.GetTagItem("headless.sql.outcome").Should().Be("non_transient");
    }

    [Fact]
    public void should_return_monitoring_api_of_correct_type()
    {
        _storage!.GetMonitoringApi().Should().BeOfType<RelationalMonitoringApi>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_get_message_by_id(bool published)
    {
        var storage = _storage!;
        var stored = published
            ? await storage.StoreMessageAsync("get-by-id-test", _CreateMessage(), cancellationToken: AbortToken)
            : await storage.StoreReceivedMessageAsync("get-received-test", "test-group", _CreateMessage(), AbortToken);

        var monitoringApi = storage.GetMonitoringApi();
        var retrieved = published
            ? await monitoringApi.GetPublishedMessageAsync(stored.StorageId, AbortToken)
            : await monitoringApi.GetReceivedMessageAsync(stored.StorageId, AbortToken);

        retrieved.Should().NotBeNull();
        retrieved!.StorageId.Should().Be(stored.StorageId);
        if (published)
        {
            retrieved.Content.Should().Be(stored.Content);
        }
    }

    [Fact]
    public async Task should_return_null_for_nonexistent_message()
    {
        (await _storage!.GetMonitoringApi().GetPublishedMessageAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0, 10, 0, 0)]
    [InlineData(3, 0, 2, 2, 3)]
    [InlineData(3, 1, 2, 1, 3)]
    [InlineData(3, 2, 2, 0, 3)]
    public async Task should_paginate_published_messages(
        int seedCount,
        int currentPage,
        int pageSize,
        int expectedItems,
        int expectedTotal
    )
    {
        for (var i = 0; i < seedCount; i++)
        {
            await _SeedPublishedAsync("page-test");
        }

        var page = await _QueryMessagesAsync(MessageType.Publish, currentPage, pageSize);

        page.Items.Should().HaveCount(expectedItems);
        page.TotalItems.Should().Be(expectedTotal);
    }

    [Fact]
    public async Task should_filter_messages_by_status()
    {
        await _SeedPublishedAsync("filter-test", StatusName.Succeeded);
        await _SeedPublishedAsync("filter-test");

        var result = await _QueryMessagesAsync(MessageType.Publish, status: StatusName.Succeeded);

        result.Items.Should().ContainSingle().Which.StatusName.Should().Be(StatusName.Succeeded);
    }

    [Theory]
    [InlineData("50%off")]
    [InlineData("user_id")]
    [InlineData("[draft]")]
    public async Task should_match_content_search_literally(string term)
    {
        // given — the decoy matches the term only when its wildcard characters are left unescaped
        var decoy = term.Replace('%', 'X').Replace('_', 'X').Replace("[draft]", "d", StringComparison.Ordinal);
        await _SeedPublishedAsync("search-test", data: $"before {term} after");
        await _SeedPublishedAsync("search-test", data: $"before {decoy} after");

        var result = await _QueryMessagesAsync(MessageType.Publish, content: term);

        result.Items.Should().ContainSingle();
    }

    [Theory]
    [InlineData(StatusName.Succeeded)]
    [InlineData(StatusName.Failed)]
    public async Task should_return_hourly_jobs(StatusName status)
    {
        await _SeedPublishedAsync("hourly-test", status);

        var monitoringApi = _storage!.GetMonitoringApi();
        var hourly =
            status == StatusName.Succeeded
                ? await monitoringApi.GetHourlySucceededJobsAsync(MessageType.Publish, AbortToken)
                : await monitoringApi.GetHourlyFailedJobsAsync(MessageType.Publish, AbortToken);

        // should have 24 hour buckets, at least one with count > 0
        hourly.Should().HaveCount(24);
        hourly.Values.Sum().Should().BeGreaterThanOrEqualTo(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_persist_scheduled_message_only_when_transaction_commits(bool commit)
    {
        var storage = _storage!;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        var databaseNow = await connection.ExecuteScalarAsync<DateTime>(
            "SELECT statement_timestamp()",
            transaction: transaction
        );
        var publishAt = new DateTimeOffset(databaseNow, TimeSpan.Zero).AddMinutes(30);
        var result = await storage.StoreScheduledMessageAsync(
            commit ? "tx-test" : "rollback-test",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = _CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            publishAt,
            transaction,
            AbortToken
        );

        result.Should().NotBeNull();
        result.StorageId.Should().NotBe(Guid.Empty);

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        var retrieved = await storage.GetMonitoringApi().GetPublishedMessageAsync(result.StorageId, AbortToken);
        if (commit)
        {
            retrieved.Should().NotBeNull();
            retrieved!.ExpiresAt.Should().BeCloseTo(publishAt, TimeSpan.FromSeconds(1));
            retrieved.NextRetryAt.Should().BeNull();
        }
        else
        {
            retrieved.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_project_delivery_metadata_without_failing_on_malformed_envelopes()
    {
        var explicitMessage = _CreateMessage();
        explicitMessage.Headers[Headers.RequestedDeliveryMode] = nameof(DeliveryMode.Direct);
        explicitMessage.Headers[Headers.ResolvedDeliveryMode] = nameof(DeliveryMode.Durable);

        var explicitPublished = await _storage!.StoreMessageAsync(
            "delivery-metadata-explicit",
            explicitMessage,
            cancellationToken: AbortToken
        );
        var malformedPublished = await _SeedPublishedAsync("delivery-metadata-malformed");
        var legacyReceived = await _storage.StoreReceivedMessageAsync(
            "delivery-metadata-legacy",
            "delivery-metadata-group",
            _CreateMessage(),
            AbortToken
        );

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.ExecuteAsync(
                """UPDATE headless.messaging_published SET "content" = @Content WHERE "id" = @Id""",
                new { Content = "not-a-message-envelope", Id = malformedPublished.StorageId }
            );
        }

        var publishedPage = await _QueryMessagesAsync(MessageType.Publish);
        var receivedPage = await _QueryMessagesAsync(MessageType.Subscribe);

        var explicitView = publishedPage.Items.Single(x => x.StorageId == explicitPublished.StorageId);
        explicitView.RequestedDeliveryMode.Should().Be(DeliveryMode.Direct);
        explicitView.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);

        var malformedView = publishedPage.Items.Single(x => x.StorageId == malformedPublished.StorageId);
        malformedView.RequestedDeliveryMode.Should().BeNull();
        malformedView.ResolvedDeliveryMode.Should().BeNull();

        var legacyView = receivedPage.Items.Single(x => x.StorageId == legacyReceived.StorageId);
        legacyView.RequestedDeliveryMode.Should().BeNull();
        legacyView.ResolvedDeliveryMode.Should().Be(DeliveryMode.Durable);
    }

    [Theory]
    [InlineData(MessageType.Publish, "messaging_published")]
    [InlineData(MessageType.Subscribe, "messaging_received")]
    public async Task should_return_bounded_unknown_lane_diagnostics_without_reading_content(
        MessageType messageType,
        string tableName
    )
    {
        var ids = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertUnknownLaneRowsAsync(connection, messageType, tableName, ids);
        var before = await connection.QuerySingleAsync<string>(
            $"""SELECT to_jsonb(message)::text FROM headless.{tableName} AS message WHERE "id" = @Id""",
            new { Id = ids[0] }
        );

        var firstPage = await _QueryUnknownLaneAsync(messageType, currentPage: 1, pageSize: 500);
        var secondPage = await _QueryUnknownLaneAsync(messageType, currentPage: 2, pageSize: 500);

        firstPage.Items.Should().HaveCount(200);
        firstPage.Size.Should().Be(200);
        firstPage.TotalItems.Should().Be(205);
        secondPage.Items.Should().HaveCount(5);
        firstPage.Items.Should().OnlyContain(item => item.MessageType == messageType && item.RawLane == 77);
        firstPage
            .Items.Select(item => item.StorageId)
            .Should()
            .NotIntersectWith(secondPage.Items.Select(item => item.StorageId));
        (
            await connection.QuerySingleAsync<string>(
                $"""SELECT to_jsonb(message)::text FROM headless.{tableName} AS message WHERE "id" = @Id""",
                new { Id = ids[0] }
            )
        )
            .Should()
            .Be(before);
    }

    [Theory]
    [InlineData(MessageType.Publish, "messaging_published")]
    [InlineData(MessageType.Subscribe, "messaging_received")]
    public async Task should_hide_malformed_unknown_lane_from_ordinary_monitoring_reads(
        MessageType messageType,
        string tableName
    )
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertUnknownLaneRowsAsync(connection, messageType, tableName, [id]);

        var monitoring = _storage!.GetMonitoringApi();
        var single =
            messageType == MessageType.Publish
                ? await monitoring.GetPublishedMessageAsync(id, AbortToken)
                : await monitoring.GetReceivedMessageAsync(id, AbortToken);
        var multiple =
            messageType == MessageType.Publish
                ? await monitoring.GetPublishedMessagesAsync([id], AbortToken)
                : await monitoring.GetReceivedMessagesAsync([id], AbortToken);
        var count =
            messageType == MessageType.Publish
                ? await monitoring.GetPublishedFailedCountAsync(AbortToken)
                : await monitoring.GetReceivedFailedCountAsync(AbortToken);
        var page = await _QueryMessagesAsync(messageType);

        single.Should().BeNull();
        multiple.Should().BeEmpty();
        count.Should().Be(0);
        page.Items.Should().BeEmpty();
        (await _QueryUnknownLaneAsync(messageType, currentPage: 1, pageSize: 10))
            .Items.Should()
            .ContainSingle()
            .Which.StorageId.Should()
            .Be(id);
    }

    [Fact]
    public async Task should_reject_undefined_message_type_for_unknown_lane_diagnostics()
    {
        Func<Task> act = async () => _ = await _QueryUnknownLaneAsync((MessageType)123);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static Message _CreateMessage(string data = "test")
    {
        var id = $"msg-{Guid.NewGuid():N}";
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { Headers.MessageId, id },
            { Headers.MessageName, "TestMessage" },
            {
                Headers.SentTime,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture)
            },
        };
        return new Message(headers, new { Data = data });
    }

    private async Task<MediumMessage> _SeedPublishedAsync(string name, StatusName? status = null, string data = "test")
    {
        var stored = await _storage!.StoreMessageAsync(name, _CreateMessage(data), cancellationToken: AbortToken);
        if (status is not null)
        {
            await _storage.ChangePublishStateAsync(stored, status.Value, cancellationToken: AbortToken);
        }

        return stored;
    }

    private ValueTask<IndexPage<MessageView>> _QueryMessagesAsync(
        MessageType messageType,
        int currentPage = 0,
        int pageSize = 10,
        StatusName? status = null,
        string? content = null
    ) =>
        _storage!
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = messageType,
                    CurrentPage = currentPage,
                    PageSize = pageSize,
                    StatusName = status,
                    Content = content,
                },
                AbortToken
            );

    private ValueTask<IndexPage<UnknownLaneMessageView>> _QueryUnknownLaneAsync(
        MessageType messageType,
        int currentPage = 1,
        int pageSize = 10
    ) =>
        _storage!
            .GetMonitoringApi()
            .GetUnknownLaneMessagesAsync(
                new UnknownLaneMessageQuery
                {
                    MessageType = messageType,
                    CurrentPage = currentPage,
                    PageSize = pageSize,
                },
                AbortToken
            );

    private static Task _InsertUnknownLaneRowsAsync(
        NpgsqlConnection connection,
        MessageType messageType,
        string tableName,
        Guid[] ids
    )
    {
        var receivedColumns =
            messageType == MessageType.Subscribe
                ? """, "consumer_identity", "exception_info", "consumer_identity_hash" """
                : string.Empty;
        var receivedValues =
            messageType == MessageType.Subscribe
                ? ", 'unknown-lane-consumer', NULL, sha256(convert_to(id::text, 'UTF8'))"
                : string.Empty;

        return connection.ExecuteAsync(
            $"""
            INSERT INTO headless.{tableName}
                ("id", "version", "name", "content", "intent_type", "retries", "inline_attempts", "added", "expires_at", "next_retry_at", "status_name", "message_id"{receivedColumns})
            SELECT id, 'v1', 'unknown-lane-diagnostic', 'not-a-message-envelope', 77, 0, 0,
                   statement_timestamp(), NULL, statement_timestamp() - INTERVAL '1 minute', 'Failed', id::text{receivedValues}
            FROM unnest(@Ids::uuid[]) AS id;
            """,
            new { Ids = ids }
        );
    }

    private void _EnsureInitialized()
    {
        if (_tableNames is not null)
        {
            return;
        }

        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        services.Configure<PostgreSqlOptions>(x => x.ConnectionString = fixture.ConnectionString);
        services.Configure<MessagingOptions>(x =>
        {
            x.Version = "v1";
            x.RetryPolicy.MaxPersistedRetries = 4;
            x.FailedMessageRetention = TimeSpan.FromHours(1);
            x.UseStorageLock = true;
        });
        services.AddSingleton<IMessageSerializer, JsonUtf8Serializer>();
        services.AddSingleton(TimeProvider.System);

        var provider = services.BuildServiceProvider();
        var postgreSqlOptions = provider.GetRequiredService<IOptions<PostgreSqlOptions>>();
        var messagingOptions = provider.GetRequiredService<IOptions<MessagingOptions>>();

        _tableNames = TestStorageOptions.TableNames();

        _storage = new RelationalDataStorage(
            postgreSqlOptions.Value.ToStorage(),
            messagingOptions,
            TestStorageOptions.For(),
            _tableNames,
            provider.GetRequiredService<IMessageSerializer>(),
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            TimeProvider.System,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
    }
}
