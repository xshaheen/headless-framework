// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Retry;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

internal sealed partial class RelationalDataStorage
{
    /// <summary>
    /// Fetches published messages eligible for retry dispatch, leasing them in the statement that selects them so no
    /// second replica can dispatch the same row.
    /// </summary>
    public ValueTask<IEnumerable<MediumMessage>> GetPublishedMessagesOfNeedRetryAsync(
        MessageLane lane,
        CancellationToken cancellationToken = default
    )
    {
        return _GetMessagesOfNeedRetryAsync(
            "messaging.get_published_messages_of_need_retry",
            _publishedTable,
            lane,
            orphaned: false,
            consumerFilter: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Fetches received messages eligible for retry dispatch, leasing them in the statement that selects them so no
    /// second replica can dispatch the same row.
    /// </summary>
    public ValueTask<IEnumerable<MediumMessage>> GetReceivedMessagesOfNeedRetryAsync(
        MessageLane lane,
        ReceivedRetryFilter? filter,
        CancellationToken cancellationToken = default
    )
    {
        return _GetMessagesOfNeedRetryAsync(
            "messaging.get_received_messages_of_need_retry",
            _receivedTable,
            lane,
            orphaned: false,
            filter is null ? null : _RenderRetryFilter(filter),
            cancellationToken
        );
    }

    public ValueTask<IEnumerable<MediumMessage>> GetReceivedInboxOrphansOfNeedRetryAsync(
        MessageLane lane,
        IReadOnlyCollection<string>? consumerIdentities,
        CancellationToken cancellationToken = default
    ) =>
        _GetMessagesOfNeedRetryAsync(
            "messaging.get_received_inbox_orphans_of_need_retry",
            _receivedTable,
            lane,
            orphaned: true,
            consumerIdentities is null
                ? null
                : new ConsumerFilterSql(_RenderConsumerIdentityInList(), command =>
                    _BindIdentities(command, consumerIdentities)
                ),
            cancellationToken
        );

    // The parameters of the received-row claim's consumer filter.
    private const string _IdentitiesParameter = "ConsumerIdentities";
    private const string _ExactIdentitiesParameter = "ConsumerExactIdentities";
    private const string _MissingSubscriptionTimeoutParameter = "MissingSubscriptionTimeout";

    private static readonly SqlColumnType _ExactIdentityType = SqlColumnType.KeyText(_NameMaxLength + 1);

    /// <summary>A predicate that narrows a received-row claim to the consumers a host runs, and its parameters.</summary>
    private sealed record ConsumerFilterSql(string Condition, Action<DbCommand> Bind);

    // Trailing spaces are padded away by SQL Server's '=' and IN comparisons, even under binary collation. Appending
    // a non-space sentinel to both sides keeps matching ordinal on every engine while keeping the column IN predicate
    // available for index seeks.
    private string _RenderConsumerIdentityInList() =>
        $"({_dialect.InList(_t.ConsumerIdentity, _IdentitiesParameter, _IdentityType)} "
        + $"AND {_dialect.InList($"CONCAT({_t.ConsumerIdentity}, '#')", _ExactIdentitiesParameter, _ExactIdentityType)})";

    private void _BindIdentities(DbCommand command, IReadOnlyCollection<string> consumerIdentities)
    {
        // Drop values wider than the column before binding: no stored row can carry them, and SQL Server's typed
        // OPENJSON projection would otherwise truncate them into a prefix match.
        var storable = consumerIdentities.Where(static identity => identity.Length <= _NameMaxLength).ToArray();
        _dialect.AddListParameter(command, _IdentitiesParameter, _IdentityType, storable);
        _dialect.AddListParameter(
            command,
            _ExactIdentitiesParameter,
            _ExactIdentityType,
            Array.ConvertAll(storable, static identity => identity + "#")
        );
    }

    /// <summary>
    /// Renders which rows a retry claim may take: a row whose identity the host runs, a row that waited for its
    /// subscription past the limit, and, unless the filter covers them, every row with an inbox record.
    /// </summary>
    private ConsumerFilterSql _RenderRetryFilter(ReceivedRetryFilter filter)
    {
        var listed = _RenderConsumerIdentityInList();
        var waitedOut =
            $"{_t.NextRetryAt} < {_dialect.ShiftByDuration(SqlDialectTokens.Now, _MissingSubscriptionTimeoutParameter, subtract: true)}";
        var condition = filter.LimitsInboxRows
            ? $"({listed} OR ({_t.IsInboxRecord} = {_t.False} AND {waitedOut}))"
            : $"({_t.IsInboxRecord} = {_t.True} OR {listed} OR {waitedOut})";

        return new ConsumerFilterSql(condition, command =>
        {
            _BindIdentities(command, filter.ConsumerIdentities);
            _dialect.AddDuration(command, _MissingSubscriptionTimeoutParameter, filter.MissingSubscriptionTimeout);
        });
    }

    private async ValueTask<IEnumerable<MediumMessage>> _GetMessagesOfNeedRetryAsync(
        string operation,
        string table,
        MessageLane lane,
        bool orphaned,
        ConsumerFilterSql? consumerFilter,
        CancellationToken cancellationToken
    )
    {
        var received = _IsReceived(table);
        var orphanFilter = received ? $" AND {_t.IsInboxOrphaned} = {(orphaned ? _t.True : _t.False)}" : string.Empty;
        // Inside the claim, so the batch limit counts only the rows this host may take.
        var consumerCondition = consumerFilter is null ? string.Empty : $" AND {consumerFilter.Condition}";
        // A received row starts a new inbox attempt with each claim, so a stale attempt is fenced out.
        var attemptAssignment = received
            ? $"{_t.AttemptId} = CASE WHEN {_t.IsInboxRecord} = {_t.True} THEN {_dialect.NewGuid()} ELSE NULL END"
            : null;
        string[] returning = received
            ? [.. _RetryClaimColumns(), .. _InboxClaimColumns(), _t.PreEntryFailures]
            // The published table's own column follows the shared ones, at ordinal 10.
            : [.. _RetryClaimColumns(), _t.Transport];
        // The claim carries no retry cap. A received row's budget belongs to its consumer's failure policy and a
        // published row's to MaxPersistedRetries; the executor and the sender check it after the claim and end a row
        // already past it. Capping the claim instead would strand a row past a lowered cap, never exhausted or purged.

        // One claim statement selects the due rows in the requested recognized lane, skipping rows another
        // replica holds, and leases them as it returns them, so no second replica can pass the same filter
        // between a read and a lease. Unknown lanes are excluded inside the filter, so they neither consume
        // capacity nor get mutated.
        //
        // Due time and lease are both the database's: NextRetryAt is compared against the same clock that stamps
        // the lease, so a replica whose clock is skewed neither picks a row up early nor leaves it waiting. Each
        // claimed row is granted its own new lease generation, the token every later write of the attempt carries.
        var scope = FencedRows.GrantScope(_LeaseTable(table), _ClaimPrefix);
        var holder = LeaseHolder;
        var sql = scope.RenderClaim(
            $"{_t.Version} = @Version AND {_t.IntentType} = @IntentType AND {_t.NextRetryAt} IS NOT NULL AND {_t.NextRetryAt} <= {SqlDialectTokens.Now}{orphanFilter}{consumerCondition} AND {_terminalGuard}",
            [_t.NextRetryAt, _t.Id],
            attemptAssignment,
            returning,
            "BatchSize",
            // Every retry pickup compares the whole key of its table's filtered retry index: Version, IntentType, the
            // orphan flag of a received row, and NextRetryAt. SQL Server cannot see how few rows are due, so left to
            // choose it reads the whole retained history.
            seek: true
        );

        return await SqlAutonomousTransaction
            .RunAsync(
                operation,
                _CreateConnection,
                async (connection, transaction, ct) =>
                {
                    var poisonMessages = new List<PoisonMessage>();
                    var claimed = await RelationalCommand
                        .ExecuteReaderAsync(
                            connection,
                            transaction,
                            sql,
                            CommandTimeoutSeconds,
                            command =>
                            {
                                _dialect.AddParameter(
                                    command,
                                    "BatchSize",
                                    SqlColumnType.Int32,
                                    orphaned ? Options.OrphanProbeBatchSize : Options.RetryBatchSize
                                );
                                _BindVersion(command);
                                _dialect.AddParameter(
                                    command,
                                    "IntentType",
                                    SqlColumnType.Int16,
                                    MessageLaneCompatibility.ToPersistedValue(lane)
                                );
                                scope.Bind(command, Options.RetryPolicy.DispatchTimeout, holder);
                                consumerFilter?.Bind(command);
                            },
                            (reader, token) =>
                                _ReadRetryClaimAsync(reader, table, lane, received, holder, poisonMessages, token),
                            ct
                        )
                        .ConfigureAwait(false);

                    await _MarkPoisonMessagesTerminalAsync(connection, transaction, table, poisonMessages, ct)
                        .ConfigureAwait(false);

                    return (IEnumerable<MediumMessage>)claimed;
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The prefix of a claim's grant parameters: ClaimDuration and ClaimHolder.
    private const string _ClaimPrefix = "Claim";

    /// <summary>
    /// Reads the lease a claim granted a row: the generation and expiry at ordinals 1 and 2, as the grant scope returns
    /// them, and the takeover count at <paramref name="takeoverOrdinal"/>.
    /// </summary>
    private static RowLeaseSnapshot _ReadClaimedLease(DbDataReader reader, string? holder, int takeoverOrdinal)
    {
        return new RowLeaseSnapshot(
            Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
            RowLeaseState.Active,
            reader.GetFieldValue<DateTimeOffset>(2),
            holder,
            Convert.ToInt32(reader.GetValue(takeoverOrdinal), CultureInfo.InvariantCulture)
        );
    }

    // The claim reads the key, the granted generation, and its expiry first (ordinals 0-2), then these.
    private string[] _RetryClaimColumns() =>
        [_t.Content, _t.IntentType, _t.Retries, _t.InlineAttempts, _t.Added, _t.NextRetryAt, _t.LeaseTakeoverCount];

    private string[] _InboxClaimColumns() =>
        [
            _t.IsInboxRecord,
            _t.TenantPresent,
            _t.TenantId,
            _t.MessageId,
            _t.ContractIdentity,
            _t.ContractVersion,
            _t.ConsumerIdentity,
            _t.Generation,
            _t.GenerationIncarnationId,
            _t.AttemptId,
            _t.IsInboxOrphaned,
        ];

    private async Task<List<MediumMessage>> _ReadRetryClaimAsync(
        DbDataReader reader,
        string table,
        MessageLane lane,
        bool received,
        string? holder,
        List<PoisonMessage> poisonMessages,
        CancellationToken cancellationToken
    )
    {
        var messages = new List<MediumMessage>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var storageId = reader.GetGuid(0);
            var content = reader.GetString(3);
            var persistedLane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(4));
            if (persistedLane != lane)
            {
                throw new InvalidOperationException(
                    $"Retry pickup for lane '{lane}' returned persisted lane '{persistedLane}'."
                );
            }

            MediumMessage mediumMessage;
            try
            {
                mediumMessage = new MediumMessage
                {
                    StorageId = storageId,
                    Origin = _serializer.DeserializeRequired(content),
                    Content = content,
                    Lane = persistedLane,
                    Retries = reader.GetInt32(5),
                    InlineAttempts = reader.GetInt32(6),
#pragma warning disable CA1849 // the GetString(3) above already pulls the large Content column synchronously, so these remaining small columns cannot add blocking this row has not already paid for.
                    Added = reader.GetFieldValue<DateTimeOffset>(7),
                    NextRetryAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                    Lease = _ReadClaimedLease(reader, holder, takeoverOrdinal: 9),
                    // Ordinal 10 is the published table's transport and the received table's first inbox column.
                    TransportName = received || reader.IsDBNull(10) ? null : reader.GetString(10),
#pragma warning restore CA1849
                };

                if (received)
                {
                    // Only the received table counts attempts that failed before the handler ran; it follows the
                    // inbox columns.
                    mediumMessage.PreEntryFailures = reader.GetInt32(21);
                }

                if (received && reader.GetBoolean(10))
                {
                    var generation = reader.GetInt64(17);
                    var incarnationId = reader.GetGuid(18);
                    var attemptId = reader.GetGuid(19);
                    mediumMessage.InboxKey = new InboxKey(
                        reader.GetBoolean(11) ? reader.GetString(12) : null,
                        reader.GetString(13),
                        persistedLane,
                        reader.GetString(14),
                        reader.GetString(15),
                        reader.GetString(16),
                        generation
                    );
                    mediumMessage.InboxGeneration = new InboxGeneration(generation, incarnationId);
                    mediumMessage.InboxAttemptFence = new InboxAttemptFence(
                        storageId,
                        persistedLane,
                        generation,
                        incarnationId,
                        attemptId,
                        mediumMessage.Lease.Generation
                    );
                    mediumMessage.IsInboxOrphaned = reader.GetBoolean(20);
                }
            }
            catch (Exception ex)
            {
                _logger.LogPoisonMessageSkipped(storageId, table, ex);
                poisonMessages.Add(_CreatePoisonMessage(storageId, ex));
                continue;
            }

            messages.Add(mediumMessage);
        }

        return messages;
    }

    /// <summary>
    /// Marks the rows a claim could not deserialize as Failed, so they stop occupying the claim, inside a savepoint
    /// of the claim's transaction: if marking fails, the healthy rows' claim still commits and the poison rows stay
    /// leased until their lease expires.
    /// </summary>
    private async ValueTask _MarkPoisonMessagesTerminalAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        IReadOnlyList<PoisonMessage> poisonMessages,
        CancellationToken cancellationToken
    )
    {
        if (poisonMessages.Count == 0)
        {
            return;
        }

        // Each UPDATE binds four fixed parameters (@Ids, @StatusName, @ExpiresAfter, @PoisonFingerprint) plus two
        // per poison row (@Poison{i}, @PoisonInfo{i}), so chunk under _MaxCommandParameters to stay below SQL Server's
        // 2,100-parameter request limit. All chunks run inside one savepoint so either every row is marked or none.
        const int fixedParameters = 4;
        const int parametersPerRow = 2;
        const int maxChunkSize = (_MaxCommandParameters - fixedParameters) / parametersPerRow;

        // Expiry is decided against the database clock by the purge, so the database clock also stamps it.
        var received = _IsReceived(table);
        var receivedAssignments = received
            // The inbox generation ends, and its retention starts, and the row stops holding its sequential key. A row
            // that parks its key keeps it, and its retention starts when the key is released.
            ? $", {_t.SequenceKey}=CASE WHEN {_t.ParksKey} = {_t.True} THEN {_t.SequenceKey} END, {_t.AttemptId}=CASE WHEN {_t.IsInboxRecord} = {_t.True} THEN NULL ELSE {_t.AttemptId} END, {_t.TerminalAt}=CASE WHEN {_t.IsInboxRecord} = {_t.True} THEN {SqlDialectTokens.Now} ELSE {_t.TerminalAt} END, {_t.EffectiveExpiresAt}=CASE WHEN {_t.IsInboxRecord} = {_t.True} AND {_t.ParksKey} = {_t.False} THEN {_dialect.ShiftBySeconds(SqlDialectTokens.Now, _t.InboxRetentionSeconds)} ELSE {_t.EffectiveExpiresAt} END"
            : string.Empty;

        const string savepointName = "headless_poison_mark_batch";
        await transaction.SaveAsync(savepointName, cancellationToken).ConfigureAwait(false);

        try
        {
            foreach (var chunk in poisonMessages.Chunk(maxChunkSize))
            {
                // Each poison row records its own failure text. Its fingerprint is the fixed poison cause: the
                // exception says why this claim could not read the row, not what failed the message.
                var exceptions = string.Join(
                    ' ',
                    chunk.Select(
                        (_, index) =>
                            string.Create(CultureInfo.InvariantCulture, $"WHEN @Poison{index} THEN @PoisonInfo{index}")
                    )
                );
                var set =
                    $"{_t.StatusName}=@StatusName, {_t.NextRetryAt}=NULL, {_RevokeAnyLeaseAssignments(ending: RowLeaseState.Settled)}, {_t.ExpiresAt}={_dialect.ShiftByDuration(SqlDialectTokens.Now, "ExpiresAfter")}, {_t.ExceptionInfo}=CASE {_t.Id} {exceptions} END, {_t.FailureFingerprint}=@PoisonFingerprint, {_t.StampChange}{receivedAssignments}";

                var sql = _dialect.Render(
                    new SqlClockedStatement(
                        $"UPDATE {table} SET {set} WHERE {_dialect.InList(_t.Id, "Ids", SqlColumnType.Guid)} AND {_terminalGuard};"
                    )
                );

                await RelationalCommand
                    .ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        sql,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            _dialect.AddListParameter(
                                command,
                                "Ids",
                                SqlColumnType.Guid,
                                chunk.Select(static message => message.StorageId).ToArray()
                            );
                            _dialect.AddParameter(command, "StatusName", _StatusType, nameof(StatusName.Failed));
                            _dialect.AddDuration(command, "ExpiresAfter", Options.FailedMessageRetention);
                            _dialect.AddParameter(
                                command,
                                "PoisonFingerprint",
                                _FingerprintType,
                                MessagingFailureFingerprints.Poison
                            );

                            for (var index = 0; index < chunk.Length; index++)
                            {
                                var suffix = index.ToString(CultureInfo.InvariantCulture);
                                _dialect.AddParameter(
                                    command,
                                    "Poison" + suffix,
                                    SqlColumnType.Guid,
                                    chunk[index].StorageId
                                );
                                _dialect.AddParameter(
                                    command,
                                    "PoisonInfo" + suffix,
                                    _ContentType,
                                    chunk[index].ExceptionInfo
                                );
                            }
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            await transaction.ReleaseAsync(savepointName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!RetryHelper.IsCancellation(ex, cancellationToken))
        {
            foreach (var poisonMessage in poisonMessages)
            {
                _logger.LogPoisonMessageTerminalMarkFailed(poisonMessage.StorageId, table, ex);
            }

            await transaction.RollbackAsync(savepointName, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Revokes the active leases on published messages held by nodes in <paramref name="deadOwners"/>, so live replicas
    /// can claim them again without waiting for each lease to expire.
    /// </summary>
    /// <returns>The number of rows whose leases were revoked.</returns>
    public ValueTask<int> ReclaimDeadPublishedOwnersAsync(
        IReadOnlyCollection<string> deadOwners,
        CancellationToken cancellationToken = default
    )
    {
        return _ReclaimDeadOwnersAsync(
            "messaging.reclaim_dead_published_owners",
            _publishedTable,
            deadOwners,
            cancellationToken
        );
    }

    /// <summary>
    /// Revokes the active leases on received messages held by nodes in <paramref name="deadOwners"/>, so live replicas
    /// can claim them again without waiting for each lease to expire.
    /// </summary>
    /// <returns>The number of rows whose leases were revoked.</returns>
    public ValueTask<int> ReclaimDeadReceivedOwnersAsync(
        IReadOnlyCollection<string> deadOwners,
        CancellationToken cancellationToken = default
    )
    {
        return _ReclaimDeadOwnersAsync(
            "messaging.reclaim_dead_received_owners",
            _receivedTable,
            deadOwners,
            cancellationToken
        );
    }

    private async ValueTask<int> _ReclaimDeadOwnersAsync(
        string operation,
        string table,
        IReadOnlyCollection<string> deadOwners,
        CancellationToken cancellationToken
    )
    {
        if (deadOwners.Count == 0)
        {
            return 0;
        }

        // Intentionally blind to the version column: reclaim only revokes leases held by dead node incarnations, then
        // the normal pickup, which filters by it, decides which rows may be dispatched. Each revoked generation is
        // fenced, so a dead holder that comes back cannot write, renew, or end the row.
        var holders = deadOwners.Distinct(StringComparer.Ordinal).ToArray();
        var leaseTable = _LeaseTable(table);
        var condition = $"{_t.IntentType} IN (0, 1) AND {_terminalGuard}";
        var write = _Write(condition: condition);
        var reclaimed = 0;

        // Each holder binds its own parameter, so a long list goes in chunks; each batch is its own short transaction.
        foreach (var chunk in holders.Chunk(_MaxCommandParameters - 1))
        {
            int revoked;
            do
            {
                revoked = await _RunAsync(
                        operation,
                        transaction: null,
                        async (connection, tx, ct) =>
                            (
                                await FencedRows
                                    .RevokeHeldByAsync(
                                        leaseTable,
                                        connection,
                                        tx,
                                        chunk,
                                        _LeaseReleaseBatchSize,
                                        write,
                                        ct
                                    )
                                    .ConfigureAwait(false)
                            ).Count,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                reclaimed += revoked;
            } while (revoked == _LeaseReleaseBatchSize);
        }

        // The batches skip a row another transaction has locked, and the caller does not pass these owners again once
        // this returns, so a skipped row would stay leased until its lease expires.
        return reclaimed
            + await _ReclaimLockedRowsAsync(operation, table, holders, condition, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Revokes the live leases of <paramref name="holders"/> on rows another transaction has locked, waiting for one row
    /// at a time. It returns once none of them is left, and throws when a row stays locked past the command timeout.
    /// </summary>
    private async Task<int> _ReclaimLockedRowsAsync(
        string operation,
        string table,
        string[] holders,
        string condition,
        CancellationToken cancellationToken
    )
    {
        var holderType = SqlColumnType.Text(_LeaseTable(table).HolderMaxLength);

        // An expired lease is not waited for: the normal pickup claims its row as soon as the lock is gone.
        var held = $"{_t.LeaseLive} AND {_dialect.InList(_t.LeaseHolder, "Holders", holderType)} AND {condition}";
        var findSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_t.Id} FROM {table} {_storage.SeekHint} WHERE {held} ORDER BY {_t.LeaseExpiresAt} {_dialect.Limit("Limit")};"
            )
        );
        var reclaimed = 0;

        while (await findAsync().ConfigureAwait(false) is { } id)
        {
            // The transition waits for the row's lock and then decides on the row as the other transaction left it, so
            // a lease a live node has taken by then stays.
            var revoked = await _TransitionAsync(
                    operation,
                    transaction: null,
                    table,
                    held,
                    _RevokeAnyLeaseAssignments(),
                    [_t.Id],
                    command =>
                    {
                        _dialect.AddListParameter(command, "Holders", holderType, holders);
                        _dialect.AddParameter(command, "Id", SqlColumnType.Guid, id);
                    },
                    _ReadAppliedAsync,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (revoked)
            {
                reclaimed++;
            }
        }

        return reclaimed;

        Task<Guid?> findAsync()
        {
            return _storage.ReadAsync(
                operation,
                findSql,
                CommandTimeoutSeconds,
                command =>
                {
                    _dialect.AddListParameter(command, "Holders", holderType, holders);
                    _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, 1);
                },
                static async (reader, ct) =>
                    await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetGuid(0) : (Guid?)null,
                cancellationToken
            );
        }
    }

    /// <summary>
    /// Deletes expired terminal messages from the specified table in batches.
    /// Only rows in <c>Succeeded</c> or <c>Failed</c> state with <c>ExpiresAt</c> before
    /// <paramref name="timeout"/> and no pending retry (<c>NextRetryAt IS NULL</c>) are removed.
    /// </summary>
    /// <returns>The number of rows deleted.</returns>
    public async ValueTask<int> DeleteExpiresAsync(
        string table,
        DateTimeOffset timeout,
        int batchCount = 1000,
        CancellationToken cancellationToken = default
    )
    {
        if (_IsReceived(table))
        {
            return await _DeleteExpiredReceivedAsync(
                    "messaging.delete_expired_received",
                    timeout,
                    batchCount,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // The cutoff is the caller's retention decision, so it stays a parameter rather than the database clock. The
        // purge skips locked rows, which SQL Server allows only at READ COMMITTED, so it runs in a transaction that
        // sets the level itself.
        var sql = _dialect.Render(
            new SqlDeleteBatch(
                table,
                [_t.Id],
                $"{_t.IntentType} IN (0, 1) AND {_t.ExpiresAt} < @Timeout AND {_t.StatusName} IN ('{nameof(StatusName.Succeeded)}','{nameof(StatusName.Failed)}') AND {_t.NextRetryAt} IS NULL",
                "BatchCount"
            )
        );

        return await SqlAutonomousTransaction
            .RunAsync(
                "messaging.delete_expired_published",
                _CreateConnection,
                (connection, transaction, ct) =>
                    RelationalCommand.ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        sql,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            _dialect.AddParameter(command, "Timeout", SqlColumnType.Timestamp, timeout);
                            _dialect.AddParameter(command, "BatchCount", SqlColumnType.Int32, batchCount);
                        },
                        ct
                    ),
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes expired received rows, writing a cleanup receipt and audit for every inbox generation it removes, so an
    /// inbox's history records why a generation is gone.
    /// </summary>
    /// <remarks>
    /// A plain row expires at the caller's cutoff; an inbox generation expires at its own retention deadline, on the
    /// database clock, unless an operator holds it. Each kind is selected by its own statement so each reads its own
    /// expiry index, and both skip rows another transaction holds.
    /// </remarks>
    private async ValueTask<int> _DeleteExpiredReceivedAsync(
        string operation,
        DateTimeOffset timeout,
        int batchCount,
        CancellationToken cancellationToken
    )
    {
        string[] columns =
        [
            _t.Id,
            _t.IsInboxRecord,
            _t.GenerationIncarnationId,
            _t.StatusName,
            _t.ConsumerIdentity,
            _t.IntentType,
            _t.EffectiveExpiresAt,
        ];
        var terminal =
            $"{_t.StatusName} IN ('{nameof(StatusName.Succeeded)}','{nameof(StatusName.Failed)}') AND {_t.NextRetryAt} IS NULL AND {_t.IntentType} IN (0, 1)";
        var plainSql = _dialect.Render(
            new SqlLockBatch(
                _receivedTable,
                columns,
                $"{_t.IsInboxRecord} = {_t.False} AND {_t.ExpiresAt} < @Timeout AND {terminal}",
                [_t.ExpiresAt, _t.Id],
                "BatchCount"
            )
        );
        var inboxSql = _dialect.Render(
            new SqlLockBatch(
                _receivedTable,
                columns,
                $"{_t.IsInboxRecord} = {_t.True} AND {_t.IsHeld} = {_t.False} AND {_t.EffectiveExpiresAt} < @Instant AND {terminal}",
                [_t.EffectiveExpiresAt, _t.Id],
                "BatchCount"
            )
        );

        var deleted = await SqlAutonomousTransaction
            .RunAsync(
                operation,
                _CreateConnection,
                async (connection, transaction, ct) =>
                {
                    var now = await _ReadNowAsync(connection, transaction, ct).ConfigureAwait(false);
                    var plain = await _ReadExpiredReceivedAsync(
                            connection,
                            transaction,
                            plainSql,
                            command => _dialect.AddParameter(command, "Timeout", SqlColumnType.Timestamp, timeout),
                            batchCount,
                            ct
                        )
                        .ConfigureAwait(false);
                    var inbox = await _ReadExpiredReceivedAsync(
                            connection,
                            transaction,
                            inboxSql,
                            command => _dialect.AddParameter(command, "Instant", SqlColumnType.Timestamp, now),
                            batchCount,
                            ct
                        )
                        .ConfigureAwait(false);
                    // Both selections are bounded by the batch, then merged in expiry order and trimmed to it; a row
                    // locked past the trim stays where it is and is unlocked when this transaction ends.
                    var candidates = plain
                        .Concat(inbox)
                        .OrderBy(static row => row.EffectiveExpiresAt ?? DateTimeOffset.MaxValue)
                        .ThenBy(static row => row.Id)
                        .Take(batchCount)
                        .ToList();

                    if (candidates.Count == 0)
                    {
                        return candidates;
                    }

                    await _WriteCleanupHistoryAsync(
                            connection,
                            transaction,
                            [.. candidates.Where(static row => row.IsInbox)],
                            now,
                            ct
                        )
                        .ConfigureAwait(false);
                    await _DeleteLockedAsync(
                            connection,
                            transaction,
                            _receivedTable,
                            _t.Id,
                            candidates.Select(static row => row.Id).ToArray(),
                            ct
                        )
                        .ConfigureAwait(false);

                    return candidates;
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var row in deleted.Where(static row => row.IsInbox))
        {
            _metrics.RecordInbox(
                InboxMetricKind.Retention,
                row.ConsumerIdentity,
                row.Lane,
                InboxMetricOutcome.Expired,
                Options.MinimumInboxGuarantee,
                _storage.ProviderName
            );
        }

        return deleted.Count;
    }

    private async Task<List<ExpiredReceivedRow>> _ReadExpiredReceivedAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        Action<DbCommand> bindCutoff,
        int batchCount,
        CancellationToken cancellationToken
    )
    {
        return await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction,
                sql,
                CommandTimeoutSeconds,
                command =>
                {
                    bindCutoff(command);
                    _dialect.AddParameter(command, "BatchCount", SqlColumnType.Int32, batchCount);
                },
                static async (reader, ct) =>
                {
                    var rows = new List<ExpiredReceivedRow>();
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        rows.Add(
                            new ExpiredReceivedRow(
                                reader.GetGuid(0),
                                reader.GetBoolean(1),
                                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetGuid(2),
                                reader.GetString(3),
                                reader.GetString(4),
                                MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(5)),
                                await _ReadInstantAsync(reader, 6, ct).ConfigureAwait(false)
                            )
                        );
                    }

                    return rows;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes one cleanup receipt and its audit per expired inbox generation, chunked so a command stays under the
    /// engine's parameter limit.
    /// </summary>
    private async Task _WriteCleanupHistoryAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyList<ExpiredReceivedRow> rows,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        // Each row binds five parameters; a VALUES list is also capped at 1,000 rows on SQL Server.
        const int chunkSize = 300;
        foreach (var chunk in rows.Chunk(chunkSize))
        {
            var receipts = new List<string>(chunk.Length);
            var audits = new List<string>(chunk.Length);
            for (var index = 0; index < chunk.Length; index++)
            {
                var i = index.ToString(CultureInfo.InvariantCulture);
                receipts.Add(
                    $"(@Op{i},@Incarnation{i},'{nameof(MessagingOperationType.Cleanup)}',@Status{i},'{_CleanupActor}','{_CleanupReason}','{nameof(InboxOperationOutcome.Applied)}',@Storage{i},@Instant)"
                );
                audits.Add(
                    $"(@Audit{i},@Op{i},@Incarnation{i},'{nameof(MessagingOperationType.Cleanup)}','{_CleanupActor}','{_CleanupReason}','{nameof(InboxOperationOutcome.Applied)}',@Instant)"
                );
            }

            var sql = $"""
                INSERT INTO {_t.Receipts} ({_t.OperationId},{_t.GenerationIncarnationId},{_t.OperationType},{_t.ExpectedStatus},{_t.Actor},{_t.Reason},{_t.Outcome},{_t.StorageId},{_t.CreatedAt})
                VALUES {string.Join(',', receipts)};
                INSERT INTO {_t.Audit} ({_t.AuditId},{_t.OperationId},{_t.GenerationIncarnationId},{_t.OperationType},{_t.Actor},{_t.Reason},{_t.Outcome},{_t.CreatedAt})
                VALUES {string.Join(',', audits)};
                """;

            await RelationalCommand
                .ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    sql,
                    CommandTimeoutSeconds,
                    command =>
                    {
                        _dialect.AddParameter(command, "Instant", SqlColumnType.Timestamp, now);
                        for (var index = 0; index < chunk.Length; index++)
                        {
                            var i = index.ToString(CultureInfo.InvariantCulture);
                            var row = chunk[index];
                            _dialect.AddParameter(command, "Op" + i, SqlColumnType.Guid, _guidGenerator.Create());
                            _dialect.AddParameter(command, "Audit" + i, SqlColumnType.Guid, _guidGenerator.Create());
                            _dialect.AddParameter(
                                command,
                                "Incarnation" + i,
                                SqlColumnType.Guid,
                                row.GenerationIncarnationId
                            );
                            _dialect.AddParameter(command, "Status" + i, _StatusType, row.StatusName);
                            _dialect.AddParameter(command, "Storage" + i, SqlColumnType.Guid, row.Id);
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private const string _CleanupActor = "headless.messaging.collector";
    private const string _CleanupReason = "retention_expired";

    private sealed record ExpiredReceivedRow(
        Guid Id,
        bool IsInbox,
        Guid? GenerationIncarnationId,
        string StatusName,
        string ConsumerIdentity,
        MessageLane Lane,
        DateTimeOffset? EffectiveExpiresAt
    );

    /// <summary>Reads the database clock once, for a transaction that stamps several rows with one instant.</summary>
    private async Task<DateTimeOffset> _ReadNowAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        return await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction,
                _dialect.Render(new SqlClockedStatement($"SELECT {SqlDialectTokens.Now};")),
                CommandTimeoutSeconds,
                bind: null,
                static async (reader, ct) =>
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("The database clock read returned no row.");
                    }

                    return await reader.GetFieldValueAsync<DateTimeOffset>(0, ct).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Selects delayed and stale-queued messages inside a transaction and invokes <paramref name="scheduleTask"/> to
    /// re-enqueue them, committing after it completes. The selection locks the rows it returns and skips rows another
    /// replica is scheduling.
    /// </summary>
    public async ValueTask ScheduleMessagesOfDelayedAsync(
        Func<DbTransaction?, IEnumerable<MediumMessage>, ValueTask> scheduleTask,
        CancellationToken cancellationToken = default
    )
    {
        // Due time is the database's: the windows are measured from the database clock, the clock every other due
        // decision reads, so a replica whose clock is skewed neither schedules a message early nor holds it back.
        // Each status is selected by its own bounded statement, so each reads its own index in due order.
        string[] columns =
        [
            _t.Id,
            _t.Content,
            _t.IntentType,
            _t.Retries,
            _t.InlineAttempts,
            _t.Added,
            _t.ExpiresAt,
            _t.Transport,
        ];
        var delayedSql = _dialect.Render(
            new SqlLockBatch(
                _publishedTable,
                columns,
                $"{_t.Version} = @Version AND {_t.IntentType} IN (0, 1) AND {_t.StatusName} = '{nameof(StatusName.Delayed)}' AND {_t.ExpiresAt} < {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Lookahead")}",
                [_t.ExpiresAt, _t.Id],
                "BatchSize"
            )
        );
        var queuedSql = _dialect.Render(
            new SqlLockBatch(
                _publishedTable,
                columns,
                $"{_t.Version} = @Version AND {_t.IntentType} IN (0, 1) AND {_t.StatusName} = '{nameof(StatusName.Queued)}' AND {_t.ExpiresAt} < {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Lookback", subtract: true)}",
                [_t.ExpiresAt, _t.Id],
                "BatchSize"
            )
        );

        await using var connection = _CreateConnection();
        await connection.OpenAutonomousAsync(cancellationToken).ConfigureAwait(false);
        // Explicit, so the selection runs at READ COMMITTED whatever a pooled session last used: SQL Server refuses to
        // skip locked rows at a stricter level.
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        var poisonMessages = new List<PoisonMessage>();
        var batchSize = Options.SchedulerBatchSize;
        var messages = new List<MediumMessage>();
        foreach (var sql in (string[])[delayedSql, queuedSql])
        {
            messages.AddRange(
                await RelationalCommand
                    .ExecuteReaderAsync(
                        connection,
                        transaction,
                        sql,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            _BindVersion(command);
                            _dialect.AddDuration(command, "Lookahead", DelayedMessageLookahead);
                            _dialect.AddDuration(command, "Lookback", _QueuedMessageLookback);
                            _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);
                        },
                        (reader, ct) => _ReadScheduledAsync(reader, poisonMessages, ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        var messageList = messages
            .OrderBy(static message => message.ExpiresAt)
            .ThenBy(static message => message.StorageId)
            .Take(batchSize)
            .ToList();

        _logger.LogSchedulerBatchFetched(messageList.Count, _publishedTable);

        await _MarkPoisonMessagesTerminalAsync(
                connection,
                transaction,
                _publishedTable,
                poisonMessages,
                cancellationToken
            )
            .ConfigureAwait(false);

        await scheduleTask(transaction, messageList).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<MediumMessage>> _ReadScheduledAsync(
        DbDataReader reader,
        List<PoisonMessage> poisonMessages,
        CancellationToken cancellationToken
    )
    {
        var messages = new List<MediumMessage>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var storageId = reader.GetGuid(0);
            var content = reader.GetString(1);

            try
            {
                messages.Add(
                    new MediumMessage
                    {
                        StorageId = storageId,
                        Origin = _serializer.DeserializeRequired(content),
                        Content = content,
                        Lane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(2)),
                        Retries = reader.GetInt32(3),
                        InlineAttempts = reader.GetInt32(4),
                        Added = await reader
                            .GetFieldValueAsync<DateTimeOffset>(5, cancellationToken)
                            .ConfigureAwait(false),
                        ExpiresAt = await _ReadInstantAsync(reader, 6, cancellationToken).ConfigureAwait(false),
                        TransportName = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(7),
                    }
                );
            }
            catch (Exception ex)
            {
                _logger.LogPoisonMessageSkipped(storageId, _publishedTable, ex);
                poisonMessages.Add(_CreatePoisonMessage(storageId, ex));
            }
        }

        return messages;
    }

    /// <summary>
    /// Renders the delayed-status claim once using a constant <c>'Delayed'</c> literal so PostgreSQL proves
    /// partial-index implication for <c>idx_messaging_published_delayed</c> and SQL Server seeks cleanly without an OR.
    /// </summary>
    private string _RenderClaimDelayed()
    {
        var scope = FencedRows.GrantScope(_t.PublishedLease, _ClaimPrefix);
        return scope.RenderClaim(
            $"""
            {_t.Version}=@Version
            AND {_t.IntentType} IN (0, 1)
            AND {_t.StatusName}='{nameof(StatusName.Delayed)}'
            AND {_t.ExpiresAt} < {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Lookahead")}
            """,
            [_t.ExpiresAt, _t.Id],
            $"{_t.StatusName}='{nameof(StatusName.Queued)}', {_t.StampChange}",
            [
                _t.Content,
                _t.IntentType,
                _t.Retries,
                _t.InlineAttempts,
                _t.Added,
                _t.ExpiresAt,
                _t.LeaseTakeoverCount,
                _t.Transport,
            ],
            "BatchSize",
            deadlineExpression: _dialect.ShiftByDuration(
                $"CASE WHEN {_t.ExpiresAt} > {SqlDialectTokens.Now} THEN {_t.ExpiresAt} ELSE {SqlDialectTokens.Now} END",
                _ClaimPrefix + "Duration"
            )
        );
    }

    /// <summary>
    /// Renders the stale-queued claim once using a constant <c>'Queued'</c> literal so PostgreSQL proves
    /// partial-index implication for <c>idx_messaging_published_version_expires_at_queued</c> and SQL Server seeks
    /// cleanly without an OR.
    /// </summary>
    private string _RenderClaimStaleQueued()
    {
        var scope = FencedRows.GrantScope(_t.PublishedLease, _ClaimPrefix);
        return scope.RenderClaim(
            $"""
            {_t.Version}=@Version
            AND {_t.IntentType} IN (0, 1)
            AND {_t.StatusName}='{nameof(StatusName.Queued)}'
            AND {_t.ExpiresAt} < {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Lookback", subtract: true)}
            """,
            [_t.ExpiresAt, _t.Id],
            // A stale Queued row claimed again only changes its lease, so its change marker stays untouched.
            $"{_t.StatusName}='{nameof(StatusName.Queued)}'",
            [
                _t.Content,
                _t.IntentType,
                _t.Retries,
                _t.InlineAttempts,
                _t.Added,
                _t.ExpiresAt,
                _t.LeaseTakeoverCount,
                _t.Transport,
            ],
            "BatchSize",
            deadlineExpression: _dialect.ShiftByDuration(
                $"CASE WHEN {_t.ExpiresAt} > {SqlDialectTokens.Now} THEN {_t.ExpiresAt} ELSE {SqlDialectTokens.Now} END",
                _ClaimPrefix + "Duration"
            )
        );
    }

    public async ValueTask<IReadOnlyList<MediumMessage>> ClaimDelayedMessagesAsync(
        CancellationToken cancellationToken = default
    )
    {
        // Two bounded claim statements inside one transaction move stale Queued rows and due Delayed rows to Queued
        // and lease them past their due time, skipping rows another replica holds. Splitting by constant status literal
        // lets each branch use its own partial/filtered index instead of scanning retained terminal rows. Stale Queued
        // rows are already past due, so they claim first and Delayed rows fill the remaining batch capacity.
        var scope = FencedRows.GrantScope(_t.PublishedLease, _ClaimPrefix);
        var holder = LeaseHolder;
        var batchSize = Options.SchedulerBatchSize;

        // The transaction commits without the caller's token: an engine may commit after accepting COMMIT even when
        // the client then observes cancellation, and the claim must not lose winners it already leased.
        var claimed = await SqlAutonomousTransaction
            .RunAsync(
                "messaging.claim_delayed_messages",
                _CreateConnection,
                async (connection, transaction, ct) =>
                {
                    var poisonMessages = new List<PoisonMessage>();
                    var messages = await RelationalCommand
                        .ExecuteReaderAsync(
                            connection,
                            transaction,
                            ClaimStaleQueuedSqlForTest,
                            CommandTimeoutSeconds,
                            command =>
                            {
                                _BindVersion(command);
                                _dialect.AddDuration(command, "Lookback", _QueuedMessageLookback);
                                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);
                                scope.Bind(command, Options.RetryPolicy.DispatchTimeout, holder);
                            },
                            (reader, token) => _ReadDelayedClaimAsync(reader, holder, poisonMessages, token),
                            ct
                        )
                        .ConfigureAwait(false);

                    var remaining = batchSize - messages.Count;
                    if (remaining > 0)
                    {
                        var delayed = await RelationalCommand
                            .ExecuteReaderAsync(
                                connection,
                                transaction,
                                ClaimDelayedSqlForTest,
                                CommandTimeoutSeconds,
                                command =>
                                {
                                    _BindVersion(command);
                                    _dialect.AddDuration(command, "Lookahead", DelayedMessageLookahead);
                                    _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, remaining);
                                    scope.Bind(command, Options.RetryPolicy.DispatchTimeout, holder);
                                },
                                (reader, token) => _ReadDelayedClaimAsync(reader, holder, poisonMessages, token),
                                ct
                            )
                            .ConfigureAwait(false);

                        messages.AddRange(delayed);
                    }

                    await _MarkPoisonMessagesTerminalAsync(connection, transaction, _publishedTable, poisonMessages, ct)
                        .ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    return messages;
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The claim reports rows in no particular order; callers dispatch in due order.
        claimed.Sort(
            static (left, right) =>
            {
                var expiresComparison = Nullable.Compare(left.ExpiresAt, right.ExpiresAt);
                return expiresComparison != 0 ? expiresComparison : left.StorageId.CompareTo(right.StorageId);
            }
        );
        return claimed;
    }

    private async Task<List<MediumMessage>> _ReadDelayedClaimAsync(
        DbDataReader reader,
        string? holder,
        List<PoisonMessage> poisonMessages,
        CancellationToken cancellationToken
    )
    {
        var messages = new List<MediumMessage>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var storageId = reader.GetGuid(0);
            var content = reader.GetString(3);
            try
            {
                messages.Add(
                    new MediumMessage
                    {
                        StorageId = storageId,
                        Origin = _serializer.DeserializeRequired(content),
                        Content = content,
                        Lane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(4)),
                        Retries = reader.GetInt32(5),
                        InlineAttempts = reader.GetInt32(6),
                        Added = await reader
                            .GetFieldValueAsync<DateTimeOffset>(7, cancellationToken)
                            .ConfigureAwait(false),
                        ExpiresAt = await reader
                            .GetFieldValueAsync<DateTimeOffset>(8, cancellationToken)
                            .ConfigureAwait(false),
#pragma warning disable CA1849 // the GetString(3) above already pulls the large Content column synchronously, so these small lease columns cannot add blocking this row has not already paid for.
                        Lease = _ReadClaimedLease(reader, holder, takeoverOrdinal: 9),
                        TransportName = reader.IsDBNull(10) ? null : reader.GetString(10),
#pragma warning restore CA1849
                    }
                );
            }
            catch (Exception ex)
            {
                _logger.LogPoisonMessageSkipped(storageId, _publishedTable, ex);
                poisonMessages.Add(_CreatePoisonMessage(storageId, ex));
            }
        }

        return messages;
    }
}
