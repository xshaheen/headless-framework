// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// Workflow signal sends, wait settlement, and the signal-key lifecycle. Locks are always taken in this order: the
/// quota bucket key lock, signal key locks (ordinal), the workflow instance, member time jobs by id, the completion
/// row, then signal key rows by key.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _SignalSendAttempts = 5;

    public Task<JobSignalSendResult> SendWorkflowSignalAsync(
        JobSignalSendRequest request,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateSignalSendRequest(request);

        return _SendWorkflowSignalWithWideningAsync(request, cancellationToken);
    }

    public Task<JobSignalSendResult> WriteWorkflowSignalAsync(
        JobSignalSendRequest request,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateSignalSendRequest(request);
        ValidateContext(relationalResource, CoordinatedContextValidation.Signal);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        // The caller's transaction cannot run again, so every lock is taken in store order on the first pass instead
        // of starting narrow and restarting when the key moved.
        return _SendSignalAsync(session, request, takeSettlementLocks: true, cancellationToken);
    }

    // A send first locks only its key. When that finds the key moved to a state that settles rows, the narrow
    // transaction rolls back and the send runs again holding the full settlement locks.
    private async Task<JobSignalSendResult> _SendWorkflowSignalWithWideningAsync(
        JobSignalSendRequest request,
        CancellationToken cancellationToken
    )
    {
        var takeSettlementLocks = false;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _runner
                    .TransactionAsync(
                        "jobs.send-workflow-signal",
                        (session, ct) => _SendSignalAsync(session, request, takeSettlementLocks, ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (SignalStateChangedException) when (attempt < _SignalSendAttempts)
            {
                takeSettlementLocks = true;
            }
        }
    }

    private async Task<JobSignalSendResult> _SendSignalAsync(
        JobsSession session,
        JobSignalSendRequest request,
        bool takeSettlementLocks,
        CancellationToken cancellationToken
    )
    {
        var scopeKey = JobContract.CanonicalScopeKey(request.TenantId);
        var key = new SignalKeyName(scopeKey, request.SignalName, request.Occurrence);
        var probe = await _ProbeSignalKeyAsync(session, key, cancellationToken).ConfigureAwait(false);

        if (probe?.OwnerJobId is null)
        {
            await JobsKeyLock
                .AcquireSignalQuotaLockAsync(session, scopeKey, request.SignalName, cancellationToken)
                .ConfigureAwait(false);
            await JobsKeyLock
                .AcquireSignalKeysAsync(
                    session,
                    [(scopeKey, request.SignalName, request.Occurrence)],
                    cancellationToken
                )
                .ConfigureAwait(false);
            probe = await _ProbeSignalKeyAsync(session, key, cancellationToken).ConfigureAwait(false);
        }

        return probe is { OwnerJobId: { } waitJobId }
            ? await _SendSignalToOwnedWaitAsync(
                    session,
                    request,
                    key,
                    waitJobId,
                    probe.Value,
                    takeSettlementLocks,
                    cancellationToken
                )
                .ConfigureAwait(false)
            : await _StoreEarlyReplyAsync(session, request, key, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SignalKeyProbe?> _ProbeSignalKeyAsync(
        JobsSession session,
        SignalKeyName key,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        await using var command = session.Command(
            $"SELECT {table.OwnerJobId}, {table.WorkflowId}, {table.State} FROM {table.Sql} WHERE {_SignalKeyIs()}"
        );
        _BindSignalKey(command, key);
        var rows = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new SignalKeyProbe(row.NullableGuid(), row.NullableGuid(), row.Enum<JobSignalKeyState>());
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    // No wait owns the key, so the reply is held until a wait reserves the key or it expires.
    private async Task<JobSignalSendResult> _StoreEarlyReplyAsync(
        JobsSession session,
        JobSignalSendRequest request,
        SignalKeyName key,
        CancellationToken cancellationToken
    )
    {
        var existing = await _LockSignalKeyAsync(session, key, includePayload: false, cancellationToken)
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (existing is not null)
        {
            if (existing.OwnerJobId is not null)
            {
                throw new InvalidOperationException(
                    $"Signal key '{request.SignalName}' occurrence '{request.Occurrence}' became owned while "
                        + "holding its advisory lock."
                );
            }

            switch (existing.State)
            {
                case JobSignalKeyState.Consumed:
                    return _SignalResult(
                        _MatchesPayload(existing, request.Version, request.PayloadDigest)
                            ? JobSignalOutcome.AlreadyDelivered
                            : JobSignalOutcome.Conflict
                    );
                case JobSignalKeyState.Closed:
                    return _SignalResult(JobSignalOutcome.Closed);
                case JobSignalKeyState.Unmatched when existing.EarlyReplyExpiresAt > now:
                    return _SignalResult(
                        _MatchesPayload(existing, request.Version, request.PayloadDigest)
                            ? JobSignalOutcome.Stored
                            : JobSignalOutcome.Conflict
                    );
            }
        }

        await _TouchSignalQuotaBucketAsync(session, key, cancellationToken).ConfigureAwait(false);
        await _RejectFullSignalQuotaAsync(session, request, key.ScopeKey, now, cancellationToken).ConfigureAwait(false);
        ExpiredUnmatchedSignalReply? replaced = null;
        var table = Tables.SignalKeys;

        if (existing is not null)
        {
            await using var delete = session.Command(
                $"DELETE FROM {table.Sql} WHERE {table.Id} = @id AND {table.State} = "
                    + $"{_Literal(JobSignalKeyState.Unmatched)} AND {table.OwnerJobId} IS NULL "
                    + $"AND {table.EarlyReplyExpiresAt} <= @now"
            );

            if (
                await delete
                    .Guid("id", existing.Id)
                    .Instant("now", now)
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false) == 1
            )
            {
                replaced = new ExpiredUnmatchedSignalReply
                {
                    SignalName = existing.SignalName,
                    Occurrence = existing.Occurrence,
                    TenantId = existing.TenantId,
                    Version = existing.PayloadVersion,
                    ReceivedAt = existing.ReceivedAt,
                };
            }
        }

        await _InsertSignalKeyAsync(
                session,
                new JobSignalKeyEntity
                {
                    Id = guidGenerator.Create(),
                    ScopeKey = key.ScopeKey,
                    SignalName = key.SignalName,
                    Occurrence = key.Occurrence,
                    TenantId = request.TenantId,
                    State = JobSignalKeyState.Unmatched,
                    PayloadVersion = request.Version,
                    PayloadDigest = request.PayloadDigest,
                    PendingPayload = [.. request.Payload],
                    ReceivedAt = now,
                    EarlyReplyExpiresAt = JobContract.SafeAddOffset(now, request.EarlyReplyLifetime),
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new JobSignalSendResult { Outcome = JobSignalOutcome.Stored, ReplacedExpiredReply = replaced };
    }

    // The bucket row makes two early replies of one signal write the same row, so engines that validate writes at
    // commit still see them conflict. A caller whose snapshot hides a committed bucket gets a retryable conflict
    // instead of a duplicate key.
    private async Task _TouchSignalQuotaBucketAsync(
        JobsSession session,
        SignalKeyName key,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalQuotaBuckets;

        try
        {
            await SqlCancellation
                .ObserveAsync(
                    SqlScopeHold.TakeAsync(
                        Dialect,
                        session.Connection,
                        session.Transaction!,
                        table.Sql,
                        [(table.ScopeKey, _ScopeKeyLength), (table.SignalName, JobContract.NameMaxLength)],
                        table.Revision,
                        [
                            [key.ScopeKey, key.SignalName],
                        ],
                        session.CommandTimeoutSeconds,
                        cancellationToken
                    ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (DBConcurrencyException exception)
        {
            throw new JobsSnapshotConflictException(
                "The signal quota scope was written after the transaction's snapshot began.",
                exception
            );
        }
    }

    private async Task _RejectFullSignalQuotaAsync(
        JobsSession session,
        JobSignalSendRequest request,
        string scopeKey,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        await using var command = session.Command(
            $"SELECT COUNT(*) FROM {table.Sql} WHERE {table.ScopeKey} = @scopeKey "
                + $"AND {table.SignalName} = @signalName AND {table.State} = {_Literal(JobSignalKeyState.Unmatched)} "
                + $"AND {table.OwnerJobId} IS NULL AND {table.EarlyReplyExpiresAt} > @now"
        );
        var counts = await command
            .Text("scopeKey", scopeKey, _ScopeKeyLength)
            .Text("signalName", request.SignalName, JobContract.NameMaxLength)
            .Instant("now", now)
            .ReadAsync(
                static reader => Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (counts[0] >= request.MaxUnmatchedReplies)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unmatched early replies for signal '{request.SignalName}' in scope '{scopeKey}' reached the configured limit of {request.MaxUnmatchedReplies}."
                )
            );
        }
    }

    private async Task<JobSignalSendResult> _SendSignalToOwnedWaitAsync(
        JobsSession session,
        JobSignalSendRequest request,
        SignalKeyName key,
        Guid waitJobId,
        SignalKeyProbe probe,
        bool takeSettlementLocks,
        CancellationToken cancellationToken
    )
    {
        // The instance comes before any member or key, so a concurrent workflow delete cannot deadlock a redelivery.
        LockedWorkflowInstance? instance = null;

        if (probe.WorkflowId is { } workflowId)
        {
            instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

            if (instance is null)
            {
                // The delete already committed and detached the key, so the tombstone alone classifies the send.
                var detached = await _LockSignalKeyAsync(session, key, includePayload: false, cancellationToken)
                    .ConfigureAwait(false);

                return _ClassifyTerminalKey(detached, request);
            }
        }

        // Redeliveries and early replies on a reserved key settle no rows, so only the key is locked.
        if (
            !takeSettlementLocks
            && probe.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed or JobSignalKeyState.Reserved
        )
        {
            return await _SendSignalUnderKeyLockAsync(session, request, key, waitJobId, instance, cancellationToken)
                .ConfigureAwait(false);
        }

        var memberIds = await _DiscoverSubtreeAsync(session, [waitJobId], cancellationToken).ConfigureAwait(false);
        var members = await _LockMembersAsync(session, memberIds, cancellationToken).ConfigureAwait(false);

        if (probe.WorkflowId is { } completionWorkflowId)
        {
            await _LockCompletionRowAsync(session, completionWorkflowId, cancellationToken).ConfigureAwait(false);
        }

        // Only a descendant wait can consume a held reply during this settlement, so only then is a payload read.
        var hasDescendantWait = members.Values.Any(member =>
            member.Id != waitJobId && JobContract.IsWorkflowWaitFunction(member.Function)
        );
        var keys = await _LockSignalKeysByOwnersOrKeyAsync(
                session,
                memberIds,
                key,
                hasDescendantWait,
                cancellationToken
            )
            .ConfigureAwait(false);
        var keyRow = keys.Find(candidate => _IsKey(candidate, key));
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (keyRow is null || keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
        {
            return _ClassifyTerminalKey(keyRow, request);
        }

        var settlement = new WaitSettlement(members, keys, now);
        var deadlinePassed = instance?.DeadlineAt is { } deadline && now >= deadline;
        members.TryGetValue(waitJobId, out var wait);

        switch (keyRow.State)
        {
            case JobSignalKeyState.Reserved:
                if (deadlinePassed)
                {
                    if (wait is not null)
                    {
                        await _CancelWaitAsync(session, settlement, wait, keyRow, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _CloseLockedKeysAsync(session, [keyRow], now, cancellationToken).ConfigureAwait(false);

                        if (probe.WorkflowId is { } expiredWorkflowId)
                        {
                            await _BringCompletionForwardAndReleaseAsync(
                                    session,
                                    expiredWorkflowId,
                                    now,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }
                    }

                    return settlement.Result(JobSignalOutcome.Closed, now);
                }

                if (
                    wait is { Status: JobStatus.Idle }
                    && await _TryGetStrandedWaitAsync(session, wait, cancellationToken).ConfigureAwait(false)
                        is { } stranded
                    && _IsReplyTooLate(keyRow, stranded.DueAt, now)
                )
                {
                    wait.WaitArmedAt = stranded.ParentExecutedAt;
                    wait.ScheduledAt = stranded.DueAt;
                    var strandedWake = await _TimeoutArmedWaitAsync(
                            session,
                            settlement,
                            wait,
                            keyRow,
                            settledByFence: false,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return settlement.Result(JobSignalOutcome.Closed, strandedWake);
                }

                return await _StoreReservedReplyAsync(session, keyRow, request, now, cancellationToken)
                    .ConfigureAwait(false);

            case JobSignalKeyState.Armed:
                if (wait is null)
                {
                    await _CloseLockedKeysAsync(session, [keyRow], now, cancellationToken).ConfigureAwait(false);

                    return _SignalResult(JobSignalOutcome.Closed);
                }

                if (wait.CancelRequested || deadlinePassed)
                {
                    await _CancelWaitAsync(session, settlement, wait, keyRow, cancellationToken).ConfigureAwait(false);

                    return settlement.Result(JobSignalOutcome.Closed, now);
                }

                // The immutable wait deadline wins even when the timeout handler has not run yet or a retry back-off
                // moved the scheduled time.
                if (
                    JobContract.AuthoritativeWaitDeadline(wait.WaitArmedAt, wait.WaitTimeoutTicks, wait.ScheduledAt)
                        is { } due
                    && now >= due
                )
                {
                    var timedOutWake = await _TimeoutArmedWaitAsync(
                            session,
                            settlement,
                            wait,
                            keyRow,
                            settledByFence: false,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return settlement.Result(JobSignalOutcome.Closed, timedOutWake);
                }

                if (!string.Equals(keyRow.ExpectedVersion, request.Version, StringComparison.Ordinal))
                {
                    return _SignalResult(JobSignalOutcome.Conflict);
                }

                var wake = await _ConsumeWaitSignalAsync(
                        session,
                        settlement,
                        wait,
                        keyRow,
                        new HeldReply(request.Version, request.PayloadDigest, request.Payload),
                        armAt: null,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return settlement.Result(JobSignalOutcome.Delivered, wake);

            default:
                return _SignalResult(JobSignalOutcome.Closed);
        }
    }

    private async Task<JobSignalSendResult> _SendSignalUnderKeyLockAsync(
        JobsSession session,
        JobSignalSendRequest request,
        SignalKeyName key,
        Guid waitJobId,
        LockedWorkflowInstance? instance,
        CancellationToken cancellationToken
    )
    {
        var keyRow = await _LockSignalKeyAsync(session, key, includePayload: false, cancellationToken)
            .ConfigureAwait(false);

        if (keyRow is null || keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
        {
            return _ClassifyTerminalKey(keyRow, request);
        }

        if (keyRow.State != JobSignalKeyState.Reserved)
        {
            throw new SignalStateChangedException();
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (instance?.DeadlineAt is { } deadline && now >= deadline)
        {
            throw new SignalStateChangedException();
        }

        var strandedDeadline = await _TryGetStrandedWaitDeadlineAsync(session, waitJobId, cancellationToken)
            .ConfigureAwait(false);

        if (strandedDeadline is { } due && _IsReplyTooLate(keyRow, due, now))
        {
            throw new SignalStateChangedException();
        }

        return await _StoreReservedReplyAsync(session, keyRow, request, now, cancellationToken).ConfigureAwait(false);
    }

    // A reply that arrived at or after the wait's deadline must time the wait out instead of being delivered.
    private static bool _IsReplyTooLate(JobSignalKeyEntity key, DateTimeOffset dueAt, DateTimeOffset now)
    {
        return key.PayloadDigest is null ? now >= dueAt : key.ReceivedAt >= dueAt;
    }

    private static JobSignalSendResult _SignalResult(JobSignalOutcome outcome)
    {
        return new JobSignalSendResult { Outcome = outcome };
    }

    private static JobSignalSendResult _ClassifyTerminalKey(JobSignalKeyEntity? key, JobSignalSendRequest request)
    {
        if (key is not { State: JobSignalKeyState.Consumed })
        {
            return _SignalResult(JobSignalOutcome.Closed);
        }

        return _SignalResult(
            _MatchesPayload(key, request.Version, request.PayloadDigest)
                ? JobSignalOutcome.AlreadyDelivered
                : JobSignalOutcome.Conflict
        );
    }

    private async Task<JobSignalSendResult> _StoreReservedReplyAsync(
        JobsSession session,
        JobSignalKeyEntity key,
        JobSignalSendRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (!string.Equals(key.ExpectedVersion, request.Version, StringComparison.Ordinal))
        {
            return _SignalResult(JobSignalOutcome.Conflict);
        }

        if (key.PayloadDigest is not null)
        {
            return _SignalResult(
                _MatchesPayload(key, request.Version, request.PayloadDigest)
                    ? JobSignalOutcome.Stored
                    : JobSignalOutcome.Conflict
            );
        }

        var table = Tables.SignalKeys;
        await using var update = session.Command(
            $"UPDATE {table.Sql} SET {table.PayloadVersion} = @version, {table.PayloadDigest} = @digest, "
                + $"{table.PendingPayload} = @payload, {table.ReceivedAt} = @now, "
                + $"{table.EarlyReplyExpiresAt} = NULL WHERE {table.Id} = @id"
        );
        await update
            .Text("version", request.Version)
            .Text("digest", request.PayloadDigest)
            .Binary("payload", request.Payload)
            .Instant("now", now)
            .Guid("id", key.Id)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return _SignalResult(JobSignalOutcome.Stored);
    }

    // The deadline of a wait whose parent already ended in a way that should have armed it.
    private async Task<DateTimeOffset?> _TryGetStrandedWaitDeadlineAsync(
        JobsSession session,
        Guid waitJobId,
        CancellationToken cancellationToken
    )
    {
        var members = await _ReadMembersAsync(session, [waitJobId], lockRows: false, cancellationToken)
            .ConfigureAwait(false);

        if (members.Count == 0 || members[0].Status != JobStatus.Idle)
        {
            return null;
        }

        var stranded = await _TryGetStrandedWaitAsync(session, members[0], cancellationToken).ConfigureAwait(false);

        return stranded?.DueAt;
    }

    private async Task<(DateTimeOffset ParentExecutedAt, DateTimeOffset DueAt)?> _TryGetStrandedWaitAsync(
        JobsSession session,
        SignalMember wait,
        CancellationToken cancellationToken
    )
    {
        if (wait.ParentId is not { } parentId || wait.WaitTimeoutTicks is not { } timeoutTicks)
        {
            return null;
        }

        var parents = await _ReadParentOutcomesAsync(session, [parentId], cancellationToken).ConfigureAwait(false);

        if (
            !parents.TryGetValue(parentId, out var parent)
            || parent.ExecutedAt is not { } executedAt
            || !ChainRunConditionRules.ParentTerminalMatches(
                wait.RunCondition,
                parent.Status,
                parent.SelectedDecisionPath,
                wait.DecisionPath
            )
        )
        {
            return null;
        }

        return (executedAt, JobContract.SafeAddOffsetStrict(executedAt, TimeSpan.FromTicks(timeoutTicks)));
    }

    public Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.TransactionAsync(
            "jobs.timeout-workflow-wait",
            (session, ct) => _TimeoutWorkflowWaitAsync(session, waitRow, ct),
            cancellationToken
        );
    }

    private async Task<WorkflowWaitTimeoutResult> _TimeoutWorkflowWaitAsync(
        JobsSession session,
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var waitJobId = waitRow.Key;
        Guid? workflowId = null;

        await using (var read = session.Command($"SELECT {table.WorkflowId} FROM {table.Sql} WHERE {table.Id} = @id"))
        {
            var rows = await read.Guid("id", waitJobId)
                .ReadAsync(static reader => new JobsRowReader(reader).NullableGuid(), cancellationToken)
                .ConfigureAwait(false);

            if (rows.Count == 0)
            {
                return WorkflowWaitTimeoutResult.Lost;
            }

            workflowId = rows[0];
        }

        var memberIds = await _DiscoverSubtreeAsync(session, [waitJobId], cancellationToken).ConfigureAwait(false);
        var instance = workflowId is { } id
            ? await session.LockInstanceAsync(id, cancellationToken).ConfigureAwait(false)
            : null;
        var members = await _LockMembersAsync(session, memberIds, cancellationToken).ConfigureAwait(false);

        if (!members.TryGetValue(waitJobId, out var wait))
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        if (workflowId is { } completionWorkflowId)
        {
            await _LockCompletionRowAsync(session, completionWorkflowId, cancellationToken).ConfigureAwait(false);
        }

        var keys = await _LockSignalKeysByOwnersAsync(session, memberIds, includePayload: false, cancellationToken)
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (ChainRunConditionRules.IsTerminal(wait.Status))
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        if (
            wait.Status != JobStatus.InProgress
            || wait.LeaseGeneration != waitRow.Generation
            || wait.LeaseState != RowLeaseState.Active
            || wait.LeaseExpiresAt is not { } expiresAt
            || expiresAt <= now
        )
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        var keyRow = keys.Find(candidate => candidate.OwnerJobId == waitJobId);

        if (keyRow is null)
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        var settlement = new WaitSettlement(members, keys, now);
        var leases = Tables.TimeJobLeases;
        var addressed = JobsClaimedWrite.On(leases, waitRow);

        if (wait.CancelRequested || (instance?.DeadlineAt is { } deadline && now >= deadline))
        {
            var cancel = JobsRowSet.For(Tables, table);
            var at = cancel.Parameter((command, name) => command.Instant(name, now));
            cancel
                .Expression(table.Status, _Literal(JobStatus.Cancelled))
                .Expression(table.CancelRequested, Tables.True)
                .Expression(table.ExecutedAt, at)
                .Expression(table.UpdatedAt, at)
                .Expression(table.CancelRequestedAt, $"COALESCE({table.CancelRequestedAt}, {at})");

            var cancelled = await FencedRows
                .SettleAsync(
                    leases,
                    session.Connection,
                    session.Transaction,
                    addressed,
                    cancel.ToWrite(),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (cancelled != LeaseSettlementStatus.Settled)
            {
                return WorkflowWaitTimeoutResult.Lost;
            }

            wait.Status = JobStatus.Cancelled;
            await _SkipChildSubtreesAsync(
                    session,
                    settlement,
                    waitJobId,
                    ChainRunConditionRules.ParentCancelledSkipReason,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await _CloseLockedKeysAsync(session, [keyRow], now, cancellationToken).ConfigureAwait(false);

            if (wait.WorkflowId is { } cancelledWorkflowId)
            {
                await _BringCompletionForwardAndReleaseAsync(session, cancelledWorkflowId, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new WorkflowWaitTimeoutResult
            {
                Outcome = WorkflowWaitTimeoutOutcome.Cancelled,
                EarliestWakeAt = now,
            };
        }

        if (keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        DateTimeOffset? notDueUntil =
            keyRow.State == JobSignalKeyState.Armed
            && JobContract.AuthoritativeWaitDeadline(wait.WaitArmedAt, wait.WaitTimeoutTicks, wait.ScheduledAt)
                is { } due
            && due > now
                ? due
                : null;

        // A key that is still reserved was never armed, and a deadline still ahead means a retry ran early. Either way
        // the row goes back to idle for the next claim.
        if (keyRow.State == JobSignalKeyState.Reserved || notDueUntil is not null)
        {
            var back = JobsRowSet.For(Tables, table);
            back.Expression(table.Status, _Literal(JobStatus.Idle));

            if (keyRow.State == JobSignalKeyState.Reserved)
            {
                back.Null(table.ScheduledAt);
            }

            back.Value(table.UpdatedAt, (command, name) => command.Instant(name, now));

            var released = await FencedRows
                .ReleaseAsync(
                    leases,
                    session.Connection,
                    session.Transaction,
                    addressed,
                    back.ToWrite(),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return released == LeaseSettlementStatus.Released
                ? new WorkflowWaitTimeoutResult
                {
                    Outcome = WorkflowWaitTimeoutOutcome.Waiting,
                    NextDueAt = notDueUntil,
                }
                : WorkflowWaitTimeoutResult.Lost;
        }

        var message = _WaitTimeoutMessage(wait);
        var fail = JobsRowSet.For(Tables, table);
        var failedAt = fail.Parameter((command, name) => command.Instant(name, now));
        fail.Expression(table.Status, _Literal(JobStatus.Failed))
            .Value(table.FailureFingerprint, (command, name) => command.Text(name, JobFailureFingerprints.WaitTimedOut))
            .Value(table.ExceptionMessage, (command, name) => command.Text(name, message))
            .Expression(table.ExecutedAt, failedAt)
            .Expression(table.UpdatedAt, failedAt);

        var failed = await FencedRows
            .SettleAsync(leases, session.Connection, session.Transaction, addressed, fail.ToWrite(), cancellationToken)
            .ConfigureAwait(false);

        if (failed != LeaseSettlementStatus.Settled)
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        await JobsAttemptLedger
            .CloseAsync(
                session,
                Tables.TimeJobAttempts,
                [(waitJobId, wait.LeaseHolder)],
                _StoreAttemptEnd(JobAttemptOutcome.Failed, message, JobFailureFingerprints.WaitTimedOut),
                insertWhenMissing: true,
                cancellationToken
            )
            .ConfigureAwait(false);
        var wake = await _TimeoutArmedWaitAsync(
                session,
                settlement,
                wait,
                keyRow,
                settledByFence: true,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new WorkflowWaitTimeoutResult { Outcome = WorkflowWaitTimeoutOutcome.TimedOut, EarliestWakeAt = wake };
    }

    private static string _WaitTimeoutMessage(SignalMember wait)
    {
        return $"Workflow wait timed out waiting for signal '{wait.SignalName}' (occurrence '{wait.SignalOccurrence}').";
    }

    private async Task<DateTimeOffset?> _ArmWaitAsync(
        JobsSession session,
        WaitSettlement settlement,
        SignalMember wait,
        DateTimeOffset parentTerminalAt,
        CancellationToken cancellationToken
    )
    {
        if (
            wait.Status != JobStatus.Idle
            || wait.ScheduledAt is not null
            || wait.SignalName is not { } signalName
            || wait.SignalOccurrence is not { } occurrence
            || wait.WaitTimeoutTicks is not { } timeoutTicks
        )
        {
            return null;
        }

        var keyRow = settlement.Keys.Find(candidate => candidate.OwnerJobId == wait.Id);

        if (keyRow is null || keyRow.State != JobSignalKeyState.Reserved)
        {
            return null;
        }

        var now = settlement.Now;

        if (
            wait.WorkflowId is { } workflowId
            && await _ReadWorkflowDeadlineUnlockedAsync(session, workflowId, cancellationToken).ConfigureAwait(false)
                is { } workflowDeadline
            && now >= workflowDeadline
        )
        {
            await _CancelWaitAsync(session, settlement, wait, keyRow, cancellationToken).ConfigureAwait(false);

            return now;
        }

        var dueAt = JobContract.SafeAddOffsetStrict(parentTerminalAt, TimeSpan.FromTicks(timeoutTicks));

        if (keyRow is { PayloadDigest: { } digest, PendingPayload: { } payload })
        {
            if (string.Equals(keyRow.PayloadVersion, wait.SignalVersion, StringComparison.Ordinal))
            {
                // The parent-based deadline arbitrates, so an on-time held reply survives a delayed recovery while a
                // late one times out.
                if (keyRow.ReceivedAt >= dueAt)
                {
                    return await timeOutAsync().ConfigureAwait(false);
                }

                return await _ConsumeWaitSignalAsync(
                        session,
                        settlement,
                        wait,
                        keyRow,
                        new HeldReply(keyRow.PayloadVersion!, digest, payload),
                        parentTerminalAt,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // A held reply of another version is dropped, and the wait arms as if none had arrived.
            settlement.Discarded.Add(
                new DiscardedWaitEarlyReply
                {
                    WorkflowId = wait.WorkflowId ?? Guid.Empty,
                    WaitJobId = wait.Id,
                    SignalName = signalName,
                    Occurrence = occurrence,
                    ExpectedVersion = wait.SignalVersion ?? JobContract.InitialVersion,
                    ActualVersion = keyRow.PayloadVersion ?? string.Empty,
                }
            );
            keyRow.PayloadVersion = null;
            keyRow.PayloadDigest = null;
            keyRow.PendingPayload = null;
            keyRow.ReceivedAt = null;
        }

        if (now >= dueAt)
        {
            return await timeOutAsync().ConfigureAwait(false);
        }

        keyRow.State = JobSignalKeyState.Armed;
        var keys = Tables.SignalKeys;

        await using (
            var update = session.Command(
                $"UPDATE {keys.Sql} SET {keys.State} = {_Literal(JobSignalKeyState.Armed)}, "
                    + $"{keys.PayloadVersion} = @version, {keys.PayloadDigest} = @digest, "
                    + $"{keys.PendingPayload} = @payload, {keys.ReceivedAt} = @receivedAt WHERE {keys.Id} = @id"
            )
        )
        {
            await update
                .Text("version", keyRow.PayloadVersion)
                .Text("digest", keyRow.PayloadDigest)
                .Binary("payload", keyRow.PendingPayload)
                .Instant("receivedAt", keyRow.ReceivedAt)
                .Guid("id", keyRow.Id)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var table = Tables.TimeJobs;
        var arm = JobsRowSet.For(Tables, table);
        arm.Value(table.WaitArmedAt, (command, name) => command.Instant(name, parentTerminalAt))
            .Value(table.ScheduledAt, (command, name) => command.Instant(name, dueAt))
            .EndLease(table, RowLeaseState.Revoked)
            .Value(table.UpdatedAt, (command, name) => command.Instant(name, now));
        await _UpdateTimeJobAsync(session, arm, wait.Id, onlyIdle: true, cancellationToken).ConfigureAwait(false);

        wait.WaitArmedAt = parentTerminalAt;
        wait.ScheduledAt = dueAt;
        settlement.Changed.Add(wait.Id);

        return dueAt;

        Task<DateTimeOffset?> timeOutAsync()
        {
            wait.WaitArmedAt = parentTerminalAt;
            wait.ScheduledAt = dueAt;

            return _TimeoutArmedWaitAsync(session, settlement, wait, keyRow, settledByFence: false, cancellationToken);
        }
    }

    private async Task<DateTimeOffset?> _ConsumeWaitSignalAsync(
        JobsSession session,
        WaitSettlement settlement,
        SignalMember wait,
        JobSignalKeyEntity keyRow,
        HeldReply reply,
        DateTimeOffset? armAt,
        CancellationToken cancellationToken
    )
    {
        var now = settlement.Now;
        await _InsertValueAsync(
                session,
                JobValueOwnerKind.TimeJob,
                wait.Id,
                JobValueKind.Signal,
                wait.SignalName!,
                reply.Version,
                reply.Payload,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        keyRow.State = JobSignalKeyState.Consumed;
        keyRow.PayloadVersion = reply.Version;
        keyRow.PayloadDigest = reply.Digest;
        keyRow.PendingPayload = null;
        keyRow.ReceivedAt ??= now;
        keyRow.ClosedAt = now;
        keyRow.EarlyReplyExpiresAt = null;
        var keys = Tables.SignalKeys;

        await using (
            var update = session.Command(
                $"UPDATE {keys.Sql} SET {keys.State} = {_Literal(JobSignalKeyState.Consumed)}, "
                    + $"{keys.PayloadVersion} = @version, {keys.PayloadDigest} = @digest, "
                    + $"{keys.PendingPayload} = NULL, {keys.ReceivedAt} = @receivedAt, {keys.ClosedAt} = @now, "
                    + $"{keys.EarlyReplyExpiresAt} = NULL WHERE {keys.Id} = @id"
            )
        )
        {
            await update
                .Text("version", reply.Version)
                .Text("digest", reply.Digest)
                .Instant("receivedAt", keyRow.ReceivedAt)
                .Instant("now", now)
                .Guid("id", keyRow.Id)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var armedAt = wait.WaitArmedAt ?? armAt ?? now;
        var table = Tables.TimeJobs;
        var succeed = JobsRowSet.For(Tables, table);
        var executedAt = succeed.Parameter((command, name) => command.Instant(name, now));
        succeed
            .Expression(table.Status, _Literal(JobStatus.Succeeded))
            .Value(table.WaitArmedAt, (command, name) => command.Instant(name, armedAt))
            .Expression(table.ExecutedAt, executedAt)
            .EndLease(table, RowLeaseState.Revoked)
            .Expression(table.UpdatedAt, executedAt);
        await _UpdateTimeJobAsync(session, succeed, wait.Id, onlyIdle: false, cancellationToken).ConfigureAwait(false);

        wait.Status = JobStatus.Succeeded;
        wait.WaitArmedAt = armedAt;
        settlement.Changed.Add(wait.Id);

        var children = settlement
            .Members.Values.Where(member => member.ParentId == wait.Id && member.Status == JobStatus.Idle)
            .ToList();
        var catchRoots = children
            .Where(static child => child.RunCondition == RunCondition.OnFailure)
            .Select(static child => child.Id)
            .ToList();

        // Untaken catch branches end first, so a chained wait that consumes a held reply sees them terminal when it
        // checks whether the workflow is ready to complete.
        await _SkipLockedSubtreesAsync(
                session,
                settlement,
                catchRoots,
                ChainRunConditionRules.WaitBranchNotTakenReason,
                cancellationToken
            )
            .ConfigureAwait(false);

        var onSuccess = children.Where(static child => child.RunCondition == RunCondition.OnSuccess).ToList();
        var ordinary = onSuccess.Where(static child => !JobContract.IsWorkflowWaitFunction(child.Function)).ToList();
        DateTimeOffset? earliestWake = null;
        var releasedRunnable = false;

        if (ordinary.Count > 0)
        {
            earliestWake = await _ReleaseWaitSuccessorsAsync(session, settlement, ordinary, cancellationToken)
                .ConfigureAwait(false);
            releasedRunnable = true;
        }

        foreach (var child in onSuccess.Where(static child => JobContract.IsWorkflowWaitFunction(child.Function)))
        {
            var wake = await _ArmWaitAsync(session, settlement, child, now, cancellationToken).ConfigureAwait(false);
            earliestWake = _Earlier(earliestWake, wake);

            // A chained wait that consumed a held reply at once left nothing runnable of its own.
            if (child.Status != JobStatus.Succeeded)
            {
                releasedRunnable = true;
            }
        }

        if (!releasedRunnable && wait.WorkflowId is { } workflowId)
        {
            await _BringCompletionForwardAndReleaseAsync(session, workflowId, now, cancellationToken)
                .ConfigureAwait(false);
            earliestWake = _Earlier(earliestWake, now);
        }

        return earliestWake;
    }

    private async Task<DateTimeOffset?> _TimeoutArmedWaitAsync(
        JobsSession session,
        WaitSettlement settlement,
        SignalMember wait,
        JobSignalKeyEntity keyRow,
        bool settledByFence,
        CancellationToken cancellationToken
    )
    {
        var now = settlement.Now;
        await _CloseLockedKeysAsync(session, [keyRow], now, cancellationToken).ConfigureAwait(false);

        if (!settledByFence)
        {
            var table = Tables.TimeJobs;
            var message = _WaitTimeoutMessage(wait);
            var armedAt = wait.WaitArmedAt;
            var scheduledAt = wait.ScheduledAt;
            var fail = JobsRowSet.For(Tables, table);
            var failedAt = fail.Parameter((command, name) => command.Instant(name, now));
            fail.Expression(table.Status, _Literal(JobStatus.Failed))
                .Value(table.FailureFingerprint, (command, name) =>
                    command.Text(name, JobFailureFingerprints.WaitTimedOut)
                )
                .Value(table.ExceptionMessage, (command, name) => command.Text(name, message))
                .Value(table.WaitArmedAt, (command, name) => command.Instant(name, armedAt))
                .Value(table.ScheduledAt, (command, name) => command.Instant(name, scheduledAt))
                .Expression(table.ExecutedAt, failedAt)
                .EndLease(table, RowLeaseState.Revoked)
                .Expression(table.UpdatedAt, failedAt);
            await _UpdateTimeJobAsync(session, fail, wait.Id, onlyIdle: false, cancellationToken).ConfigureAwait(false);
        }

        wait.Status = JobStatus.Failed;
        settlement.Changed.Add(wait.Id);

        var children = settlement
            .Members.Values.Where(member => member.ParentId == wait.Id && member.Status == JobStatus.Idle)
            .ToList();
        var catches = children.Where(static child => child.RunCondition == RunCondition.OnFailure).ToList();
        var untaken = children
            .Where(static child => child.RunCondition is RunCondition.OnSuccess or RunCondition.OnDecision)
            .Select(static child => child.Id)
            .ToList();
        DateTimeOffset? earliestWake = null;

        if (catches.Count > 0)
        {
            earliestWake = await _ReleaseWaitSuccessorsAsync(session, settlement, catches, cancellationToken)
                .ConfigureAwait(false);
        }

        await _SkipLockedSubtreesAsync(
                session,
                settlement,
                untaken,
                ChainRunConditionRules.WaitBranchNotTakenReason,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (catches.Count == 0 && wait.WorkflowId is { } workflowId)
        {
            await _BringCompletionForwardAndReleaseAsync(session, workflowId, now, cancellationToken)
                .ConfigureAwait(false);
            earliestWake = _Earlier(earliestWake, now);
        }

        return earliestWake;
    }

    // Ends a wait whose workflow can no longer use a reply, with everything below it.
    private async Task _CancelWaitAsync(
        JobsSession session,
        WaitSettlement settlement,
        SignalMember wait,
        JobSignalKeyEntity keyRow,
        CancellationToken cancellationToken
    )
    {
        var now = settlement.Now;

        if (!ChainRunConditionRules.IsTerminal(wait.Status))
        {
            var table = Tables.TimeJobs;
            var cancel = JobsRowSet.For(Tables, table);
            var at = cancel.Parameter((command, name) => command.Instant(name, now));
            cancel
                .Expression(table.Status, _Literal(JobStatus.Cancelled))
                .Expression(table.CancelRequested, Tables.True)
                .Expression(table.CancelRequestedAt, $"COALESCE({table.CancelRequestedAt}, {at})")
                .Expression(table.ExecutedAt, at)
                .EndLease(table, RowLeaseState.Revoked)
                .Expression(table.UpdatedAt, at);
            await _UpdateTimeJobAsync(session, cancel, wait.Id, onlyIdle: false, cancellationToken)
                .ConfigureAwait(false);
            wait.Status = JobStatus.Cancelled;
            settlement.Changed.Add(wait.Id);
            await _SkipChildSubtreesAsync(
                    session,
                    settlement,
                    wait.Id,
                    ChainRunConditionRules.ParentCancelledSkipReason,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await _CloseLockedKeysAsync(session, [keyRow], now, cancellationToken).ConfigureAwait(false);

        if (wait.WorkflowId is { } workflowId)
        {
            await _BringCompletionForwardAndReleaseAsync(session, workflowId, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<DateTimeOffset> _ReleaseWaitSuccessorsAsync(
        JobsSession session,
        WaitSettlement settlement,
        List<SignalMember> children,
        CancellationToken cancellationToken
    )
    {
        var now = settlement.Now;
        var table = Tables.TimeJobs;
        var immediate = new List<Guid>(children.Count);
        var future = new List<SignalMember>();
        var earliestWake = DateTimeOffset.MaxValue;

        foreach (var child in children)
        {
            if (child.ScheduledAt is { } scheduled && scheduled > now)
            {
                future.Add(child);
                earliestWake = scheduled < earliestWake ? scheduled : earliestWake;
            }
            else
            {
                immediate.Add(child.Id);
                child.ScheduledAt = now;
                earliestWake = now < earliestWake ? now : earliestWake;
            }

            settlement.Changed.Add(child.Id);
        }

        foreach (var chunk in immediate.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, now));
            set.Expression(table.ScheduledAt, at)
                .Expression(table.EligibleAt, _EligibleWhenOrdinaryStep(at))
                .EndLease(table, RowLeaseState.Revoked)
                .Expression(table.UpdatedAt, at);

            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                WHERE {set.InIds(table.Id, chunk)} AND {table.Status} = {_Literal(JobStatus.Idle)}
                """
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var child in future)
        {
            var eligibleAt = child.ScheduledAt!.Value;
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, eligibleAt));
            set.Expression(table.EligibleAt, _EligibleWhenOrdinaryStep(at))
                .EndLease(table, RowLeaseState.Revoked)
                .Value(table.UpdatedAt, (command, name) => command.Instant(name, now));
            await _UpdateTimeJobAsync(session, set, child.Id, onlyIdle: true, cancellationToken).ConfigureAwait(false);
        }

        return earliestWake == DateTimeOffset.MaxValue ? now : earliestWake;
    }

    // Only an ordinary workflow step counts against the dispatch grace, so only it gets an eligibility instant.
    private string _EligibleWhenOrdinaryStep(string instant)
    {
        var table = Tables.TimeJobs;

        return $"CASE WHEN {table.WorkflowId} IS NOT NULL AND {table.JoinPolicy} IS NULL"
            + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
            + $" AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
            + $" THEN {instant} ELSE {table.EligibleAt} END";
    }

    private async Task _UpdateTimeJobAsync(
        JobsSession session,
        JobsRowSet set,
        Guid jobId,
        bool onlyIdle,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var idle = onlyIdle ? $" AND {table.Status} = {_Literal(JobStatus.Idle)}" : string.Empty;

        await using var update = session.Command(
            $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @jobId{idle}"
        );
        set.Bind(update);
        await update.Guid("jobId", jobId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task _SkipChildSubtreesAsync(
        JobsSession session,
        WaitSettlement settlement,
        Guid parentId,
        string reason,
        CancellationToken cancellationToken
    )
    {
        var roots = settlement
            .Members.Values.Where(member => member.ParentId == parentId)
            .Select(static member => member.Id)
            .ToList();

        return _SkipLockedSubtreesAsync(session, settlement, roots, reason, cancellationToken);
    }

    // Skips the idle rows of the subtrees under the roots, using only rows this transaction already holds.
    private async Task _SkipLockedSubtreesAsync(
        JobsSession session,
        WaitSettlement settlement,
        List<Guid> rootIds,
        string reason,
        CancellationToken cancellationToken
    )
    {
        var skipped = new List<Guid>();
        var queue = new Queue<Guid>(rootIds);
        var visited = new HashSet<Guid>(rootIds);
        var childrenByParent = settlement
            .Members.Values.Where(static member => member.ParentId is not null)
            .ToLookup(static member => member.ParentId!.Value);

        while (queue.TryDequeue(out var id))
        {
            if (!settlement.Members.TryGetValue(id, out var member) || member.Status != JobStatus.Idle)
            {
                continue;
            }

            skipped.Add(id);
            member.Status = JobStatus.Skipped;
            settlement.Changed.Add(id);

            foreach (var child in childrenByParent[id])
            {
                if (visited.Add(child.Id))
                {
                    queue.Enqueue(child.Id);
                }
            }
        }

        if (skipped.Count == 0)
        {
            return;
        }

        var table = Tables.TimeJobs;

        foreach (var chunk in skipped.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, settlement.Now));
            set.Expression(table.Status, _Literal(JobStatus.Skipped))
                .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
                .Expression(table.ExecutedAt, at)
                .EndLease(table, RowLeaseState.Revoked)
                .Expression(table.UpdatedAt, at);

            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                WHERE {set.InIds(table.Id, chunk)} AND {table.Status} = {_Literal(JobStatus.Idle)}
                """
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var moved = skipped.ToHashSet();
        await _CloseLockedKeysAsync(
                session,
                settlement.Keys.Where(candidate => candidate.OwnerJobId is { } owner && moved.Contains(owner)),
                settlement.Now,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _BringCompletionForwardAndReleaseAsync(
        JobsSession session,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        await _BringFutureWorkflowCompletionsForwardAsync(session, [workflowId], cancellationToken)
            .ConfigureAwait(false);
        await _ReleaseReadyCompletionAsync(session, workflowId, now, cancellationToken).ConfigureAwait(false);
    }

    // Makes the completion row due once every other member ended. Returns how many rows moved.
    private async Task<int> _ReleaseReadyCompletionAsync(
        JobsSession session,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table);
        var at = set.Parameter((command, name) => command.Instant(name, now));
        set.Expression(table.ScheduledAt, at).EndLease(table, RowLeaseState.Revoked).Expression(table.UpdatedAt, at);
        var gate = WorkflowCompletionGateSql.Build(Tables, string.Empty);

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {table.WorkflowId} = @workflowId
                AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'
                AND {table.Status} = {_Literal(JobStatus.Idle)}
                {gate}
            """
        );
        set.Bind(update);

        return await update.Guid("workflowId", workflowId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async partial Task<int?> _TryUpdateWorkflowStepWithWaitArmingAsync(
        JobExecutionState state,
        FencedRow<Guid> row,
        JobAttemptEnd? endedAttempt,
        bool needsValues,
        CancellationToken cancellationToken
    )
    {
        if (state.WorkflowId is not { } workflowId || state.HasDirectWaitChild == false)
        {
            return null;
        }

        // Without the hint, one cheap read keeps ordinary steps off the wider transaction.
        if (state.HasDirectWaitChild is null)
        {
            var hasWait = await _runner
                .ReadAsync(
                    "jobs.probe-wait-child",
                    async (session, ct) =>
                        (await _ReadUnarmedWaitChildrenAsync(session, row.Key, ct).ConfigureAwait(false)).Length > 0,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!hasWait)
            {
                return null;
            }
        }

        var (updated, discarded) = await _runner
            .TransactionAsync(
                "jobs.settle-step-and-arm-waits",
                (session, ct) =>
                    _SettleStepAndArmWaitsAsync(session, state, row, workflowId, endedAttempt, needsValues, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
        _LogDiscardedEarlyReplies(discarded);

        return updated;
    }

    private async Task<(int Updated, List<DiscardedWaitEarlyReply> Discarded)> _SettleStepAndArmWaitsAsync(
        JobsSession session,
        JobExecutionState state,
        FencedRow<Guid> row,
        Guid workflowId,
        JobAttemptEnd? endedAttempt,
        bool needsValues,
        CancellationToken cancellationToken
    )
    {
        var waitIds = await _ReadUnarmedWaitChildrenAsync(session, row.Key, cancellationToken).ConfigureAwait(false);
        var memberIds = await _DiscoverSubtreeAsync(session, waitIds, cancellationToken).ConfigureAwait(false);
        Guid[] lockIds = [row.Key, .. memberIds];
        var members = await _LockMembersAsync(session, lockIds, cancellationToken).ConfigureAwait(false);
        await _LockCompletionRowAsync(session, workflowId, cancellationToken).ConfigureAwait(false);

        var outcome = await JobsClaimedWrite
            .ApplyAsync(
                session,
                Tables.TimeJobs,
                row,
                state,
                JobsExecutionWrites.TimeJob(Tables, state, timeProvider.GetUtcNow()),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (outcome == ClaimedWriteOutcome.Rejected)
        {
            return (0, []);
        }

        if (outcome != ClaimedWriteOutcome.Applied)
        {
            return (1, []);
        }

        await _ApplySettlementAsync(
                session,
                Tables.TimeJobAttempts,
                JobValueOwnerKind.TimeJob,
                state,
                endedAttempt,
                isSuccess: needsValues,
                cancellationToken
            )
            .ConfigureAwait(false);

        var parents = await _ReadParentOutcomesAsync(session, [row.Key], cancellationToken).ConfigureAwait(false);

        if (waitIds.Length == 0 || !parents.TryGetValue(row.Key, out var parent))
        {
            return (1, []);
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var keys = await _LockSignalKeysByOwnersAsync(session, memberIds, includePayload: true, cancellationToken)
            .ConfigureAwait(false);
        var settlement = new WaitSettlement(members, keys, now);

        foreach (var waitId in waitIds)
        {
            if (
                members.TryGetValue(waitId, out var wait)
                && ChainRunConditionRules.ParentTerminalMatches(
                    wait.RunCondition,
                    parent.Status,
                    parent.SelectedDecisionPath,
                    wait.DecisionPath
                )
            )
            {
                await _ArmWaitAsync(session, settlement, wait, parent.ExecutedAt ?? now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return (1, settlement.Discarded);
    }

    private Task<Guid[]> _ReadUnarmedWaitChildrenAsync(
        JobsSession session,
        Guid parentId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        return _ReadIdsAsync(
            session,
            $"{table.ParentId} = @parentId AND {table.Function} = '{JobContract.WorkflowWaitFunction}'"
                + $" AND {table.Status} = {_Literal(JobStatus.Idle)} AND {table.ScheduledAt} IS NULL",
            command => command.Guid("parentId", parentId),
            cancellationToken
        );
    }

    private async partial Task _PreLockCancellationSubtreeAsync(
        JobsSession session,
        Guid[] rootJobIds,
        CancellationToken cancellationToken
    )
    {
        if (rootJobIds.Length == 0)
        {
            return;
        }

        var memberIds = await _DiscoverSubtreeAsync(session, rootJobIds, cancellationToken).ConfigureAwait(false);
        var members = await _LockMembersAsync(session, memberIds, cancellationToken).ConfigureAwait(false);
        await _LockCompletionRowsAsync(session, members.Values, cancellationToken).ConfigureAwait(false);
    }

    private async Task _LockCompletionRowsAsync(
        JobsSession session,
        IEnumerable<SignalMember> members,
        CancellationToken cancellationToken
    )
    {
        foreach (var workflowId in members.Select(static member => member.WorkflowId).OfType<Guid>().Distinct().Order())
        {
            await _LockCompletionRowAsync(session, workflowId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async partial Task<DateTimeOffset?> _ArmMatchingWaitsAsync(
        JobsSession session,
        Guid[] waitIds,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    )
    {
        return await _ArmWaitsAsync(
                session,
                waitIds,
                prelocked: null,
                additionalClosingSkippedIds,
                directCloseJobIds,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<DateTimeOffset?> _ArmWaitsAsync(
        JobsSession session,
        Guid[] waitIds,
        (Guid[] MemberIds, Dictionary<Guid, SignalMember> Members)? prelocked,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    )
    {
        var closingSkipped = additionalClosingSkippedIds is { Count: > 0 }
            ? await _FilterClosingSkippedWaitsAsync(session, additionalClosingSkippedIds, cancellationToken)
                .ConfigureAwait(false)
            : [];
        Guid[] directClose = directCloseJobIds is null ? [] : [.. directCloseJobIds];

        if (waitIds.Length == 0 && closingSkipped.Count == 0 && directClose.Length == 0)
        {
            return null;
        }

        Guid[] memberIds = [];
        Dictionary<Guid, SignalMember> members = [];

        if (prelocked is { } held)
        {
            (memberIds, members) = held;
        }
        else if (waitIds.Length > 0)
        {
            memberIds = await _DiscoverSubtreeAsync(session, waitIds, cancellationToken).ConfigureAwait(false);
            members = await _LockMembersAsync(session, memberIds, cancellationToken).ConfigureAwait(false);
            await _LockCompletionRowsAsync(session, members.Values, cancellationToken).ConfigureAwait(false);
        }

        // Every key this pass can touch is locked in one statement, so keys are taken in key order once.
        Guid[] closing = [.. closingSkipped, .. directClose];
        Guid[] owners = [.. memberIds.Union(closing)];
        var keys = await _LockSignalKeysByOwnersAsync(
                session,
                owners,
                includePayload: waitIds.Length > 0,
                cancellationToken
            )
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var settlement = new WaitSettlement(members, keys, now);
        DateTimeOffset? earliestWake = null;

        if (waitIds.Length > 0)
        {
            var parentIds = waitIds
                .Select(id => members.TryGetValue(id, out var member) ? member.ParentId : null)
                .OfType<Guid>()
                .Distinct()
                .ToArray();
            var parents = await _ReadParentOutcomesAsync(session, parentIds, cancellationToken).ConfigureAwait(false);

            foreach (var waitId in waitIds)
            {
                if (
                    !members.TryGetValue(waitId, out var wait)
                    || wait.Status != JobStatus.Idle
                    || wait.ScheduledAt is not null
                    || wait.ParentId is not { } parentId
                    || !parents.TryGetValue(parentId, out var parent)
                    || !ChainRunConditionRules.ParentTerminalMatches(
                        wait.RunCondition,
                        parent.Status,
                        parent.SelectedDecisionPath,
                        wait.DecisionPath
                    )
                )
                {
                    continue;
                }

                var wake = await _ArmWaitAsync(session, settlement, wait, parent.ExecutedAt ?? now, cancellationToken)
                    .ConfigureAwait(false);
                earliestWake = _Earlier(earliestWake, wake);
            }
        }

        if (closing.Length > 0)
        {
            var closingSet = closing.ToHashSet();
            await _CloseLockedKeysAsync(
                    session,
                    keys.Where(key => key.OwnerJobId is { } owner && closingSet.Contains(owner)),
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        _LogDiscardedEarlyReplies(settlement.Discarded);

        return earliestWake;
    }

    private async partial Task<PreparedStrandedWorkflowWaits?> _PrepareStrandedWorkflowWaitsAsync(
        JobsSession session,
        CancellationToken cancellationToken
    )
    {
        var stranded = await _ReadStrandedWaitsAsync(session, cancellationToken).ConfigureAwait(false);

        if (stranded.Count == 0)
        {
            return null;
        }

        var toArm = new List<Guid>();
        var cancelRoots = new List<Guid>();
        var pruneRoots = new List<Guid>();
        var failedRoots = new List<Guid>();

        foreach (var wait in stranded)
        {
            if (
                ChainRunConditionRules.ParentTerminalMatches(
                    wait.RunCondition,
                    wait.ParentStatus,
                    wait.SelectedDecisionPath,
                    wait.DecisionPath
                )
            )
            {
                toArm.Add(wait.Id);
            }
            else if (wait.ParentStatus == JobStatus.Cancelled)
            {
                cancelRoots.Add(wait.Id);
            }
            else if (wait.ParentStatus is JobStatus.Succeeded or JobStatus.DueDone)
            {
                pruneRoots.Add(wait.Id);
            }
            else
            {
                failedRoots.Add(wait.Id);
            }
        }

        if (
            (cancelRoots.Count > 0 || pruneRoots.Count > 0 || failedRoots.Count > 0)
            && OnBeforeReconcileMismatchSkipAsync is { } seam
        )
        {
            await seam().ConfigureAwait(false);
        }

        // Signal keys come last in the lock order, so these skips leave them for the completing step to close.
        var pruned = await _SkipSubtreesAsync(
                session,
                [.. pruneRoots],
                ChainRunConditionRules.DecisionPathNotSelectedReason,
                ChainRunConditionRules.DecisionDescendantSkippedReason,
                SkipGuard.ParentTerminalRunConditionMismatched,
                cancellationToken
            )
            .ConfigureAwait(false);
        var cancelled = await _SkipSubtreesAsync(
                session,
                [.. cancelRoots],
                ChainRunConditionRules.ParentCancelledSkipReason,
                ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                SkipGuard.ParentTerminalRunConditionMismatched,
                cancellationToken
            )
            .ConfigureAwait(false);
        var failed = await _SkipSubtreesAsync(
                session,
                [.. failedRoots],
                ChainRunConditionRules.RunConditionMismatchReason,
                ChainRunConditionRules.AncestorSkippedReason,
                SkipGuard.ParentTerminalRunConditionMismatched,
                cancellationToken
            )
            .ConfigureAwait(false);
        await _OnPrunedRowsSkippedAsync(
                session,
                [.. pruned, .. cancelled, .. failed],
                closeSignalKeys: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        var memberIds = await _DiscoverSubtreeAsync(session, toArm, cancellationToken).ConfigureAwait(false);
        var members = await _LockMembersAsync(session, memberIds, cancellationToken).ConfigureAwait(false);
        await _LockCompletionRowsAsync(session, members.Values, cancellationToken).ConfigureAwait(false);
        Guid[] directClose = [.. pruned, .. cancelled];

        return toArm.Count == 0 && directClose.Length == 0
            ? null
            : new StrandedWaitPlan([.. toArm], directClose, memberIds, members);
    }

    private async partial Task _CompleteStrandedWorkflowWaitsAsync(
        JobsSession session,
        PreparedStrandedWorkflowWaits? prepared,
        IReadOnlyCollection<Guid>? deferredSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    )
    {
        var plan = prepared as StrandedWaitPlan;
        Guid[] directClose = [.. plan?.DirectCloseIds ?? [], .. directCloseJobIds ?? []];

        if (plan is null && directClose.Length == 0 && deferredSkippedIds is not { Count: > 0 })
        {
            return;
        }

        await _ArmWaitsAsync(
                session,
                plan?.WaitIds ?? [],
                plan is null ? null : (plan.MemberIds, plan.Members),
                deferredSkippedIds,
                directClose,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<List<StrandedWait>> _ReadStrandedWaitsAsync(
        JobsSession session,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var top = Tables.IsSqlServer ? "TOP (@take) " : string.Empty;
        var limit = Tables.IsSqlServer ? string.Empty : "LIMIT @take";

        // The parent's columns are renamed, so the unqualified references can only bind to the wait row.
        await using var command = session.Command(
            $"""
            SELECT {top}{table.Id}, {table.RunCondition}, {table.DecisionPath}, stranded_status, stranded_path
            FROM {table.Sql}
            INNER JOIN (SELECT {table.Id} AS stranded_id, {table.Status} AS stranded_status,
                    {table.SelectedDecisionPath} AS stranded_path FROM {table.Sql}) AS stranded_parent
                ON stranded_parent.stranded_id = {table.ParentId}
            WHERE {table.Function} = '{JobContract.WorkflowWaitFunction}' AND {table.Status} = {_Literal(
                JobStatus.Idle
            )}
                AND {table.ScheduledAt} IS NULL
                AND stranded_status IN ({JobsTerminalStatuses.Succeeded}, {_Literal(JobStatus.Failed)}, {_Literal(
                JobStatus.Cancelled
            )})
            {limit}
            """
        );

        return await command
            .Int32("take", JobsClaimDefaults.MaxClaimBatchSize)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new StrandedWait(
                        Id: row.Guid(),
                        RunCondition: row.NullableEnum<RunCondition>(),
                        DecisionPath: row.NullableString(),
                        ParentStatus: row.Enum<JobStatus>(),
                        SelectedDecisionPath: row.NullableString()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async partial Task _CloseSignalKeysForJobsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken
    )
    {
        if (jobIds.Count == 0)
        {
            return;
        }

        var keys = await _LockSignalKeysByOwnersAsync(session, jobIds, includePayload: false, cancellationToken)
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        await _CloseLockedKeysAsync(session, keys, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task _CloseSignalKeysForWorkflowAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        var keys = await _LockSignalKeysAsync(
                session,
                $"{table.WorkflowId} = @workflowId",
                command => command.Guid("workflowId", workflowId),
                includePayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        await _CloseLockedKeysAsync(session, keys, now, cancellationToken).ConfigureAwait(false);
    }

    private async partial Task _CloseSignalKeysForClosingSkippedRowsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    )
    {
        var closing = await _FilterClosingSkippedWaitsAsync(session, skippedJobIds, cancellationToken)
            .ConfigureAwait(false);
        await _CloseSignalKeysForJobsAsync(session, closing, cancellationToken).ConfigureAwait(false);
    }

    // A skipped wait closes its key only when no path can arm it again.
    private async Task<List<Guid>> _FilterClosingSkippedWaitsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var waits = new List<(Guid Id, Guid? ParentId, string? SkippedReason)>();

        foreach (var chunk in skippedJobIds.Distinct().Chunk(_IdChunkSize))
        {
            await using var command = session.Command(
                $"SELECT {table.Id}, {table.ParentId}, {table.SkippedReason} FROM {table.Sql} WHERE "
                    + $"{Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} "
                    + $"AND {table.Function} = '{JobContract.WorkflowWaitFunction}'"
            );
            waits.AddRange(
                await command
                    .Ids("ids", chunk)
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return (row.Guid(), row.NullableGuid(), row.NullableString());
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        var closing = new List<Guid>(waits.Count);
        var undecided = new List<(Guid Id, Guid ParentId)>();

        foreach (var (waitId, parentId, reason) in waits)
        {
            if (
                reason
                is ChainRunConditionRules.WaitBranchNotTakenReason
                    or ChainRunConditionRules.ParentCancelledSkipReason
                    or ChainRunConditionRules.ParentCancelledCascadeSkipReason
                    or ChainRunConditionRules.CancelledAncestorSkippedReason
            )
            {
                closing.Add(waitId);
            }
            else if (parentId is { } parent)
            {
                undecided.Add((waitId, parent));
            }
        }

        var ancestors = await _ReadSkippedAncestorChainsAsync(
                session,
                [.. undecided.Select(static x => x.ParentId)],
                cancellationToken
            )
            .ConfigureAwait(false);
        closing.AddRange(
            undecided.Where(wait => _HasClosingAncestor(ancestors, wait.ParentId)).Select(static wait => wait.Id)
        );

        return closing;
    }

    // Reads the ancestors of a batch one level at a time, so it costs one statement per level rather than one per wait
    // per level. A chain is followed only through skipped rows.
    private async Task<
        Dictionary<Guid, (Guid? ParentId, string Function, JobStatus Status)>
    > _ReadSkippedAncestorChainsAsync(JobsSession session, Guid[] parentIds, CancellationToken cancellationToken)
    {
        var table = Tables.TimeJobs;
        var nodes = new Dictionary<Guid, (Guid? ParentId, string Function, JobStatus Status)>();
        Guid[] frontier = [.. parentIds.Distinct()];

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && frontier.Length > 0; hop++)
        {
            var next = new HashSet<Guid>();

            foreach (var chunk in frontier.Chunk(_IdChunkSize))
            {
                await using var command = session.Command(
                    $"SELECT {table.Id}, {table.ParentId}, {table.Function}, {table.Status} FROM {table.Sql} WHERE "
                        + Dialect.InList(table.Id, "ids", SqlColumnType.Guid)
                );
                var rows = await command
                    .Ids("ids", chunk)
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return (
                                Id: row.Guid(),
                                ParentId: row.NullableGuid(),
                                Function: row.String(),
                                Status: row.Enum<JobStatus>()
                            );
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                foreach (var (id, parentId, function, status) in rows)
                {
                    nodes[id] = (parentId, function, status);

                    if (status == JobStatus.Skipped && parentId is { } parent)
                    {
                        next.Add(parent);
                    }
                }
            }

            frontier = [.. next.Where(id => !nodes.ContainsKey(id))];
        }

        return nodes;
    }

    private static bool _HasClosingAncestor(
        Dictionary<Guid, (Guid? ParentId, string Function, JobStatus Status)> ancestors,
        Guid parentId
    )
    {
        Guid? current = parentId;

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && current is { } id; hop++)
        {
            if (!ancestors.TryGetValue(id, out var node))
            {
                return false;
            }

            if (node.Status != JobStatus.Skipped)
            {
                return ChainRunConditionRules.ShouldCloseWaitSignalForNonSkippedAncestor(node.Status, node.Function);
            }

            current = node.ParentId;
        }

        return false;
    }

    // Deleted workflows leave their keys behind as tombstones, so a late redelivery is still classified.
    private async partial Task _DetachSignalKeysForDeletedWorkflowsAsync(
        JobsSession session,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Length == 0)
        {
            return;
        }

        var table = Tables.SignalKeys;
        var keys = await _LockSignalKeysAsync(
                session,
                Dialect.InList(table.WorkflowId, "workflows", SqlColumnType.Guid),
                command => command.Ids("workflows", workflowIds),
                includePayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (keys.Count == 0)
        {
            return;
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var retention = optionsBuilder.SignalTombstoneRetention;
        var defaultExpiry = JobContract.SafeAddOffset(now, retention);
        var open = keys.Where(static key => key.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
            .Select(static key => key.Id)
            .ToList();
        var ended = keys.Where(static key => key.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
            .ToList();

        await _DetachSignalKeysAsync(session, open, close: true, now, defaultExpiry, cancellationToken)
            .ConfigureAwait(false);
        await _DetachSignalKeysAsync(
                session,
                [.. ended.Where(key => key.ClosedAt is null || key.ClosedAt <= now).Select(static key => key.Id)],
                close: false,
                now,
                defaultExpiry,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A close instant ahead of this clock starts its retention from itself, never from the earlier delete.
        foreach (var key in ended.Where(key => key.ClosedAt > now))
        {
            await _DetachSignalKeysAsync(
                    session,
                    [key.Id],
                    close: false,
                    now,
                    JobContract.SafeAddOffset(key.ClosedAt!.Value, retention),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private async Task _DetachSignalKeysAsync(
        JobsSession session,
        List<Guid> keyIds,
        bool close,
        DateTimeOffset now,
        DateTimeOffset tombstoneExpiresAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        var closing = close
            ? $"{table.State} = {_Literal(JobSignalKeyState.Closed)}, {table.ClosedAt} = @now, "
                + $"{table.PendingPayload} = NULL, {table.EarlyReplyExpiresAt} = NULL, "
            : $"{table.PendingPayload} = NULL, {table.EarlyReplyExpiresAt} = NULL, ";

        foreach (var chunk in keyIds.Chunk(_IdChunkSize))
        {
            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {closing}{table.OwnerJobId} = NULL, {table.WorkflowId} = NULL, "
                    + $"{table.WorkflowDeletedAt} = @now, {table.TombstoneExpiresAt} = @expiresAt "
                    + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
            );
            await update
                .Instant("now", now)
                .Instant("expiresAt", tombstoneExpiresAt)
                .Ids("ids", chunk)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task<JobStoredSignalValue> ReadWorkflowSignalAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string signalName,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(signalName);

        return _runner.ReadAsync(
            "jobs.read-workflow-signal",
            (session, ct) =>
                _ReadWorkflowSignalAsync(
                    session,
                    workflowId,
                    readerJobId,
                    callerTenantId,
                    rejectCrossTenant,
                    signalName,
                    ct
                ),
            cancellationToken
        );
    }

    private async Task<JobStoredSignalValue> _ReadWorkflowSignalAsync(
        JobsSession session,
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string signalName,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        Guid? current;

        await using (
            var command = session.Command(
                $"SELECT {table.ParentId}, {table.TenantId}, {table.CompensationForStepId} FROM {table.Sql} "
                    + $"WHERE {table.Id} = @id AND {table.WorkflowId} = @workflowId"
            )
        )
        {
            var readers = await command
                .Guid("id", readerJobId)
                .Guid("workflowId", workflowId)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return (
                            ParentId: row.NullableGuid(),
                            TenantId: row.NullableString(),
                            StepId: row.NullableGuid()
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (
                readers.Count == 0
                || !JobContract.IsWorkflowTenantAllowed(readers[0].TenantId, callerTenantId, rejectCrossTenant)
            )
            {
                return JobStoredSignalValue.Missing;
            }

            // An undo job reads the replies its forward step could read.
            current = readers[0].StepId ?? readers[0].ParentId;
        }

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && current is { } ancestorId; hop++)
        {
            await using var command = session.Command(
                $"SELECT {table.ParentId}, {table.Function}, {table.SignalName} FROM {table.Sql} "
                    + $"WHERE {table.Id} = @id AND {table.WorkflowId} = @workflowId"
            );
            var ancestors = await command
                .Guid("id", ancestorId)
                .Guid("workflowId", workflowId)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return (ParentId: row.NullableGuid(), Function: row.String(), SignalName: row.NullableString());
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (ancestors.Count == 0)
            {
                break;
            }

            var (parentId, function, ancestorSignal) = ancestors[0];

            if (
                JobContract.IsWorkflowWaitFunction(function)
                && string.Equals(ancestorSignal, signalName, StringComparison.Ordinal)
            )
            {
                return await _ReadSignalValueAsync(session, ancestorId, signalName, cancellationToken)
                    .ConfigureAwait(false);
            }

            current = parentId;
        }

        return JobStoredSignalValue.Missing;
    }

    private async Task<JobStoredSignalValue> _ReadSignalValueAsync(
        JobsSession session,
        Guid waitJobId,
        string signalName,
        CancellationToken cancellationToken
    )
    {
        var values = Tables.JobValues;
        await using var command = session.Command(
            $"SELECT {values.Version}, {values.Payload}, {values.SavedAt} FROM {values.Sql} "
                + $"WHERE {values.OwnerKind} = @ownerKind AND {values.OwnerId} = @ownerId "
                + $"AND {values.ValueKind} = @valueKind AND {values.Name} = @name"
        );
        var rows = await command
            .Enum<JobValueOwnerKind>("ownerKind", JobValueOwnerKind.TimeJob)
            .Guid("ownerId", waitJobId)
            .Enum<JobValueKind>("valueKind", JobValueKind.Signal)
            .Text("name", signalName)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new JobStoredSignalValue
                    {
                        Authorized = true,
                        Version = row.String(),
                        Payload = row.Binary(),
                        SavedAt = row.Instant(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.Count == 0 ? new JobStoredSignalValue { Authorized = true } : rows[0];
    }

    public Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        // Two deletes: a retry of the second alone would lose the replies the first one already reported.
        return _runner.TransactionAsync(
            "jobs.sweep-signal-keys",
            (session, ct) => _SweepSignalKeysAsync(session, maxBatchSize, ct),
            cancellationToken
        );
    }

    private async Task<JobSignalSweepResult> _SweepSignalKeysAsync(
        JobsSession session,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        var replies = await _DeleteExpiredSignalKeysAsync(
                session,
                $"{table.State} = {_Literal(JobSignalKeyState.Unmatched)} AND {table.OwnerJobId} IS NULL",
                table.EarlyReplyExpiresAt,
                maxBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);
        var tombstones = await _DeleteExpiredSignalKeysAsync(
                session,
                $"{table.OwnerJobId} IS NULL AND {table.State} IN ({_Literal(JobSignalKeyState.Consumed)}, "
                    + $"{_Literal(JobSignalKeyState.Closed)})",
                table.TombstoneExpiresAt,
                maxBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);

        return replies.Count == 0 && tombstones.Count == 0
            ? JobSignalSweepResult.Empty
            : new JobSignalSweepResult { ExpiredUnmatchedReplies = replies, DeletedTombstones = tombstones.Count };
    }

    // Deletes one batch, skipping rows a send holds, and reports each deleted row. The state literals and an instant
    // fixed for the statement let each engine use the filtered expiry index.
    private async Task<List<ExpiredUnmatchedSignalReply>> _DeleteExpiredSignalKeysAsync(
        JobsSession session,
        string filter,
        string expiryColumn,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        string[] columns = [table.SignalName, table.Occurrence, table.TenantId, table.PayloadVersion, table.ReceivedAt];
        DateTimeOffset? storeNow = null;
        string sql;

        switch (Tables.Engine)
        {
            case JobsSqlEngine.PostgreSql:
                // The batch is locked in a materialized query so its LIMIT runs exactly once.
                sql = $"""
                    WITH doomed AS MATERIALIZED (
                        SELECT ctid FROM {table.Sql}
                        WHERE {filter} AND {expiryColumn} IS NOT NULL AND {expiryColumn} <= statement_timestamp()
                        ORDER BY {expiryColumn}
                        LIMIT @take
                        FOR UPDATE SKIP LOCKED
                    )
                    DELETE FROM {table.Sql} AS target USING doomed
                    WHERE target.ctid = doomed.ctid
                    RETURNING {string.Join(", ", columns)}
                    """;

                break;

            case JobsSqlEngine.SqlServer:
                sql = $"""
                    WITH target AS (
                        SELECT TOP (@take) * FROM {table.Sql} WITH (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                        WHERE {filter} AND {expiryColumn} IS NOT NULL
                            AND {expiryColumn} <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
                        ORDER BY {expiryColumn}
                    )
                    DELETE FROM target
                    OUTPUT {string.Join(", ", columns.Select(static column => "deleted." + column))};
                    """;

                break;

            default:
                storeNow = timeProvider.GetUtcNow();
                sql = $"""
                    DELETE FROM {table.Sql}
                    WHERE {table.Id} IN (
                        SELECT {table.Id} FROM {table.Sql}
                        WHERE {filter} AND {expiryColumn} IS NOT NULL AND {expiryColumn} <= @now
                        ORDER BY {expiryColumn}
                        LIMIT @take
                    )
                    RETURNING {string.Join(", ", columns)}
                    """;

                break;
        }

        await using var command = session.Command(sql);
        command.Int32("take", maxBatchSize);

        if (storeNow is { } now)
        {
            command.Instant("now", now);
        }

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new ExpiredUnmatchedSignalReply
                    {
                        SignalName = row.String(),
                        Occurrence = row.String(),
                        TenantId = row.NullableString(),
                        Version = row.NullableString(),
                        ReceivedAt = row.NullableInstant(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        return GetUnmatchedSignalRepliesAsync(limit, after: null, cancellationToken);
    }

    public Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        return _runner.ReadAsync(
            "jobs.list-unmatched-signal-replies",
            (session, ct) => _ReadUnmatchedSignalRepliesAsync(session, limit, after, ct),
            cancellationToken
        );
    }

    private async Task<IReadOnlyList<JobUnmatchedSignalReply>> _ReadUnmatchedSignalRepliesAsync(
        JobsSession session,
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var top = Tables.IsSqlServer ? "TOP (@take) " : string.Empty;
        var take = Tables.IsSqlServer ? string.Empty : "LIMIT @take";
        var cursor = after is null
            ? string.Empty
            : $" AND ({table.ReceivedAt} < @afterReceivedAt OR ({table.ReceivedAt} = @afterReceivedAt AND "
                + $"({table.ScopeKey} > @afterScope OR ({table.ScopeKey} = @afterScope AND "
                + $"({table.SignalName} > @afterName OR ({table.SignalName} = @afterName AND "
                + $"{table.Occurrence} > @afterOccurrence))))))";

        await using var command = session.Command(
            $"SELECT {top}{table.SignalName}, {table.Occurrence}, {table.PayloadVersion}, {table.TenantId}, "
                + $"{table.ReceivedAt}, {table.EarlyReplyExpiresAt} FROM {table.Sql} "
                + $"WHERE {table.State} = {_Literal(JobSignalKeyState.Unmatched)} AND {table.OwnerJobId} IS NULL "
                + $"AND {table.EarlyReplyExpiresAt} IS NOT NULL AND {table.EarlyReplyExpiresAt} > @now{cursor} "
                + $"ORDER BY {table.ReceivedAt} DESC, {table.ScopeKey}, {table.SignalName}, {table.Occurrence} {take}"
        );
        command.Int32("take", limit).Instant("now", now);

        if (after is not null)
        {
            command
                .Instant("afterReceivedAt", after.ReceivedAt)
                .Text("afterScope", after.ScopeKey, _ScopeKeyLength)
                .Text("afterName", after.SignalName, JobContract.NameMaxLength)
                .Text("afterOccurrence", after.Occurrence, JobContract.NameMaxLength);
        }

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new JobUnmatchedSignalReply
                    {
                        SignalName = row.String(),
                        Occurrence = row.String(),
                        Version = row.NullableString() ?? JobContract.InitialVersion,
                        TenantId = row.NullableString(),
                        ReceivedAt = row.NullableInstant() ?? DateTimeOffset.MinValue,
                        ExpiresAt = row.Instant(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static void _ValidateSignalSendRequest(JobSignalSendRequest request)
    {
        Argument.IsNotNull(request);

        if (request.TenantId is not null)
        {
            JobContract.ValidateName(request.TenantId);
            Argument.HasMaxLength(request.TenantId, JobsTenancyOptions.TenantIdMaxLength);
        }

        JobContract.ValidateName(request.SignalName);
        JobContract.ValidateVersion(request.Version);
        JobContract.ValidateName(request.Occurrence);
        Argument.IsNotNullOrWhiteSpace(request.PayloadDigest);
        Argument.IsNotNull(request.Payload);
        JobContract.ValidateWaitTimeout(request.EarlyReplyLifetime, nameof(request.EarlyReplyLifetime));
        Argument.IsPositive(request.MaxUnmatchedReplies);
    }

    private static bool _MatchesPayload(JobSignalKeyEntity key, string version, string digest)
    {
        return string.Equals(key.PayloadVersion, version, StringComparison.Ordinal)
            && string.Equals(key.PayloadDigest, digest, StringComparison.Ordinal);
    }

    private void _LogDiscardedEarlyReplies(List<DiscardedWaitEarlyReply> discarded)
    {
        foreach (var reply in discarded)
        {
            JobsSignalLog.EarlyReplyVersionMismatchDiscarded(
                logger,
                reply.WorkflowId,
                reply.WaitJobId,
                reply.SignalName,
                reply.ExpectedVersion,
                reply.ActualVersion
            );
        }
    }

    // A scope key is a two-character kind prefix plus the tenant id.
    private const int _ScopeKeyLength = JobsTenancyOptions.TenantIdMaxLength + 2;

    private string _SignalKeyIs()
    {
        var table = Tables.SignalKeys;

        return $"{table.ScopeKey} = @scopeKey AND {table.SignalName} = @signalName AND {table.Occurrence} = @occurrence";
    }

    private static void _BindSignalKey(JobsCommand command, SignalKeyName key)
    {
        command
            .Text("scopeKey", key.ScopeKey, _ScopeKeyLength)
            .Text("signalName", key.SignalName, JobContract.NameMaxLength)
            .Text("occurrence", key.Occurrence, JobContract.NameMaxLength);
    }

    private static bool _IsKey(JobSignalKeyEntity row, SignalKeyName key)
    {
        return string.Equals(row.ScopeKey, key.ScopeKey, StringComparison.Ordinal)
            && string.Equals(row.SignalName, key.SignalName, StringComparison.Ordinal)
            && string.Equals(row.Occurrence, key.Occurrence, StringComparison.Ordinal);
    }

    private async Task<JobSignalKeyEntity?> _LockSignalKeyAsync(
        JobsSession session,
        SignalKeyName key,
        bool includePayload,
        CancellationToken cancellationToken
    )
    {
        var rows = await _LockSignalKeysAsync(
                session,
                _SignalKeyIs(),
                command => _BindSignalKey(command, key),
                includePayload,
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<List<JobSignalKeyEntity>> _LockSignalKeysByOwnersAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> ownerIds,
        bool includePayload,
        CancellationToken cancellationToken
    )
    {
        if (ownerIds.Count == 0)
        {
            return [];
        }

        return await _LockSignalKeysAsync(
                session,
                Dialect.InList(Tables.SignalKeys.OwnerJobId, "owners", SqlColumnType.Guid),
                command => command.Ids("owners", ownerIds),
                includePayload,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private Task<List<JobSignalKeyEntity>> _LockSignalKeysByOwnersOrKeyAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> ownerIds,
        SignalKeyName key,
        bool includePayload,
        CancellationToken cancellationToken
    )
    {
        var owned = Dialect.InList(Tables.SignalKeys.OwnerJobId, "owners", SqlColumnType.Guid);

        return _LockSignalKeysAsync(
            session,
            $"(({_SignalKeyIs()}) OR {owned})",
            command =>
            {
                _BindSignalKey(command, key);
                command.Ids("owners", ownerIds);
            },
            includePayload,
            cancellationToken
        );
    }

    private async Task<List<JobSignalKeyEntity>> _LockSignalKeysAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        bool includePayload,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        var columns = includePayload
            ? table.ColumnList
            : table.ColumnList.Replace(
                table.PendingPayload,
                "NULL AS " + table.PendingPayload,
                StringComparison.Ordinal
            );
        var hint = Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
        var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"SELECT {columns} FROM {table.Sql} {hint} WHERE {condition} "
                + $"ORDER BY {table.ScopeKey}, {table.SignalName}, {table.Occurrence} {lockClause}"
        );
        bind(command);

        return await command.ReadAsync(JobsRows.SignalKey, cancellationToken).ConfigureAwait(false);
    }

    // Callers hold the rows' locks. Only a key still waiting for a reply closes.
    private async Task _CloseLockedKeysAsync(
        JobsSession session,
        IEnumerable<JobSignalKeyEntity> keys,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var open = keys.Where(static key => key.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
            .ToList();

        if (open.Count == 0)
        {
            return;
        }

        var table = Tables.SignalKeys;

        foreach (var chunk in open.Chunk(_IdChunkSize))
        {
            Guid[] ids = [.. chunk.Select(static key => key.Id)];
            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {table.State} = {_Literal(JobSignalKeyState.Closed)}, "
                    + $"{table.ClosedAt} = @now, {table.PendingPayload} = NULL, {table.EarlyReplyExpiresAt} = NULL "
                    + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.State} IN "
                    + $"({_Literal(JobSignalKeyState.Reserved)}, {_Literal(JobSignalKeyState.Armed)})"
            );
            await update.Instant("now", now).Ids("ids", ids).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var key in open)
        {
            key.State = JobSignalKeyState.Closed;
        }
    }

    private async Task _InsertSignalKeyAsync(
        JobsSession session,
        JobSignalKeyEntity key,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        await using var insert = session.Command(
            $"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES (@id, @scopeKey, @signalName, @occurrence, "
                + "@tenantId, @ownerJobId, @workflowId, @expectedVersion, @state, @payloadVersion, @payloadDigest, "
                + "@pendingPayload, @receivedAt, @earlyReplyExpiresAt, @closedAt, @workflowDeletedAt, "
                + "@tombstoneExpiresAt)"
        );
        _BindSignalKey(insert, new SignalKeyName(key.ScopeKey, key.SignalName, key.Occurrence));
        await insert
            .Guid("id", key.Id)
            .Text("tenantId", key.TenantId)
            .Guid("ownerJobId", key.OwnerJobId)
            .Guid("workflowId", key.WorkflowId)
            .Text("expectedVersion", key.ExpectedVersion)
            .Enum<JobSignalKeyState>("state", key.State)
            .Text("payloadVersion", key.PayloadVersion)
            .Text("payloadDigest", key.PayloadDigest)
            .Binary("pendingPayload", key.PendingPayload)
            .Instant("receivedAt", key.ReceivedAt)
            .Instant("earlyReplyExpiresAt", key.EarlyReplyExpiresAt)
            .Instant("closedAt", key.ClosedAt)
            .Instant("workflowDeletedAt", key.WorkflowDeletedAt)
            .Instant("tombstoneExpiresAt", key.TombstoneExpiresAt)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    // The ids of the roots and every time job below them.
    private async Task<Guid[]> _DiscoverSubtreeAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> rootIds,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var collected = new HashSet<Guid>(rootIds);
        Guid[] frontier = [.. collected];

        for (var depth = 0; depth < JobValueLimits.MaxPredecessorWalkHops && frontier.Length != 0; depth++)
        {
            var next = new List<Guid>();

            foreach (var parents in frontier.Chunk(_IdChunkSize))
            {
                var children = await _ReadIdsAsync(
                        session,
                        Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid),
                        command => command.Ids("parentIds", parents),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                next.AddRange(children.Where(collected.Add));
            }

            frontier = [.. next];
        }

        return [.. collected];
    }

    private async Task<Dictionary<Guid, SignalMember>> _LockMembersAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var members = await _ReadMembersAsync(session, ids, lockRows: true, cancellationToken).ConfigureAwait(false);

        return members.ToDictionary(static member => member.Id);
    }

    // A locking read takes the whole set in one id-ordered statement, so concurrent settlements queue instead of
    // deadlocking.
    private async Task<List<SignalMember>> _ReadMembersAsync(
        JobsSession session,
        Guid[] ids,
        bool lockRows,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        var hint = lockRows && Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
        var lockClause = lockRows && Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ParentId}, {table.WorkflowId}, {table.Function}, {table.Status}, "
                + $"{table.RunCondition}, {table.DecisionPath}, {table.ScheduledAt}, {table.CancelRequested}, "
                + $"{table.SignalName}, {table.SignalVersion}, {table.SignalOccurrence}, {table.WaitTimeoutTicks}, "
                + $"{table.WaitArmedAt}, {table.LeaseGeneration}, {table.LeaseState}, {table.LeaseExpiresAt}, "
                + $"{table.LeaseHolder} FROM {table.Sql} {hint} "
                + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} ORDER BY {table.Id} {lockClause}"
        );

        return await command
            .Ids("ids", [.. ids.Order()])
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new SignalMember
                    {
                        Id = row.Guid(),
                        ParentId = row.NullableGuid(),
                        WorkflowId = row.NullableGuid(),
                        Function = row.String(),
                        Status = row.Enum<JobStatus>(),
                        RunCondition = row.NullableEnum<RunCondition>(),
                        DecisionPath = row.NullableString(),
                        ScheduledAt = row.NullableInstant(),
                        CancelRequested = row.Boolean(),
                        SignalName = row.NullableString(),
                        SignalVersion = row.NullableString(),
                        SignalOccurrence = row.NullableString(),
                        WaitTimeoutTicks = row.NullableInt64(),
                        WaitArmedAt = row.NullableInstant(),
                        LeaseGeneration = row.Int64(),
                        LeaseState = (RowLeaseState)row.Int16(),
                        LeaseExpiresAt = row.NullableInstant(),
                        LeaseHolder = row.NullableString(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<
        Dictionary<Guid, (JobStatus Status, DateTimeOffset? ExecutedAt, string? SelectedDecisionPath)>
    > _ReadParentOutcomesAsync(JobsSession session, Guid[] ids, CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.Status}, {table.ExecutedAt}, {table.SelectedDecisionPath} FROM {table.Sql} "
                + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
        );
        var rows = await command
            .Ids("ids", ids)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (
                        Id: row.Guid(),
                        Status: row.Enum<JobStatus>(),
                        ExecutedAt: row.NullableInstant(),
                        SelectedDecisionPath: row.NullableString()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.ToDictionary(
            static row => row.Id,
            static row => (row.Status, row.ExecutedAt, row.SelectedDecisionPath)
        );
    }

    private async Task<DateTimeOffset?> _ReadWorkflowDeadlineUnlockedAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var workflows = Tables.WorkflowInstances;
        // The deadline never changes once committed, and taking a workflow lock here would invert the lock order.
        var hint = Tables.IsSqlServer ? "WITH (NOLOCK)" : string.Empty;
        await using var command = session.Command(
            $"SELECT {workflows.DeadlineAt} FROM {workflows.Sql} {hint} WHERE {workflows.Id} = @id"
        );
        var rows = await command
            .Guid("id", workflowId)
            .ReadAsync(static reader => new JobsRowReader(reader).NullableInstant(), cancellationToken)
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task _LockCompletionRowAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var hint = Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
        var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"SELECT {table.Id} FROM {table.Sql} {hint} WHERE {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} = '{JobContract.WorkflowCompletionFunction}' {lockClause}"
        );
        await command
            .Guid("workflowId", workflowId)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);
    }

#pragma warning disable CA1032, CA1064, RCS1194 // A private control-flow signal that never leaves the send that throws it.
    private sealed class SignalStateChangedException : Exception;
#pragma warning restore CA1032, CA1064, RCS1194

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SignalKeyName(string ScopeKey, string SignalName, string Occurrence);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct SignalKeyProbe(Guid? OwnerJobId, Guid? WorkflowId, JobSignalKeyState State);

    private sealed record HeldReply(string Version, string Digest, byte[] Payload);

    private sealed record StrandedWait(
        Guid Id,
        RunCondition? RunCondition,
        string? DecisionPath,
        JobStatus ParentStatus,
        string? SelectedDecisionPath
    );

    private sealed class StrandedWaitPlan(
        Guid[] waitIds,
        Guid[] directCloseIds,
        Guid[] memberIds,
        Dictionary<Guid, SignalMember> members
    ) : PreparedStrandedWorkflowWaits
    {
        public Guid[] WaitIds { get; } = waitIds;

        public Guid[] DirectCloseIds { get; } = directCloseIds;

        public Guid[] MemberIds { get; } = memberIds;

        public Dictionary<Guid, SignalMember> Members { get; } = members;
    }

    // The rows one settlement holds, the instant it decides at, and what it changed.
    private sealed class WaitSettlement(
        Dictionary<Guid, SignalMember> members,
        List<JobSignalKeyEntity> keys,
        DateTimeOffset now
    )
    {
        public Dictionary<Guid, SignalMember> Members { get; } = members;

        public List<JobSignalKeyEntity> Keys { get; } = keys;

        public DateTimeOffset Now { get; } = now;

        public List<Guid> Changed { get; } = [];

        public List<DiscardedWaitEarlyReply> Discarded { get; } = [];

        public JobSignalSendResult Result(JobSignalOutcome outcome, DateTimeOffset? earliestWakeAt)
        {
            return new JobSignalSendResult
            {
                Outcome = outcome,
                EarliestWakeAt = earliestWakeAt,
                ChangedJobIds = Changed,
                DiscardedVersionMismatches = Discarded,
            };
        }
    }

    private sealed class SignalMember
    {
        public required Guid Id { get; init; }

        public Guid? ParentId { get; init; }

        public Guid? WorkflowId { get; init; }

        public required string Function { get; init; }

        public required JobStatus Status { get; set; }

        public RunCondition? RunCondition { get; init; }

        public string? DecisionPath { get; init; }

        public DateTimeOffset? ScheduledAt { get; set; }

        public bool CancelRequested { get; init; }

        public string? SignalName { get; init; }

        public string? SignalVersion { get; init; }

        public string? SignalOccurrence { get; init; }

        public long? WaitTimeoutTicks { get; init; }

        public DateTimeOffset? WaitArmedAt { get; set; }

        public long LeaseGeneration { get; init; }

        public RowLeaseState LeaseState { get; init; }

        public DateTimeOffset? LeaseExpiresAt { get; init; }

        public string? LeaseHolder { get; init; }
    }
}
