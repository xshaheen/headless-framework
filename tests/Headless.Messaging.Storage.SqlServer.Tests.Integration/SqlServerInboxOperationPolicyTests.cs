// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.SqlServer;
using Headless.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

[Collection<SqlServerInboxCollection>]
public sealed class SqlServerInboxOperationPolicyTests(SqlServerTestFixture fixture)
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
        var table = receipts ? "MessagingInboxOperationReceipts" : "MessagingInboxAudit";

        await using var blocker = new SqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(AbortToken);
        await blocker.ExecuteScalarAsync(
            _Cmd($"SELECT COUNT(*) FROM [{schema}].[{table}] WITH (TABLOCKX,HOLDLOCK);", transaction: transaction)
        );

        // The cancellation bound makes a missing command timeout fail without waiting for the driver's default.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        Func<Task> act = receipts
            ? async () => _ = await storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, token)
            : async () => _ = await storage.DeleteExpiredInboxAuditsAsync(cutoffs, 1, token);
        await act.Should().ThrowAsync<SqlException>().Where(ex => ex.Number == -2);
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
            UPDATE [{schema}].[MessagingInboxAudit] SET [CreatedAt]=@Audit;
            UPDATE [{schema}].[MessagingInboxOperationReceipts] SET [CreatedAt]=@Receipt;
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
        var count = await _ExecuteScalarAsync<int>(
            // Index names repeat in every schema, so scope the count to this schema's history tables.
            $"""
            SELECT COUNT(*) FROM sys.indexes WHERE name IN (@Receipts,@Audits,@Operation)
              AND object_id IN (OBJECT_ID(N'[{schema}].[MessagingInboxOperationReceipts]'), OBJECT_ID(N'[{schema}].[MessagingInboxAudit]'));
            """,
            new
            {
                Receipts = "IX_MessagingInboxOperationReceipts_Type_CreatedAt",
                Audits = "IX_MessagingInboxAudit_Type_CreatedAt",
                Operation = "IX_MessagingInboxAudit_Operation",
            }
        );
        count.Should().Be(3);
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

        await using var blocker = new SqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(AbortToken);
        var lockResult = await blocker.ExecuteScalarAsync<int>(
            _Cmd(
                "DECLARE @Result int; EXEC @Result=sp_getapplock @Resource=@Resource,@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000; SELECT @Result;",
                new { Resource = $"headless.messaging.inbox.operation.{request.OperationId:D}" },
                transaction
            )
        );
        lockResult.Should().BeGreaterThanOrEqualTo(0);

        var deletion = storage.DeleteExpiredInboxReceiptsAsync(cutoffs, 1, AbortToken).AsTask();
        var mutation = storage
            .GetInboxOperationsApi()
            .HoldAsync(conflict ? request with { Reason = "conflicting replay" } : request, AbortToken)
            .AsTask();
        try
        {
            // SQL Server may report a queued application-lock waiter as blocked by the earlier waiter.
            var overlapped = await _WaitForBlockedSessionsAsync(
                """
                WITH blocked AS (
                    SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id=@Blocker
                    UNION ALL
                    SELECT r.session_id FROM sys.dm_exec_requests r
                    INNER JOIN blocked b ON r.blocking_session_id=b.session_id
                ) SELECT COUNT(DISTINCT session_id) FROM blocked OPTION (MAXRECURSION 16);
                """,
                new { Blocker = blocker.ServerProcessId }
            );
            var graph = await _ExecuteScalarAsync<string>(
                """
                SELECT COALESCE(STRING_AGG(CONVERT(nvarchar(max),CONCAT(session_id,':',blocking_session_id,':',wait_type)),N';'),N'no waiters')
                FROM sys.dm_exec_requests WHERE wait_type IS NOT NULL AND database_id=DB_ID();
                """
            );
            Logger.LogInformation(
                "Operation-lock blocker {Blocker}; session:blocker:wait graph {Graph}",
                blocker.ServerProcessId,
                graph
            );
            overlapped
                .Should()
                .BeTrue(
                    $"both operations must wait on operation-lock owner {blocker.ServerProcessId}; observed session:blocker:wait graph {graph}"
                );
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
        var (orphanAudits, receiptCount) = await blocker.QuerySingleAsync<(int OrphanAudits, int ReceiptCount)>(
            _Cmd(
                $"""
                SELECT
                    (SELECT COUNT(*) FROM [{schema}].[MessagingInboxAudit] a
                     LEFT JOIN [{schema}].[MessagingInboxOperationReceipts] r ON r.[OperationId]=a.[OperationId]
                     WHERE r.[OperationId] IS NULL) AS OrphanAudits,
                    (SELECT COUNT(*) FROM [{schema}].[MessagingInboxOperationReceipts]) AS ReceiptCount;
                """
            )
        );
        orphanAudits.Should().Be(0);
        receiptCount.Should().Be(result.IsReplay && !conflict ? 0 : 1);
    }

    protected override Task AgeHistoryAsync(ServiceProvider provider, TimeSpan age) =>
        _ExecuteAsync(
            $"""
            UPDATE [{_GetSchema(
                provider
            )}].[MessagingInboxOperationReceipts] SET [CreatedAt]=DATEADD(second,-@Age,[CreatedAt]);
            UPDATE [{_GetSchema(provider)}].[MessagingInboxAudit] SET [CreatedAt]=DATEADD(second,-@Age,[CreatedAt]);
            """,
            new { Age = (int)age.TotalSeconds }
        );

    protected override async Task ExpireGenerationAsync(ServiceProvider provider, Guid storageId)
    {
        var table = provider.GetRequiredService<IStorageTableNames>().GetReceivedTableName();
        var affected = await _ExecuteAsync(
            $"UPDATE {table} SET [EffectiveExpiresAt]=DATEADD(second,-1,SYSUTCDATETIME()) WHERE [Id]=@Id;",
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
            $"UPDATE {table} SET [LeaseExpiresAt]=DATEADD(second,-1,SYSUTCDATETIME()),[NextRetryAt]=DATEADD(second,-1,SYSUTCDATETIME()) WHERE [Id]=@Id;",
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

        await using var blocker = new SqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(AbortToken);
        await blocker.ExecuteScalarAsync(
            _Cmd(
                $"SELECT [Id] FROM {table} WITH (UPDLOCK,HOLDLOCK) WHERE [Id]=@Id;",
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
            // The table name is the default one every run of this suite uses, so the database filter keeps a blocked
            // request of another run on the same server from counting.
            var blocked = await _WaitForBlockedSessionsAsync(
                "SELECT COUNT(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.blocking_session_id > 0 AND r.database_id = DB_ID() AND CHARINDEX(@Table,t.text) > 0;",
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
        setup.UseSqlServer(fixture.ConnectionString);
    }

    private static CommandDefinition _Cmd(string sql, object? param = null, SqlTransaction? transaction = null) =>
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
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        return await connection.ExecuteAsync(_Cmd(sql, param));
    }

    private async Task<DateTimeOffset> _GetDatabaseUtcNowAsync() =>
        new(await _ExecuteScalarAsync<DateTime>("SELECT SYSUTCDATETIME()"), TimeSpan.Zero);

    private async Task<T?> _ExecuteScalarAsync<T>(string sql, object? param = null)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        return await connection.ExecuteScalarAsync<T>(_Cmd(sql, param));
    }

    private async Task<bool> _WaitForBlockedSessionsAsync(string sql, object param)
    {
        await using var observer = new SqlConnection(fixture.ConnectionString);
        await observer.OpenAsync(AbortToken);

        try
        {
            await Eventually.UntilAsync(
                async _ => await observer.ExecuteScalarAsync<int>(_Cmd(sql, param)) >= 2,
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
