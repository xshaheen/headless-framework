// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlInboxCollection>]
public sealed partial class PostgreSqlInboxOperationPolicyTests(PostgreSqlTestFixture fixture)
    : InboxOperationPolicyConformanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_apply_configured_timeout_to_blocked_history_queries(bool receipts)
    {
        await using var provider = _CreateProvider();
        var (storage, schema) = await _InitializeAsync(provider);
        provider.GetRequiredService<IOptions<MessagingOptions>>().Value.CommandTimeout = TimeSpan.FromSeconds(1);
        await storage.GetInboxOperationsApi().HoldAsync(_Request(Guid.NewGuid(), StatusName.Succeeded), AbortToken);
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        var table = receipts ? "messaging_inbox_operation_receipts" : "messaging_inbox_audit";

        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = await blocker.BeginTransactionAsync(AbortToken);
        await blocker.ExecuteScalarAsync(
            _Cmd($"""LOCK TABLE "{schema}"."{table}" IN ACCESS EXCLUSIVE MODE;""", transaction: transaction)
        );

        // The cancellation bound makes a missing command timeout fail without waiting for the driver's default.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        Func<Task> act = receipts
            ? async () => _ = await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, token)
            : async () => _ = await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, token);
        await act.Should().ThrowAsync<NpgsqlException>().Where(ex => ex.InnerException is TimeoutException);
    }

    [Theory]
    [InlineData(-365)]
    [InlineData(365)]
    public async Task should_use_database_history_clock_and_exact_cutoff(int skewDays)
    {
        await using var provider = _CreateProvider(
            new FakeTimeProvider((await _GetDatabaseUtcNowAsync()).AddDays(skewDays))
        );
        var (storage, schema) = await _InitializeAsync(provider);
        await storage.GetInboxOperationsApi().HoldAsync(_Request(Guid.NewGuid(), StatusName.Succeeded), AbortToken);
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(0);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken)).Should().Be(0);

        var alignSql = $"""
            UPDATE "{schema}"."messaging_inbox_audit" SET "created_at"=@Audit;
            UPDATE "{schema}"."messaging_inbox_operation_receipts" SET "created_at"=@Receipt;
            """;
        await _ExecuteAsync(
            alignSql,
            new { Audit = cutoffs.OperatorAudit, Receipt = cutoffs.OperatorReceipt.AddSeconds(1) }
        );
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(1);
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken)).Should().Be(0);

        await _ExecuteAsync(alignSql, new { Audit = cutoffs.OperatorAudit, Receipt = cutoffs.OperatorReceipt });
        (await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_create_history_indexes_and_keep_them_on_reentry()
    {
        await using var provider = _CreateProvider();
        var (_, schema) = await _InitializeAsync(provider);
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        var count = await _ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pg_indexes WHERE schemaname=@Schema AND indexname IN ('idx_messaging_inbox_receipts_type_created','idx_messaging_inbox_audit_type_created','idx_messaging_inbox_audit_operation');",
            new { Schema = schema }
        );
        count.Should().Be(3L);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_serialize_receipt_deletion_with_operation_replay(bool conflict)
    {
        await using var provider = _CreateProvider();
        var (storage, schema) = await _InitializeAsync(provider);
        var request = _Request(Guid.NewGuid(), StatusName.Succeeded);
        await storage.GetInboxOperationsApi().HoldAsync(request, AbortToken);
        await AgeHistoryAsync(provider, TimeSpan.FromDays(100));
        var cutoffs = await storage.GetInboxHistoryRetentionCutoffsAsync(AbortToken);
        (await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, AbortToken)).Should().Be(1);

        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = await blocker.BeginTransactionAsync(AbortToken);
        await blocker.ExecuteAsync(
            _Cmd(
                "SELECT pg_advisory_xact_lock(hashtextextended('headless.messaging.inbox.operation.' || @OperationId::text,0));",
                new { request.OperationId },
                transaction
            )
        );

        var deletion = storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken).AsTask();
        var mutation = storage
            .GetInboxOperationsApi()
            .HoldAsync(conflict ? request with { Reason = "conflicting replay" } : request, AbortToken)
            .AsTask();
        try
        {
            var overlapped = await _WaitForBlockedSessionsAsync(
                "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND @Blocker = ANY(pg_blocking_pids(pid));",
                new { Blocker = blocker.ProcessID }
            );
            overlapped
                .Should()
                .BeTrue("receipt deletion and the public operation must both wait on the operation identity lock");
        }
        finally
        {
            await transaction.CommitAsync(AbortToken);
            await Task.WhenAll(deletion, mutation);
        }

        var result = await mutation;
        (await deletion).Should().Be(conflict && result.IsReplay ? 0 : 1);
        result
            .Outcome.Should()
            .Be(conflict && result.IsReplay ? InboxOperationOutcome.OperationConflict : InboxOperationOutcome.NotFound);
        var (orphanAudits, receiptCount) = await blocker.QuerySingleAsync<(long OrphanAudits, long ReceiptCount)>(
            _Cmd(
                $"""
                SELECT
                    (SELECT COUNT(*) FROM "{schema}"."messaging_inbox_audit" a
                     LEFT JOIN "{schema}"."messaging_inbox_operation_receipts" r ON r."operation_id"=a."operation_id"
                     WHERE r."operation_id" IS NULL) AS "OrphanAudits",
                    (SELECT COUNT(*) FROM "{schema}"."messaging_inbox_operation_receipts") AS "ReceiptCount";
                """
            )
        );
        orphanAudits.Should().Be(0L);
        receiptCount.Should().Be(result.IsReplay && !conflict ? 0L : 1L);
    }

    protected override Task AgeHistoryAsync(ServiceProvider provider, TimeSpan age) =>
        _ExecuteAsync(
            $"""
            UPDATE "{_GetSchema(provider)}"."messaging_inbox_operation_receipts" SET "created_at"="created_at"-@Age;
            UPDATE "{_GetSchema(provider)}"."messaging_inbox_audit" SET "created_at"="created_at"-@Age;
            """,
            new { Age = age }
        );

    protected override async Task ExpireGenerationAsync(ServiceProvider provider, Guid storageId)
    {
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        var affected = await _ExecuteAsync(
            $"""UPDATE {table} SET "effective_expires_at"=clock_timestamp()-INTERVAL '1 second' WHERE "id"=@Id;""",
            new { Id = storageId }
        );
        affected.Should().Be(1);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_use_store_clock_for_orphan_operation_claims(MessageLane lane)
    {
        var clock = new FakeTimeProvider((await _GetDatabaseUtcNowAsync()).AddDays(30));
        await using var provider = _CreateProvider(clock);
        var (storage, _) = await _InitializeAsync(provider);
        var message = await _PrepareDeferredOrphanAsync(storage, lane);
        await _LeaseAsync(storage, message);
        var operations = storage.GetInboxOperationsApi();
        var incarnation = message.InboxGeneration!.IncarnationId;
        (await operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Active);

        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        var affected = await _ExecuteAsync(
            $"""UPDATE {table} SET "lease_expires_at"=clock_timestamp()-INTERVAL '1 second', "next_retry_at"=clock_timestamp()-INTERVAL '1 second' WHERE "id"=@Id;""",
            new { Id = message.StorageId }
        );
        affected.Should().Be(1);
        clock.AdjustTime((await _GetDatabaseUtcNowAsync()).AddDays(-30));
        (await operations.HoldAsync(_Request(incarnation, StatusName.Scheduled), AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        // Retry due times use the scheduling clock; only ownership decisions were under skew.
        clock.AdjustTime(await _GetDatabaseUtcNowAsync());
        var recovered = (await storage.GetReceivedInboxOrphansOfNeedRetryAsync(lane, null, AbortToken))
            .Should()
            .ContainSingle()
            .Which;
        (await storage.ConfirmReceivedInboxRoutableAsync(recovered, AbortToken)).Should().BeTrue();
        (await storage.ChangeReceiveStateAsync(recovered, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        var rows = await operations.QueryAsync(
            new InboxGenerationQuery { IncarnationId = incarnation },
            _Authorization(),
            AbortToken
        );
        rows.Items.Should().ContainSingle().Which.IsHeld.Should().BeTrue();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_serialize_blocked_recovery_claim_and_orphan_purge(MessageLane lane)
    {
        await using var provider = _CreateProvider();
        var (storage, _) = await _InitializeAsync(provider);
        var message = await _PrepareDeferredOrphanAsync(storage, lane);
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();

        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = await blocker.BeginTransactionAsync(AbortToken);
        await blocker.ExecuteScalarAsync(
            _Cmd(
                $"""SELECT "id" FROM {table} WHERE "id"=@Id FOR UPDATE;""",
                new { Id = message.StorageId },
                transaction
            )
        );

        var claim = storage
            .LeaseReceiveAndReserveAttemptAsync(message, TimeSpan.FromMinutes(5), message.InlineAttempts, AbortToken)
            .AsTask();
        var purge = storage
            .GetInboxOperationsApi()
            .PurgeAsync(_Request(message.InboxGeneration!.IncarnationId, StatusName.Scheduled), AbortToken)
            .AsTask();
        try
        {
            var blocked = await _WaitForBlockedSessionsAsync(
                "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0 AND POSITION(@Table IN query) > 0;",
                new { Table = table }
            );
            blocked.Should().BeTrue("both operations must overlap while waiting for the locked generation");
        }
        finally
        {
            await transaction.CommitAsync(AbortToken);
            await Task.WhenAll(claim, purge);
        }

        await _AssertRecoveryPurgeAsync(storage, message, claim, purge);
    }

    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
        setup.ConfigureStorage(storage => storage.Schema = $"inbox_policy_{Guid.NewGuid():N}");
        setup.UsePostgreSql(fixture.ConnectionString);
    }

    private static CommandDefinition _Cmd(string sql, object? param = null, NpgsqlTransaction? transaction = null) =>
        new(sql, param, transaction: transaction, cancellationToken: AbortToken);

    private static string _GetSchema(ServiceProvider provider) =>
        provider.GetRequiredService<IOptions<MessagingStorageOptions>>().Value.Schema;

    private static async Task<(IDataStorage Storage, string Schema)> _InitializeAsync(ServiceProvider provider)
    {
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        return (provider.GetRequiredService<IDataStorage>(), _GetSchema(provider));
    }

    private static async Task<MediumMessage> _PrepareDeferredOrphanAsync(IDataStorage storage, MessageLane lane)
    {
        var message = await _AdmitAsync(storage, lane);
        await _LeaseAsync(storage, message);
        (await storage.DeferReceivedInboxOrphanAsync(message, AbortToken)).Should().BeTrue();
        return message;
    }

    private async Task<int> _ExecuteAsync(string sql, object? param = null)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        return await connection.ExecuteAsync(_Cmd(sql, param));
    }

    private async Task<DateTimeOffset> _GetDatabaseUtcNowAsync() =>
        new(await _ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()"), TimeSpan.Zero);

    private async Task<T?> _ExecuteScalarAsync<T>(string sql, object? param = null)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        return await connection.ExecuteScalarAsync<T>(_Cmd(sql, param));
    }

    private async Task<bool> _WaitForBlockedSessionsAsync(string sql, object param)
    {
        await using var observer = new NpgsqlConnection(fixture.ConnectionString);
        await observer.OpenAsync(AbortToken);

        try
        {
            await Eventually.UntilAsync(
                async _ => await observer.ExecuteScalarAsync<long>(_Cmd(sql, param)) >= 2,
                timeout: TimeSpan.FromSeconds(5),
                interval: TimeSpan.FromMilliseconds(20),
                cancellationToken: AbortToken
            );

            return true;
        }
        catch (TimeoutException)
        {
            // The caller asserts on the result, so its message carries what was observed instead of the timeout.
            return false;
        }
    }
}
