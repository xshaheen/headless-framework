// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Tests.Capabilities;

namespace Tests;

/// <summary>
/// Integration tests for PostgreSQL data storage using real PostgreSQL container.
/// Inherits from <see cref="DataStorageTestsBase"/> to run standard storage tests. Left unsealed so the EF Core leaf
/// runs every one of them against storage configured from a context.
/// </summary>
// The non-generic attribute, here and on the EF Core leaf: xUnit lets a derived class replace an inherited collection
// attribute only when both are the same attribute type, and two closed generic ones count as two collections.
[Collection(typeof(PostgreSqlStorageCollection))]
public partial class PostgreSqlStorageTests(PostgreSqlTestFixture fixture) : DataStorageTestsBase
{
    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public override Task should_expire_terminal_poison_inbox_and_allow_readmission(MessageLane lane) =>
        base.should_expire_terminal_poison_inbox_and_allow_readmission(lane);

    protected override Task PreparePoisonInboxRecoveryAsync(Guid storageId, CancellationToken cancellationToken) =>
        _ExecuteAsync(
            """UPDATE headless.messaging_received SET "content"='not-json',"next_retry_at"=statement_timestamp()-INTERVAL '1 minute',"lease_expires_at"=statement_timestamp()-INTERVAL '1 minute' WHERE "id"=@Id;""",
            new { Id = storageId },
            cancellationToken
        );

    protected override Task<PersistedInboxPoisonState> ReadInboxPoisonStateAsync(
        Guid storageId,
        CancellationToken cancellationToken
    ) =>
        _QuerySingleAsync<PersistedInboxPoisonState>(
            """SELECT statement_timestamp() AS "DatabaseNow","status_name" AS "StatusName","terminal_at" AS "TerminalAt","effective_expires_at" AS "EffectiveExpiresAt","attempt_id" AS "AttemptId","next_retry_at" AS "NextRetryAt","lease_state" AS "LeaseState","content" AS "Content" FROM headless.messaging_received WHERE "id"=@Id;""",
            new { Id = storageId },
            cancellationToken
        );

    protected override Task ExpirePoisonInboxAsync(Guid storageId, CancellationToken cancellationToken) =>
        _ExecuteAsync(
            """UPDATE headless.messaging_received SET "effective_expires_at"=statement_timestamp()-INTERVAL '1 minute' WHERE "id"=@Id;""",
            new { Id = storageId },
            cancellationToken
        );

    private IStorageTableNames? _tableNames;
    private IDataStorage? _storage;
    private IMessageSerializer? _serializer;
    private IOptions<PostgreSqlOptions>? _postgreSqlOptions;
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
        var connection = new NpgsqlConnection(fixture.ConnectionString);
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
        await _ExecuteScalarAsync<DateTime>("SELECT statement_timestamp()", cancellationToken: cancellationToken);

    /// <inheritdoc />
    protected override async Task<PersistedLeaseIdentity?> GetPersistedLeaseIdentityAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    ) =>
        await _QuerySingleAsync<PersistedLeaseIdentity>(
            $"""SELECT "lease_generation" AS "LeaseGeneration", "lease_state" AS "LeaseState", "lease_expires_at" AS "LeaseExpiresAt", "lease_holder" AS "LeaseHolder" FROM headless.{(published ? "messaging_published" : "messaging_received")} WHERE "id"=@Id""",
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
        var tableName = published ? "messaging_published" : "messaging_received";
        var receivedColumns = published
            ? string.Empty
            : ", \"consumer_identity\", \"exception_info\", \"consumer_identity_hash\"";
        var receivedValues = published ? string.Empty : ", 'unsupported-lane-consumer', NULL, @ConsumerIdentityHash";
        var sql = $"""
            INSERT INTO headless.{tableName}
                ("id", "version", "name", "content", "intent_type", "retries", "added", "expires_at", "next_retry_at", "lease_generation", "lease_state", "lease_expires_at", "lease_holder", "status_name", "message_id", "correlation_id"{receivedColumns})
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
                    "v1",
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
        var tableName = published ? "messaging_published" : "messaging_received";
        var exceptionInfo = published ? "NULL::text" : "\"exception_info\"";
        var sql = $"""
            SELECT "intent_type" AS "RawLane", "status_name" AS "StatusName", "expires_at" AS "ExpiresAt",
                   "next_retry_at" AS "NextRetryAt", "lease_generation" AS "LeaseGeneration", "lease_state" AS "LeaseState",
                   "lease_expires_at" AS "LeaseExpiresAt", "lease_holder" AS "LeaseHolder",
                   {exceptionInfo} AS "ExceptionInfo"
            FROM headless.{tableName}
            WHERE "id"=@Id;
            """;

        return await _QuerySingleAsync<PersistedPoisonRetryState>(sql, new { Id = storageId }, cancellationToken);
    }

    private IDataStorage _CreateStorage(
        TimeProvider timeProvider,
        PostgreSqlOptions? storageOptions = null,
        IOptions<MessagingOptions>? messagingOptions = null
    )
    {
        return new RelationalDataStorage(
            (storageOptions ?? _postgreSqlOptions!.Value).ToStorage(),
            messagingOptions ?? _messagingOptions!,
            TestStorageOptions.For(),
            _tableNames!,
            _serializer!,
            new SequentialGuidGenerator(SequentialGuidType.Version7),
            timeProvider,
            NodeMembership,
            NullLogger<RelationalDataStorage>.Instance
        );
    }

    /// <inheritdoc />
    protected override int? DatabaseHostPort => fixture.Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort);

    /// <inheritdoc />
    protected override IDataStorage CreateStorageThrough(string host, int port)
    {
        _EnsureInitialized();
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Host = host,
            Port = port,
            // A cut route can leave a connection attempt unanswered; fail it well inside the test's own timeout.
            Timeout = 5,
            CommandTimeout = 5,
        }.ConnectionString;

        return _CreateStorage(TimeProvider.System, new PostgreSqlOptions { ConnectionString = connectionString });
    }

    /// <summary>
    /// Resolves the connection settings the storage under test is built on. The EF Core leaf reads them from a context
    /// registration instead.
    /// </summary>
    protected virtual IOptions<PostgreSqlOptions> ResolveStorageOptions() =>
        Options.Create(new PostgreSqlOptions { ConnectionString = fixture.ConnectionString });

    /// <summary>Gets the database the suite runs against.</summary>
    protected PostgreSqlTestFixture Fixture => fixture;

    /// <inheritdoc />
    protected override IDataStorage CreateStorageWithRetryBatchSize(int retryBatchSize)
    {
        _EnsureInitialized();
        var messagingOptions = new MessagingOptions { Version = "v1", RetryBatchSize = retryBatchSize };
        messagingOptions.RetryPolicy.MaxPersistedRetries = 4;
        messagingOptions.FailedMessageRetention = TimeSpan.FromHours(1);

        return _CreateStorage(TimeProvider.System, messagingOptions: Options.Create(messagingOptions));
    }

    /// <inheritdoc />
    protected override async Task<int> CountReceivedMessagesByIdentityAsync(
        string messageId,
        string consumerIdentity,
        CancellationToken cancellationToken
    ) =>
        (int)
            await _ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM headless.messaging_received WHERE \"message_id\" = @MessageId AND \"consumer_identity\" = @ConsumerIdentity",
                new { MessageId = messageId, ConsumerIdentity = consumerIdentity },
                cancellationToken
            );

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        _EnsureInitialized();
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: AbortToken);

        // Other classes in this collection share the tables and do not all clean up after themselves, so a test that
        // counts rows (the backlog reads) starts from empty tables rather than from whatever ran before it.
        await _TruncateTablesAsync(AbortToken);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        // Clean up tables after tests (ignore errors if schema doesn't exist)
        try
        {
            await _TruncateTablesAsync(AbortToken);
        }
        catch (PostgresException)
        {
            // Schema may not exist if test failed before initialization
        }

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
            x.Version = "v1";
            x.RetryPolicy.MaxPersistedRetries = 4;
            x.FailedMessageRetention = TimeSpan.FromHours(1);
            x.UseStorageLock = true;
        });
        services.AddSingleton<IMessageSerializer, JsonUtf8Serializer>();
        services.AddSingleton(TimeProvider.System);

        var provider = services.BuildServiceProvider();

        _postgreSqlOptions = ResolveStorageOptions();
        _messagingOptions = provider.GetRequiredService<IOptions<MessagingOptions>>();
        _serializer = provider.GetRequiredService<IMessageSerializer>();

        _tableNames = TestStorageOptions.TableNames();

        _storage = _CreateStorage(TimeProvider.System);
    }

    #region Data Storage Tests

    [Fact]
    public async Task should_record_messaging_steps_and_create_final_inbox_key_index()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        var (indexCount, constraintCount, receiptColumnCount) = await connection.QuerySingleAsync<(
            long IndexCount,
            long ConstraintCount,
            long ReceiptColumnCount
        )>(
            """
            SELECT (
                SELECT COUNT(*) FROM pg_indexes
                WHERE schemaname='headless' AND indexname IN ('uq_messaging_received_inbox_root_key','uq_messaging_received_inbox_lifecycle_generation')
            ) AS "IndexCount", (
                SELECT COUNT(*) FROM pg_constraint WHERE conname IN ('ck_messaging_received_inbox_identity','ck_messaging_received_inbox_lifecycle')
                  AND conrelid='headless.messaging_received'::regclass
            ) AS "ConstraintCount", (
                SELECT COUNT(*) FROM information_schema.columns
                WHERE table_schema='headless' AND table_name='messaging_inbox_operation_receipts'
                  AND column_name IN ('expected_status','outcome','child_incarnation_id','target_kind','expected_due_at','message_name','message_id','lane','outbox_name')
            ) AS "ReceiptColumnCount";
            """
        );
        // The schema runner's history replaces the hand-rolled readiness marker: every Messaging step is recorded.
        var steps = await connection.QueryAsync<string>(
            "SELECT step_version FROM headless.headless_schema_history WHERE feature='Messaging' ORDER BY step_version;"
        );

        indexCount.Should().Be(2);
        constraintCount.Should().Be(2);
        receiptColumnCount.Should().Be(9);
        steps.Should().Equal("1", "2", "3", "4", "5", "6");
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
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            """
            UPDATE headless.messaging_received SET "status_name"='Failed',"next_retry_at"=NULL,"terminal_at"=statement_timestamp()-INTERVAL '2 days',"effective_expires_at"=statement_timestamp()-INTERVAL '1 day'
            WHERE "id"=@Id;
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
              (SELECT COUNT(*) FROM headless.messaging_received WHERE "id"=@Id) AS "Rows",
              (SELECT COUNT(*) FROM headless.messaging_inbox_operation_receipts WHERE "storage_id"=@Id AND "operation_type"='Cleanup') AS "Receipts",
              (SELECT COUNT(*) FROM headless.messaging_inbox_audit a JOIN headless.messaging_inbox_operation_receipts r ON r."operation_id"=a."operation_id" WHERE r."storage_id"=@Id AND a."operation_type"='Cleanup') AS "Audits";
            """,
            new { Id = admitted.Message.StorageId }
        );
        persisted.Should().Be((0, 1, 1));
    }

    [Fact]
    public override Task should_store_and_find_rows_under_a_version_containing_sql_metacharacters()
    {
        return base.should_store_and_find_rows_under_a_version_containing_sql_metacharacters();
    }

    [Fact]
    public async Task should_ignore_caller_cancellation_once_delayed_claim_commit_starts()
    {
        _EnsureInitialized();

        const int lockClassId = 31_415;
        const int lockObjectId = 92_653;
        var expiresAt = (await GetDatabaseUtcNowOrSkipAsync()).AddSeconds(30);
        var stored = await _storage!.StoreMessageAsync(
            "delayed-claim-commit-cancellation",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                ExpiresAt = expiresAt,
            },
            cancellationToken: AbortToken
        );
        stored.ExpiresAt = expiresAt;
        (await _storage.ChangePublishStateAsync(stored, StatusName.Delayed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();

        await using var controlConnection = new NpgsqlConnection(fixture.ConnectionString);
        await controlConnection.OpenAsync(AbortToken);
        await controlConnection.ExecuteAsync(
            new CommandDefinition(
                """
                CREATE OR REPLACE FUNCTION headless.block_delayed_claim_commit()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $function$
                BEGIN
                    PERFORM pg_advisory_xact_lock(31415, 92653);
                    RETURN NEW;
                END;
                $function$;

                DROP TRIGGER IF EXISTS block_delayed_claim_commit ON headless.messaging_published;
                CREATE CONSTRAINT TRIGGER block_delayed_claim_commit
                    AFTER UPDATE ON headless.messaging_published
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW
                    WHEN (OLD."status_name" = 'Delayed' AND NEW."status_name" = 'Queued')
                    EXECUTE FUNCTION headless.block_delayed_claim_commit();
                """,
                cancellationToken: AbortToken
            )
        );
        await controlConnection.ExecuteAsync(
            new CommandDefinition(
                "SELECT pg_advisory_lock(@LockClassId, @LockObjectId);",
                new { LockClassId = lockClassId, LockObjectId = lockObjectId },
                cancellationToken: AbortToken
            )
        );

        var lockHeld = true;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
            var claimStorage = (IDelayedMessageClaimStorage)_storage!;
            var claimTask = claimStorage.ClaimDelayedMessagesAsync(cancellation.Token).AsTask();
            await _WaitForAdvisoryLockWaiterAsync(controlConnection, lockClassId, lockObjectId, AbortToken);

            await cancellation.CancelAsync();
            // real-wait: the cancel request must have time to reach PostgreSQL and abort the blocked COMMIT if the code wrongly honored it; no signal reports a cancellation that did not happen
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, AbortToken);
            var commitStayedInFlight = !claimTask.IsCompleted;

            await controlConnection.ExecuteAsync(
                new CommandDefinition(
                    "SELECT pg_advisory_unlock(@LockClassId, @LockObjectId);",
                    new { LockClassId = lockClassId, LockObjectId = lockObjectId },
                    cancellationToken: AbortToken
                )
            );
            lockHeld = false;

            var claimed = await claimTask;

            commitStayedInFlight.Should().BeTrue("the in-flight COMMIT must not observe caller cancellation");
            claimed.Should().ContainSingle(message => message.StorageId == stored.StorageId);
            var persisted = await controlConnection.QuerySingleAsync<DelayedClaimState>(
                new CommandDefinition(
                    """
                    SELECT "status_name" AS "StatusName", "lease_state" AS "LeaseState", "lease_holder" AS "LeaseHolder"
                    FROM headless.messaging_published
                    WHERE "id"=@Id;
                    """,
                    new { Id = stored.StorageId },
                    cancellationToken: AbortToken
                )
            );
            persisted.StatusName.Should().Be(nameof(StatusName.Queued));
            persisted.LeaseState.Should().Be((short)RowLeaseState.Active);
            persisted.LeaseHolder.Should().Be(NodeMembership.GetLeaseHolder());
        }
        finally
        {
            if (lockHeld)
            {
                await controlConnection.ExecuteAsync(
                    new CommandDefinition(
                        "SELECT pg_advisory_unlock(@LockClassId, @LockObjectId);",
                        new { LockClassId = lockClassId, LockObjectId = lockObjectId },
                        cancellationToken: AbortToken
                    )
                );
            }

            await controlConnection.ExecuteAsync(
                new CommandDefinition(
                    """
                    DROP TRIGGER IF EXISTS block_delayed_claim_commit ON headless.messaging_published;
                    DROP FUNCTION IF EXISTS headless.block_delayed_claim_commit();
                    """,
                    cancellationToken: AbortToken
                )
            );
        }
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

    #region PostgreSQL-Specific Tests

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public override Task should_stamp_fresh_dispatch_lease_from_database_clock(bool published, bool reserveAttempt)
    {
        return base.should_stamp_fresh_dispatch_lease_from_database_clock(published, reserveAttempt);
    }

    [Fact]
    public async Task should_preserve_sub_second_fresh_dispatch_lease_duration()
    {
        var storage = GetStorage();
        var message = await storage.StoreMessageAsync(
            "sub-second-database-clock-lease",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        var leaseDuration = TimeSpan.FromMilliseconds(750);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        var databaseTimeBefore = await connection.ExecuteScalarAsync<DateTime>("SELECT statement_timestamp()");

        (await storage.LeasePublishAsync(message, leaseDuration, AbortToken)).Should().BeTrue();

        var persistedLease = await connection.QuerySingleAsync<PersistedLease>(
            """SELECT statement_timestamp() AS "DatabaseTimeAfter", "lease_generation" AS "LeaseGeneration", "lease_expires_at" AS "LeaseExpiresAt", "lease_holder" AS "LeaseHolder" FROM headless.messaging_published WHERE "id"=@Id""",
            new { Id = message.StorageId }
        );
        persistedLease.LeaseExpiresAt.Should().BeOnOrAfter(databaseTimeBefore.Add(leaseDuration));
        persistedLease.LeaseExpiresAt.Should().BeOnOrBefore(persistedLease.DatabaseTimeAfter.Add(leaseDuration));
    }

    [Fact]
    public async Task should_preserve_active_receive_lease_when_fast_application_clock_redelivers()
    {
        var storage = GetStorage();
        var origin = CreateMessage();
        var stored = await storage.StoreReceivedMessageAsync(
            "fast-clock-redelivery",
            "fast-clock-group",
            origin,
            AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            stored,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        NodeMembership.SetIdentity("fast-clock-redelivery-owner");
        (await storage.LeaseReceiveAsync(stored, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();

        const string leaseSql =
            """SELECT statement_timestamp() AS "DatabaseTimeAfter", "lease_generation" AS "LeaseGeneration", "lease_expires_at" AS "LeaseExpiresAt", "lease_holder" AS "LeaseHolder" FROM headless.messaging_received WHERE "id"=@Id""";
        var before = await _QuerySingleAsync<PersistedLease>(leaseSql, new { Id = stored.StorageId }, AbortToken);

        var fastClockStorage = _CreateStorage(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider((await GetDatabaseUtcNowOrSkipAsync()).AddYears(10))
        );
        var redelivery = await fastClockStorage.StoreReceivedMessageAsync(
            "fast-clock-redelivery",
            "fast-clock-group",
            origin,
            AbortToken
        );
        var after = await _QuerySingleAsync<PersistedLease>(leaseSql, new { Id = stored.StorageId }, AbortToken);

        redelivery.StorageId.Should().NotBe(stored.StorageId, "the active-lease guard must reject the upsert");
        after.LeaseGeneration.Should().Be(before.LeaseGeneration);
        after.LeaseExpiresAt.Should().Be(before.LeaseExpiresAt);
        after.LeaseHolder.Should().Be(before.LeaseHolder);
    }

    [Fact]
    public async Task should_create_database_schema()
    {
        var result = await _QueryFirstOrDefaultAsync<string>(
            "SELECT schema_name FROM information_schema.schemata WHERE schema_name = 'headless'",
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
        NodeMembership.SetIdentity("postgresql-transactional-inbox");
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
            """SELECT "status_name"='Succeeded' FROM headless.messaging_received WHERE "id"=@Id""";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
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
    [InlineData("headless.messaging_published")]
    [InlineData("headless.messaging_received")]
    public async Task should_create_tables(string tableName)
    {
        var parts = tableName.Split('.');
        var result = await _QueryFirstOrDefaultAsync<string>(
            """
            SELECT table_name FROM information_schema.tables
            WHERE table_catalog = current_database() AND table_schema = @Schema AND table_name = @Table
            """,
            new { Schema = parts[0], Table = parts[1] },
            AbortToken
        );
        result.Should().Be(parts[1]);
    }

    [Fact]
    public void should_return_postgresql_monitoring_api()
    {
        GetStorage().GetMonitoringApi().Should().BeOfType<RelationalMonitoringApi>();
    }

    [Theory]
    // The status index serves the backlog, the failure counts, and the status-filtered lists, without the succeeded rows.
    [InlineData(
        "idx_messaging_published_unsucceeded",
        "(status_name, added, id)|INCLUDE (intent_type, expires_at, next_retry_at)|WHERE|<>|Succeeded"
    )]
    [InlineData(
        "idx_messaging_received_unsucceeded",
        "(status_name, added, id)|INCLUDE (intent_type, expires_at, next_retry_at)|WHERE|<>|Succeeded"
    )]
    [InlineData("idx_messaging_published_added_status", "(added, id)|INCLUDE (intent_type, status_name)")]
    [InlineData("idx_messaging_received_added_status", "(added, id)|INCLUDE (intent_type, status_name)")]
    [InlineData("idx_messaging_published_expired", "(expires_at, id)|WHERE|Succeeded|Failed|next_retry_at IS NULL")]
    [InlineData(
        "idx_messaging_received_expired",
        "(expires_at, id)|WHERE|next_retry_at IS NULL|is_inbox_record = false"
    )]
    // #509 — partial index for the Queued branch of the delayed scheduler's OR predicate.
    [InlineData("idx_messaging_published_version_expires_at_queued", "(version, expires_at)|WHERE|Queued")]
    // #507 — trigram content indexes created when pg_trgm is available (managed-PG degradation is covered by restricted-role tests).
    [InlineData("idx_messaging_published_content_trgm", "gin|gin_trgm_ops")]
    [InlineData("idx_messaging_received_content_trgm", "gin|gin_trgm_ops")]
    public async Task should_create_expected_pg_indexes(string indexName, string expectedTokensPipe)
    {
        var indexDef = await _QueryFirstOrDefaultAsync<string>(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'headless' AND indexname = @IndexName",
            new { IndexName = indexName },
            AbortToken
        );

        indexDef.Should().NotBeNull();
        foreach (var token in expectedTokensPipe.Split('|'))
        {
            indexDef.Should().Contain(token);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public async Task should_initialize_schema_for_restricted_role_according_to_pg_trgm_availability(
        bool preinstallTrgm,
        int expectedTrgmIndexes
    )
    {
        await RestrictedPostgreSqlDatabase.ExecuteAsync(
            preinstallTrgm,
            async connectionString =>
            {
                await TestMessagingSchema.ApplyAsync(connectionString, cancellationToken: AbortToken);

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(AbortToken);
                var trgmPredicate = preinstallTrgm
                    ? "indexname IN ('idx_messaging_published_content_trgm', 'idx_messaging_received_content_trgm')"
                    : "indexname LIKE 'idx_%_content_trgm'";
                var counts = await connection.QuerySingleAsync<(int Tables, int CoreIndexes, int TrgmIndexes)>(
                    new CommandDefinition(
                        $"""
                        SELECT
                            (SELECT COUNT(1)::int FROM information_schema.tables WHERE table_schema = 'headless' AND table_name IN ('messaging_published', 'messaging_received')) AS "Tables",
                            (SELECT COUNT(1)::int FROM pg_indexes WHERE schemaname = 'headless' AND indexname IN ('idx_messaging_published_unsucceeded', 'idx_messaging_received_unsucceeded')) AS "CoreIndexes",
                            (SELECT COUNT(1)::int FROM pg_indexes WHERE schemaname = 'headless' AND {trgmPredicate}) AS "TrgmIndexes";
                        """,
                        cancellationToken: AbortToken
                    )
                );

                counts.Should().Be((2, 2, expectedTrgmIndexes));
            },
            AbortToken
        );
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_terminalize_poison_retry_row_when_content_cannot_deserialize(string tableName)
    {
        var storage = GetStorage();
        var id = Guid.NewGuid();
        var now = TimeProvider.GetUtcNow();

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                tableName,
                id,
                rawLane: 0,
                content: "not-json",
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
        }

        var picked = await _ClaimRetryAsync(storage, tableName, MessageLane.Bus);
        picked.Should().NotContain(message => message.StorageId == id);

        var exceptionColumn = tableName is "messaging_received" ? "\"exception_info\"" : "NULL::text";
        var row = await _QuerySingleAsync<(
            string StatusName,
            DateTimeOffset? NextRetryAt,
            short LeaseState,
            string? ExceptionInfo
        )>(
            $"""SELECT "status_name" AS "StatusName", "next_retry_at" AS "NextRetryAt", "lease_state" AS "LeaseState", {exceptionColumn} AS "ExceptionInfo" FROM headless.{tableName} WHERE "id" = @Id""",
            new { Id = id },
            AbortToken
        );

        row.StatusName.Should().Be(nameof(StatusName.Failed));
        row.NextRetryAt.Should().BeNull();
        row.LeaseState.Should().NotBe((short)RowLeaseState.Active);

        if (tableName is "messaging_received")
        {
            row.ExceptionInfo.Should().Contain("JsonException");
        }
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_return_healthy_retry_row_when_same_claim_batch_contains_poison(string tableName)
    {
        var storage = GetStorage();
        var serializer = GetSerializer();
        var poisonId = Guid.NewGuid();
        var healthyId = Guid.NewGuid();
        // A day back, so the rows sort ahead of every due row the rest of the suite leaves in the shared table and
        // fall inside one claim batch.
        var now = TimeProvider.GetUtcNow().AddDays(-1);

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await _InsertRetryRowAsync(
                connection,
                tableName,
                poisonId,
                rawLane: 0,
                content: "not-json",
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
            await _InsertRetryRowAsync(
                connection,
                tableName,
                healthyId,
                rawLane: 0,
                content: serializer.Serialize(CreateMessage("healthy-retry")),
                nextRetryAt: now.AddMinutes(-1),
                added: now
            );
        }

        var picked = await _ClaimRetryAsync(storage, tableName, MessageLane.Bus);
        picked.Select(message => message.StorageId).Should().Contain(healthyId).And.NotContain(poisonId);

        var poisonNextRetryAt = await _ExecuteScalarAsync<DateTimeOffset?>(
            $"""SELECT "next_retry_at" FROM headless.{tableName} WHERE "id" = @Id""",
            new { Id = poisonId },
            AbortToken
        );
        poisonNextRetryAt.Should().BeNull();
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_skip_unknown_lanes_without_consuming_retry_batch_or_mutating_rows(string tableName)
    {
        var storage = CreateStorageWithRetryBatchSize(1);
        var now = TimeProvider.GetUtcNow();
        var unknownAheadId = Guid.NewGuid();
        var busId = Guid.NewGuid();
        var unknownBetweenId = Guid.NewGuid();
        var queueId = Guid.NewGuid();
        var content = _serializer!.Serialize(CreateMessage("recognized-retry"));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertRetryRowAsync(connection, tableName, unknownAheadId, rawLane: 77, content, now.AddMinutes(-5));
        await _InsertRetryRowAsync(connection, tableName, busId, rawLane: 0, content, now.AddMinutes(-4));
        await _InsertRetryRowAsync(
            connection,
            tableName,
            unknownBetweenId,
            rawLane: -3,
            content: "not-a-message-envelope",
            nextRetryAt: now.AddMinutes(-3)
        );
        await _InsertRetryRowAsync(connection, tableName, queueId, rawLane: 1, content, now.AddMinutes(-2));

        var unknownAheadBefore = await _ReadPersistedRowJsonAsync(connection, tableName, unknownAheadId);
        var unknownBetweenBefore = await _ReadPersistedRowJsonAsync(connection, tableName, unknownBetweenId);

        var claimed = await Task.WhenAll(
            _ClaimRetryAsync(storage, tableName, MessageLane.Bus),
            _ClaimRetryAsync(storage, tableName, MessageLane.Queue)
        );

        claimed[0].Should().ContainSingle(message => message.StorageId == busId);
        claimed[1].Should().ContainSingle(message => message.StorageId == queueId);
        (await _ReadPersistedRowJsonAsync(connection, tableName, unknownAheadId)).Should().Be(unknownAheadBefore);
        (await _ReadPersistedRowJsonAsync(connection, tableName, unknownBetweenId)).Should().Be(unknownBetweenBefore);

        await connection.ExecuteAsync(
            $"""UPDATE headless.{tableName} SET "intent_type" = 0 WHERE "id" = @Id""",
            new { Id = unknownAheadId }
        );

        var repairedClaim = await _ClaimRetryAsync(storage, tableName, MessageLane.Bus);
        repairedClaim.Should().ContainSingle(message => message.StorageId == unknownAheadId);
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_not_auto_delete_expired_unknown_lane_rows(string tableName)
    {
        var storage = GetStorage();
        var id = Guid.NewGuid();
        var now = TimeProvider.GetUtcNow();
        var content = _serializer!.Serialize(CreateMessage("unknown-expired"));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertRetryRowAsync(
            connection,
            tableName,
            id,
            rawLane: 77,
            content,
            nextRetryAt: null,
            statusName: nameof(StatusName.Succeeded),
            expiresAt: now.AddHours(-1)
        );
        var before = await _ReadPersistedRowJsonAsync(connection, tableName, id);

        (await storage.DeleteExpiresAsync($"headless.{tableName}", now, cancellationToken: AbortToken)).Should().Be(0);

        (await _ReadPersistedRowJsonAsync(connection, tableName, id)).Should().Be(before);
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_not_reclaim_dead_owner_lease_on_unknown_lane_rows(string tableName)
    {
        const string deadOwner = "dead-unknown-lane-owner";
        var storage = GetStorage();
        var id = Guid.NewGuid();
        var now = TimeProvider.GetUtcNow();
        var content = _serializer!.Serialize(CreateMessage("unknown-owner"));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertRetryRowAsync(connection, tableName, id, rawLane: 77, content, now.AddMinutes(-1));
        await connection.ExecuteAsync(
            $"""UPDATE headless.{tableName} SET "lease_generation" = 1, "lease_state" = 1, "lease_expires_at" = @LeaseExpiresAt, "lease_holder" = @LeaseHolder WHERE "id" = @Id""",
            new
            {
                Id = id,
                LeaseExpiresAt = now.AddMinutes(5),
                LeaseHolder = deadOwner,
            }
        );
        var before = await _ReadPersistedRowJsonAsync(connection, tableName, id);

        var reclaimed = tableName is "messaging_published"
            ? await storage.ReclaimDeadPublishedOwnersAsync([deadOwner], AbortToken)
            : await storage.ReclaimDeadReceivedOwnersAsync([deadOwner], AbortToken);

        reclaimed.Should().Be(0);
        (await _ReadPersistedRowJsonAsync(connection, tableName, id)).Should().Be(before);
    }

    [Fact]
    public async Task should_not_claim_or_schedule_delayed_unknown_lane_rows()
    {
        var storage = GetStorage();
        var id = Guid.NewGuid();
        var now = TimeProvider.GetUtcNow();
        var content = _serializer!.Serialize(CreateMessage("unknown-delayed"));

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _InsertRetryRowAsync(
            connection,
            "messaging_published",
            id,
            rawLane: 77,
            content,
            nextRetryAt: null,
            statusName: nameof(StatusName.Delayed),
            expiresAt: now.AddMinutes(-1)
        );
        var before = await _ReadPersistedRowJsonAsync(connection, "messaging_published", id);

        var claimed = await ((IDelayedMessageClaimStorage)storage).ClaimDelayedMessagesAsync(AbortToken);
        IReadOnlyList<MediumMessage>? scheduled = null;
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduled = messages.ToList();
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        claimed.Should().NotContain(message => message.StorageId == id);
        scheduled.Should().NotBeNull().And.NotContain(message => message.StorageId == id);
        (await _ReadPersistedRowJsonAsync(connection, "messaging_published", id)).Should().Be(before);
    }

    [Theory]
    [InlineData("messaging_published", "added")]
    [InlineData("messaging_published", "expires_at")]
    [InlineData("messaging_published", "next_retry_at")]
    [InlineData("messaging_received", "added")]
    [InlineData("messaging_received", "expires_at")]
    [InlineData("messaging_received", "next_retry_at")]
    public async Task should_use_timestamptz_for_time_columns(string table, string column)
    {
        var dataType = await _QueryFirstOrDefaultAsync<string>(
            """
            SELECT data_type FROM information_schema.columns
            WHERE table_schema = 'headless' AND table_name = @Table AND column_name = @Column
            """,
            new { Table = table, Column = column },
            AbortToken
        );
        dataType.Should().Be("timestamp with time zone");
    }

    [Theory]
    [InlineData("messaging_published")]
    [InlineData("messaging_received")]
    public async Task should_create_lease_holder_column_with_the_default_width(string table)
    {
        var (dataType, maxLength) = await _QuerySingleAsync<(string DataType, int? MaxLength)>(
            """
            SELECT data_type AS "DataType", character_maximum_length AS "MaxLength"
            FROM information_schema.columns
            WHERE table_schema = 'headless' AND table_name = @Table AND column_name = 'lease_holder'
            """,
            new { Table = table },
            AbortToken
        );

        dataType.Should().Be("character varying");
        maxLength.Should().Be(DataStorageConstants.LeaseHolderMaxLength);
    }

    // -------------------------------------------------------------------------
    // EXPLAIN ANALYZE & partial-index shape — pin key columns, partial predicates,
    // and query plans so accidental schema/query drift fails fast.
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(
        "idx_messaging_received_version_next_retry_at",
        "version,intent_type,next_retry_at",
        "next_retry_at",
        "IS NOT NULL"
    )]
    [InlineData(
        "idx_messaging_published_version_next_retry_at",
        "version,intent_type,next_retry_at",
        "next_retry_at",
        "IS NOT NULL"
    )]
    [InlineData("idx_messaging_received_lease_holder_active", "lease_holder", "lease_state", "= 1")]
    [InlineData("idx_messaging_published_lease_holder_active", "lease_holder", "lease_state", "= 1")]
    [InlineData(
        "idx_messaging_received_sequence",
        "version,consumer_identity,sequence_key,sequence_no",
        "sequence_key",
        "IS NOT NULL"
    )]
    public async Task should_key_partial_indexes_with_expected_columns_and_predicates(
        string indexName,
        string expectedColumnsCsv,
        string predicateToken1,
        string predicateToken2
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var columns = (
            await connection.QueryAsync<string>(
                """
                SELECT a.attname
                FROM pg_index i
                JOIN pg_class c ON c.oid = i.indexrelid
                JOIN pg_namespace n ON n.oid = c.relnamespace
                JOIN unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                WHERE n.nspname = 'headless'
                  AND c.relname = @IndexName
                  AND k.ord <= i.indnkeyatts
                ORDER BY k.ord;
                """,
                new { IndexName = indexName }
            )
        ).ToList();

        columns.Should().BeEquivalentTo(expectedColumnsCsv.Split(','), opts => opts.WithStrictOrdering());

        var predicate = await connection.QueryFirstOrDefaultAsync<string>(
            """
            SELECT pg_get_expr(i.indpred, i.indrelid, true)
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'headless' AND c.relname = @IndexName;
            """,
            new { IndexName = indexName }
        );
        predicate.Should().NotBeNull().And.Contain(predicateToken1).And.Contain(predicateToken2);
    }

    [Theory]
    [InlineData("messaging_received", "idx_messaging_received_version_next_retry_at")]
    [InlineData("messaging_published", "idx_messaging_published_version_next_retry_at")]
    public async Task should_use_partial_indexes_in_retry_pickup_query_plan(string tableSuffix, string nextRetryIndex)
    {
        // given — the planner only prefers an index over a sequential scan once the table has
        // enough rows for an index lookup to be cheaper. A freshly-initialised test container
        // starts with an empty table, so we synthesise a small load profile (a mix of rows that
        // satisfy and violate the partial-index predicate) and ANALYZE to refresh statistics.
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        var qualifiedTable = $"headless.\"{tableSuffix}\"";
        const int seedRows = 50;
        var seedSql = tableSuffix switch
        {
            "messaging_received" => $$"""
                INSERT INTO {{qualifiedTable}} ("id","version","name","consumer_identity","content","intent_type","retries","added","expires_at","next_retry_at","status_name","message_id","consumer_identity_hash")
                SELECT gen_random_uuid(), 'v1', 'plan-test', 'plan-test-consumer', '{}', (g % 2)::smallint, 0, now(), NULL,
                       CASE WHEN g % 2 = 0 THEN now() - interval '1 minute' ELSE NULL END,
                       'Failed', 'plan-' || g, sha256(convert_to('plan-' || g, 'UTF8'))
                FROM generate_series(1000, 1000 + {{seedRows - 1}}) g
                ON CONFLICT DO NOTHING;
                """,
            "messaging_published" => $$"""
                INSERT INTO {{qualifiedTable}} ("id","version","name","content","intent_type","retries","added","expires_at","next_retry_at","status_name","message_id")
                SELECT gen_random_uuid(), 'v1', 'plan-test', '{}', (g % 2)::smallint, 0, now(), NULL,
                       CASE WHEN g % 2 = 0 THEN now() - interval '1 minute' ELSE NULL END,
                       'Failed', 'plan-' || g
                FROM generate_series(1000, 1000 + {{seedRows - 1}}) g
                ON CONFLICT DO NOTHING;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(tableSuffix), tableSuffix, "Unknown table suffix."),
        };
        await connection.ExecuteAsync(seedSql);
        await connection.ExecuteAsync($"ANALYZE {qualifiedTable};");

        // The query mirrors RelationalDataStorage._GetMessagesOfNeedRetryAsync. We omit
        // "FOR UPDATE SKIP LOCKED" because EXPLAIN does not require row-level locking and
        // the planner does not include it in the index-selection decision under FORMAT JSON.
        //
        // Disable seq scan for the plan capture so the test pins the planner's preferred
        // *index*-backed path. With seq scan enabled, PostgreSQL can still pick the partial
        // index, but on small tables it may pick a seq scan even after seeding — the assertion
        // we care about is "the planner has a usable index", not "the planner picks it for 50
        // rows".
        var explainSql = $"""
            SET LOCAL enable_seqscan = off;
            EXPLAIN (ANALYZE, FORMAT JSON)
            SELECT "id","content","intent_type","retries","added","next_retry_at" FROM {qualifiedTable}
            WHERE "retries" <= @Retries
              AND "version" = @Version
              AND "intent_type" = @IntentType
              AND "next_retry_at" IS NOT NULL
              AND "next_retry_at" <= now()
            LIMIT 200
            """;

        // when
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var planJson = await connection.QueryFirstOrDefaultAsync<string>(
            explainSql,
            new
            {
                Retries = 50,
                Version = "v1",
                IntentType = (short)MessageLane.Queue,
            },
            transaction: transaction
        );
        await transaction.CommitAsync(AbortToken);

        // then — the plan should reference the partial index.
        planJson.Should().NotBeNullOrEmpty();
        var nodeTypes = _CollectPlanProperties(planJson!, "Node Type");
        var indexNames = _CollectPlanProperties(planJson!, "Index Name");

        string[] indexScanNodeTypes = ["Index Scan", "Index Only Scan", "Bitmap Index Scan", "Bitmap Heap Scan"];
        nodeTypes.Should().Contain(t => indexScanNodeTypes.Contains(t));
        indexNames
            .Should()
            .Contain(
                name => string.Equals(name, nextRetryIndex, StringComparison.Ordinal),
                because: "the retry-pickup query must use the partial index ({0}) to avoid sequential scans",
                nextRetryIndex
            );
    }

    [Fact]
    public async Task should_create_inbox_constraints_for_each_application_schema()
    {
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, cancellationToken: AbortToken);
        var schema = $"inbox_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        try
        {
            await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, schema, AbortToken);
            var constraints = await connection.QueryAsync<string>(
                """
                SELECT conname FROM pg_constraint
                WHERE conrelid = format('%I.messaging_received', @Schema)::regclass
                  AND conname IN ('ck_messaging_received_inbox_identity', 'ck_messaging_received_inbox_lifecycle');
                """,
                new { Schema = schema }
            );
            constraints
                .Should()
                .BeEquivalentTo("ck_messaging_received_inbox_identity", "ck_messaging_received_inbox_lifecycle");
        }
        finally
        {
            await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
        }
    }

    [Fact]
    public async Task should_complete_concurrent_initializers_on_one_schema_with_every_index()
    {
        var referenceSchema = $"init_ref_{Guid.NewGuid():N}";
        var concurrentSchema = $"init_par_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        try
        {
            await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, referenceSchema, AbortToken);

            await Task.WhenAll(
                TestMessagingSchema.ApplyAsync(fixture.ConnectionString, concurrentSchema, AbortToken),
                TestMessagingSchema.ApplyAsync(fixture.ConnectionString, concurrentSchema, AbortToken)
            );

            const string indexCountSql = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname=@Schema;";
            var expected = await connection.ExecuteScalarAsync<int>(indexCountSql, new { Schema = referenceSchema });
            var actual = await connection.ExecuteScalarAsync<int>(indexCountSql, new { Schema = concurrentSchema });
            expected.Should().BePositive();
            actual.Should().Be(expected);
        }
        finally
        {
            await connection.ExecuteAsync(
                $"DROP SCHEMA IF EXISTS \"{referenceSchema}\" CASCADE; DROP SCHEMA IF EXISTS \"{concurrentSchema}\" CASCADE;"
            );
        }
    }

    [Fact]
    public async Task should_prefix_every_object_with_messaging_and_stay_below_identifier_limit()
    {
        var schema = $"names_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        try
        {
            await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, schema, AbortToken);

            // PostgreSQL silently truncates identifiers to 63 bytes, so a name at the limit means two
            // objects could collapse into one; every name must stay strictly below it.
            var names = (
                await connection.QueryAsync<string>(
                    """
                    SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = @Schema AND c.relkind IN ('r', 'i')
                    UNION ALL
                    SELECT con.conname FROM pg_constraint con JOIN pg_namespace n ON n.oid = con.connamespace
                    WHERE n.nspname = @Schema AND con.contype IN ('c', 'f', 'u');
                    """,
                    new { Schema = schema }
                )
            )
                // The schema runner's history table and its key share the schema but are not Messaging objects.
                .Where(name => !name.Contains(SchemaRunner.HistoryTableName, StringComparison.Ordinal))
                .ToList();

            names.Should().NotBeEmpty();
            names.Should().OnlyContain(name => Encoding.UTF8.GetByteCount(name) < 63);
            names.Should().OnlyContain(name => name.Contains("messaging_", StringComparison.Ordinal));

            // PostgreSQL folds unquoted identifiers to lower case, so every table, index, constraint, and column
            // must be lower snake_case to stay addressable without quoting.
            var columns = (
                await connection.QueryAsync<string>(
                    """
                    SELECT a.attname FROM pg_attribute a
                    JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = @Schema AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped;
                    """,
                    new { Schema = schema }
                )
            ).ToList();

            columns.Should().NotBeEmpty();
            names
                .Concat(columns)
                .Should()
                .OnlyContain(name => name.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '_'));
        }
        finally
        {
            await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
        }
    }

    private async Task<int> _ExecuteAsync(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(sql, param, cancellationToken: cancellationToken));
    }

    private async Task<T?> _ExecuteScalarAsync<T>(
        string sql,
        object? param = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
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
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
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
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await connection.QueryFirstOrDefaultAsync<T>(
            new CommandDefinition(sql, param, cancellationToken: cancellationToken)
        );
    }

    private Task _TruncateTablesAsync(CancellationToken cancellationToken) =>
        _ExecuteAsync(
            """
            TRUNCATE TABLE headless.messaging_published;
            TRUNCATE TABLE headless.messaging_received;
            """,
            cancellationToken: cancellationToken
        );

    private static Task<IEnumerable<MediumMessage>> _ClaimRetryAsync(
        IDataStorage storage,
        string tableName,
        MessageLane lane
    ) =>
        (
            tableName is "messaging_published"
                ? storage.GetPublishedMessagesOfNeedRetryAsync(lane, AbortToken)
                : storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken)
        ).AsTask();

    private static List<string> _CollectPlanProperties(string explainJson, string propertyName)
    {
        List<string> values = [];
        using var doc = JsonDocument.Parse(explainJson);
        foreach (var planEntry in doc.RootElement.EnumerateArray())
        {
            if (planEntry.TryGetProperty("Plan", out var rootPlan))
            {
                _WalkPlanForProperty(rootPlan, propertyName, values);
            }
        }

        return values;
    }

    private static Task _InsertRetryRowAsync(
        NpgsqlConnection connection,
        string tableName,
        Guid id,
        short rawLane,
        string content,
        DateTimeOffset? nextRetryAt,
        string statusName = nameof(StatusName.Failed),
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? added = null
    )
    {
        var published = tableName is "messaging_published";
        var receivedColumns = published
            ? string.Empty
            : ", \"consumer_identity\", \"exception_info\", \"consumer_identity_hash\"";
        var receivedValues = published ? string.Empty : ", 'lane-contract-group', NULL, @ConsumerIdentityHash";
        var messageId = $"lane-contract-{id:N}";

        return connection.ExecuteAsync(
            $"""
            INSERT INTO headless.{tableName}
                ("id", "version", "name", "content", "intent_type", "retries", "inline_attempts", "added", "expires_at", "next_retry_at", "status_name", "message_id"{receivedColumns})
            VALUES
                (@Id, 'v1', @Name, @Content, @RawLane, 0, 0, @Added, @ExpiresAt, @NextRetryAt, @StatusName, @MessageId{receivedValues});
            """,
            new
            {
                Id = id,
                Name = published ? "lane-contract-published" : "lane-contract-received",
                Content = content,
                RawLane = rawLane,
                Added = added ?? nextRetryAt ?? expiresAt ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ExpiresAt = expiresAt,
                NextRetryAt = nextRetryAt,
                StatusName = statusName,
                MessageId = messageId,
                ConsumerIdentityHash = RelationalDataStorage.CreateConsumerIdentityHash(
                    "v1",
                    messageId,
                    rawLane,
                    "lane-contract-group"
                ),
            }
        );
    }

    private static Task<string> _ReadPersistedRowJsonAsync(NpgsqlConnection connection, string tableName, Guid id)
    {
        return connection.QuerySingleAsync<string>(
            $"""SELECT to_jsonb(message)::text FROM headless.{tableName} AS message WHERE "id" = @Id""",
            new { Id = id }
        );
    }

    private static void _WalkPlanForProperty(JsonElement plan, string propertyName, List<string> collector)
    {
        if (plan.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var str = value.GetString();
            if (!string.IsNullOrEmpty(str))
            {
                collector.Add(str);
            }
        }

        if (plan.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                _WalkPlanForProperty(child, propertyName, collector);
            }
        }
    }

    [Fact]
    public Task should_serialize_concurrent_keyed_admission_and_sequence_block_reads()
    {
        return VerifyKeyedAdmissionSerializesWithBlockReadsAsync(async cancellationToken =>
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await Eventually.UntilAsync(
                async token =>
                    await connection.ExecuteScalarAsync<long>(
                        new CommandDefinition(
                            """
                            SELECT COUNT(*)
                            FROM pg_locks
                            WHERE locktype = 'advisory'
                              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                              AND NOT granted;
                            """,
                            cancellationToken: token
                        )
                    ) >= 2,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(25),
                cancellationToken: cancellationToken,
                conditionExpression: "both concurrent keyed admission and sequence block check to wait on the advisory lock"
            );
        });
    }

    private static Task _WaitForAdvisoryLockWaiterAsync(
        NpgsqlConnection connection,
        int lockClassId,
        int lockObjectId,
        CancellationToken cancellationToken
    ) =>
        Eventually.UntilAsync(
            token =>
                connection.ExecuteScalarAsync<bool>(
                    new CommandDefinition(
                        """
                        SELECT EXISTS (
                            SELECT 1
                            FROM pg_locks
                            WHERE locktype = 'advisory'
                              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                              AND classid::bigint = @LockClassId
                              AND objid::bigint = @LockObjectId
                              AND NOT granted
                        );
                        """,
                        new { LockClassId = lockClassId, LockObjectId = lockObjectId },
                        cancellationToken: token
                    )
                ),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(25),
            cancellationToken: cancellationToken,
            conditionExpression: "the delayed-claim COMMIT to reach the deferred advisory lock"
        );

    private sealed class DelayedClaimState
    {
        public required string StatusName { get; init; }

        public short LeaseState { get; init; }

        public string? LeaseHolder { get; init; }
    }

    private sealed class PersistedLease
    {
        public required DateTime DatabaseTimeAfter { get; init; }

        public long LeaseGeneration { get; init; }

        public required DateTime LeaseExpiresAt { get; init; }

        public string? LeaseHolder { get; init; }
    }

    [Fact]
    public async Task should_use_partial_indexes_for_delayed_message_claim_with_literal_status_predicates()
    {
        var storage = (RelationalDataStorage)GetStorage();
        var delayedSql = storage.ClaimDelayedSqlForTest;
        var queuedSql = storage.ClaimStaleQueuedSqlForTest;

        delayedSql.Should().Contain("'Delayed'").And.NotContain("@DelayedStatusName");
        queuedSql.Should().Contain("'Queued'").And.NotContain("@QueuedStatusName");

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        // The planner weighs the rows and statistics it finds, and on a nearly empty table several indexes cost almost
        // the same, so rows other tests left behind could decide the plan. This mix outweighs them: mostly finished
        // rows, a delayed backlog that is mostly not due, and a few queued ones. The rollback removes it.
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO headless.messaging_published ("id","version","name","content","intent_type","retries","added","expires_at","status_name","message_id")
                SELECT gen_random_uuid(), 'v1', 'plan-test', '{}', (g % 2)::smallint, 0, now(),
                       now() + (g * seed.step - seed.lag) * interval '1 second', seed.status, 'plan-' || seed.status || g
                FROM (VALUES ('Succeeded', 5000, 17, 1000), ('Delayed', 1000, 30, 60), ('Queued', 200, 10, 3600))
                    AS seed(status, amount, step, lag), generate_series(1, seed.amount) g;
                ANALYZE headless.messaging_published;
                """,
                transaction: transaction,
                cancellationToken: AbortToken
            )
        );
        await connection.ExecuteAsync(
            new CommandDefinition(
                "SET LOCAL enable_seqscan = off;",
                transaction: transaction,
                cancellationToken: AbortToken
            )
        );

        async Task<string> explainAsync(string sql, string windowParam, TimeSpan window)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "EXPLAIN (FORMAT TEXT) " + sql;
            command.Parameters.AddWithValue("Version", "v1");
            command.Parameters.AddWithValue(windowParam, window);
            command.Parameters.AddWithValue("BatchSize", 100);
            command.Parameters.AddWithValue("ClaimDuration", TimeSpan.FromMinutes(5));
            command.Parameters.AddWithValue("ClaimHolder", "explain-node");

            var lines = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(AbortToken);
            while (await reader.ReadAsync(AbortToken))
            {
                lines.Add(reader.GetString(0));
            }

            return string.Join('\n', lines);
        }

        var delayedPlan = await explainAsync(delayedSql, "Lookahead", TimeSpan.FromMinutes(2));
        var queuedPlan = await explainAsync(queuedSql, "Lookback", TimeSpan.FromMinutes(1));

        await transaction.RollbackAsync(AbortToken);

        delayedPlan.Should().Contain("idx_messaging_published_delayed");
        queuedPlan.Should().Contain("idx_messaging_published_version_expires_at_queued");
    }

    #endregion
}
