// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

/// <summary>
/// The bulk received-row operations a batch consumer drives: lease and reserve, renew, state write, defer, release,
/// and the transactional complete and commit probe.
/// </summary>
/// <remarks>
/// <para>
/// The lease and the deferral are one claim statement each: one clock reading, every row judged and written by that
/// statement, and each written row reported back. A row another transaction has locked is skipped and reported held,
/// as every batch claim of this store skips it, so the statement never waits and never deadlocks. A list parameter
/// carries the rows, so a batch of any size stays under an engine's parameter limit.
/// </para>
/// <para>
/// Renewal, release, the state write, and completion keep the one-row shape (a locking read, then the fenced
/// transition), because each must wait out another writer of its row and read the clock after that wait. Their rows
/// run in storage-id order inside one transaction, the caller's or the store's own, so the batch commits once and two
/// batches over the same rows cannot deadlock.
/// </para>
/// </remarks>
internal sealed partial class RelationalDataStorage
{
    private const string _RowsParameter = "Rows";
    private const string _RefusedParameter = "Refused";
    private const string _BatchSizeParameter = "BatchSize";

    // A row as the caller read it: its id and the two retry counters the write is fenced on.
    private static readonly SqlColumnType[] _CounterRowTypes =
    [
        SqlColumnType.Guid,
        SqlColumnType.Int32,
        SqlColumnType.Int32,
    ];

    // A completed row's fenced generation: id, lane, inbox generation, and its incarnation.
    private static readonly SqlColumnType[] _CompletedProbeTypes =
    [
        SqlColumnType.Guid,
        SqlColumnType.Int16,
        SqlColumnType.Int64,
        SqlColumnType.Guid,
    ];

    // A witnessed row: the completed row's columns, then the witness its failure write stamped as the attempt.
    private static readonly SqlColumnType[] _WitnessedProbeTypes =
    [
        SqlColumnType.Guid,
        SqlColumnType.Int16,
        SqlColumnType.Int64,
        SqlColumnType.Guid,
        SqlColumnType.Guid,
    ];

    /// <summary>The bulk statements, rendered once: they depend only on the dialect and the table names.</summary>
    private sealed record BatchReceiveSql(string Lease, string Defer, string Refusals, string Probe);

    private BatchReceiveSql _RenderBatchReceive()
    {
        var counterRows = _dialect.InTuples([_t.Id, _t.Retries, _t.InlineAttempts], _RowsParameter, _CounterRowTypes);

        // The claim adds the lease's own fence (no live attempt holds the row) to this filter. A granted row reserves
        // its next inline attempt and, when it is an inbox row, starts a new inbox attempt, as the one-row take does.
        var lease = FencedRows
            .GrantScope(_t.ReceivedLease, _TakePrefix)
            .RenderClaim(
                $"{counterRows} AND {_terminalGuard}",
                [_t.Id],
                $"{_t.InlineAttempts}={_t.InlineAttempts} + 1, {_t.AttemptId}=CASE WHEN {_t.IsInboxRecord} = {_t.True} THEN {_dialect.NewGuid()} ELSE NULL END",
                [_t.LeaseTakeoverCount, _t.AttemptId],
                _BatchSizeParameter
            );

        // Only the due time moves, and only on a row no attempt holds, as the one-row deferral does.
        var defer = _dialect.Render(
            new SqlClaimNext(
                _receivedTable,
                [_t.Id],
                $"{counterRows} AND NOT {_t.LeaseLive} AND {_terminalGuard}",
                [_t.Id],
                _deferReceivedRetrySet,
                [_t.Id],
                _BatchSizeParameter
            )
        );

        var refusals = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_t.Id}, CASE WHEN {_terminalGuard} THEN 0 ELSE 1 END, CASE WHEN {_t.LeaseLive} THEN 1 ELSE 0 END, {_t.Retries}, {_t.InlineAttempts} FROM {_receivedTable} WHERE {_dialect.InList(_t.Id, _RefusedParameter, SqlColumnType.Guid)};"
            )
        );

        var completed = _dialect.InTuples(
            [_t.Id, _t.IntentType, _t.Generation, _t.GenerationIncarnationId],
            "Completed",
            _CompletedProbeTypes
        );
        var witnessed = _dialect.InTuples(
            [_t.Id, _t.IntentType, _t.Generation, _t.GenerationIncarnationId, _t.AttemptId],
            "Witnessed",
            _WitnessedProbeTypes
        );

        // Either kind of row proves the commit on its own, so a row a later writer has advanced since never hides it.
        var probe = $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM {_receivedTable}
                WHERE {_t.IsInboxRecord} = {_t.True}
                  AND (
                    ({completed} AND {_t.StatusName}='{nameof(
                StatusName.Succeeded
            )}' AND {_t.NextRetryAt} IS NULL AND {_t.AttemptId} IS NULL)
                    OR {witnessed}
                  )
            ) THEN 1 ELSE 0 END;
            """;

        return new BatchReceiveSql(lease, defer, refusals, probe);
    }

    public async ValueTask<IReadOnlyList<ReceivedRowResult>> LeaseReceivesAndReserveAttemptsAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        const string operation = "messaging.lease_receives_and_reserve_attempts";
        var holder = LeaseHolder;
        var scope = FencedRows.GrantScope(_t.ReceivedLease, _TakePrefix);
        var granted = await _RunAsync(
                operation,
                transaction: null,
                (connection, tx, ct) =>
                    RelationalCommand.ExecuteReaderAsync(
                        connection,
                        tx,
                        _batchReceiveSql.Lease,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            _BindCounterRows(command, messages);
                            scope.Bind(command, leaseDuration, holder);
                            _dialect.AddParameter(command, _BatchSizeParameter, SqlColumnType.Int32, messages.Count);
                        },
                        (reader, token) => _ReadGrantedLeasesAsync(reader, holder, token),
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        var refusals = await _ReadRefusalsAsync(operation, messages, granted.ContainsKey, cancellationToken)
            .ConfigureAwait(false);

        var results = new ReceivedRowResult[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (!granted.TryGetValue(message.StorageId, out var grant))
            {
                results[i] = ReceivedRowBatches.Refused(message.StorageId, refusals[message.StorageId]);
                continue;
            }

            // Mirror what the store wrote, not a locally recomputed lease or counter.
            message.Lease = grant.Lease;
            message.InlineAttempts++;
            if (grant.AttemptId is { } attemptId && message.InboxGeneration is { } generation)
            {
                message.InboxAttemptFence = new InboxAttemptFence(
                    message.StorageId,
                    message.Lane,
                    generation.Number,
                    generation.IncarnationId,
                    attemptId,
                    grant.Lease.Generation
                );
            }

            results[i] = new ReceivedRowResult
            {
                StorageId = message.StorageId,
                Outcome = ReceivedRowOutcome.Applied,
                Lease = grant.Lease,
            };
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<ReceivedRowResult>> RenewReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        var leaseTable = _t.ReceivedLease;
        var order = ReceivedRowBatches.StorageIdOrder(messages, static message => message.StorageId);
        var renewals = await _RunAsync(
                "messaging.renew_receive_leases",
                transaction: null,
                async (connection, tx, ct) =>
                {
                    var outcomes = new LeaseRenewalResult?[messages.Count];
                    foreach (var i in order)
                    {
                        var message = messages[i];
                        if (message.Lease.State != RowLeaseState.Active)
                        {
                            continue;
                        }

                        outcomes[i] = await FencedRows
                            .RenewAsync(leaseTable, connection, tx, _LeaseRow(leaseTable, message), leaseDuration, ct)
                            .ConfigureAwait(false);
                    }

                    return outcomes;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var results = new ReceivedRowResult[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (renewals[i] is not { Status: LeaseRenewalStatus.Renewed } renewal)
            {
                results[i] = ReceivedRowBatches.Refused(
                    message.StorageId,
                    renewals[i]?.Status == LeaseRenewalStatus.Settled
                        ? ReceivedRowOutcome.Terminal
                        : ReceivedRowOutcome.Stale
                );
                continue;
            }

            message.Lease = message.Lease with { ExpiresAt = renewal.ExpiresAt };
            results[i] = new ReceivedRowResult
            {
                StorageId = message.StorageId,
                Outcome = ReceivedRowOutcome.Applied,
                Lease = message.Lease,
            };
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<ReceivedRowResult>> ChangeReceiveRetryStatesAsync(
        IReadOnlyList<ReceiveRetryStateChange> changes,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(changes);
        ReceivedRowBatches.RequireDistinct(changes, static change => change.Message.StorageId, nameof(changes));

        if (changes.Count == 0)
        {
            return [];
        }

        var writes = new ChangeStateWrite[changes.Count];
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            writes[i] = new ChangeStateWrite(
                _receivedTable,
                change.Message,
                change.State,
                change.ContentWrite is MessageContentWrite.Refresh ? _RefreshContent(change.Message) : null,
                change.RetryDelay,
                change.KeepLease,
                change.OriginalRetries,
                change.OriginalInlineAttempts,
                change.SettleWitness
            );
        }

        return await _WriteChangeStatesAsync(
                "messaging.change_receive_retry_states",
                writes,
                transaction,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    async ValueTask<IReadOnlyList<ReceivedRowResult>> ITransactionalInboxStorage.CompleteReceivedInboxesAsync(
        IReadOnlyList<MediumMessage> messages,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsNotNull(transaction);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        var writes = new ChangeStateWrite[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            writes[i] = new ChangeStateWrite(
                _receivedTable,
                message,
                StatusName.Succeeded,
                message.HasUnpersistedOriginChanges ? _RefreshContent(message) : null,
                RetryDelay: null,
                KeepLease: false,
                message.Retries,
                message.InlineAttempts,
                SettleWitness: null
            );
        }

        return await _WriteChangeStatesAsync(
                "messaging.complete_received_inboxes",
                writes,
                transaction,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes each row's fenced state change in storage-id order, in the caller's transaction or one of the store's own,
    /// and hands each applied row's lease, and its settle witness, back on the row's message.
    /// </summary>
    private async Task<IReadOnlyList<ReceivedRowResult>> _WriteChangeStatesAsync(
        string operation,
        ChangeStateWrite[] writes,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        var order = ReceivedRowBatches.StorageIdOrder(writes, static write => write.Message.StorageId);
        var written = await _RunAsync(
                operation,
                transaction,
                async (connection, tx, ct) =>
                {
                    var outcomes = new SqlFenced<LockedRowLease, RowLeaseSnapshot>[writes.Length];
                    foreach (var i in order)
                    {
                        outcomes[i] = await _WriteChangeStateAsync(connection, tx, writes[i], ct).ConfigureAwait(false);
                    }

                    return outcomes;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var results = new ReceivedRowResult[writes.Length];
        for (var i = 0; i < writes.Length; i++)
        {
            var write = writes[i];
            var message = write.Message;
            if (!written[i].IsAccepted)
            {
                results[i] = ReceivedRowBatches.Refused(message.StorageId, _RefusalOf(written[i]));
                continue;
            }

            message.Lease = written[i].Match(static (lease, _) => lease, static _ => default);
            if (write.SettleWitness is { } witness && message.InboxAttemptFence is { } fence)
            {
                message.InboxAttemptFence = fence with { AttemptId = witness };
            }

            results[i] = new ReceivedRowResult
            {
                StorageId = message.StorageId,
                Outcome = ReceivedRowOutcome.Applied,
                Lease = message.Lease,
            };
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<ReceivedRowResult>> DeferReceivedDispatchesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositiveOrZero(delay);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        const string operation = "messaging.defer_received_dispatches";
        var deferred = await _RunAsync(
                operation,
                transaction: null,
                (connection, tx, ct) =>
                    RelationalCommand.ExecuteReaderAsync(
                        connection,
                        tx,
                        _batchReceiveSql.Defer,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            _BindCounterRows(command, messages);
                            _dialect.AddDuration(command, "RetryDelay", delay);
                            _dialect.AddParameter(command, _BatchSizeParameter, SqlColumnType.Int32, messages.Count);
                        },
                        static async (reader, token) =>
                        {
                            var ids = new HashSet<Guid>();
                            while (await reader.ReadAsync(token).ConfigureAwait(false))
                            {
                                ids.Add(reader.GetGuid(0));
                            }

                            return ids;
                        },
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        var refusals = await _ReadRefusalsAsync(operation, messages, deferred.Contains, cancellationToken)
            .ConfigureAwait(false);

        var results = new ReceivedRowResult[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var storageId = messages[i].StorageId;
            results[i] = deferred.Contains(storageId)
                ? new ReceivedRowResult { StorageId = storageId, Outcome = ReceivedRowOutcome.Applied }
                : ReceivedRowBatches.Refused(storageId, refusals[storageId]);
        }

        return results;
    }

    public async ValueTask<IReadOnlyList<ReceivedRowResult>> ReleaseReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        var leaseTable = _t.ReceivedLease;
        var order = ReceivedRowBatches.StorageIdOrder(messages, static message => message.StorageId);

        // The release also makes the row due at once on the store's clock, so retry pickup takes it now instead of
        // waiting out a due time set for the dispatch that never ran.
        var set = $"{_t.NextRetryAt}={SqlDialectTokens.Now}, {_t.StampChange}";
        var released = await _RunAsync(
                "messaging.release_receive_leases",
                transaction: null,
                async (connection, tx, ct) =>
                {
                    var outcomes = new SqlFenced<LockedRowLease, bool>?[messages.Count];
                    foreach (var i in order)
                    {
                        var message = messages[i];
                        if (message.Lease.State != RowLeaseState.Active)
                        {
                            continue;
                        }

                        var write = _Write(
                            set: set,
                            condition: _releaseLeaseCondition[1],
                            bind: command =>
                            {
                                _BindLane(command, message.Lane);
                                _BindInboxAttempt(command, message.InboxAttemptFence, matchStorageId: true);
                            }
                        );
                        outcomes[i] = await FencedRows
                            .ReleaseAsync(
                                leaseTable,
                                connection,
                                tx,
                                _LeaseRow(leaseTable, message),
                                write,
                                _ReadNothing,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    return outcomes;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var results = new ReceivedRowResult[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var storageId = messages[i].StorageId;
            results[i] = released[i] switch
            {
                { IsAccepted: true } => new ReceivedRowResult
                {
                    StorageId = storageId,
                    Outcome = ReceivedRowOutcome.Applied,
                },
                { } refused => ReceivedRowBatches.Refused(storageId, _RefusalOf(refused)),
                null => ReceivedRowBatches.Refused(storageId, ReceivedRowOutcome.Stale),
            };
        }

        return results;
    }

    async ValueTask<InboxCommitProbe> ITransactionalInboxStorage.ProbeReceivedInboxBatchCommitAsync(
        ReceivedInboxBatchProbe batch,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(batch);

        if (batch.Completed.Count == 0 && batch.Witnessed.Count == 0)
        {
            return InboxCommitProbe.Indeterminate;
        }

        IReadOnlyList<object> completedRow(InboxAttemptFence fence) =>
            [
                fence.StorageId,
                MessageLaneCompatibility.ToPersistedValue(fence.Lane),
                fence.Generation,
                fence.GenerationIncarnationId,
            ];

        IReadOnlyList<object> witnessedRow(InboxAttemptFence fence) => [.. completedRow(fence), fence.AttemptId];

        try
        {
            await using var connection = _CreateConnection();
            return await RelationalCommand
                .ExecuteReaderAsync(
                    connection,
                    transaction: null,
                    _batchReceiveSql.Probe,
                    CommandTimeoutSeconds,
                    command =>
                    {
                        _AddParameters(
                            command,
                            _dialect.CreateTupleListParameters(
                                "Completed",
                                _CompletedProbeTypes,
                                [.. batch.Completed.Select(completedRow)]
                            )
                        );
                        _AddParameters(
                            command,
                            _dialect.CreateTupleListParameters(
                                "Witnessed",
                                _WitnessedProbeTypes,
                                [.. batch.Witnessed.Select(witnessedRow)]
                            )
                        );
                    },
                    static async (reader, ct) =>
                        await reader.ReadAsync(ct).ConfigureAwait(false)
                        && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 1
                            ? InboxCommitProbe.Committed
                            : InboxCommitProbe.Indeterminate,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogInboxCommitProbeFailed(ex);
            return InboxCommitProbe.Indeterminate;
        }
    }

    /// <summary>Binds each message's id and retry counters as the tuple list the claim filters on.</summary>
    private void _BindCounterRows(DbCommand command, IReadOnlyList<MediumMessage> messages)
    {
        _AddParameters(
            command,
            _dialect.CreateTupleListParameters(
                _RowsParameter,
                _CounterRowTypes,
                [
                    .. messages.Select(static message =>
                        (IReadOnlyList<object>)[message.StorageId, message.Retries, message.InlineAttempts]
                    ),
                ]
            )
        );
    }

    private static void _AddParameters(DbCommand command, IReadOnlyList<DbParameter> parameters)
    {
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>Reads each granted row of a bulk lease: its id, the granted lease, and the inbox attempt it started.</summary>
    private static async Task<Dictionary<Guid, (RowLeaseSnapshot Lease, Guid? AttemptId)>> _ReadGrantedLeasesAsync(
        DbDataReader reader,
        string? holder,
        CancellationToken cancellationToken
    )
    {
        // The grant scope returns the id, the generation, and the expiry first; the takeover count and the attempt follow.
        var granted = new Dictionary<Guid, (RowLeaseSnapshot, Guid?)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Guid? attemptId = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetGuid(4);
            granted[reader.GetGuid(0)] = (_ReadClaimedLease(reader, holder, takeoverOrdinal: 3), attemptId);
        }

        return granted;
    }

    /// <summary>
    /// Reads why each row a bulk lease or deferral left out was refused, after that write committed. A row another
    /// writer had locked when the write skipped it reads as held.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, ReceivedRowOutcome>> _ReadRefusalsAsync(
        string operation,
        IReadOnlyList<MediumMessage> messages,
        Func<Guid, bool> applied,
        CancellationToken cancellationToken
    )
    {
        var refused = messages.Where(message => !applied(message.StorageId)).ToArray();
        var outcomes = new Dictionary<Guid, ReceivedRowOutcome>(refused.Length);
        if (refused.Length == 0)
        {
            return outcomes;
        }

        Dictionary<Guid, (bool Terminal, bool Live, int Retries, int InlineAttempts)> rows;
        try
        {
            // Read outside the write's transaction, which has committed, so the read holds no lock while it waits on a
            // row another writer still has locked.
            await using var connection = _CreateConnection();
            rows = await RelationalCommand
                .ExecuteReaderAsync(
                    connection,
                    transaction: null,
                    _batchReceiveSql.Refusals,
                    CommandTimeoutSeconds,
                    command =>
                        _dialect.AddListParameter(
                            command,
                            _RefusedParameter,
                            SqlColumnType.Guid,
                            refused.Select(static message => message.StorageId).ToArray()
                        ),
                    static async (reader, ct) =>
                    {
                        var read = new Dictionary<Guid, (bool, bool, int, int)>();
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            read[reader.GetGuid(0)] = (
                                Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1,
                                Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1,
                                reader.GetInt32(3),
                                reader.GetInt32(4)
                            );
                        }

                        return read;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The write already committed, so its granted rows must still reach the caller; only the reasons are lost.
            _logger.LogReceivedRowRefusalsUnread(refused.Length, operation, ex);
            foreach (var message in refused)
            {
                outcomes[message.StorageId] = ReceivedRowOutcome.Held;
            }

            return outcomes;
        }

        foreach (var message in refused)
        {
            outcomes[message.StorageId] = rows.TryGetValue(message.StorageId, out var row)
                ? row switch
                {
                    { Terminal: true } => ReceivedRowOutcome.Terminal,
                    { Live: true } => ReceivedRowOutcome.Held,
                    _ when row.Retries != message.Retries || row.InlineAttempts != message.InlineAttempts =>
                        ReceivedRowOutcome.Stale,
                    _ => ReceivedRowOutcome.Held,
                }
                : ReceivedRowOutcome.NotFound;
        }

        return outcomes;
    }

    /// <summary>Why a fenced one-row write was refused, from the lease its locking read found.</summary>
    private static ReceivedRowOutcome _RefusalOf<TAccepted>(SqlFenced<LockedRowLease, TAccepted> written)
    {
        return written.Before switch
        {
            null => ReceivedRowOutcome.NotFound,
            { Status: LeaseFenceStatus.Settled } => ReceivedRowOutcome.Terminal,
            _ => ReceivedRowOutcome.Stale,
        };
    }
}
