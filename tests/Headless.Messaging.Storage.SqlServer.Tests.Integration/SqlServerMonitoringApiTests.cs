// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqlServerTestFixture>]
public sealed class SqlServerMonitoringApiTests(SqlServerTestFixture fixture) : TestBase
{
    private RelationalDataStorage _storage = null!;
    private FakeTimeProvider _timeProvider = null!;
    private IMonitoringApi _monitoringApi = null!;

    public override async ValueTask InitializeAsync()
    {
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        services.Configure<SqlServerMessagingOptions>(x =>
        {
            x.ConnectionString = fixture.ConnectionString;
        });
        services.Configure<MessagingOptions>(x =>
        {
            x.UseStorageLock = true;
        });
        services.AddTestMessagingSchema();
        services.AddSingleton<IMessageSerializer, JsonUtf8Serializer>();

        var provider = services.BuildServiceProvider();
        var tableNames = provider.GetRequiredService<IStorageTableNames>();
        await provider.ApplyMessagingSchemaAsync();

        // Other classes in this collection share the `headless` schema and not all reset on teardown,
        // so start each monitoring test from an empty table to keep the counts exact.
        await _TruncateTablesAsync();

        _storage = new RelationalDataStorage(
            provider.GetRequiredService<IOptions<SqlServerMessagingOptions>>().Value.ToStorage(),
            provider.GetRequiredService<IOptions<MessagingOptions>>(),
            TestStorageOptions.For(),
            tableNames,
            provider.GetRequiredService<IMessageSerializer>(),
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            _timeProvider,
            new NullNodeMembership(),
            NullLogger<RelationalDataStorage>.Instance
        );
        _monitoringApi = _storage.GetMonitoringApi();

        await base.InitializeAsync();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _TruncateTablesAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(2, 1, 1, 2)]
    public async Task should_return_statistics_with_counts_by_status(
        int publishedSucceeded,
        int publishedFailed,
        int receivedSucceeded,
        int receivedFailed
    )
    {
        for (var i = 0; i < publishedSucceeded; i++)
        {
            await _CreatePublishedMessageAsync(StatusName.Succeeded);
        }

        for (var i = 0; i < publishedFailed; i++)
        {
            await _CreatePublishedMessageAsync(StatusName.Failed);
        }

        for (var i = 0; i < receivedSucceeded; i++)
        {
            await _CreateReceivedMessageAsync(StatusName.Succeeded);
        }

        for (var i = 0; i < receivedFailed; i++)
        {
            await _CreateReceivedMessageAsync(StatusName.Failed);
        }

        var stats = await _monitoringApi.GetStatisticsAsync(AbortToken);

        stats.PublishedSucceeded.Should().Be(publishedSucceeded);
        stats.PublishedFailed.Should().Be(publishedFailed);
        stats.ReceivedSucceeded.Should().Be(receivedSucceeded);
        stats.ReceivedFailed.Should().Be(receivedFailed);
        stats.PublishedDelayed.Should().Be(0);
    }

    [Theory]
    [InlineData(MessageType.Publish, StatusName.Failed, 2, 1)]
    [InlineData(MessageType.Publish, StatusName.Succeeded, 1, 1)]
    [InlineData(MessageType.Subscribe, StatusName.Failed, 3, 0)]
    [InlineData(MessageType.Subscribe, StatusName.Succeeded, 1, 0)]
    public async Task should_return_status_counts(MessageType messageType, StatusName status, int matching, int other)
    {
        var opposite = status == StatusName.Failed ? StatusName.Succeeded : StatusName.Failed;
        for (var i = 0; i < matching; i++)
        {
            _ =
                messageType == MessageType.Publish
                    ? await _CreatePublishedMessageAsync(status)
                    : await _CreateReceivedMessageAsync(status);
        }

        for (var i = 0; i < other; i++)
        {
            _ =
                messageType == MessageType.Publish
                    ? await _CreatePublishedMessageAsync(opposite)
                    : await _CreateReceivedMessageAsync(opposite);
        }

        var count = (messageType, status) switch
        {
            (MessageType.Publish, StatusName.Failed) => await _monitoringApi.GetPublishedFailedCountAsync(AbortToken),
            (MessageType.Publish, StatusName.Succeeded) => await _monitoringApi.GetPublishedSucceededCountAsync(
                AbortToken
            ),
            (MessageType.Subscribe, StatusName.Failed) => await _monitoringApi.GetReceivedFailedCountAsync(AbortToken),
            (MessageType.Subscribe, StatusName.Succeeded) => await _monitoringApi.GetReceivedSucceededCountAsync(
                AbortToken
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };

        count.Should().Be(matching);
    }

    [Theory]
    [InlineData(MessageType.Publish)]
    [InlineData(MessageType.Subscribe)]
    public async Task should_get_message_by_id(MessageType messageType)
    {
        var stored =
            messageType == MessageType.Publish
                ? await _CreatePublishedMessageAsync(StatusName.Scheduled)
                : await _CreateReceivedMessageAsync(StatusName.Scheduled);

        var retrieved =
            messageType == MessageType.Publish
                ? await _monitoringApi.GetPublishedMessageAsync(stored.StorageId, AbortToken)
                : await _monitoringApi.GetReceivedMessageAsync(stored.StorageId, AbortToken);

        retrieved.Should().NotBeNull();
        retrieved!.StorageId.Should().Be(stored.StorageId);
    }

    [Fact]
    public async Task should_return_null_for_nonexistent_published_message()
    {
        (await _monitoringApi.GetPublishedMessageAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_read_message_details_when_a_caller_holds_a_serializable_transaction_scope(
        bool received,
        bool batch
    )
    {
        var stored = received
            ? await _CreateReceivedMessageAsync(StatusName.Scheduled)
            : await _CreatePublishedMessageAsync(StatusName.Scheduled);
        using var transaction = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.Serializable },
            TransactionScopeAsyncFlowOption.Enabled
        );

        if (batch)
        {
            var messages = received
                ? await _monitoringApi.GetReceivedMessagesAsync([stored.StorageId], AbortToken)
                : await _monitoringApi.GetPublishedMessagesAsync([stored.StorageId], AbortToken);
            messages.Should().ContainSingle().Which.StorageId.Should().Be(stored.StorageId);
        }
        else
        {
            var message = received
                ? await _monitoringApi.GetReceivedMessageAsync(stored.StorageId, AbortToken)
                : await _monitoringApi.GetPublishedMessageAsync(stored.StorageId, AbortToken);
            message.Should().NotBeNull();
            message!.StorageId.Should().Be(stored.StorageId);
        }

        transaction.Complete();
    }

    [Theory]
    [InlineData(MessageType.Publish)]
    [InlineData(MessageType.Subscribe)]
    public async Task should_get_messages_by_ids(MessageType messageType)
    {
        var first =
            messageType == MessageType.Publish
                ? await _CreatePublishedMessageAsync(StatusName.Succeeded)
                : await _CreateReceivedMessageAsync(StatusName.Failed);
        var second =
            messageType == MessageType.Publish
                ? await _CreatePublishedMessageAsync(StatusName.Succeeded)
                : await _CreateReceivedMessageAsync(StatusName.Succeeded);
        if (messageType == MessageType.Publish)
        {
            await _CreatePublishedMessageAsync(StatusName.Succeeded); // stored but not requested
        }

        var result =
            messageType == MessageType.Publish
                ? await _monitoringApi.GetPublishedMessagesAsync([first.StorageId, second.StorageId], AbortToken)
                : await _monitoringApi.GetReceivedMessagesAsync([first.StorageId, second.StorageId], AbortToken);

        result.Select(m => m.StorageId).Should().BeEquivalentTo([first.StorageId, second.StorageId]);
    }

    [Fact]
    public async Task should_return_only_existing_messages_when_some_ids_missing()
    {
        var existing = await _CreatePublishedMessageAsync(StatusName.Succeeded);

        var result = await _monitoringApi.GetPublishedMessagesAsync([existing.StorageId, Guid.NewGuid()], AbortToken);

        result.Should().ContainSingle().Which.StorageId.Should().Be(existing.StorageId);
    }

    [Fact]
    public async Task should_return_empty_when_ids_empty()
    {
        (await _monitoringApi.GetPublishedMessagesAsync([], AbortToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(3, 0)]
    public async Task should_paginate_published_messages(int currentPage, int expectedItems)
    {
        for (var i = 0; i < 5; i++)
        {
            await _CreatePublishedMessageAsync(StatusName.Succeeded);
        }

        var page = await _QueryMessagesAsync(
            MessageType.Publish,
            currentPage: currentPage,
            pageSize: 2,
            status: StatusName.Succeeded
        );

        page.Items.Should().HaveCount(expectedItems);
        page.TotalItems.Should().Be(5);
        page.Index.Should().Be(currentPage);
        page.Size.Should().Be(2);
    }

    [Fact]
    public async Task should_filter_messages_by_status()
    {
        await _CreatePublishedMessageAsync(StatusName.Succeeded);
        await _CreatePublishedMessageAsync(StatusName.Failed);
        await _CreatePublishedMessageAsync(StatusName.Failed);

        var result = await _QueryMessagesAsync(MessageType.Publish, status: StatusName.Failed);

        result.Items.Should().HaveCount(2);
        result.Items.Should().AllSatisfy(m => m.StatusName.Should().Be(StatusName.Failed));
    }

    [Fact]
    public async Task should_filter_messages_by_name()
    {
        await _CreatePublishedMessageAsync(StatusName.Succeeded, "orders.created");
        await _CreatePublishedMessageAsync(StatusName.Succeeded, "users.updated");

        var result = await _QueryMessagesAsync(MessageType.Publish, name: "orders.created");

        result.Items.Should().ContainSingle().Which.Name.Should().Be("orders.created");
    }

    [Theory]
    [InlineData("50%off")]
    [InlineData("user_id")]
    [InlineData("[draft]")]
    public async Task should_match_content_search_literally(string term)
    {
        // given — the decoy matches the term only when its wildcard characters are left unescaped
        var decoy = term.Replace('%', 'X').Replace('_', 'X').Replace("[draft]", "d", StringComparison.Ordinal);
        await _CreatePublishedMessageAsync(payload: new { Data = $"before {term} after" });
        await _CreatePublishedMessageAsync(payload: new { Data = $"before {decoy} after" });

        var result = await _QueryMessagesAsync(MessageType.Publish, content: term);

        result.Items.Should().ContainSingle().Which.Content.Should().Contain(term);
    }

    [Fact]
    public async Task should_project_delivery_metadata_without_failing_on_malformed_envelopes()
    {
        var explicitMessage = _CreateMessage();
        explicitMessage.Headers[Headers.RequestedDeliveryMode] = nameof(DeliveryMode.Direct);
        explicitMessage.Headers[Headers.ResolvedDeliveryMode] = nameof(DeliveryMode.Durable);

        var explicitPublished = await _storage.StoreMessageAsync(
            "delivery-metadata-explicit",
            explicitMessage,
            cancellationToken: AbortToken
        );
        var malformedPublished = await _storage.StoreMessageAsync(
            "delivery-metadata-malformed",
            _CreateMessage(),
            cancellationToken: AbortToken
        );
        var legacyReceived = await _storage.StoreReceivedMessageAsync(
            "delivery-metadata-legacy",
            "delivery-metadata-group",
            _CreateMessage(),
            AbortToken
        );

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.ExecuteAsync(
                "UPDATE headless.MessagingPublished SET Content = @Content WHERE Id = @Id",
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
    [InlineData(MessageType.Publish, "MessagingPublished")]
    [InlineData(MessageType.Subscribe, "MessagingReceived")]
    public async Task should_return_bounded_deterministic_unknown_lane_diagnostics_without_mutation(
        MessageType messageType,
        string tableName
    )
    {
        var oldestId = Guid.NewGuid();
        var recognizedId = Guid.NewGuid();
        var newestId = Guid.NewGuid();
        var now = _timeProvider.GetUtcNow();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertDiagnosticRowAsync(connection, tableName, oldestId, rawLane: 70, now.AddMinutes(-3));
        await _InsertDiagnosticRowAsync(connection, tableName, recognizedId, rawLane: 0, now.AddMinutes(-2));
        await _InsertDiagnosticRowAsync(connection, tableName, newestId, rawLane: 71, now.AddMinutes(-1));
        var snapshotSql =
            $"SELECT Id, IntentType, Name, StatusName, Content FROM headless.{tableName} ORDER BY Added, Id";
        var before = (
            await connection.QueryAsync<(Guid Id, short RawLane, string Name, string StatusName, string Content)>(
                snapshotSql
            )
        ).ToList();

        var firstPage = await _QueryUnknownLaneAsync(messageType, currentPage: 1, pageSize: 1);
        var secondPage = await _QueryUnknownLaneAsync(messageType, currentPage: 2, pageSize: 1);
        var cappedPage = await _QueryUnknownLaneAsync(messageType, currentPage: 0, pageSize: 500);

        firstPage.Items.Should().ContainSingle().Which.StorageId.Should().Be(oldestId);
        firstPage.Items[0].RawLane.Should().Be(70);
        firstPage.Items[0].MessageType.Should().Be(messageType);
        firstPage.TotalItems.Should().Be(2);
        secondPage.Items.Should().ContainSingle().Which.StorageId.Should().Be(newestId);
        cappedPage.Index.Should().Be(0);
        cappedPage.Size.Should().Be(200);
        cappedPage.Items.Select(message => message.StorageId).Should().Equal(oldestId, newestId);
        typeof(UnknownLaneMessageView).GetProperties().Select(property => property.Name).Should().NotContain("Content");

        var after = (
            await connection.QueryAsync<(Guid Id, short RawLane, string Name, string StatusName, string Content)>(
                snapshotSql
            )
        ).ToList();
        after.Should().BeEquivalentTo(before, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData(MessageType.Publish, "MessagingPublished")]
    [InlineData(MessageType.Subscribe, "MessagingReceived")]
    public async Task should_hide_malformed_unknown_lane_from_ordinary_monitoring_reads(
        MessageType messageType,
        string tableName
    )
    {
        var id = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertDiagnosticRowAsync(connection, tableName, id, rawLane: 70, added: _timeProvider.GetUtcNow());

        var single =
            messageType == MessageType.Publish
                ? await _monitoringApi.GetPublishedMessageAsync(id, AbortToken)
                : await _monitoringApi.GetReceivedMessageAsync(id, AbortToken);
        var multiple =
            messageType == MessageType.Publish
                ? await _monitoringApi.GetPublishedMessagesAsync([id], AbortToken)
                : await _monitoringApi.GetReceivedMessagesAsync([id], AbortToken);
        var count =
            messageType == MessageType.Publish
                ? await _monitoringApi.GetPublishedFailedCountAsync(AbortToken)
                : await _monitoringApi.GetReceivedFailedCountAsync(AbortToken);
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
    public async Task should_reject_unknown_message_type_for_unknown_lane_diagnostics()
    {
        Func<Task> act = async () => _ = await _QueryUnknownLaneAsync((MessageType)42);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(MessageType.Publish, StatusName.Failed)]
    [InlineData(MessageType.Subscribe, StatusName.Succeeded)]
    public async Task should_return_hourly_jobs_timeline(MessageType messageType, StatusName status)
    {
        _ =
            messageType == MessageType.Publish
                ? await _CreatePublishedMessageAsync(status)
                : await _CreateReceivedMessageAsync(status);

        var timeline =
            status == StatusName.Failed
                ? await _monitoringApi.GetHourlyFailedJobsAsync(messageType, AbortToken)
                : await _monitoringApi.GetHourlySucceededJobsAsync(messageType, AbortToken);

        timeline.Should().HaveCount(24);
    }

    /// <summary>
    /// Without read committed snapshot a list query locks the index row it found while it looks up the full row, so a
    /// writer that takes the same two locks in the other order deadlocks with it.
    /// </summary>
    [Fact]
    public async Task should_list_messages_when_the_read_is_chosen_as_deadlock_victim()
    {
        // given: one failed row among enough others that the list seeks (StatusName, Added) and then looks the row up
        var failed = await _CreateReceivedMessageAsync(StatusName.Failed);
        await using var writer = new SqlConnection(fixture.ConnectionString);
        await writer.OpenAsync(AbortToken);
        await writer.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO headless.MessagingReceived
                    (Id, Version, Name, Content, IntentType, Retries, Added, StatusName, MessageId, ConsumerIdentity, ConsumerIdentityHash)
                SELECT TOP (500) NEWID(), 'v1', 'filler', REPLICATE('x', 2000), 0, 0, SYSUTCDATETIME(), 'Succeeded',
                    CONVERT(nvarchar(50), NEWID()), 'filler', HASHBYTES('SHA2_256', CONVERT(varchar(50), NEWID()))
                FROM sys.all_objects;
                UPDATE STATISTICS headless.MessagingReceived WITH FULLSCAN;
                SET DEADLOCK_PRIORITY HIGH;
                """,
                cancellationToken: AbortToken
            )
        );
        var deadlocksBefore = await _ReadDeadlockCountAsync();
        var writerSession = await writer.ExecuteScalarAsync<int>("SELECT CAST(@@SPID AS int);");
        await using var transaction = await writer.BeginTransactionAsync(AbortToken);

        // when: the writer holds the row itself, the list waits for it holding the index row, and the writer then
        // moves that index row. The first update has to change the value, because SQL Server may let a read pass the lock
        // of an update that changes nothing, and no index holds this column, so only the row is locked
        await updateRowAsync("Content = CONCAT(Content, ' ')");
        var listing = _QueryMessagesAsync(MessageType.Subscribe, status: StatusName.Failed).AsTask();
        await Eventually.UntilAsync(
            async token =>
            {
                await using var observer = new SqlConnection(fixture.ConnectionString);
                return await observer.ExecuteScalarAsync<int>(
                        new CommandDefinition(
                            "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @Session AND wait_type LIKE 'LCK_M_%';",
                            new { Session = writerSession },
                            cancellationToken: token
                        )
                    ) > 0;
            },
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: AbortToken
        );
        await updateRowAsync("Added = DATEADD(second, 1, Added)");
        await transaction.CommitAsync(AbortToken);

        // then: the server ended the list as the victim, and the list read the row again
        var page = await listing;
        (await _ReadDeadlockCountAsync()).Should().BeGreaterThan(deadlocksBefore, "the locks must form a real cycle");
        page.TotalItems.Should().Be(1);
        page.Items.Should().ContainSingle().Which.StorageId.Should().Be(failed.StorageId);

        async Task updateRowAsync(string set) =>
            await writer.ExecuteAsync(
                new CommandDefinition(
                    $"UPDATE headless.MessagingReceived SET {set} WHERE Id = @Id;",
                    new { Id = failed.StorageId },
                    transaction,
                    cancellationToken: AbortToken
                )
            );
    }

    private async Task<long> _ReadDeadlockCountAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT cntr_value FROM sys.dm_os_performance_counters
                WHERE object_name LIKE '%:Locks%' AND counter_name = 'Number of Deadlocks/sec' AND instance_name = '_Total';
                """,
                cancellationToken: AbortToken
            )
        );
    }

    private async Task _TruncateTablesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "TRUNCATE TABLE headless.MessagingPublished; TRUNCATE TABLE headless.MessagingReceived;",
                cancellationToken: AbortToken
            )
        );
    }

    private static Message _CreateMessage(object? payload = null) =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            },
            payload
        );

    private async Task<MediumMessage> _CreatePublishedMessageAsync(
        StatusName status = StatusName.Succeeded,
        string name = "test.name",
        object? payload = null
    )
    {
        var stored = await _storage.StoreMessageAsync(name, _CreateMessage(payload), null, AbortToken);
        stored.ExpiresAt = _timeProvider.GetUtcNow().AddHours(1);
        await _storage.ChangePublishStateAsync(stored, status, cancellationToken: AbortToken);
        return stored;
    }

    private async Task<MediumMessage> _CreateReceivedMessageAsync(StatusName status)
    {
        var stored = await _storage.StoreReceivedMessageAsync("test.name", "test.group", _CreateMessage(), AbortToken);
        stored.ExpiresAt = _timeProvider.GetUtcNow().AddHours(1);
        await _storage.ChangeReceiveStateAsync(stored, status, cancellationToken: AbortToken);
        return stored;
    }

    private ValueTask<IndexPage<MessageView>> _QueryMessagesAsync(
        MessageType messageType,
        int currentPage = 0,
        int pageSize = 10,
        StatusName? status = null,
        string? name = null,
        string? content = null
    ) =>
        _monitoringApi.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = messageType,
                CurrentPage = currentPage,
                PageSize = pageSize,
                StatusName = status,
                Name = name,
                Content = content,
            },
            AbortToken
        );

    private ValueTask<IndexPage<UnknownLaneMessageView>> _QueryUnknownLaneAsync(
        MessageType messageType,
        int currentPage = 1,
        int pageSize = 10
    ) =>
        _monitoringApi.GetUnknownLaneMessagesAsync(
            new UnknownLaneMessageQuery
            {
                MessageType = messageType,
                CurrentPage = currentPage,
                PageSize = pageSize,
            },
            AbortToken
        );

    private static Task _InsertDiagnosticRowAsync(
        SqlConnection connection,
        string tableName,
        Guid id,
        short rawLane,
        DateTimeOffset added
    )
    {
        var receivedColumns = string.Equals(tableName, "MessagingReceived", StringComparison.Ordinal)
            ? ", ConsumerIdentity, ExceptionInfo, ConsumerIdentityHash"
            : string.Empty;
        var receivedValues = string.Equals(tableName, "MessagingReceived", StringComparison.Ordinal)
            ? ", 'diagnostic-consumer', NULL, @ConsumerIdentityHash"
            : string.Empty;
        return connection.ExecuteAsync(
            $"""
            INSERT INTO headless.{tableName}
                (Id, Version, Name, Content, IntentType, Retries, Added, ExpiresAt, NextRetryAt, StatusName, MessageId{receivedColumns})
            VALUES
                (@Id, 'v1', @Name, @Content, @IntentType, 0, @Added, NULL, @NextRetryAt, 'Failed', @MessageId{receivedValues});
            """,
            new
            {
                Id = id,
                Name = $"diagnostic-{rawLane}",
                Content = $"opaque-{rawLane}",
                IntentType = rawLane,
                Added = added,
                NextRetryAt = added,
                MessageId = $"diagnostic-{id:N}",
                ConsumerIdentityHash = RelationalDataStorage.CreateConsumerIdentityHash(
                    $"diagnostic-{id:N}",
                    rawLane,
                    "diagnostic-consumer"
                ),
            }
        );
    }
}
