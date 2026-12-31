// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tests.Capabilities;

namespace Tests;

/// <summary>
/// Integration tests for SQL Server data storage using real SQL Server container.
/// Inherits from <see cref="DataStorageTestsBase"/> to run standard storage tests. Left unsealed so the EF Core leaf
/// runs every one of them against storage configured from a context.
/// </summary>
// The non-generic attribute, here and on the EF Core leaf: xUnit lets a derived class replace an inherited collection
// attribute only when both are the same attribute type, and two closed generic ones count as two collections.
[Collection(typeof(SqlServerStorageCollection))]
public partial class SqlServerStorageTests(SqlServerTestFixture fixture) : DataStorageTestsBase
{
    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public override Task should_expire_terminal_poison_inbox_and_allow_readmission(MessageLane lane) =>
        base.should_expire_terminal_poison_inbox_and_allow_readmission(lane);

    protected override Task PreparePoisonInboxRecoveryAsync(Guid storageId, CancellationToken cancellationToken) =>
        _ExecuteAsync(
            "UPDATE headless.MessagingReceived SET Content=N'not-json',NextRetryAt=DATEADD(minute,-1,SYSUTCDATETIME()),LeaseExpiresAt=DATEADD(minute,-1,SYSUTCDATETIME()) WHERE Id=@Id;",
            new { Id = storageId },
            cancellationToken
        );

    protected override Task<PersistedInboxPoisonState> ReadInboxPoisonStateAsync(
        Guid storageId,
        CancellationToken cancellationToken
    ) =>
        _QuerySingleAsync<PersistedInboxPoisonState>(
            "SELECT CONVERT(datetimeoffset(7),SYSUTCDATETIME()) AS DatabaseNow,StatusName,TerminalAt,EffectiveExpiresAt,AttemptId,NextRetryAt,LeaseState,Content FROM headless.MessagingReceived WHERE Id=@Id;",
            new { Id = storageId },
            cancellationToken
        );

    protected override Task ExpirePoisonInboxAsync(Guid storageId, CancellationToken cancellationToken) =>
        _ExecuteAsync(
            "UPDATE headless.MessagingReceived SET EffectiveExpiresAt=DATEADD(minute,-1,SYSUTCDATETIME()) WHERE Id=@Id;",
            new { Id = storageId },
            cancellationToken
        );

    private IStorageTableNames? _tableNames;
    private IDataStorage? _storage;
    private IMessageSerializer? _serializer;
    private IOptions<SqlServerMessagingOptions>? _sqlServerOptions;
    private IOptions<MessagingOptions>? _messagingOptions;

    /// <inheritdoc />
    protected override DataStorageCapabilities Capabilities =>
        new()
        {
            SupportsExpiration = true,
            SupportsConcurrentOperations = true,
            SupportsDelayedScheduling = true,
            SupportsMonitoringApi = true,
        };

    /// <inheritdoc />
    protected override IDataStorage GetStorage()
    {
        _EnsureInitialized();
        return _storage!;
    }

    /// <inheritdoc />
    protected override async Task<System.Data.Common.DbConnection?> OpenDatabaseConnectionAsync(
        CancellationToken cancellationToken
    )
    {
        var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    /// <inheritdoc />
    protected override IStorageTableNames GetTableNames()
    {
        _EnsureInitialized();
        return _tableNames!;
    }

    /// <inheritdoc />
    protected override Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        return TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    protected override IMessageSerializer GetSerializer()
    {
        _EnsureInitialized();
        return _serializer!;
    }

    /// <inheritdoc />
    protected override IDataStorage CreateStorageWithTimeProvider(TimeProvider timeProvider)
    {
        _EnsureInitialized();
        return _CreateStorage(timeProvider);
    }

    /// <inheritdoc />
    protected override bool TrySetDispatchTimeout(TimeSpan dispatchTimeout)
    {
        _EnsureInitialized();
        _messagingOptions!.Value.RetryPolicy.DispatchTimeout = dispatchTimeout;
        return true;
    }

    /// <inheritdoc />
    protected override async Task<DateTime?> GetDatabaseUtcNowAsync(CancellationToken cancellationToken) =>
        await _ExecuteScalarAsync<DateTime>("SELECT SYSUTCDATETIME()", cancellationToken: cancellationToken);

    /// <inheritdoc />
    protected override async Task<PersistedLeaseIdentity?> GetPersistedLeaseIdentityAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    ) =>
        await _QuerySingleAsync<PersistedLeaseIdentity>(
            $"SELECT LeaseGeneration, LeaseState, LeaseExpiresAt, LeaseHolder FROM headless.{(published ? "MessagingPublished" : "MessagingReceived")} WHERE Id = @Id",
            new { Id = storageId },
            cancellationToken
        );

    /// <inheritdoc />
    protected override async Task<Guid?> SeedUnsupportedLaneRetryRowAsync(
        IDataStorage storage,
        bool published,
        short rawLane,
        DateTimeOffset nextRetryAt,
        CancellationToken cancellationToken,
        string? correlationId = null
    )
    {
        _EnsureInitialized();
        var id = Guid.NewGuid();
        var content = _serializer!.Serialize(CreateMessage($"unsupported-lane-{id:N}"));
        var tableName = published ? "MessagingPublished" : "MessagingReceived";
        var receivedColumns = published ? string.Empty : ", ConsumerIdentity, ExceptionInfo, ConsumerIdentityHash";
        var receivedValues = published ? string.Empty : ", 'unsupported-lane-consumer', NULL, @ConsumerIdentityHash";
        var sql = $"""
            INSERT INTO headless.{tableName}
                (Id, Version, Name, Content, IntentType, Retries, Added, ExpiresAt, NextRetryAt, LeaseGeneration, LeaseState, LeaseExpiresAt, LeaseHolder, StatusName, MessageId, CorrelationId{receivedColumns})
            VALUES
                (@Id, 'v1', 'unsupported-lane', @Content, @IntentType, 0, @Added, NULL, @NextRetryAt, 1, 1, @LeaseExpiresAt, 'stale-unsupported-lane-owner', 'Failed', @MessageId, @CorrelationId{receivedValues});
            """;

        await _ExecuteAsync(
            sql,
            new
            {
                Id = id,
                Content = content,
                IntentType = rawLane,
                Added = TimeProvider.GetUtcNow(),
                NextRetryAt = nextRetryAt,
                LeaseExpiresAt = nextRetryAt,
                MessageId = $"unsupported-lane-{id:N}",
                CorrelationId = correlationId,
                ConsumerIdentityHash = RelationalDataStorage.CreateConsumerIdentityHash(
                    $"unsupported-lane-{id:N}",
                    rawLane,
                    "unsupported-lane-consumer"
                ),
            },
            cancellationToken
        );

        return id;
    }

    /// <inheritdoc />
    protected override async Task<PersistedPoisonRetryState?> GetPersistedPoisonRetryStateAsync(
        IDataStorage storage,
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        var tableName = published ? "MessagingPublished" : "MessagingReceived";
        var exceptionInfo = published ? "CAST(NULL AS nvarchar(max))" : "ExceptionInfo";
        var sql = $"""
            SELECT IntentType AS RawLane, StatusName, ExpiresAt, NextRetryAt, LeaseGeneration, LeaseState, LeaseExpiresAt, LeaseHolder,
                   {exceptionInfo} AS ExceptionInfo
            FROM headless.{tableName}
            WHERE Id=@Id;
            """;

        return await _QuerySingleAsync<PersistedPoisonRetryState>(sql, new { Id = storageId }, cancellationToken);
    }

    private RelationalDataStorage _CreateStorage(
        TimeProvider timeProvider,
        SqlServerMessagingOptions? storageOptions = null,
        IOptions<MessagingOptions>? messagingOptions = null
    )
    {
        return new RelationalDataStorage(
            (storageOptions ?? _sqlServerOptions!.Value).ToStorage(),
            messagingOptions ?? _messagingOptions!,
            TestStorageOptions.For(),
            _tableNames!,
            _serializer!,
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            timeProvider,
            NodeMembership,
            NullLogger<RelationalDataStorage>.Instance
        );
    }

    /// <inheritdoc />
    protected override int? DatabaseHostPort => fixture.HostPort;

    /// <inheritdoc />
    protected override IDataStorage CreateStorageThrough(string host, int port)
    {
        _EnsureInitialized();
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            DataSource = $"{host},{port}",
            // A cut route can leave a connection attempt unanswered; fail it well inside the test's own timeout.
            ConnectTimeout = 5,
            CommandTimeout = 5,
        }.ConnectionString;

        return _CreateStorage(
            TimeProvider.System,
            new SqlServerMessagingOptions { ConnectionString = connectionString }
        );
    }

    /// <summary>
    /// Resolves the connection settings the storage under test is built on. The EF Core leaf reads them from a context
    /// registration instead.
    /// </summary>
    protected virtual IOptions<SqlServerMessagingOptions> ResolveStorageOptions() =>
        Options.Create(new SqlServerMessagingOptions { ConnectionString = fixture.ConnectionString });

    /// <summary>Gets the database the suite runs against.</summary>
    protected SqlServerTestFixture Fixture => fixture;

    /// <inheritdoc />
    protected override IDataStorage CreateStorageWithRetryBatchSize(int retryBatchSize) =>
        _CreateStorage(new MessagingOptions { RetryBatchSize = retryBatchSize });

    /// <inheritdoc />
    protected override Task<int> CountReceivedMessagesByIdentityAsync(
        string messageId,
        string consumerIdentity,
        CancellationToken cancellationToken
    ) =>
        _ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM headless.MessagingReceived WHERE [MessageId] = @MessageId AND [ConsumerIdentity] = @ConsumerIdentity",
            new { MessageId = messageId, ConsumerIdentity = consumerIdentity },
            cancellationToken
        );

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        _EnsureInitialized();
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: AbortToken);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        // Clean up tables after tests
        await _ExecuteAsync(
            "TRUNCATE TABLE headless.MessagingPublished; TRUNCATE TABLE headless.MessagingReceived;",
            cancellationToken: AbortToken
        );

        await base.DisposeAsyncCore();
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
        services.Configure<MessagingOptions>(x =>
        {
            x.RetryPolicy.MaxPersistedRetries = 4;
            x.FailedMessageRetention = TimeSpan.FromHours(1);
            x.UseStorageLock = true;
        });
        services.AddSingleton<IMessageSerializer, JsonUtf8Serializer>();
        services.AddSingleton(TimeProvider.System);

        var provider = services.BuildServiceProvider();

        _sqlServerOptions = ResolveStorageOptions();
        _messagingOptions = provider.GetRequiredService<IOptions<MessagingOptions>>();
        _serializer = provider.GetRequiredService<IMessageSerializer>();

        _tableNames = TestStorageOptions.TableNames();

        _storage = _CreateStorage(TimeProvider.System);
    }

    #region Data Storage Tests

    [Fact]
    public async Task should_record_messaging_steps_and_create_final_inbox_key_index()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var (indexCount, constraintCount, receiptColumnCount) = await connection.QuerySingleAsync<(
            long IndexCount,
            long ConstraintCount,
            long ReceiptColumnCount
        )>(
            """
            SELECT (
                SELECT COUNT_BIG(*) FROM sys.indexes
                WHERE object_id=OBJECT_ID(N'headless.MessagingReceived') AND name IN (N'UX_MessagingReceived_InboxRootKey',N'UX_MessagingReceived_InboxLifecycleGeneration')
            ) AS IndexCount, (
                SELECT COUNT_BIG(*) FROM sys.check_constraints WHERE name IN (N'CK_MessagingReceived_InboxIdentity',N'CK_MessagingReceived_InboxLifecycle')
                  AND parent_object_id=OBJECT_ID(N'headless.MessagingReceived')
            ) AS ConstraintCount, (
                SELECT COUNT_BIG(*) FROM sys.columns
                WHERE object_id=OBJECT_ID(N'headless.MessagingInboxOperationReceipts')
                  AND name IN(N'ExpectedStatus',N'Outcome',N'ChildIncarnationId',N'TargetKind',N'ExpectedDueAt',N'MessageName',N'MessageId',N'Lane',N'OutboxName')
            ) AS ReceiptColumnCount;
            """
        );
        // The schema runner's history replaces the hand-rolled readiness marker: every Messaging step is recorded.
        var steps = await connection.QueryAsync<string>(
            "SELECT StepVersion FROM headless.headless_schema_history WHERE Feature=N'Messaging' ORDER BY StepVersion;"
        );

        indexCount.Should().Be(2);
        constraintCount.Should().Be(2);
        receiptColumnCount.Should().Be(9);
        steps.Should().Equal("1", "2", "3", "4", "5", "6", "7", "8");
    }

    [Fact]
    public async Task should_preserve_cleanup_receipt_and_audit_after_inbox_row_deletion()
    {
        var storage = _storage!;
        var admitted = await storage.AdmitReceivedMessageAsync(
            "orders.created",
            "orders.cleanup",
            "v1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage($"cleanup-{Guid.NewGuid():N}", "orders.created"),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken: AbortToken
        );
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            """
            UPDATE headless.MessagingReceived SET StatusName=N'Failed',NextRetryAt=NULL,TerminalAt=DATEADD(day,-2,SYSDATETIMEOFFSET()),EffectiveExpiresAt=DATEADD(day,-1,SYSDATETIMEOFFSET())
            WHERE Id=@Id;
            """,
            new { Id = admitted.Message.StorageId }
        );

        (
            await storage.DeleteExpiresAsync(
                _tableNames!.GetReceivedTableName(),
                await GetDatabaseUtcNowOrSkipAsync(),
                cancellationToken: AbortToken
            )
        )
            .Should()
            .Be(1);
        var persisted = await connection.QuerySingleAsync<(long Rows, long Receipts, long Audits)>(
            """
            SELECT
              (SELECT COUNT_BIG(*) FROM headless.MessagingReceived WHERE Id=@Id) AS Rows,
              (SELECT COUNT_BIG(*) FROM headless.MessagingInboxOperationReceipts WHERE StorageId=@Id AND OperationType=N'Cleanup') AS Receipts,
              (SELECT COUNT_BIG(*) FROM headless.MessagingInboxAudit a JOIN headless.MessagingInboxOperationReceipts r ON r.OperationId=a.OperationId WHERE r.StorageId=@Id AND a.OperationType=N'Cleanup') AS Audits;
            """,
            new { Id = admitted.Message.StorageId }
        );
        persisted.Should().Be((0, 1, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_persist_scheduled_message_only_when_transaction_commits(bool commit)
    {
        var storage = GetStorage();
        var publishAt = (await GetDatabaseUtcNowOrSkipAsync()).AddMinutes(30);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        var stored = await storage.StoreScheduledMessageAsync(
            commit ? "scheduled-transaction-commit" : "scheduled-transaction-rollback",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            publishAt,
            transaction,
            AbortToken
        );

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        var retrieved = await storage.GetMonitoringApi().GetPublishedMessageAsync(stored.StorageId, AbortToken);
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
    public async Task should_preserve_sub_second_retry_lease_precision()
    {
        _EnsureInitialized();
        _messagingOptions!.Value.RetryPolicy.DispatchTimeout = TimeSpan.FromMilliseconds(500);
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "sub-second-retry-lease",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        var beforeClaim = await GetDatabaseUtcNowOrSkipAsync();
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(m => m.StorageId == storedMessage.StorageId)
            .Subject;

        claimed.Lease.ExpiresAt.Should().BeAfter(beforeClaim.AddMilliseconds(100));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public override Task should_stamp_fresh_dispatch_lease_from_database_clock(bool published, bool reserveAttempt)
    {
        return base.should_stamp_fresh_dispatch_lease_from_database_clock(published, reserveAttempt);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public override Task should_stamp_reserved_and_renewed_leases_from_the_database_clock(bool published, bool renew)
    {
        return base.should_stamp_reserved_and_renewed_leases_from_the_database_clock(published, renew);
    }

    #endregion

    #region SQL Server-Specific Tests

    [Fact]
    public async Task should_create_database_schema()
    {
        var result = await _QueryFirstOrDefaultAsync<string>(
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'headless'",
            cancellationToken: AbortToken
        );
        result.Should().Be("headless");
    }

    [Fact]
    public async Task transactional_inbox_completion_should_disappear_when_provider_transaction_rolls_back()
    {
        var storage = GetStorage();
        var origin = CreateMessage($"transactional-rollback-{Guid.NewGuid():N}", "orders.created");
        var admission = await storage.AdmitReceivedMessageAsync(
            "orders.created",
            "orders.consumer",
            "v1",
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = origin,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            generation: 0,
            cancellationToken: AbortToken
        );
        var message = admission.Message;
        var originalInlineAttempts = message.InlineAttempts++;
        NodeMembership.SetIdentity("sqlserver-transactional-inbox");
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                message,
                TimeSpan.FromMinutes(1),
                originalInlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        const string succeededSql =
            "SELECT CAST(CASE WHEN StatusName='Succeeded' THEN 1 ELSE 0 END AS bit) FROM headless.MessagingReceived WHERE Id=@Id";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        (await ((ITransactionalInboxStorage)storage).CompleteReceivedInboxAsync(message, transaction, AbortToken))
            .Should()
            .BeTrue();
        var succeededInside = await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(
                succeededSql,
                new { Id = message.StorageId },
                transaction,
                cancellationToken: AbortToken
            )
        );
        succeededInside.Should().BeTrue();

        await transaction.RollbackAsync(AbortToken);

        var succeededOutside = await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(succeededSql, new { Id = message.StorageId }, cancellationToken: AbortToken)
        );
        succeededOutside.Should().BeFalse();
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public async Task should_create_tables(string tableName)
    {
        var result = await _QueryFirstOrDefaultAsync<string>(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'headless' AND TABLE_NAME = @TableName",
            new { TableName = tableName },
            AbortToken
        );
        result.Should().Be(tableName);
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public async Task should_create_lease_holder_column_with_the_default_width(string tableName)
    {
        var (dataType, maxLength) = await _QuerySingleAsync<(string DataType, int? MaxLength)>(
            """
            SELECT DATA_TYPE AS DataType, CHARACTER_MAXIMUM_LENGTH AS MaxLength
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = 'headless' AND TABLE_NAME = @TableName AND COLUMN_NAME = 'LeaseHolder'
            """,
            new { TableName = tableName },
            AbortToken
        );

        dataType.Should().Be("nvarchar");
        maxLength.Should().Be(DataStorageConstants.LeaseHolderMaxLength);
    }

    [Fact]
    public void should_return_sqlserver_monitoring_api()
    {
        GetStorage().GetMonitoringApi().Should().BeOfType<RelationalMonitoringApi>();
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public async Task should_skip_unknown_lane_without_starving_concurrent_lane_claims(string tableName)
    {
        var busStorage = _CreateStorage(new MessagingOptions { RetryBatchSize = 1 });
        var queueStorage = _CreateStorage(new MessagingOptions { RetryBatchSize = 1 });
        var serializer = GetSerializer();
        var now = TimeProvider.GetUtcNow();
        var published = tableName is "MessagingPublished";
        var unknownId = (
            await SeedUnsupportedLaneRetryRowAsync(
                busStorage,
                published,
                rawLane: 77,
                nextRetryAt: now.AddMinutes(-5),
                AbortToken
            )
        )!.Value;
        var betweenUnknownId = (
            await SeedUnsupportedLaneRetryRowAsync(
                busStorage,
                published,
                rawLane: 78,
                nextRetryAt: now.AddMinutes(-3).AddSeconds(-30),
                AbortToken
            )
        )!.Value;
        var busId = Guid.NewGuid();
        var queueId = Guid.NewGuid();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                tableName,
                busId,
                serializer.Serialize(CreateMessage("healthy-bus-retry")),
                nextRetryAt: now.AddMinutes(-4),
                rawLane: 0
            );
            await _InsertRetryRowAsync(
                connection,
                tableName,
                queueId,
                serializer.Serialize(CreateMessage("healthy-queue-retry")),
                nextRetryAt: now.AddMinutes(-3),
                rawLane: 1
            );
        }

        var unknownBefore = await GetPersistedPoisonRetryStateAsync(busStorage, published, unknownId, AbortToken);
        var betweenUnknownBefore = await GetPersistedPoisonRetryStateAsync(
            busStorage,
            published,
            betweenUnknownId,
            AbortToken
        );

        var claims = await Task.WhenAll(
            _ClaimRetryAsync(busStorage, published, MessageLane.Bus),
            _ClaimRetryAsync(queueStorage, published, MessageLane.Queue)
        );

        claims[0].Select(message => message.StorageId).Should().Equal(busId);
        claims[1].Select(message => message.StorageId).Should().Equal(queueId);
        (await GetPersistedPoisonRetryStateAsync(busStorage, published, unknownId, AbortToken))
            .Should()
            .Be(unknownBefore, "automatic pickup must not mutate unknown lanes");
        (await GetPersistedPoisonRetryStateAsync(busStorage, published, betweenUnknownId, AbortToken))
            .Should()
            .Be(betweenUnknownBefore, "unknown lanes between valid rows must not consume claim capacity or be mutated");

        await _ExecuteAsync(
            $"UPDATE headless.{tableName} SET IntentType = 1, LeaseState = 3, LeaseExpiresAt = NULL WHERE Id = @Id",
            new { Id = unknownId },
            AbortToken
        );

        var repaired = await _ClaimRetryAsync(queueStorage, published, MessageLane.Queue);
        repaired.Select(message => message.StorageId).Should().Equal(unknownId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_reclaim_dead_owner_lease_on_unknown_lane_rows(bool published)
    {
        const string deadOwner = "stale-unsupported-lane-owner";
        var storage = GetStorage();
        var id = (
            await SeedUnsupportedLaneRetryRowAsync(
                storage,
                published,
                rawLane: 77,
                nextRetryAt: TimeProvider.GetUtcNow().AddMinutes(5),
                AbortToken
            )
        )!.Value;
        var before = await GetPersistedPoisonRetryStateAsync(storage, published, id, AbortToken);

        var reclaimed = published
            ? await storage.ReclaimDeadPublishedOwnersAsync([deadOwner], AbortToken)
            : await storage.ReclaimDeadReceivedOwnersAsync([deadOwner], AbortToken);

        reclaimed.Should().Be(0);
        (await GetPersistedPoisonRetryStateAsync(storage, published, id, AbortToken))
            .Should()
            .Be(before, "automatic reclaim must not mutate unknown lanes");
    }

    [Fact]
    public async Task should_preserve_unknown_lanes_during_expiry_and_delayed_maintenance()
    {
        var storage = _CreateStorage(new MessagingOptions { SchedulerBatchSize = 2 });
        var serializer = GetSerializer();
        var now = TimeProvider.GetUtcNow();
        var unknownExpiredId = Guid.NewGuid();
        var unknownDelayedId = Guid.NewGuid();
        var unknownQueuedId = Guid.NewGuid();
        var validDelayedId = Guid.NewGuid();
        var validQueuedId = Guid.NewGuid();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                unknownExpiredId,
                serializer.Serialize(CreateMessage("unknown-expired")),
                nextRetryAt: null,
                statusName: StatusName.Failed,
                expiresAt: now.AddHours(-2),
                rawLane: 70
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                unknownDelayedId,
                serializer.Serialize(CreateMessage("unknown-delayed")),
                nextRetryAt: null,
                statusName: StatusName.Delayed,
                expiresAt: now.AddMinutes(-30),
                rawLane: 71
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                unknownQueuedId,
                serializer.Serialize(CreateMessage("unknown-queued")),
                nextRetryAt: null,
                statusName: StatusName.Queued,
                expiresAt: now.AddMinutes(-20),
                rawLane: 72
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                validDelayedId,
                serializer.Serialize(CreateMessage("valid-delayed")),
                nextRetryAt: null,
                statusName: StatusName.Delayed,
                expiresAt: now.AddMinutes(-10),
                rawLane: 0
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                validQueuedId,
                serializer.Serialize(CreateMessage("valid-queued")),
                nextRetryAt: null,
                statusName: StatusName.Queued,
                expiresAt: now.AddMinutes(-5),
                rawLane: 1
            );
        }

        List<MediumMessage> scheduled = [];
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduled.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );
        var claimed = await storage.ClaimDelayedMessagesAsync(AbortToken);
        var deleted = await storage.DeleteExpiresAsync(
            "headless.MessagingPublished",
            now.AddHours(-1),
            batchCount: 10,
            AbortToken
        );

        scheduled.Select(message => message.StorageId).Should().BeEquivalentTo([validDelayedId, validQueuedId]);
        claimed.Select(message => message.StorageId).Should().BeEquivalentTo([validDelayedId, validQueuedId]);
        deleted.Should().Be(0);

        Guid[] unknownIds = [unknownExpiredId, unknownDelayedId, unknownQueuedId];
        await using var assertConnection = new SqlConnection(fixture.ConnectionString);
        var unknownRows = (
            await assertConnection.QueryAsync<(Guid Id, short IntentType, string StatusName, short LeaseState)>(
                """
                SELECT Id, IntentType, StatusName, LeaseState
                FROM headless.MessagingPublished
                WHERE Id IN @Ids
                ORDER BY Id;
                """,
                new { Ids = unknownIds }
            )
        ).ToList();
        unknownRows.Should().HaveCount(3);
        unknownRows.Should().AllSatisfy(row => row.LeaseState.Should().NotBe((short)RowLeaseState.Active));
        unknownRows.Single(row => row.Id == unknownExpiredId).IntentType.Should().Be(70);
        unknownRows.Single(row => row.Id == unknownDelayedId).StatusName.Should().Be(nameof(StatusName.Delayed));
        unknownRows.Single(row => row.Id == unknownQueuedId).StatusName.Should().Be(nameof(StatusName.Queued));
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public async Task should_terminalize_poison_retry_row_when_content_cannot_deserialize(string tableName)
    {
        var storage = GetStorage();
        var id = Guid.NewGuid();
        var now = TimeProvider.GetUtcNow();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                tableName,
                id,
                content: "not-json",
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
        }

        var picked = await _ClaimRetryAsync(storage, tableName is "MessagingPublished", MessageLane.Bus);
        picked.Should().NotContain(message => message.StorageId == id);

        var exceptionColumn = tableName is "MessagingReceived" ? "ExceptionInfo" : "CAST(NULL AS nvarchar(max))";
        var row = await _QuerySingleAsync<(
            string StatusName,
            DateTimeOffset? NextRetryAt,
            short LeaseState,
            string? ExceptionInfo
        )>(
            $"SELECT StatusName, NextRetryAt, LeaseState, {exceptionColumn} AS ExceptionInfo FROM headless.{tableName} WHERE Id = @Id",
            new { Id = id },
            AbortToken
        );

        row.StatusName.Should().Be(nameof(StatusName.Failed));
        row.NextRetryAt.Should().BeNull();
        row.LeaseState.Should().NotBe((short)RowLeaseState.Active);

        if (tableName is "MessagingReceived")
        {
            row.ExceptionInfo.Should().Contain("JsonException");
        }
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public async Task should_return_healthy_retry_row_when_same_claim_batch_contains_poison(string tableName)
    {
        var storage = GetStorage();
        var serializer = GetSerializer();
        var poisonId = Guid.NewGuid();
        var healthyId = Guid.NewGuid();
        // A day back, so the rows sort ahead of every due row the rest of the suite leaves in the shared table and
        // fall inside one claim batch.
        var now = TimeProvider.GetUtcNow().AddDays(-1);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                tableName,
                poisonId,
                content: "not-json",
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
            await _InsertRetryRowAsync(
                connection,
                tableName,
                healthyId,
                serializer.Serialize(CreateMessage("healthy-retry")),
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
        }

        var picked = await _ClaimRetryAsync(storage, tableName is "MessagingPublished", MessageLane.Bus);
        picked.Select(message => message.StorageId).Should().Contain(healthyId).And.NotContain(poisonId);

        var poisonNextRetryAt = await _ExecuteScalarAsync<DateTimeOffset?>(
            $"SELECT NextRetryAt FROM headless.{tableName} WHERE Id = @Id",
            new { Id = poisonId },
            AbortToken
        );
        poisonNextRetryAt.Should().BeNull();
    }

    [Fact]
    public async Task should_apply_scheduler_batch_size_across_delayed_and_queued_branches()
    {
        var storage = _CreateStorage(new MessagingOptions { SchedulerBatchSize = 1 });
        var serializer = GetSerializer();
        var now = await GetDatabaseUtcNowOrSkipAsync();
        var delayedId = Guid.NewGuid();
        var queuedId = Guid.NewGuid();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                delayedId,
                serializer.Serialize(CreateMessage("sql-delayed")),
                nextRetryAt: null,
                statusName: StatusName.Delayed,
                expiresAt: now
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                queuedId,
                serializer.Serialize(CreateMessage("sql-queued")),
                nextRetryAt: null,
                statusName: StatusName.Queued,
                expiresAt: now.AddMinutes(-2)
            );
        }

        List<MediumMessage> scheduled = [];
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduled.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        scheduled.Should().ContainSingle();
        Guid[] expectedIds = [delayedId, queuedId];
        expectedIds.Should().Contain(scheduled[0].StorageId);
    }

    [Fact]
    public async Task should_not_lock_scheduler_candidates_beyond_batch_size()
    {
        var firstStorage = _CreateStorage(new MessagingOptions { SchedulerBatchSize = 1 });
        var secondStorage = _CreateStorage(new MessagingOptions { SchedulerBatchSize = 1 });
        var serializer = GetSerializer();
        var now = await GetDatabaseUtcNowOrSkipAsync();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            for (var index = 0; index < 3; index++)
            {
                await _InsertRetryRowAsync(
                    connection,
                    "MessagingPublished",
                    Guid.NewGuid(),
                    serializer.Serialize(CreateMessage($"sql-delayed-{index}")),
                    nextRetryAt: null,
                    statusName: StatusName.Delayed,
                    expiresAt: now.AddMinutes(-10 + index)
                );
                await _InsertRetryRowAsync(
                    connection,
                    "MessagingPublished",
                    Guid.NewGuid(),
                    serializer.Serialize(CreateMessage($"sql-queued-{index}")),
                    nextRetryAt: null,
                    statusName: StatusName.Queued,
                    expiresAt: now.AddMinutes(-20 + index)
                );
            }
        }

        List<MediumMessage> firstMessages = [];
        List<MediumMessage> secondMessages = [];
        var firstSchedulerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstScheduler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstSchedule = firstStorage
            .ScheduleMessagesOfDelayedAsync(
                async (_, messages) =>
                {
                    firstMessages.AddRange(messages);
                    firstSchedulerEntered.SetResult();
                    await releaseFirstScheduler.Task.Bounded();
                },
                AbortToken
            )
            .AsTask();

        await firstSchedulerEntered.Task.Bounded();

        await secondStorage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                secondMessages.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        releaseFirstScheduler.SetResult();
        await firstSchedule.WaitAsync(AbortToken).Bounded();

        firstMessages.Should().ContainSingle();
        secondMessages.Should().ContainSingle();
        secondMessages[0].StorageId.Should().NotBe(firstMessages[0].StorageId);
    }

    [Fact]
    public async Task should_pick_oldest_retry_rows_with_configured_batch_size()
    {
        var storage = _CreateStorage(new MessagingOptions { RetryBatchSize = 2 });
        var serializer = GetSerializer();
        var now = await GetDatabaseUtcNowOrSkipAsync();
        var oldestId = Guid.NewGuid();
        var middleId = Guid.NewGuid();
        var newestId = Guid.NewGuid();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                oldestId,
                serializer.Serialize(CreateMessage("sql-oldest")),
                nextRetryAt: now.AddMinutes(-3)
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                middleId,
                serializer.Serialize(CreateMessage("sql-middle")),
                nextRetryAt: now.AddMinutes(-2)
            );
            await _InsertRetryRowAsync(
                connection,
                "MessagingPublished",
                newestId,
                serializer.Serialize(CreateMessage("sql-newest")),
                nextRetryAt: now.AddMinutes(-1)
            );
        }

        var picked = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();

        picked.Select(message => message.StorageId).Should().BeEquivalentTo([oldestId, middleId]);
        picked.Should().NotContain(message => message.StorageId == newestId);
    }

    [Theory]
    [InlineData(false, "MessagingReceived")]
    [InlineData(false, "MessagingPublished")]
    [InlineData(true, "MessagingReceived")]
    [InlineData(true, "MessagingPublished")]
    public async Task should_claim_recovery_with_read_committed_snapshot_enabled_or_disabled(
        bool readCommittedSnapshotEnabled,
        string tableName
    )
    {
        var databaseName = fixture.DerivedDatabaseName($"rcsi_{Guid.NewGuid():N}");
        var masterBuilder = new SqlConnectionStringBuilder(fixture.AdminConnectionString) { Pooling = false };
        var databaseBuilder = new SqlConnectionStringBuilder(fixture.ConnectionStringFor(databaseName))
        {
            Pooling = false,
        };

        await using var master = new SqlConnection(masterBuilder.ConnectionString);
        await master.OpenAsync(AbortToken);
        await fixture.CreateDatabaseAsync(databaseName, AbortToken);

        try
        {
            await master.ExecuteAsync(
                $"ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshotEnabled ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE;"
            );
            var messagingOptions = new MessagingOptions { RetryBatchSize = 1 };
            var sqlServerOptions = Options.Create(
                new SqlServerMessagingOptions { ConnectionString = databaseBuilder.ConnectionString }
            );
            await TestMessagingSchema.ApplyAsync(sqlServerOptions.Value, cancellationToken: AbortToken);
            var storage = _CreateStorage(messagingOptions, databaseBuilder.ConnectionString);

            var retryId = Guid.NewGuid();
            await using (var connection = new SqlConnection(databaseBuilder.ConnectionString))
            {
                await connection.OpenAsync(AbortToken);
                (
                    await connection.ExecuteScalarAsync<bool>(
                        "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name=DB_NAME();"
                    )
                )
                    .Should()
                    .Be(readCommittedSnapshotEnabled);
                await _InsertRetryRowAsync(
                    connection,
                    tableName,
                    retryId,
                    GetSerializer().Serialize(CreateMessage("sql-rcsi-recovery")),
                    nextRetryAt: (await GetDatabaseUtcNowOrSkipAsync()).AddMinutes(-1)
                );
            }

            var claimed = await _ClaimRetryAsync(storage, tableName is "MessagingPublished", MessageLane.Bus);
            claimed.Should().ContainSingle(message => message.StorageId == retryId);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await master.ExecuteAsync(
                $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];"
            );
        }
    }

    // -------------------------------------------------------------------------
    // Filtered-index shape verification — pins key column order and filter
    // predicates so schema/query drift fails fast.
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(
        "MessagingReceived",
        "IX_MessagingReceived_RetryPickup",
        "Version,IntentType,IsInboxOrphaned,NextRetryAt",
        "NextRetryAt",
        "IS NOT NULL"
    )]
    [InlineData(
        "MessagingPublished",
        "IX_MessagingPublished_Version_NextRetryAt",
        "Version,IntentType,NextRetryAt",
        "NextRetryAt",
        "IS NOT NULL"
    )]
    [InlineData("MessagingReceived", "IX_MessagingReceived_LeaseHolder_Active", "LeaseHolder", "LeaseState", "(1)")]
    [InlineData("MessagingPublished", "IX_MessagingPublished_LeaseHolder_Active", "LeaseHolder", "LeaseState", "(1)")]
    [InlineData(
        "MessagingReceived",
        "IX_MessagingReceived_Sequence",
        "Version,ConsumerIdentity,SequenceKey,SequenceNo",
        "SequenceKey",
        "IS NOT NULL"
    )]
    [InlineData(
        "MessagingReceived",
        "IX_MessagingReceived_SequencePosition",
        "Version,ConsumerIdentity,SequenceKey,SequencePosition",
        "SequencePosition",
        "IS NOT NULL"
    )]
    [InlineData("MessagingReceived", "IX_MessagingReceived_ParkedKey", "TerminalAt,Id", "ParksKey", "(1)")]
    public async Task should_key_filtered_indexes_with_expected_columns_and_predicates(
        string tableName,
        string indexName,
        string expectedColumnsCsv,
        string filterToken1,
        string filterToken2
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var columns = (
            await connection.QueryAsync<string>(
                """
                SELECT c.name
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                JOIN sys.objects o ON o.object_id = i.object_id
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE s.name = N'headless'
                  AND o.name = @TableName
                  AND i.name = @IndexName
                  AND ic.is_included_column = 0
                ORDER BY ic.key_ordinal;
                """,
                new { TableName = tableName, IndexName = indexName }
            )
        ).ToList();

        columns.Should().BeEquivalentTo(expectedColumnsCsv.Split(','), opts => opts.WithStrictOrdering());

        var filterDefinition = await connection.QueryFirstOrDefaultAsync<string>(
            """
            SELECT i.filter_definition
            FROM sys.indexes i
            JOIN sys.objects o ON o.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name = N'headless'
              AND o.name = @TableName
              AND i.name = @IndexName;
            """,
            new { TableName = tableName, IndexName = indexName }
        );

        filterDefinition.Should().NotBeNull().And.Contain(filterToken1).And.Contain(filterToken2);
    }

    private async Task<int> _ExecuteAsync(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(sql, param, cancellationToken: cancellationToken));
    }

    private async Task<T?> _ExecuteScalarAsync<T>(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<T>(
            new CommandDefinition(sql, param, cancellationToken: cancellationToken)
        );
    }

    private async Task<T> _QuerySingleAsync<T>(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.QuerySingleAsync<T>(
            new CommandDefinition(sql, param, cancellationToken: cancellationToken)
        );
    }

    private async Task<T?> _QueryFirstOrDefaultAsync<T>(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.QueryFirstOrDefaultAsync<T>(
            new CommandDefinition(sql, param, cancellationToken: cancellationToken)
        );
    }

    private RelationalDataStorage _CreateStorage(MessagingOptions messagingOptions, string? connectionString = null)
    {
        _EnsureInitialized();
        messagingOptions.RetryPolicy.MaxPersistedRetries = 4;
        messagingOptions.FailedMessageRetention = TimeSpan.FromHours(1);

        return _CreateStorage(
            TimeProvider.System,
            new SqlServerMessagingOptions { ConnectionString = connectionString ?? fixture.ConnectionString },
            Options.Create(messagingOptions)
        );
    }

    private static Task _InsertRetryRowAsync(
        SqlConnection connection,
        string tableName,
        Guid id,
        string content,
        DateTimeOffset? nextRetryAt,
        StatusName statusName = StatusName.Failed,
        DateTimeOffset? expiresAt = null,
        short rawLane = 0,
        DateTimeOffset? added = null
    )
    {
        var published = tableName is "MessagingPublished";
        var receivedColumns = published ? string.Empty : ", ConsumerIdentity, ExceptionInfo, ConsumerIdentityHash";
        var receivedValues = published ? string.Empty : ", 'healthy-group', NULL, @ConsumerIdentityHash";
        var messageId = $"sql-{id:N}";

        return connection.ExecuteAsync(
            $"""
            INSERT INTO headless.{tableName}
                (Id, Version, Name, Content, IntentType, Retries, Added, ExpiresAt, NextRetryAt, StatusName, MessageId{receivedColumns})
            VALUES
                (@Id, 'v1', @Name, @Content, @IntentType, 0, @Added, @ExpiresAt, @NextRetryAt, @StatusName, @MessageId{receivedValues});
            """,
            new
            {
                Id = id,
                Name = published ? "sql-provider-test" : "healthy-received",
                Content = content,
                IntentType = rawLane,
                Added = added ?? nextRetryAt ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ExpiresAt = expiresAt,
                NextRetryAt = nextRetryAt,
                StatusName = statusName.ToString("G"),
                MessageId = messageId,
                ConsumerIdentityHash = RelationalDataStorage.CreateConsumerIdentityHash(
                    messageId,
                    rawLane,
                    "healthy-group"
                ),
            }
        );
    }

    [Fact]
    public Task should_serialize_concurrent_keyed_admission_and_sequence_block_reads()
    {
        return VerifyKeyedAdmissionSerializesWithBlockReadsAsync(cancellationToken =>
            _WaitForTwoLockWaitersAsync("APPLICATION:%", cancellationToken)
        );
    }

    [Fact]
    public Task should_serialize_a_key_release_with_putting_a_row_off_behind_the_key()
    {
        // Any lock, not only the key's: the release first reads the failed row to learn its key, and on a table this small
        // the server scans, so that read can stop at the uncommitted row before the release asks for the key's lock.
        return VerifyKeyReleaseSerializesWithParkingAsync(cancellationToken =>
            _WaitForTwoLockWaitersAsync("%", cancellationToken)
        );
    }

    private async Task _WaitForTwoLockWaitersAsync(string resource, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Not sys.dm_tran_locks: the server ends a session that reads it (error 596) when another test module on this
        // shared server drops its database at that moment.
        await Eventually.UntilAsync(
            async token =>
                await connection.ExecuteScalarAsync<int>(
                    new CommandDefinition(
                        """
                        SELECT COUNT(*)
                        FROM sys.dm_exec_requests
                        WHERE database_id = DB_ID()
                          AND wait_type LIKE 'LCK[_]M[_]%'
                          AND wait_resource LIKE @resource;
                        """,
                        new { resource },
                        cancellationToken: token
                    )
                ) >= 2,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(25),
            cancellationToken: cancellationToken,
            conditionExpression: "both callers to wait on a lock"
        );
    }

    private static async Task<IReadOnlyList<MediumMessage>> _ClaimRetryAsync(
        IDataStorage storage,
        bool published,
        MessageLane lane
    )
    {
        var messages = published
            ? await storage.GetPublishedMessagesOfNeedRetryAsync(lane, AbortToken)
            : await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken);
        return messages.ToList();
    }

    #endregion
}
