// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Text;
using Headless.Checks;
using Headless.Fencing;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>
/// Shared relational notification send-ledger store over <see cref="ISqlDialect"/> and <see cref="FencedRows"/>.
/// Used by both <c>Headless.Notifications.PostgreSql</c> and <c>Headless.Notifications.SqlServer</c>.
/// </summary>
#pragma warning disable CA2100 // SQL text is rendered once from validated table/column identifiers and dialect primitives; values are bound as parameters.
internal sealed class RelationalNotificationLedgerStore : INotificationLedgerStore
{
    private const string _AbandonedLeaseKind = "AbandonedLease";
    private const string _AbandonedLeaseError = "Send lease expired before the attempt completed; outcome is unknown.";
    private const string _AbandonedPendingKind = "Abandoned";
    private const string _AbandonedPendingError =
        "Notification remained unsent past its abandonment deadline or expiration.";
    private const string _ExpiredBeforeSendKind = "Expired";
    private const string _ExpiredBeforeSendError = "Notification expired before delivery was attempted.";

    private readonly RelationalNotificationsStorage _storage;
    private readonly ISqlDialect _dialect;
    private readonly NotificationLedgerTable _t;
    private readonly FencedRowTable<Guid> _leases;
    private readonly string _insertIfAbsentSql;
    private readonly string _deleteUnclaimedPendingSql;
    private readonly string _lockByIdForClaimSql;
    private readonly string _markExpiredBeforeSendSql;
    private readonly string _incrementAttemptSql;
    private readonly string _lockByCallbackTokenSql;
    private readonly string _lockByProviderMessageIdSql;
    private readonly string _applyCallbackSql;
    private readonly string _cancelSql;
    private readonly string _countCancelRequestedSql;
    private readonly string _sweepIdlePendingSql;
    private readonly string _purgeTerminalSql;
    private readonly string _raiseFailureSet;
    private readonly string _listPendingFailuresSql;
    private readonly string _clearPendingFailureSql;
    private readonly string _selectAllColumns;
    private readonly string _readTable;
    private readonly string _getByIdSql;
    private readonly string _getSendStatusSql;
    private readonly string _getByKeySql;

    public RelationalNotificationLedgerStore(RelationalNotificationsStorage storage)
    {
        _storage = Argument.IsNotNull(storage);
        _dialect = storage.Dialect;
        _t = storage.Table;
        _leases = storage.Table.CreateLeaseTable(storage.Dialect, storage.CommandTimeoutSeconds);

        const string now = SqlDialectTokens.Now;
        var t = _t;
        var idle = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Idle);
        var active = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Active);
        var settled = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Settled);
        var pending = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Pending);
        var sent = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Sent);
        var retrying = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Retrying);
        var failed = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Failed);
        var unknown = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Unknown);
        var denied = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Denied);
        var cancelled = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Cancelled);

        _insertIfAbsentSql = _dialect.Render(
            new SqlInsertIfAbsent(
                t.Table,
                t.NaturalKeyColumns,
                [
                    t.Id,
                    t.NotificationType,
                    t.TemplateCode,
                    t.Locale,
                    t.SendStatus,
                    t.DeliveryStatus,
                    t.DenialReason,
                    t.CallbackToken,
                    t.AttemptCount,
                    t.CreatedAt,
                    t.UpdatedAt,
                    t.ExpiresAt,
                    t.LeaseGeneration,
                    t.LeaseState,
                    t.LeaseTakeoverCount,
                    t.SenderName,
                    t.IsCritical,
                    t.ReferenceKind,
                    t.ReferenceId,
                    t.DueAt,
                ],
                [
                    "@SendId",
                    "@NotificationType",
                    "@TemplateCode",
                    "@Locale",
                    "@SendStatus",
                    "0",
                    "@DenialReason",
                    "@CallbackToken",
                    "0",
                    now,
                    now,
                    "@ExpiresAt",
                    "0",
                    idle,
                    "0",
                    "@SenderName",
                    "@IsCritical",
                    "@ReferenceKind",
                    "@ReferenceId",
                    $"CASE WHEN @DueAt > {now} THEN @DueAt ELSE {now} END",
                ],
                [t.Id]
            )
        );

        _deleteUnclaimedPendingSql =
            $"DELETE FROM {t.Table} WHERE {t.Id} = @SendId AND {t.SendStatus} = {pending} AND {t.LeaseState} = {idle} AND {t.AttemptCount} = 0;";

        _lockByIdForClaimSql =
            _dialect.Render(
                new SqlLockedRead(
                    t.Table,
                    t.IdKeyColumns,
                    [
                        t.TenantId,
                        t.EventId,
                        t.Channel,
                        t.RecipientKind,
                        t.RecipientId,
                        t.SendStatus,
                        t.ExpiresAt,
                        t.AttemptCount,
                        t.LeaseState,
                        t.LeaseExpiresAt,
                        t.NotificationType,
                        t.TemplateCode,
                        t.Locale,
                        t.CallbackToken,
                        t.SenderName,
                        t.IsCritical,
                        t.ReferenceKind,
                        t.ReferenceId,
                        t.DueAt,
                    ]
                )
            ) + _dialect.Render(new SqlClockedStatement($"SELECT {now};"));

        _markExpiredBeforeSendSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {t.Table} SET {t.SendStatus} = {failed}, {t.FailureKind} = @FailureKind, {t.FailureError} = @FailureError, {t.FailureCode} = NULL, {t.UpdatedAt} = {now} WHERE {t.Id} = @SendId AND {t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active};"
            )
        );

        _incrementAttemptSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {t.Table} SET {t.AttemptCount} = {t.AttemptCount} + 1, {t.UpdatedAt} = {now} WHERE {t.Id} = @SendId AND {t.LeaseGeneration} = @Generation;"
            )
        );

        string[] callbackColumns =
        [
            t.Id,
            t.DeliveryStatus,
            t.ProviderMessageId,
            t.TenantId,
            t.EventId,
            t.Channel,
            t.RecipientKind,
            t.RecipientId,
            t.DeliveryFailureCode,
            t.ReferenceKind,
            t.ReferenceId,
            t.RaisedFailures,
        ];

        _lockByCallbackTokenSql = _dialect.Render(
            new SqlLockedRead(
                t.Table,
                [new(t.Channel, "Channel"), new(t.CallbackToken, "CallbackToken")],
                callbackColumns,
                KeyPredicate: $"{t.CallbackToken} IS NOT NULL"
            )
        );

        _lockByProviderMessageIdSql = _dialect.Render(
            new SqlLockedRead(
                t.Table,
                [new(t.TenantId, "TenantId"), new(t.Channel, "Channel"), new(t.ProviderMessageId, "ProviderMessageId")],
                callbackColumns,
                KeyPredicate: $"{t.ProviderMessageId} IS NOT NULL"
            )
        );

        // Every expression reads the row as it was before the update, so the order of the three does not matter.
        var newFailure = $"(@RaisedFailure & (~{t.RaisedFailures}))";
        _raiseFailureSet =
            $"{t.RaisedFailures} = ({t.RaisedFailures} | @RaisedFailure), {t.PendingFailures} = ({t.PendingFailures} | {newFailure}), {t.FailureOccurredAt} = CASE WHEN {newFailure} = 0 THEN {t.FailureOccurredAt} WHEN {t.PendingFailures} = 0 OR @RaisedFailureAt < {t.FailureOccurredAt} THEN @RaisedFailureAt ELSE {t.FailureOccurredAt} END";

        _applyCallbackSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {t.Table} SET {t.DeliveryStatus} = CASE WHEN @NextDeliveryStatus > {t.DeliveryStatus} THEN @NextDeliveryStatus ELSE {t.DeliveryStatus} END, {t.DeliveryFailureCode} = CASE WHEN @NextDeliveryStatus > {t.DeliveryStatus} OR (@NextDeliveryStatus = {t.DeliveryStatus} AND {newFailure} <> 0) THEN @DeliveryFailureCode ELSE {t.DeliveryFailureCode} END, {t.ProviderMessageId} = COALESCE({t.ProviderMessageId}, @ProviderMessageId), {t.DeliveredAt} = CASE WHEN @IsDelivered = 1 AND {t.DeliveredAt} IS NULL THEN COALESCE(@OccurredAt, {now}) ELSE {t.DeliveredAt} END, {t.LastCallbackAt} = {now}, {t.UpdatedAt} = {now}, {_raiseFailureSet} WHERE {t.Id} = @SendId;"
            )
        );

        // Leaves updated_at alone, so a send's retention window does not depend on when its failure was queued.
        _clearPendingFailureSql =
            $"UPDATE {t.Table} SET {t.PendingFailures} = ({t.PendingFailures} & (~@QueuedFailure)) WHERE {t.Id} = @SendId;";

        // One update decides both outcomes, so a claim cannot slip in between reading the lease and writing the status.
        // It takes no update-lock hint: SQL Server would keep the locks of the reference's finished sends too.
        // IS NOT NULL repeats the filter of the reference index, which SQL Server needs to see to use it.
        var ofReference =
            $"{t.ReferenceKind} = @ReferenceKind AND {t.ReferenceId} = @ReferenceId AND {t.ReferenceId} IS NOT NULL AND {t.TenantId} = @TenantId AND {t.SendStatus} IN ({pending}, {retrying})";
        // SQL Server takes a hint for an update's target only in a FROM clause; PostgreSQL would read one as a
        // self-join.
        var updateSource = storage.ReferenceSeekSource is { } source ? $" FROM {source}" : string.Empty;
        _cancelSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {t.Table} SET {t.SendStatus} = CASE WHEN {t.LeaseState} = {active} THEN {t.SendStatus} ELSE {cancelled} END, {t.CancelRequested} = CASE WHEN {t.LeaseState} = {active} THEN {_dialect.BooleanLiteral(value: true)} ELSE {t.CancelRequested} END, {t.LeaseState} = CASE WHEN {t.LeaseState} <> {active} AND {t.LeaseGeneration} > 0 THEN {settled} ELSE {t.LeaseState} END, {t.UpdatedAt} = {now}{updateSource} WHERE {ofReference};"
            )
        );

        // The update above wrote every row this reads, so the same transaction sees each of them settled.
        _countCancelRequestedSql =
            $"SELECT COUNT(*) FROM {storage.ReferenceSeekSource ?? t.Table} WHERE {ofReference} AND {t.CancelRequested} = {_dialect.BooleanLiteral(value: true)};";

        // Sweeps unclaimed Pending/Retrying rows that stayed due for AbandonmentTimeout or expired. The first condition
        // is implied by both others; it bounds the index seek, so sends planned for later are never read.
        // Rows with an active lease belong to Phase A (FencedRows.AbandonExpiredAsync -> Unknown).
        _sweepIdlePendingSql = _dialect.Render(
            new SqlClaimNext(
                t.Table,
                [t.Id],
                $"({t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active} AND {t.DueAt} <= {now} AND ({t.DueAt} <= {_dialect.ShiftByDuration(now, "AbandonmentTimeout", subtract: true)} OR ({t.ExpiresAt} IS NOT NULL AND {t.ExpiresAt} <= {now})))",
                [t.DueAt, t.Id],
                $"{t.SendStatus} = {failed}, {t.LeaseState} = CASE WHEN {t.LeaseGeneration} > 0 THEN {settled} ELSE {t.LeaseState} END, {t.FailureKind} = @AbandonedKind, {t.FailureError} = @AbandonedError, {t.FailureCode} = NULL, {t.UpdatedAt} = {now}",
                [t.Id],
                "BatchSize",
                Seek: true
            )
        );

        _purgeTerminalSql = _dialect.Render(
            new SqlDeleteBatch(
                t.Table,
                [t.Id],
                $"{t.SendStatus} IN ({sent}, {failed}, {unknown}, {denied}, {cancelled}) AND {t.LeaseState} <> {active} AND {t.UpdatedAt} <= {_dialect.ShiftByDuration(now, "Retention", subtract: true)}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );

        _selectAllColumns = string.Join(", ", t.AllSelectColumns);
        _readTable = _dialect.ReadWithoutWaiting(t.Table);
        _listPendingFailuresSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {t.Id}, {t.TenantId}, {t.EventId}, {t.Channel}, {t.RecipientKind}, {t.RecipientId}, {t.ReferenceKind}, {t.ReferenceId}, {t.PendingFailures}, {t.FailureOccurredAt}, {t.DeliveryStatus}, {t.FailureCode}, {t.DeliveryFailureCode} FROM {_readTable} WHERE {t.PendingFailures} > 0 AND {t.UpdatedAt} <= {_dialect.ShiftByDuration(now, "OlderThan", subtract: true)} ORDER BY {t.UpdatedAt}, {t.Id} {_dialect.Limit("BatchSize")};"
            )
        );
        // Point lookups by ID or natural key must not skip locked rows (READPAST would report an existing row as missing).
        var pointReadTable = _dialect.ReadWithoutHoldingLock(t.Table);
        _getByIdSql = $"SELECT {_selectAllColumns} FROM {pointReadTable} WHERE {t.Id} = @SendId;";
        _getSendStatusSql = $"SELECT {t.SendStatus} FROM {pointReadTable} WHERE {t.Id} = @SendId;";
        _getByKeySql =
            $"SELECT {_selectAllColumns} FROM {pointReadTable} WHERE {t.TenantId} = @TenantId AND {t.EventId} = @EventId AND {t.Channel} = @Channel AND {t.RecipientKind} = @RecipientKind AND {t.RecipientId} = @RecipientId;";
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            _storage,
            static storage => storage.CreateConnection(),
            connection,
            _storage.PackageName,
            UnitOfWorkNotificationsFeature.Operation
        );
    }

    public async ValueTask<NotificationLedgerInsertResult> TryInsertAsync(
        NotificationLedgerInsertRequest entry,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(entry);

        if (unitOfWork is not null)
        {
            var (connection, transaction) = _RequireLive(unitOfWork);

            return await _InsertOnceAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        }

        return await SqlAutonomousTransaction
            .RunAsync(
                "notifications.insert",
                _storage.CreateConnection,
                (connection, transaction, ct) => _InsertOnceAsync(connection, transaction, entry, ct),
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<bool> TryDeleteUnclaimedPendingAsync(Guid sendId, CancellationToken cancellationToken)
    {
        return SqlAutonomousTransaction.RunAsync(
            "notifications.delete_unclaimed",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                await using var command = _CreateCommand(connection, transaction, _deleteUnclaimedPendingSql);
                _dialect.AddParameter(command, "SendId", SqlColumnType.Guid, sendId);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationClaimResult> ClaimForSendAsync(
        Guid sendId,
        TimeSpan leaseDuration,
        string holder,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(leaseDuration);
        Argument.IsNotNullOrWhiteSpace(holder);
        Argument.HasMaxLength(holder, FencingFieldLimits.HolderMaxLength);
        Argument.IsPortableKey(holder);

        return SqlAutonomousTransaction.RunAsync(
            "notifications.claim",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                NotificationLedgerKey key;
                NotificationClaimedSend send;
                NotificationSendStatus status;
                DateTimeOffset? expiresAt;
                int attemptCount;
                RowLeaseState leaseState;
                DateTimeOffset? leaseExpiresAt;
                DateTimeOffset dueAt;
                DateTimeOffset now;

                await using (var lockCommand = _CreateCommand(connection, transaction, _lockByIdForClaimSql))
                {
                    _dialect.AddParameter(lockCommand, "SendId", SqlColumnType.Guid, sendId);

                    await using var reader = await lockCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return new NotificationClaimResult { Status = NotificationClaimStatus.NotFound };
                    }

                    key = new NotificationLedgerKey
                    {
                        TenantId = reader.GetString(0),
                        EventId = reader.GetString(1),
                        Channel = reader.GetString(2),
                        RecipientKind = reader.GetString(3),
                        RecipientId = reader.GetString(4),
                    };
                    status = (NotificationSendStatus)reader.GetInt16(5);
                    expiresAt = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(6, ct).ConfigureAwait(false);
                    attemptCount = reader.GetInt32(7);
                    leaseState = (RowLeaseState)reader.GetInt16(8);
                    leaseExpiresAt = await reader.IsDBNullAsync(9, ct).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(9, ct).ConfigureAwait(false);

                    send = new NotificationClaimedSend
                    {
                        Key = key,
                        NotificationType = reader.GetString(10),
                        TemplateCode = reader.GetString(11),
                        Locale = await reader.IsDBNullAsync(12, ct).ConfigureAwait(false) ? null : reader.GetString(12),
                        CallbackToken = await reader.IsDBNullAsync(13, ct).ConfigureAwait(false)
                            ? null
                            : reader.GetString(13),
                        SenderName = await reader.IsDBNullAsync(14, ct).ConfigureAwait(false)
                            ? null
                            : reader.GetString(14),
                        IsCritical = reader.GetBoolean(15),
                        ExpiresAt = expiresAt,
                        Reference = _ReadReference(reader, 16),
                    };
                    dueAt = await reader.GetFieldValueAsync<DateTimeOffset>(18, ct).ConfigureAwait(false);

                    await reader.NextResultAsync(ct).ConfigureAwait(false);
                    await reader.ReadAsync(ct).ConfigureAwait(false);
                    now = await reader.GetFieldValueAsync<DateTimeOffset>(0, ct).ConfigureAwait(false);
                }

                if (NotificationDeliveryStatusRules.IsTerminalSendStatus(status))
                {
                    return new NotificationClaimResult
                    {
                        Status = NotificationClaimStatus.AlreadyTerminal,
                        SendId = sendId,
                        CurrentSendStatus = status,
                        Key = key,
                    };
                }

                // Refuse any already-active lease immediately, even when the same process/holder retries concurrently:
                // FencedRows.GrantAsync treats same-holder grants as idempotent re-grants, which would permit duplicate
                // concurrent provider calls on one host.
                if (leaseState == RowLeaseState.Active)
                {
                    var isLive = leaseExpiresAt is { } leaseExpiry && leaseExpiry > now;

                    return new NotificationClaimResult
                    {
                        Status = isLive ? NotificationClaimStatus.Held : NotificationClaimStatus.ExpiredLease,
                        SendId = sendId,
                        CurrentSendStatus = status,
                        Key = key,
                    };
                }

                if (expiresAt is { } expiry && expiry <= now && leaseState != RowLeaseState.Active)
                {
                    await using var expireCommand = _CreateCommand(connection, transaction, _markExpiredBeforeSendSql);
                    _dialect.AddParameter(expireCommand, "SendId", SqlColumnType.Guid, sendId);
                    _dialect.AddParameter(
                        expireCommand,
                        "FailureKind",
                        SqlColumnType.Text(NotificationFieldLimits.FailureKindMaxLength),
                        _ExpiredBeforeSendKind
                    );
                    _dialect.AddParameter(
                        expireCommand,
                        "FailureError",
                        SqlColumnType.Text(NotificationFieldLimits.FailureErrorMaxLength),
                        _ExpiredBeforeSendError
                    );
                    await expireCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                    return new NotificationClaimResult
                    {
                        Status = NotificationClaimStatus.ExpiredBeforeSend,
                        SendId = sendId,
                        AttemptCount = attemptCount,
                        CurrentSendStatus = NotificationSendStatus.Failed,
                        Key = key,
                        Send = send,
                    };
                }

                // A Retrying send is due since its last attempt, and its delivery waited out the back-off already.
                if (status == NotificationSendStatus.Pending && NotificationSendSchedule.IsTooEarly(dueAt - now))
                {
                    return new NotificationClaimResult
                    {
                        Status = NotificationClaimStatus.NotDue,
                        SendId = sendId,
                        CurrentSendStatus = status,
                        DueIn = dueAt - now,
                        Key = key,
                    };
                }

                // LeaseTakeover.AfterSweep guarantees an expired Active lease is NEVER taken over by a second worker.
                var grant = await FencedRows
                    .GrantAsync(
                        _leases,
                        connection,
                        transaction,
                        sendId,
                        leaseDuration,
                        new LeaseGrantOptions { Holder = holder, Takeover = LeaseTakeover.AfterSweep },
                        ct
                    )
                    .ConfigureAwait(false);

                if (grant is null)
                {
                    return new NotificationClaimResult { Status = NotificationClaimStatus.NotFound };
                }

                if (grant.Status == LeaseGrantStatus.Held)
                {
                    return new NotificationClaimResult
                    {
                        Status = NotificationClaimStatus.Held,
                        SendId = sendId,
                        CurrentSendStatus = status,
                        Key = key,
                    };
                }

                if (grant.Status == LeaseGrantStatus.Expired)
                {
                    return new NotificationClaimResult
                    {
                        Status = NotificationClaimStatus.ExpiredLease,
                        SendId = sendId,
                        CurrentSendStatus = status,
                        Key = key,
                    };
                }

                await using (var bumpCommand = _CreateCommand(connection, transaction, _incrementAttemptSql))
                {
                    _dialect.AddParameter(bumpCommand, "SendId", SqlColumnType.Guid, sendId);
                    _dialect.AddParameter(bumpCommand, "Generation", SqlColumnType.Int64, grant.Row!.Generation);
                    await bumpCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                return new NotificationClaimResult
                {
                    Status = NotificationClaimStatus.Claimed,
                    SendId = sendId,
                    LeaseGeneration = grant.Row!.Generation,
                    AttemptCount = attemptCount + 1,
                    CurrentSendStatus = status,
                    SinceDue = now - dueAt,
                    ExpiresIn = expiresAt - now,
                    Key = key,
                    Send = send,
                };
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationOutcomeWriteResult> CompleteSendAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationChannelSendResult result,
        bool canRetry,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(result);

        var row = new FencedRow<Guid>(_leases.Name, sendId, leaseGeneration);
        var providerMessageId = NotificationRequestResolver.Truncate(
            result.ProviderMessageId,
            NotificationFieldLimits.ProviderMessageIdMaxLength
        );
        var failureKind = NotificationRequestResolver.Truncate(
            result.FailureKind,
            NotificationFieldLimits.FailureKindMaxLength
        );
        var failureError = NotificationRequestResolver.Truncate(
            result.FailureError,
            NotificationFieldLimits.FailureErrorMaxLength
        );
        var denialReason = NotificationRequestResolver.Truncate(
            result.DenialReason,
            NotificationFieldLimits.DenialReasonMaxLength
        );

        var targetStatus = result.Outcome switch
        {
            NotificationChannelSendOutcome.Sent => NotificationSendStatus.Sent,
            NotificationChannelSendOutcome.Retrying when canRetry => NotificationSendStatus.Retrying,
            NotificationChannelSendOutcome.Retrying => NotificationSendStatus.Failed,
            NotificationChannelSendOutcome.Failed => NotificationSendStatus.Failed,
            NotificationChannelSendOutcome.Denied => NotificationSendStatus.Denied,
            _ => NotificationSendStatus.Unknown,
        };

        var isRelease = targetStatus == NotificationSendStatus.Retrying;

        return SqlAutonomousTransaction.RunAsync(
            "notifications.complete",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                const string now = SqlDialectTokens.Now;
                var write =
                    targetStatus == NotificationSendStatus.Sent
                        ? new FencedRowWrite(
                            Set: $"{_t.SendStatus} = @OutcomeStatus, {_t.ProviderMessageId} = COALESCE({_t.ProviderMessageId}, @OutcomeProviderMessageId), {_t.SentAt} = {now}, {_t.UpdatedAt} = {now}, {_t.FailureKind} = NULL, {_t.FailureError} = NULL, {_t.FailureCode} = NULL",
                            Bind: cmd =>
                            {
                                _dialect.AddParameter(cmd, "OutcomeStatus", SqlColumnType.Int16, (short)targetStatus);
                                _dialect.AddParameter(
                                    cmd,
                                    "OutcomeProviderMessageId",
                                    SqlColumnType.KeyText(NotificationFieldLimits.ProviderMessageIdMaxLength),
                                    providerMessageId
                                );
                            }
                        )
                        : new FencedRowWrite(
                            Set: $"{(isRelease ? $"{_ReleasedStatusSet("@OutcomeStatus")}, {_t.DueAt} = {now}" : $"{_t.SendStatus} = @OutcomeStatus")}, {_t.FailureKind} = @OutcomeFailureKind, {_t.FailureError} = @OutcomeFailureError, {_t.FailureCode} = @OutcomeFailureCode, {_t.DenialReason} = @OutcomeDenialReason, {_t.UpdatedAt} = {now}",
                            Bind: cmd =>
                            {
                                _dialect.AddParameter(cmd, "OutcomeStatus", SqlColumnType.Int16, (short)targetStatus);
                                _dialect.AddParameter(
                                    cmd,
                                    "OutcomeFailureKind",
                                    SqlColumnType.Text(NotificationFieldLimits.FailureKindMaxLength),
                                    failureKind
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "OutcomeFailureError",
                                    SqlColumnType.Text(NotificationFieldLimits.FailureErrorMaxLength),
                                    failureError
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "OutcomeFailureCode",
                                    SqlColumnType.Text(NotificationFieldLimits.FailureCodeMaxLength),
                                    result.FailureCode
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "OutcomeDenialReason",
                                    SqlColumnType.Text(NotificationFieldLimits.DenialReasonMaxLength),
                                    denialReason
                                );
                            }
                        );

                if (failure is { } mark)
                {
                    var bindOutcome = write.Bind;
                    write = write with
                    {
                        Set = $"{write.Set}, {_raiseFailureSet}",
                        Bind = cmd =>
                        {
                            bindOutcome?.Invoke(cmd);
                            _BindRaisedFailure(cmd, mark);
                        },
                    };
                }

                if (isRelease)
                {
                    return await _ReleaseAsync(connection, transaction, row, write, ct).ConfigureAwait(false);
                }

                var settlement = await FencedRows
                    .SettleAsync(_leases, connection, transaction, row, write, ct)
                    .ConfigureAwait(false);

                return settlement == LeaseSettlementStatus.Settled
                    ? new NotificationOutcomeWriteResult(Applied: true)
                    : new NotificationOutcomeWriteResult(Applied: false, RefusalReason: settlement.ToString());
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationOutcomeWriteResult> PostponeSendAsync(
        Guid sendId,
        long leaseGeneration,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken
    )
    {
        var row = new FencedRow<Guid>(_leases.Name, sendId, leaseGeneration);
        var write = new FencedRowWrite(
            Set: $"{_ReleasedStatusSet("@PostponedStatus")}, {_t.DueAt} = @PostponedDueAt, {_t.AttemptCount} = {_t.AttemptCount} - 1, {_t.UpdatedAt} = {SqlDialectTokens.Now}",
            Bind: cmd =>
            {
                _dialect.AddParameter(
                    cmd,
                    "PostponedStatus",
                    SqlColumnType.Int16,
                    (short)NotificationSendStatus.Pending
                );
                _dialect.AddParameter(cmd, "PostponedDueAt", SqlColumnType.Timestamp, dueAt);
            }
        );

        return SqlAutonomousTransaction.RunAsync(
            "notifications.postpone",
            _storage.CreateConnection,
            (connection, transaction, ct) => _ReleaseAsync(connection, transaction, row, write, ct),
            TimeProvider.System,
            cancellationToken
        );
    }

    public async ValueTask<NotificationCancelResult> CancelAsync(
        string tenantId,
        NotificationReference reference,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(tenantId);
        Argument.IsNotNull(reference);

        if (unitOfWork is not null)
        {
            var (connection, transaction) = _RequireLive(unitOfWork);

            return await SqlCancellation
                .ObserveAsync(
                    _CancelOnceAsync(connection, transaction, tenantId, reference, cancellationToken),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await SqlAutonomousTransaction
            .RunAsync(
                "notifications.cancel",
                _storage.CreateConnection,
                (connection, transaction, ct) => _CancelOnceAsync(connection, transaction, tenantId, reference, ct),
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<NotificationCallbackWriteResult> ApplyCallbackEventAsync(
        string channel,
        NotificationCallbackEvent callbackEvent,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(channel);
        Argument.IsNotNull(callbackEvent);

        var hasToken = !string.IsNullOrWhiteSpace(callbackEvent.CallbackToken);
        var providerMessageId = NotificationRequestResolver.Truncate(
            callbackEvent.ProviderMessageId,
            NotificationFieldLimits.ProviderMessageIdMaxLength
        );
        var tenantId = callbackEvent.TenantId ?? string.Empty;

        return SqlAutonomousTransaction.RunAsync(
            "notifications.callback",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                Guid sendId;
                NotificationDeliveryStatus previousStatus;
                string? existingProviderMessageId;
                NotificationLedgerKey key;
                string? previousFailureCode;
                NotificationReference? reference;
                int raisedFailures;

                await using (
                    var findCommand = _CreateCommand(
                        connection,
                        transaction,
                        hasToken ? _lockByCallbackTokenSql : _lockByProviderMessageIdSql
                    )
                )
                {
                    if (hasToken)
                    {
                        _dialect.AddParameter(
                            findCommand,
                            "Channel",
                            SqlColumnType.KeyText(NotificationFieldLimits.ChannelMaxLength),
                            channel
                        );
                        _dialect.AddParameter(
                            findCommand,
                            "CallbackToken",
                            SqlColumnType.KeyText(NotificationFieldLimits.CallbackTokenMaxLength),
                            callbackEvent.CallbackToken!
                        );
                    }
                    else
                    {
                        _dialect.AddParameter(
                            findCommand,
                            "TenantId",
                            SqlColumnType.KeyText(NotificationFieldLimits.TenantIdMaxLength),
                            tenantId
                        );
                        _dialect.AddParameter(
                            findCommand,
                            "Channel",
                            SqlColumnType.KeyText(NotificationFieldLimits.ChannelMaxLength),
                            channel
                        );
                        _dialect.AddParameter(
                            findCommand,
                            "ProviderMessageId",
                            SqlColumnType.KeyText(NotificationFieldLimits.ProviderMessageIdMaxLength),
                            providerMessageId!
                        );
                    }

                    await using var reader = await findCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return new NotificationCallbackWriteResult(
                            new NotificationCallbackItemResult { Outcome = NotificationCallbackOutcome.NotFound }
                        );
                    }

                    sendId = reader.GetGuid(0);
                    previousStatus = (NotificationDeliveryStatus)reader.GetInt16(1);
                    existingProviderMessageId = await reader.IsDBNullAsync(2, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(2);
                    key = new NotificationLedgerKey
                    {
                        TenantId = reader.GetString(3),
                        EventId = reader.GetString(4),
                        Channel = reader.GetString(5),
                        RecipientKind = reader.GetString(6),
                        RecipientId = reader.GetString(7),
                    };
                    previousFailureCode = await reader.IsDBNullAsync(8, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(8);
                    reference = _ReadReference(reader, 9);
                    raisedFailures = reader.GetInt16(11);

                    if (
                        hasToken
                        && callbackEvent.TenantId is not null
                        && !string.Equals(key.TenantId, tenantId, StringComparison.Ordinal)
                    )
                    {
                        return new NotificationCallbackWriteResult(
                            new NotificationCallbackItemResult { Outcome = NotificationCallbackOutcome.NotFound }
                        );
                    }
                }

                var canAdvance = NotificationDeliveryStatusRules.CanAdvance(
                    previousStatus,
                    callbackEvent.DeliveryStatus
                );
                var shouldBindProviderId =
                    existingProviderMessageId is null && !string.IsNullOrWhiteSpace(providerMessageId);

                var raisesFailure = failure is { } mark && (raisedFailures & (int)mark.Kind) == 0;
                var replacesFailureCode =
                    canAdvance || (raisesFailure && callbackEvent.DeliveryStatus == previousStatus);

                if (canAdvance || shouldBindProviderId || raisesFailure)
                {
                    await using var updateCommand = _CreateCommand(connection, transaction, _applyCallbackSql);
                    _dialect.AddParameter(updateCommand, "SendId", SqlColumnType.Guid, sendId);
                    _dialect.AddParameter(
                        updateCommand,
                        "NextDeliveryStatus",
                        SqlColumnType.Int16,
                        (short)callbackEvent.DeliveryStatus
                    );
                    _dialect.AddParameter(
                        updateCommand,
                        "DeliveryFailureCode",
                        SqlColumnType.Text(NotificationFieldLimits.FailureCodeMaxLength),
                        callbackEvent.FailureCode
                    );
                    _dialect.AddParameter(
                        updateCommand,
                        "ProviderMessageId",
                        SqlColumnType.KeyText(NotificationFieldLimits.ProviderMessageIdMaxLength),
                        shouldBindProviderId ? providerMessageId : null
                    );
                    _dialect.AddParameter(
                        updateCommand,
                        "IsDelivered",
                        SqlColumnType.Int16,
                        canAdvance && callbackEvent.DeliveryStatus == NotificationDeliveryStatus.Delivered
                            ? (short)1
                            : (short)0
                    );
                    _dialect.AddParameter(
                        updateCommand,
                        "OccurredAt",
                        SqlColumnType.Timestamp,
                        callbackEvent.OccurredAt
                    );
                    _BindRaisedFailure(updateCommand, failure);

                    await updateCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var currentStatus = canAdvance ? callbackEvent.DeliveryStatus : previousStatus;

                return new NotificationCallbackWriteResult(
                    new NotificationCallbackItemResult
                    {
                        SendId = sendId,
                        Outcome = canAdvance
                            ? NotificationCallbackOutcome.Applied
                            : NotificationCallbackOutcome.AlreadyAtOrBeyond,
                        PreviousStatus = previousStatus,
                        CurrentStatus = currentStatus,
                        Key = key,
                        DeliveryFailureCode = replacesFailureCode ? callbackEvent.FailureCode : previousFailureCode,
                        Reference = reference,
                    },
                    raisesFailure
                );
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<IReadOnlyList<NotificationPendingFailures>> ListPendingFailuresAsync(
        TimeSpan olderThan,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousRead.RunAsync<IReadOnlyList<NotificationPendingFailures>>(
            "notifications.failures.list",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _CreateCommand(connection, transaction: null, _listPendingFailuresSql);
                _dialect.AddDuration(command, "OlderThan", olderThan);
                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);

                var failures = new List<NotificationPendingFailures>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    failures.Add(_ReadPendingFailures(reader));
                }

                return failures;
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public async ValueTask ClearPendingFailureAsync(
        Guid sendId,
        NotificationDeliveryFailureKind kind,
        CancellationToken cancellationToken
    )
    {
        _ = await SqlAutonomousTransaction
            .RunAsync(
                "notifications.failures.clear",
                _storage.CreateConnection,
                async (connection, transaction, ct) =>
                {
                    await using var command = _CreateCommand(connection, transaction, _clearPendingFailureSql);
                    _dialect.AddParameter(command, "SendId", SqlColumnType.Guid, sendId);
                    _dialect.AddParameter(command, "QueuedFailure", SqlColumnType.Int16, (short)kind);

                    return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<NotificationSweepResult> SweepAbandonedAsync(
        TimeSpan abandonmentTimeout,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousTransaction.RunAsync(
            "notifications.sweep",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                const string now = SqlDialectTokens.Now;

                // Phase A: expired Active leases -> Abandoned + Unknown (provider call may have left the process).
                var abandonedLeases = await FencedRows
                    .AbandonExpiredAsync(
                        _leases,
                        connection,
                        transaction,
                        batchSize,
                        new FencedRowWrite(
                            Set: $"{_t.SendStatus} = @SweepUnknownStatus, {_t.FailureKind} = @SweepFailureKind, {_t.FailureError} = @SweepFailureError, {_t.FailureCode} = NULL, {_t.UpdatedAt} = {now}",
                            Condition: $"{_t.SendStatus} IN (@SweepPendingStatus, @SweepRetryingStatus)",
                            Bind: cmd =>
                            {
                                _dialect.AddParameter(
                                    cmd,
                                    "SweepUnknownStatus",
                                    SqlColumnType.Int16,
                                    (short)NotificationSendStatus.Unknown
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "SweepPendingStatus",
                                    SqlColumnType.Int16,
                                    (short)NotificationSendStatus.Pending
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "SweepRetryingStatus",
                                    SqlColumnType.Int16,
                                    (short)NotificationSendStatus.Retrying
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "SweepFailureKind",
                                    SqlColumnType.Text(NotificationFieldLimits.FailureKindMaxLength),
                                    _AbandonedLeaseKind
                                );
                                _dialect.AddParameter(
                                    cmd,
                                    "SweepFailureError",
                                    SqlColumnType.Text(NotificationFieldLimits.FailureErrorMaxLength),
                                    _AbandonedLeaseError
                                );
                            }
                        ),
                        ct
                    )
                    .ConfigureAwait(false);

                // Phase B: unclaimed/idle Pending or Retrying rows past AbandonmentTimeout or ExpiresAt -> Failed.
                var abandonedIdleCount = 0;

                await using (var idleCommand = _CreateCommand(connection, transaction, _sweepIdlePendingSql))
                {
                    _dialect.AddDuration(idleCommand, "AbandonmentTimeout", abandonmentTimeout);
                    _dialect.AddParameter(idleCommand, "BatchSize", SqlColumnType.Int32, batchSize);
                    _dialect.AddParameter(
                        idleCommand,
                        "AbandonedKind",
                        SqlColumnType.Text(NotificationFieldLimits.FailureKindMaxLength),
                        _AbandonedPendingKind
                    );
                    _dialect.AddParameter(
                        idleCommand,
                        "AbandonedError",
                        SqlColumnType.Text(NotificationFieldLimits.FailureErrorMaxLength),
                        _AbandonedPendingError
                    );

                    await using var reader = await idleCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        abandonedIdleCount++;
                    }
                }

                return new NotificationSweepResult
                {
                    ExpiredLeasesMarkedUnknown = abandonedLeases.Count,
                    AbandonedPendingMarkedFailed = abandonedIdleCount,
                };
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<int> PurgeTerminalAsync(
        TimeSpan retentionWindow,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(retentionWindow);
        Argument.IsPositive(batchSize);

        return SqlAutonomousTransaction.RunAsync(
            "notifications.retention.purge",
            _storage.CreateConnection,
            async (connection, transaction, ct) =>
            {
                await using var command = _CreateCommand(connection, transaction, _purgeTerminalSql);
                _dialect.AddDuration(command, "Retention", retentionWindow);
                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        return SqlAutonomousRead.RunAsync(
            "notifications.inspect.get_by_id",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _CreateCommand(connection, transaction: null, _getByIdSql);
                _dialect.AddParameter(command, "SendId", SqlColumnType.Guid, id);

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false) ? _ReadRecord(reader) : null;
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationSendRecord?> GetByKeyAsync(
        NotificationLedgerKey key,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousRead.RunAsync(
            "notifications.inspect.get_by_key",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _CreateCommand(connection, transaction: null, _getByKeySql);
                _BindNaturalKey(command, key);

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false) ? _ReadRecord(reader) : null;
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousRead.RunAsync(
            "notifications.inspect.list",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                var sql = new StringBuilder();
                sql.Append("SELECT ").Append(_selectAllColumns).Append(" FROM ").Append(_readTable);

                var conditions = new List<string>();
                _AppendQueryConditions(query, conditions);

                if (after is not null)
                {
                    conditions.Add(
                        $"({_t.CreatedAt} < @AfterCreatedAt OR ({_t.CreatedAt} = @AfterCreatedAt AND {_t.Id} < @AfterId))"
                    );
                }

                if (conditions.Count > 0)
                {
                    sql.Append(" WHERE ").AppendJoin(" AND ", conditions);
                }

                sql.Append(" ORDER BY ")
                    .Append(_t.CreatedAt)
                    .Append(" DESC, ")
                    .Append(_t.Id)
                    .Append(" DESC ")
                    .Append(_dialect.Limit("PageSizePlusOne"))
                    .Append(';');

                await using var command = _CreateCommand(connection, transaction: null, sql.ToString());
                _BindQueryParameters(command, query);

                if (after is not null)
                {
                    _dialect.AddParameter(command, "AfterCreatedAt", SqlColumnType.Timestamp, after.CreatedAt);
                    _dialect.AddParameter(command, "AfterId", SqlColumnType.Guid, after.Id);
                }

                _dialect.AddParameter(command, "PageSizePlusOne", SqlColumnType.Int32, pageSize + 1);

                var items = new List<NotificationSendRecord>(pageSize);
                var hasMore = false;

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (items.Count == pageSize)
                    {
                        hasMore = true;
                        break;
                    }

                    items.Add(_ReadRecord(reader));
                }

                NotificationLedgerPosition? next = null;

                if (hasMore && items.Count > 0)
                {
                    var last = items[^1];
                    next = new NotificationLedgerPosition { CreatedAt = last.CreatedAt, Id = last.Id };
                }

                return new NotificationLedgerPage { Items = items, Next = next };
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    public ValueTask<NotificationLedgerCounts> CountAsync(
        NotificationLedgerQuery query,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousRead.RunAsync(
            "notifications.inspect.count",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                // Each branch already names its status as a literal, so the parameter would only repeat it.
                var filterQuery = query with { SendStatus = null };
                var conditions = new List<string>();
                _AppendQueryConditions(filterQuery, conditions);
                var filter = string.Concat(conditions.Select(static condition => $" AND {condition}"));

                // One row limit per status: a single GROUP BY reads every matching row before a cap can apply. The
                // status is a literal because PostgreSQL plans a parameter without knowing how rare its value is.
                // ORDER BY (SELECT NULL) satisfies an engine whose row limit needs an order without asking for a sort.
                var sql = string.Join(
                    " UNION ALL ",
                    _CountedStatuses(query)
                        .Select(status =>
                        {
                            var literal = NotificationLedgerTable.SendStatusLiteral(status);

                            return $"SELECT {literal}, COUNT(*) FROM (SELECT 1 AS hit FROM {_readTable} WHERE {_t.SendStatus} = {literal}{filter} ORDER BY (SELECT NULL) {_dialect.Limit("CountLimit")}) AS counted{literal}";
                        })
                );

                await using var command = _CreateCommand(connection, transaction: null, sql + ";");
                _BindQueryParameters(command, filterQuery);
                _dialect.AddParameter(
                    command,
                    "CountLimit",
                    SqlColumnType.Int32,
                    NotificationLedgerCount.DefaultCap + 1
                );

                var byStatus = new Dictionary<NotificationSendStatus, int>();

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var status = (NotificationSendStatus)reader.GetInt32(0);
                    byStatus[status] = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                }

                static NotificationLedgerCount countFor(
                    Dictionary<NotificationSendStatus, int> counts,
                    NotificationSendStatus status
                )
                {
                    if (!counts.TryGetValue(status, out var value))
                    {
                        return new(0, Capped: false);
                    }

                    return value > NotificationLedgerCount.DefaultCap
                        ? new(NotificationLedgerCount.DefaultCap, Capped: true)
                        : new(value, Capped: false);
                }

                return new NotificationLedgerCounts
                {
                    Pending = countFor(byStatus, NotificationSendStatus.Pending),
                    Sent = countFor(byStatus, NotificationSendStatus.Sent),
                    Retrying = countFor(byStatus, NotificationSendStatus.Retrying),
                    Failed = countFor(byStatus, NotificationSendStatus.Failed),
                    Unknown = countFor(byStatus, NotificationSendStatus.Unknown),
                    Denied = countFor(byStatus, NotificationSendStatus.Denied),
                    Cancelled = countFor(byStatus, NotificationSendStatus.Cancelled),
                };
            },
            TimeProvider.System,
            cancellationToken
        );
    }

    private static NotificationSendStatus[] _CountedStatuses(NotificationLedgerQuery query)
    {
        return query.SendStatus is { } only ? [only] : Enum.GetValues<NotificationSendStatus>();
    }

    private async Task<NotificationLedgerInsertResult> _InsertOnceAsync(
        DbConnection connection,
        DbTransaction transaction,
        NotificationLedgerInsertRequest entry,
        CancellationToken cancellationToken
    )
    {
        await using var command = _CreateCommand(connection, transaction, _insertIfAbsentSql);
        _BindNaturalKey(command, entry.Key);
        _dialect.AddParameter(command, "SendId", SqlColumnType.Guid, entry.Id);
        _dialect.AddParameter(
            command,
            "NotificationType",
            SqlColumnType.KeyText(NotificationFieldLimits.NotificationTypeMaxLength),
            entry.NotificationType
        );
        _dialect.AddParameter(
            command,
            "TemplateCode",
            SqlColumnType.KeyText(NotificationFieldLimits.TemplateCodeMaxLength),
            entry.TemplateCode
        );
        _dialect.AddParameter(
            command,
            "Locale",
            SqlColumnType.KeyText(NotificationFieldLimits.LocaleMaxLength),
            entry.Locale
        );
        _dialect.AddParameter(command, "SendStatus", SqlColumnType.Int16, (short)entry.SendStatus);
        _dialect.AddParameter(
            command,
            "DenialReason",
            SqlColumnType.Text(NotificationFieldLimits.DenialReasonMaxLength),
            entry.DenialReason
        );
        _dialect.AddParameter(
            command,
            "CallbackToken",
            SqlColumnType.KeyText(NotificationFieldLimits.CallbackTokenMaxLength),
            entry.CallbackToken
        );
        _dialect.AddParameter(command, "DueAt", SqlColumnType.Timestamp, entry.DueAt);
        _dialect.AddParameter(command, "ExpiresAt", SqlColumnType.Timestamp, entry.ExpiresAt);
        _dialect.AddParameter(
            command,
            "SenderName",
            SqlColumnType.Text(NotificationFieldLimits.SenderNameMaxLength),
            entry.SenderName
        );
        _dialect.AddParameter(command, "IsCritical", SqlColumnType.Boolean, entry.IsCritical);
        _dialect.AddParameter(
            command,
            "ReferenceKind",
            SqlColumnType.KeyText(NotificationFieldLimits.ReferenceKindMaxLength),
            entry.Reference?.Kind
        );
        _dialect.AddParameter(
            command,
            "ReferenceId",
            SqlColumnType.KeyText(NotificationFieldLimits.ReferenceIdMaxLength),
            entry.Reference?.Id
        );

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && Convert.ToBoolean(reader.GetValue(0), CultureInfo.InvariantCulture)
        )
        {
            return new NotificationLedgerInsertResult(Inserted: true, SendId: reader.GetGuid(1));
        }

        return new NotificationLedgerInsertResult(Inserted: false, SendId: null);
    }

    /// <summary>
    /// The status a release writes: the parameter's, unless the send's cancellation was asked for
    /// meanwhile.
    /// </summary>
    private string _ReleasedStatusSet(string statusParameter) =>
        $"{_t.SendStatus} = CASE WHEN {_t.CancelRequested} = {_dialect.BooleanLiteral(value: true)} THEN {NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Cancelled)} ELSE {statusParameter} END";

    private async Task<NotificationOutcomeWriteResult> _ReleaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        FencedRow<Guid> row,
        FencedRowWrite write,
        CancellationToken cancellationToken
    )
    {
        var released = await FencedRows
            .ReleaseAsync(
                _leases,
                connection,
                transaction,
                row,
                write with
                {
                    Returning = [_dialect.Name("SendStatus")],
                },
                static (reader, _) => ValueTask.FromResult((NotificationSendStatus)reader.GetInt16(1)),
                cancellationToken
            )
            .ConfigureAwait(false);

        var refused = released.Before?.Status ?? LeaseFenceStatus.Stale;

        if (!released.IsAccepted && refused != LeaseFenceStatus.Released)
        {
            return new NotificationOutcomeWriteResult(Applied: false, RefusalReason: refused.ToString());
        }

        // A repeat of a release that landed without its answer is that release, so it reports what the first one wrote.
        // The refused write still holds the row's lock.
        var status = released.Match(static (written, _) => (NotificationSendStatus?)written, static _ => null)
            ?? await _ReadSendStatusAsync(connection, transaction, row.Key, cancellationToken).ConfigureAwait(false);

        return new NotificationOutcomeWriteResult(Applied: true, Cancelled: status == NotificationSendStatus.Cancelled);
    }

    private async Task<NotificationSendStatus> _ReadSendStatusAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid sendId,
        CancellationToken cancellationToken
    )
    {
        await using var command = _CreateCommand(connection, transaction, _getSendStatusSql);
        _dialect.AddParameter(command, "SendId", SqlColumnType.Guid, sendId);

        return (NotificationSendStatus)
            Convert.ToInt16(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture
            );
    }

    private async Task<NotificationCancelResult> _CancelOnceAsync(
        DbConnection connection,
        DbTransaction transaction,
        string tenantId,
        NotificationReference reference,
        CancellationToken cancellationToken
    )
    {
        int written;

        await using (var command = _CreateCommand(connection, transaction, _cancelSql))
        {
            _BindTenantReference(command, tenantId, reference);
            written = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (written == 0)
        {
            return new NotificationCancelResult { CancelledCount = 0, InFlightCount = 0 };
        }

        await using var countCommand = _CreateCommand(connection, transaction, _countCancelRequestedSql);
        _BindTenantReference(countCommand, tenantId, reference);
        var inFlight = Convert.ToInt32(
            await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture
        );

        return new NotificationCancelResult { CancelledCount = written - inFlight, InFlightCount = inFlight };
    }

    private void _BindTenantReference(DbCommand command, string tenantId, NotificationReference reference)
    {
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(NotificationFieldLimits.TenantIdMaxLength),
            tenantId
        );
        _dialect.AddParameter(
            command,
            "ReferenceKind",
            SqlColumnType.KeyText(NotificationFieldLimits.ReferenceKindMaxLength),
            reference.Kind
        );
        _dialect.AddParameter(
            command,
            "ReferenceId",
            SqlColumnType.KeyText(NotificationFieldLimits.ReferenceIdMaxLength),
            reference.Id
        );
    }

    private (DbConnection Connection, DbTransaction Transaction) _RequireLive(IUnitOfWork unitOfWork)
    {
        return RelationalEnlistment.RequireLive(
            unitOfWork,
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _storage.PackageName,
            UnitOfWorkNotificationsFeature.Operation
        );
    }

    private DbCommand _CreateCommand(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = _storage.CommandTimeoutSeconds;
        command.CommandText = sql;

        return command;
    }

    private void _BindRaisedFailure(DbCommand command, NotificationFailureMark? failure)
    {
        var bits = failure is { } mark ? (short)mark.Kind : (short)0;
        _dialect.AddParameter(command, "RaisedFailure", SqlColumnType.Int16, bits);
        _dialect.AddParameter(command, "RaisedFailureAt", SqlColumnType.Timestamp, failure?.OccurredAt);
    }

    private void _BindNaturalKey(DbCommand command, NotificationLedgerKey key)
    {
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(NotificationFieldLimits.TenantIdMaxLength),
            key.TenantId
        );
        _dialect.AddParameter(
            command,
            "EventId",
            SqlColumnType.KeyText(NotificationFieldLimits.EventIdMaxLength),
            key.EventId
        );
        _dialect.AddParameter(
            command,
            "Channel",
            SqlColumnType.KeyText(NotificationFieldLimits.ChannelMaxLength),
            key.Channel
        );
        _dialect.AddParameter(
            command,
            "RecipientKind",
            SqlColumnType.KeyText(NotificationFieldLimits.RecipientKindMaxLength),
            key.RecipientKind
        );
        _dialect.AddParameter(
            command,
            "RecipientId",
            SqlColumnType.KeyText(NotificationFieldLimits.RecipientIdMaxLength),
            key.RecipientId
        );
    }

    private void _AppendQueryConditions(NotificationLedgerQuery query, List<string> conditions)
    {
        if (!query.Tenant.IncludeAll)
        {
            conditions.Add($"{_t.TenantId} = @QueryTenantId");
        }

        if (query.EventId is not null)
        {
            conditions.Add($"{_t.EventId} = @QueryEventId");
        }

        if (query.NotificationType is not null)
        {
            conditions.Add($"{_t.NotificationType} = @QueryNotificationType");
        }

        if (query.Channel is not null)
        {
            conditions.Add($"{_t.Channel} = @QueryChannel");
        }

        if (query.RecipientKind is not null)
        {
            conditions.Add($"{_t.RecipientKind} = @QueryRecipientKind");
        }

        if (query.RecipientId is not null)
        {
            conditions.Add($"{_t.RecipientId} = @QueryRecipientId");
        }

        if (query.Reference is not null)
        {
            // IS NOT NULL repeats the filter of the reference index: SQL Server uses a filtered index only when the
            // query's own predicate implies it, which a parameter cannot prove.
            conditions.Add(
                $"{_t.ReferenceKind} = @QueryReferenceKind AND {_t.ReferenceId} = @QueryReferenceId AND {_t.ReferenceId} IS NOT NULL"
            );
        }

        if (query.CreatedFrom is not null)
        {
            conditions.Add($"{_t.CreatedAt} >= @QueryCreatedFrom");
        }

        if (query.CreatedBefore is not null)
        {
            conditions.Add($"{_t.CreatedAt} < @QueryCreatedBefore");
        }

        if (query.Locale is not null)
        {
            conditions.Add($"{_t.Locale} = @QueryLocale");
        }

        if (query.SendStatus is not null)
        {
            conditions.Add($"{_t.SendStatus} = @QuerySendStatus");
        }

        if (query.DeliveryStatus is not null)
        {
            conditions.Add($"{_t.DeliveryStatus} = @QueryDeliveryStatus");
        }
    }

    private void _BindQueryParameters(DbCommand command, NotificationLedgerQuery query)
    {
        if (!query.Tenant.IncludeAll)
        {
            _dialect.AddParameter(
                command,
                "QueryTenantId",
                SqlColumnType.KeyText(NotificationFieldLimits.TenantIdMaxLength),
                query.Tenant.TenantId ?? string.Empty
            );
        }

        if (query.EventId is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryEventId",
                SqlColumnType.KeyText(NotificationFieldLimits.EventIdMaxLength),
                query.EventId
            );
        }

        if (query.NotificationType is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryNotificationType",
                SqlColumnType.KeyText(NotificationFieldLimits.NotificationTypeMaxLength),
                query.NotificationType
            );
        }

        if (query.Channel is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryChannel",
                SqlColumnType.KeyText(NotificationFieldLimits.ChannelMaxLength),
                query.Channel
            );
        }

        if (query.RecipientKind is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryRecipientKind",
                SqlColumnType.KeyText(NotificationFieldLimits.RecipientKindMaxLength),
                query.RecipientKind
            );
        }

        if (query.RecipientId is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryRecipientId",
                SqlColumnType.KeyText(NotificationFieldLimits.RecipientIdMaxLength),
                query.RecipientId
            );
        }

        if (query.Reference is { } reference)
        {
            _dialect.AddParameter(
                command,
                "QueryReferenceKind",
                SqlColumnType.KeyText(NotificationFieldLimits.ReferenceKindMaxLength),
                reference.Kind
            );
            _dialect.AddParameter(
                command,
                "QueryReferenceId",
                SqlColumnType.KeyText(NotificationFieldLimits.ReferenceIdMaxLength),
                reference.Id
            );
        }

        if (query.CreatedFrom is { } createdFrom)
        {
            _dialect.AddParameter(command, "QueryCreatedFrom", SqlColumnType.Timestamp, createdFrom);
        }

        if (query.CreatedBefore is { } createdBefore)
        {
            _dialect.AddParameter(command, "QueryCreatedBefore", SqlColumnType.Timestamp, createdBefore);
        }

        if (query.Locale is not null)
        {
            _dialect.AddParameter(
                command,
                "QueryLocale",
                SqlColumnType.KeyText(NotificationFieldLimits.LocaleMaxLength),
                query.Locale
            );
        }

        if (query.SendStatus is { } sendStatus)
        {
            _dialect.AddParameter(command, "QuerySendStatus", SqlColumnType.Int16, (short)sendStatus);
        }

        if (query.DeliveryStatus is { } deliveryStatus)
        {
            _dialect.AddParameter(command, "QueryDeliveryStatus", SqlColumnType.Int16, (short)deliveryStatus);
        }
    }

    private static NotificationSendRecord _ReadRecord(DbDataReader reader)
    {
        return new NotificationSendRecord
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            EventId = reader.GetString(2),
            NotificationType = reader.GetString(3),
            TemplateCode = reader.GetString(4),
            Channel = reader.GetString(5),
            RecipientKind = reader.GetString(6),
            RecipientId = reader.GetString(7),
            Locale = reader.IsDBNull(8) ? null : reader.GetString(8),
            SendStatus = (NotificationSendStatus)reader.GetInt16(9),
            DeliveryStatus = (NotificationDeliveryStatus)reader.GetInt16(10),
            DenialReason = reader.IsDBNull(11) ? null : reader.GetString(11),
            ProviderMessageId = reader.IsDBNull(12) ? null : reader.GetString(12),
            CallbackToken = reader.IsDBNull(13) ? null : reader.GetString(13),
            FailureKind = reader.IsDBNull(14) ? null : reader.GetString(14),
            FailureError = reader.IsDBNull(15) ? null : reader.GetString(15),
            AttemptCount = reader.GetInt32(16),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(17),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(18),
            SentAt = reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
            DeliveredAt = reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20),
            LastCallbackAt = reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            ExpiresAt = reader.IsDBNull(22) ? null : reader.GetFieldValue<DateTimeOffset>(22),
            LeaseGeneration = reader.GetInt64(23),
            LeaseState = (RowLeaseState)reader.GetInt16(24),
            LeaseExpiresAt = reader.IsDBNull(25) ? null : reader.GetFieldValue<DateTimeOffset>(25),
            LeaseHolder = reader.IsDBNull(26) ? null : reader.GetString(26),
            LeaseTakeoverCount = reader.GetInt32(27),
            SenderName = reader.IsDBNull(28) ? null : reader.GetString(28),
            IsCritical = reader.GetBoolean(29),
            FailureCode = reader.IsDBNull(30) ? null : reader.GetString(30),
            DeliveryFailureCode = reader.IsDBNull(31) ? null : reader.GetString(31),
            Reference = _ReadReference(reader, 32),
            DueAt = reader.GetFieldValue<DateTimeOffset>(34),
        };
    }

    private static NotificationPendingFailures _ReadPendingFailures(DbDataReader reader)
    {
        return new NotificationPendingFailures
        {
            SendId = reader.GetGuid(0),
            Key = new NotificationLedgerKey
            {
                TenantId = reader.GetString(1),
                EventId = reader.GetString(2),
                Channel = reader.GetString(3),
                RecipientKind = reader.GetString(4),
                RecipientId = reader.GetString(5),
            },
            Reference = _ReadReference(reader, 6),
            Kinds = reader.GetInt16(8),
            OccurredAt = reader.GetFieldValue<DateTimeOffset>(9),
            DeliveryStatus = (NotificationDeliveryStatus)reader.GetInt16(10),
            FailureCode = reader.IsDBNull(11) ? null : reader.GetString(11),
            DeliveryFailureCode = reader.IsDBNull(12) ? null : reader.GetString(12),
        };
    }

    /// <summary>Reads the reference whose kind is at <paramref name="ordinal"/> and identifier in the next column.</summary>
    private static NotificationReference? _ReadReference(DbDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal + 1)
            ? null
            : new NotificationReference(reader.GetString(ordinal), reader.GetString(ordinal + 1));
    }
}
