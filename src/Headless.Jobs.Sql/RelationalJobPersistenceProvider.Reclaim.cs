// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// The sweeps that recover rows a dead node owned, or whose running attempt let its lease lapse.
/// </summary>
/// <remarks>
/// Each sweep is one transaction, so a crash between its statements never leaves a half-reclaimed node. It ends a lease
/// as it moves the row, so the lost attempt's late completion is refused, and it judges lease expiry by the database
/// clock, never this node's, so a still-leased running row survives clock skew between nodes. An Idle or Queued row
/// never started and is taken back at once; a running row waits for its lease to lapse, so a busy node survives a
/// membership blip.
/// </remarks>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _MaxExpiredUndoBatchSize = 200;

    private const string _CompensationAttemptTimedOutReason =
        "Compensation attempt exceeded its configured attempt timeout.";

    public Task<JobReclaimCounts> ReleaseDeadNodeTimeJobResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        // Cancellation is honored only until the reclaim starts; its writes then run to completion, because a node-left
        // reclaim can race the host's own shutdown.
        cancellationToken.ThrowIfCancellationRequested();

        return _runner.TransactionAsync(
            "jobs.release-dead-node-time-jobs",
            (session, _) => _SweepTimeJobsAsync(session, instanceIdentifier),
            CancellationToken.None
        );
    }

    public Task<JobReclaimCounts> ReclaimStalledTimeJobsAsync(CancellationToken cancellationToken = default)
    {
        return _runner.TransactionAsync(
            "jobs.reclaim-stalled-time-jobs",
            (session, _) => _SweepTimeJobsAsync(session, deadOwner: null),
            cancellationToken
        );
    }

    public Task<JobReclaimCounts> ReleaseDeadNodeOccurrenceResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return _runner.TransactionAsync(
            "jobs.release-dead-node-cron-occurrences",
            (session, _) => _SweepOccurrencesAsync(session, instanceIdentifier),
            CancellationToken.None
        );
    }

    public Task<JobReclaimCounts> ReclaimStalledCronJobOccurrencesAsync(CancellationToken cancellationToken = default)
    {
        return _runner.TransactionAsync(
            "jobs.reclaim-stalled-cron-occurrences",
            (session, _) => _SweepOccurrencesAsync(session, deadOwner: null),
            cancellationToken
        );
    }

    // The rows one sweep arm moves, and the attempt history it closes for them.
    private sealed record SweptRows(
        IJobsLeasedTable Table,
        JobAttemptsTable Attempts,
        string RetryCount,
        string Filter,
        Action<JobsCommand>? Bind
    );

    // With a dead owner the sweep is scoped to its rows and revokes their leases; without one it recovers lapsed leases
    // on any node and abandons them.
    private async Task<JobReclaimCounts> _SweepTimeJobsAsync(JobsSession session, string? deadOwner)
    {
        var table = Tables.TimeJobs;
        var endState = deadOwner is null ? RowLeaseState.Abandoned : RowLeaseState.Revoked;
        var reason = deadOwner is null ? _LeaseLapsedReason : _NodeNotAliveReason;
        var fingerprint = deadOwner is null ? JobFailureFingerprints.LeaseLapsed : JobFailureFingerprints.NodeNotAlive;
        var storeNow = await _StoreNowAsync(session, CancellationToken.None).ConfigureAwait(false);

        var owned = deadOwner is null ? string.Empty : $" AND {_OwnedBy(table)}";
        Action<JobsCommand>? bindOwner = deadOwner is null ? null : command => command.Text("owner", deadOwner);

        // A cancelled workflow or fan-out member must not run again or fail its catch, so it ends Cancelled whatever its
        // node-death policy, and every policy arm excludes it.
        var cancelledMember =
            $"{table.CancelRequested} = {Tables.True} AND ({table.WorkflowId} IS NOT NULL"
            + $" OR {table.JoinPolicy} IS NOT NULL OR {table.JoinId} IS NOT NULL)";
        var notCancelled = AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables);
        var running = $"{table.Status} = {_Literal(JobStatus.InProgress)} AND {_LeaseExpired(table)}";
        var waiting = $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})";

        SweptRows runningRows(string condition) =>
            new(table, Tables.TimeJobAttempts, table.RetryCount, $"{running} AND {condition}{owned}", bindOwner);

        // The rows the terminal arms end, whose untimed children no executor will run or skip.
        List<Guid> ended = [];
        List<Guid> cancelledIds = [];
        List<Guid> deferredSkipped = [];
        var cancelled = 0;

        // Run before the policy arms, and again after them to catch a cancel that committed during the sweep.
        async Task cancelMembersAsync()
        {
            List<Guid> moved = [];
            cancelled += await _MoveRunningRowsAsync(
                    session,
                    runningRows(cancelledMember),
                    set => _EndCancelled(set, endState, storeNow),
                    _StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason),
                    movedIds: moved
                )
                .ConfigureAwait(false);
            cancelledIds.AddRange(moved);
            ended.AddRange(moved);

            // A row that never started has no attempt to close. A stalled sweep takes only a claim whose lease lapsed.
            var waitingFilter = deadOwner is null
                ? $"{table.Status} = {_Literal(JobStatus.Queued)} AND {_LeaseExpired(table)} AND {cancelledMember}"
                : $"{waiting} AND {cancelledMember}{owned}";

            cancelled += await _CancelWaitingRowsAsync(
                    session,
                    waitingFilter,
                    bindOwner,
                    endState,
                    storeNow,
                    cancelledIds,
                    ended
                )
                .ConfigureAwait(false);
        }

        await cancelMembersAsync().ConfigureAwait(false);

        var (undoReleased, undoFailed) = await _ReclaimExpiredUndoAttemptsAsync(
                session,
                deadOwner,
                endState,
                reason,
                storeNow,
                ended
            )
            .ConfigureAwait(false);
        var released = undoReleased;

        if (deadOwner is not null)
        {
            var set = JobsRowSet.For(Tables, table);
            set.EndLease(table, endState)
                .Expression(table.Status, _Literal(JobStatus.Idle))
                .Null(table.AttemptStartedAt)
                .Now(table.UpdatedAt);
            _StampUntimedChainDescendant(set);

            await using var release = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {waiting} AND {notCancelled}{owned}"
            );
            set.Bind(release);
            released += await release.Bind(bindOwner).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // A lapsed running row was a started attempt, so handing it back charges one retry.
        released += await _MoveRunningRowsAsync(
                session,
                runningRows(
                    $"{table.OnNodeDeath} = {_Literal(NodeDeathPolicy.Retry)}"
                        + $" AND {table.CompensationForStepId} IS NULL AND {notCancelled}"
                ),
                set =>
                {
                    set.EndLease(table, endState)
                        .Expression(table.Status, _Literal(JobStatus.Idle))
                        .Null(table.AttemptStartedAt)
                        .Now(table.UpdatedAt);
                    _StampUntimedChainDescendant(set);

                    // A workflow member becomes dispatchable again, which restarts its dispatch-grace clock.
                    set.Expression(
                        table.EligibleAt,
                        $"CASE WHEN {table.WorkflowId} IS NOT NULL"
                            + $" AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
                            + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
                            + $" THEN {set.Parameter((command, name) => command.Instant(name, storeNow))}"
                            + $" ELSE {table.EligibleAt} END"
                    );
                },
                _StoreAttemptEnd(JobAttemptOutcome.Lost, reason),
                chargeAttemptInFlight: true
            )
            .ConfigureAwait(false);

        var failed =
            undoFailed
            + await _MoveRunningRowsAsync(
                    session,
                    runningRows($"{table.OnNodeDeath} = {_Literal(NodeDeathPolicy.MarkFailed)} AND {notCancelled}"),
                    set =>
                    {
                        set.EndLease(table, endState)
                            .Expression(table.Status, _Literal(JobStatus.Failed))
                            .Null(table.AttemptStartedAt)
                            .Value(table.ExceptionMessage, (command, name) => command.Text(name, reason))
                            .Value(table.FailureFingerprint, (command, name) => command.Text(name, fingerprint))
                            .Value(table.ExecutedAt, (command, name) => command.Instant(name, storeNow))
                            .Value(table.UpdatedAt, (command, name) => command.Instant(name, storeNow));
                    },
                    _StoreAttemptEnd(JobAttemptOutcome.Failed, reason, fingerprint),
                    movedIds: ended
                )
                .ConfigureAwait(false);

        var skipped = await _MoveRunningRowsAsync(
                session,
                runningRows($"{table.OnNodeDeath} = {_Literal(NodeDeathPolicy.Skip)} AND {notCancelled}"),
                set =>
                {
                    set.EndLease(table, endState)
                        .Expression(table.Status, _Literal(JobStatus.Skipped))
                        .Null(table.AttemptStartedAt)
                        .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
                        .Value(table.ExecutedAt, (command, name) => command.Instant(name, storeNow))
                        .Value(table.UpdatedAt, (command, name) => command.Instant(name, storeNow));
                },
                _StoreAttemptEnd(JobAttemptOutcome.Skipped, reason),
                movedIds: ended
            )
            .ConfigureAwait(false);

        await cancelMembersAsync().ConfigureAwait(false);

        Guid[] endedIds = [.. ended];
        await _SettleUntimedChildrenOfEndedRowsAsync(session, endedIds, deferredSkipped).ConfigureAwait(false);

        if (deadOwner is null)
        {
            await _SettleStrandedUntimedChildrenAsync(session, deferredSkipped).ConfigureAwait(false);

            // Stranded waits lock their subtrees before completion rows move, which keeps the lock order.
            var strandedWaits = await _PrepareStrandedWorkflowWaitsAsync(session, CancellationToken.None)
                .ConfigureAwait(false);
            await _BringEndedWorkflowCompletionsForwardAsync(session, endedIds).ConfigureAwait(false);
            await _CompleteStrandedWorkflowWaitsAsync(
                    session,
                    strandedWaits,
                    deferredSkipped,
                    cancelledIds,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        else
        {
            await _BringEndedWorkflowCompletionsForwardAsync(session, endedIds).ConfigureAwait(false);

            // Signal keys come last in the lock order, so they close in one pass after every job write.
            if (deferredSkipped.Count > 0 || cancelledIds.Count > 0)
            {
                await _ArmMatchingWaitsAsync(session, [], deferredSkipped, cancelledIds, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        return new JobReclaimCounts
        {
            Released = released,
            MarkedFailed = failed,
            Skipped = skipped,
            Cancelled = cancelled,
        };
    }

    private async Task<JobReclaimCounts> _SweepOccurrencesAsync(JobsSession session, string? deadOwner)
    {
        var table = Tables.CronJobOccurrences;
        var endState = deadOwner is null ? RowLeaseState.Abandoned : RowLeaseState.Revoked;
        var reason = deadOwner is null ? _LeaseLapsedReason : _NodeNotAliveReason;
        var fingerprint = deadOwner is null ? JobFailureFingerprints.LeaseLapsed : JobFailureFingerprints.NodeNotAlive;
        var owned = deadOwner is null ? string.Empty : $" AND {_OwnedBy(table)}";
        Action<JobsCommand>? bindOwner = deadOwner is null ? null : command => command.Text("owner", deadOwner);
        var running = $"{table.Status} = {_Literal(JobStatus.InProgress)} AND {_LeaseExpired(table)}";

        SweptRows runningRows(NodeDeathPolicy policy) =>
            new(
                table,
                Tables.CronJobOccurrenceAttempts,
                table.RetryCount,
                $"{running} AND {table.OnNodeDeath} = {_Literal(policy)}{owned}",
                bindOwner
            );

        var released = 0;

        if (deadOwner is not null)
        {
            var set = JobsRowSet.For(Tables, table);
            set.EndLease(table, endState).Expression(table.Status, _Literal(JobStatus.Idle)).Now(table.UpdatedAt);

            await using var release = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                WHERE {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}){owned}
                """
            );
            set.Bind(release);
            released = await release.Bind(bindOwner).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        released += await _MoveRunningRowsAsync(
                session,
                runningRows(NodeDeathPolicy.Retry),
                set =>
                    set.EndLease(table, endState)
                        .Expression(table.Status, _Literal(JobStatus.Idle))
                        .Now(table.UpdatedAt),
                _StoreAttemptEnd(JobAttemptOutcome.Lost, reason),
                chargeAttemptInFlight: true
            )
            .ConfigureAwait(false);

        var failed = await _MoveRunningRowsAsync(
                session,
                runningRows(NodeDeathPolicy.MarkFailed),
                set =>
                    set.EndLease(table, endState)
                        .Expression(table.Status, _Literal(JobStatus.Failed))
                        .Value(table.ExceptionMessage, (command, name) => command.Text(name, reason))
                        .Value(table.FailureFingerprint, (command, name) => command.Text(name, fingerprint))
                        .Now(table.ExecutedAt)
                        .Now(table.UpdatedAt),
                _StoreAttemptEnd(JobAttemptOutcome.Failed, reason, fingerprint)
            )
            .ConfigureAwait(false);

        // The instant is spent: a replacement row at the same instant would race recovery, which owns re-running it.
        var skipped = await _MoveRunningRowsAsync(
                session,
                runningRows(NodeDeathPolicy.Skip),
                set =>
                    set.EndLease(table, endState)
                        .Expression(table.Status, _Literal(JobStatus.Skipped))
                        .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
                        .Value(table.Disposition, static (command, name) =>
                            command.Enum(name, CronOccurrenceDisposition.Accounted)
                        )
                        .Now(table.ExecutedAt)
                        .Now(table.UpdatedAt),
                _StoreAttemptEnd(JobAttemptOutcome.Skipped, reason)
            )
            .ConfigureAwait(false);

        return new JobReclaimCounts
        {
            Released = released,
            MarkedFailed = failed,
            Skipped = skipped,
        };
    }

    // The non-terminal rows whose active lease the owner holds. A dead node's idle rows that nobody holds, and a fast
    // restart's freshly granted rows, do not match.
    private static string _OwnedBy(IJobsLeasedTable table)
    {
        return $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)})"
            + $" AND {table.LeaseState} = {_ActiveLease} AND {table.LeaseHolder} = @owner";
    }

    private static string _LeaseExpired(IJobsLeasedTable table)
    {
        return $"{table.LeaseState} = {_ActiveLease} AND {AcquirePredicateSql.NotLive(table)}";
    }

    // An untimed chain descendant ran in-tree under its root's claim, so once handed back no claim selects it. A due
    // time makes it wait behind the parent-terminal gate like a timed child. A root, a timed row, and a descendant the
    // gate would not hold keep their scheduled time.
    private void _StampUntimedChainDescendant(JobsRowSet set)
    {
        var table = Tables.TimeJobs;
        set.Expression(
            table.ScheduledAt,
            $"CASE WHEN {table.ScheduledAt} IS NULL AND {table.ParentId} IS NOT NULL"
                + $" AND {table.RunCondition} IN ({_GatedRunConditions}) THEN {SqlDialectTokens.Now}"
                + $" ELSE {table.ScheduledAt} END"
        );
    }

    private void _EndCancelled(JobsRowSet set, RowLeaseState endState, DateTimeOffset storeNow)
    {
        var table = Tables.TimeJobs;
        set.EndLease(table, endState)
            .Expression(table.Status, _Literal(JobStatus.Cancelled))
            .Null(table.AttemptStartedAt)
            .Value(table.ExecutedAt, (command, name) => command.Instant(name, storeNow))
            .Value(table.UpdatedAt, (command, name) => command.Instant(name, storeNow));
    }

    private async Task<int> _CancelWaitingRowsAsync(
        JobsSession session,
        string filter,
        Action<JobsCommand>? bind,
        RowLeaseState endState,
        DateTimeOffset storeNow,
        List<Guid> cancelledIds,
        List<Guid> ended
    )
    {
        var table = Tables.TimeJobs;
        var candidates = await _ReadIdsAsync(session, filter, bind, CancellationToken.None).ConfigureAwait(false);
        var total = 0;

        foreach (var chunk in candidates.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            _EndCancelled(set, endState, storeNow);

            int affected;

            await using (
                var update = session.Command(
                    $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {filter} AND {set.InIds(table.Id, chunk)}"
                )
            )
            {
                set.Bind(update);
                affected = await update.Bind(bind).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
            }

            total += affected;

            Guid[] moved = chunk;

            if (affected != chunk.Length)
            {
                moved =
                    affected == 0
                        ? []
                        : await _ReadIdsAsync(
                                session,
                                $"{Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.Status} = {_Literal(JobStatus.Cancelled)}",
                                command => command.Ids("ids", chunk),
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
            }

            cancelledIds.AddRange(moved);
            ended.AddRange(moved);
        }

        return total;
    }

    private async Task _BringEndedWorkflowCompletionsForwardAsync(JobsSession session, Guid[] endedJobIds)
    {
        var table = Tables.TimeJobs;
        HashSet<Guid> workflowIds = [];

        foreach (var chunk in endedJobIds.Chunk(_IdChunkSize))
        {
            await using var query = session.Command(
                $"""
                SELECT DISTINCT {table.WorkflowId}
                FROM {table.Sql}
                WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.WorkflowId} IS NOT NULL
                """
            );
            workflowIds.UnionWith(
                await query
                    .Ids("ids", chunk)
                    .ReadAsync(static reader => reader.GetGuid(0), CancellationToken.None)
                    .ConfigureAwait(false)
            );
        }

        await _BringFutureWorkflowCompletionsForwardAsync(session, workflowIds, CancellationToken.None)
            .ConfigureAwait(false);
    }

    // Undo jobs carry their own attempt timeout: an expired one past it spends a retry here, and any other is an
    // ordinary lost attempt.
    private async Task<(int Released, int Failed)> _ReclaimExpiredUndoAttemptsAsync(
        JobsSession session,
        string? deadOwner,
        RowLeaseState endState,
        string lostReason,
        DateTimeOffset storeNow,
        List<Guid> ended
    )
    {
        var table = Tables.TimeJobs;
        var owned = deadOwner is null ? string.Empty : $" AND {_OwnedBy(table)}";
        Action<JobsCommand>? bindOwner = deadOwner is null ? null : command => command.Text("owner", deadOwner);
        var expired =
            $"{table.Status} = {_Literal(JobStatus.InProgress)} AND {table.CompensationForStepId} IS NOT NULL"
            + $" AND {_LeaseExpired(table)} AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables)}{owned}";

        List<ExpiredUndoAttempt> candidates;

        await using (
            var query = session.Command(
                $"""
                SELECT {table.Id}, {table.LeaseHolder}, {table.LeaseGeneration}, {table.RetryCount}, {table.Retries},
                    {table.RetryDelays}, {table.AttemptStartedAt}, {table.CompensationAttemptTimeoutTicks}
                FROM {table.Sql}
                WHERE {expired}
                ORDER BY {table.AttemptStartedAt}, {table.Id}
                {Dialect.Limit("take")}
                """
            )
        )
        {
            candidates = await query
                .Int32("take", _MaxExpiredUndoBatchSize)
                .Bind(bindOwner)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return new ExpiredUndoAttempt(
                            row.Guid(),
                            row.NullableString(),
                            row.Int64(),
                            row.Int32(),
                            row.Int32(),
                            JobsStoreJson.DeserializeDelays(row.NullableString()),
                            row.NullableInstant(),
                            row.NullableInt64()
                        );
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        var released = 0;
        var failed = 0;
        List<Guid> lost = [];

        foreach (var candidate in candidates)
        {
            var timedOut =
                candidate is { TimeoutTicks: > 0 and var ticks, AttemptStartedAt: { } startedAt }
                && JobContract.SafeAddOffset(startedAt, TimeSpan.FromTicks(ticks)) <= storeNow;

            if (!timedOut)
            {
                lost.Add(candidate.Id);

                continue;
            }

            var nextRetryCount = candidate.RetryCount + 1;
            var exhausted = nextRetryCount > candidate.Retries;
            var set = JobsRowSet.For(Tables, table);
            set.EndLease(table, endState)
                .Null(table.AttemptStartedAt)
                .Value(table.ExceptionMessage, static (command, name) =>
                    command.Text(name, _CompensationAttemptTimedOutReason)
                )
                .Value(table.FailureFingerprint, static (command, name) =>
                    command.Text(name, JobFailureFingerprints.CompensationAttemptTimedOut)
                );

            if (exhausted)
            {
                set.Expression(table.Status, _Literal(JobStatus.Failed))
                    .Value(table.ExecutedAt, (command, name) => command.Instant(name, storeNow))
                    .Value(table.UpdatedAt, (command, name) => command.Instant(name, storeNow));
            }
            else
            {
                var delay = candidate.RetryDelays is { Length: > 0 } delays
                    ? JobRetryDelayRules.GetDelay(delays, nextRetryCount - 1)
                    : TimeSpan.Zero;
                var nextDue = storeNow.Add(delay);
                set.Expression(table.Status, _Literal(JobStatus.Idle))
                    .Null(table.IncompatibleBackoffUntil)
                    .Value(table.RetryCount, (command, name) => command.Int32(name, nextRetryCount))
                    .Value(table.ScheduledAt, (command, name) => command.Instant(name, nextDue))
                    .Value(table.EligibleAt, (command, name) => command.Instant(name, nextDue))
                    .Now(table.UpdatedAt);
            }

            int updated;

            await using (
                var update = session.Command(
                    $"""
                    UPDATE {table.Sql}
                    SET {set.Assignments()}
                    WHERE {expired} AND {table.Id} = @id AND {table.LeaseGeneration} = @generation
                        AND {table.RetryCount} = @retryCount
                    """
                )
            )
            {
                set.Bind(update);
                updated = await update
                    .Guid("id", candidate.Id)
                    .Int64("generation", candidate.Generation)
                    .Int32("retryCount", candidate.RetryCount)
                    .Bind(bindOwner)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }

            if (updated != 1)
            {
                continue;
            }

            if (exhausted)
            {
                failed++;
                ended.Add(candidate.Id);
            }
            else
            {
                released++;
            }

            await JobsAttemptLedger
                .CloseAsync(
                    session,
                    Tables.TimeJobAttempts,
                    [(candidate.Id, candidate.Holder)],
                    _StoreAttemptEnd(
                        JobAttemptOutcome.Failed,
                        _CompensationAttemptTimedOutReason,
                        JobFailureFingerprints.CompensationAttemptTimedOut
                    ),
                    insertWhenMissing: true,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        foreach (var chunk in lost.Chunk(_IdChunkSize))
        {
            var rows = new SweptRows(
                table,
                Tables.TimeJobAttempts,
                table.RetryCount,
                $"{expired} AND {table.OnNodeDeath} = {_Literal(NodeDeathPolicy.Retry)}"
                    + $" AND {Dialect.InList(table.Id, "lost", SqlColumnType.Guid)}",
                command =>
                {
                    command.Ids("lost", chunk).Bind(bindOwner);
                }
            );

            released += await _MoveRunningRowsAsync(
                    session,
                    rows,
                    set =>
                    {
                        set.EndLease(table, endState)
                            .Expression(table.Status, _Literal(JobStatus.Idle))
                            .Null(table.AttemptStartedAt)
                            .Value(table.EligibleAt, (command, name) => command.Instant(name, storeNow))
                            .Now(table.UpdatedAt);
                        _StampUntimedChainDescendant(set);
                    },
                    _StoreAttemptEnd(JobAttemptOutcome.Lost, lostReason),
                    chargeAttemptInFlight: true
                )
                .ConfigureAwait(false);
        }

        return (released, failed);
    }

    private readonly record struct ExpiredUndoAttempt(
        Guid Id,
        string? Holder,
        long Generation,
        int RetryCount,
        int Retries,
        TimeSpan[]? RetryDelays,
        DateTimeOffset? AttemptStartedAt,
        long? TimeoutTicks
    );

    /// <summary>
    /// Applies a sweep arm that moves running rows out of InProgress, and closes the attempts of the rows it moved.
    /// </summary>
    /// <remarks>
    /// The arm first reads the rows it would move, then moves only those, still under its own predicate. When every one
    /// moved, each gets its attempt closed, or inserted closed when its open was lost. When a concurrent writer moved
    /// some first, the rows this arm moved cannot be told apart from those, so only attempts still open on rows no
    /// longer running are closed: that writer closed its own, and nothing is closed twice.
    /// <para>
    /// With <paramref name="chargeAttemptInFlight" />, the move adds one retry for the attempt the lapse interrupted. A
    /// run whose holder was waiting between in-process retries has none in flight: the retry write already charged the
    /// failed attempt and closed it, so those runs move first, without the charge.
    /// </para>
    /// <para>
    /// <paramref name="movedIds" /> collects the rows no longer running, so a terminal arm can settle what the executor
    /// would have settled after them. A run moved between attempts is not collected, so pass it only to an arm without
    /// <paramref name="chargeAttemptInFlight" />.
    /// </para>
    /// </remarks>
    private async Task<int> _MoveRunningRowsAsync(
        JobsSession session,
        SweptRows rows,
        Action<JobsRowSet> assign,
        JobAttemptEnd end,
        bool chargeAttemptInFlight = false,
        List<Guid>? movedIds = null
    )
    {
        var movedBetweenAttempts = 0;
        var apply = assign;

        if (chargeAttemptInFlight)
        {
            movedBetweenAttempts = await _MoveRunsBetweenAttemptsAsync(session, rows, assign, end)
                .ConfigureAwait(false);
            apply = set =>
            {
                assign(set);
                set.Expression(rows.RetryCount, $"{rows.RetryCount} + 1");
            };
        }

        var candidates = await _ReadSweepCandidatesAsync(session, rows).ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return movedBetweenAttempts;
        }

        Guid[] ids = [.. candidates.Select(static candidate => candidate.RunId)];
        var affected = await _UpdateSweptRowsAsync(session, rows, ids, apply, condition: null).ConfigureAwait(false);

        if (affected == candidates.Count)
        {
            movedIds?.AddRange(ids);
            await JobsAttemptLedger
                .CloseAsync(session, rows.Attempts, candidates, end, insertWhenMissing: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (affected > 0)
        {
            // A row another writer moved first is reported too; settling what follows from a move is idempotent.
            var moved = await _CloseMovedAttemptsAsync(session, rows, ids, end).ConfigureAwait(false);
            movedIds?.AddRange(moved);
        }

        return affected + movedBetweenAttempts;
    }

    // Moves the runs whose holder was waiting between in-process retries: the last attempt is a Failed one the current
    // holder closed, and none is open. The write re-checks that, so an attempt that opened after the read stays with
    // the charging arm.
    private async Task<int> _MoveRunsBetweenAttemptsAsync(
        JobsSession session,
        SweptRows rows,
        Action<JobsRowSet> assign,
        JobAttemptEnd end
    )
    {
        var candidates = await _ReadSweepCandidatesAsync(session, rows).ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return 0;
        }

        var attempts = rows.Attempts;
        Dictionary<Guid, (int Number, string? OwnerId, bool Failed)> lastByRun = [];

        foreach (var chunk in candidates.Chunk(_IdChunkSize))
        {
            Guid[] runIds = [.. chunk.Select(static candidate => candidate.RunId)];

            await using var query = session.Command(
                $"""
                SELECT {attempts.RunId}, {attempts.Number}, {attempts.OwnerId}, {attempts.EndedAt}, {attempts.Outcome}
                FROM {attempts.Sql}
                WHERE {Dialect.InList(attempts.RunId, "ids", SqlColumnType.Guid)}
                """
            );
            var found = await query
                .Ids("ids", runIds)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);
                        var runId = row.Guid();
                        var number = row.Int32();
                        var ownerId = row.NullableString();
                        var ended = row.NullableInstant() is not null;
                        var outcome = row.NullableEnum<JobAttemptOutcome>();

                        return (
                            RunId: runId,
                            Number: number,
                            OwnerId: ownerId,
                            Failed: ended && outcome == JobAttemptOutcome.Failed
                        );
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            foreach (var (runId, number, ownerId, attemptFailed) in found)
            {
                if (!lastByRun.TryGetValue(runId, out var last) || number > last.Number)
                {
                    lastByRun[runId] = (number, ownerId, attemptFailed);
                }
            }
        }

        Guid[] ids =
        [
            .. candidates
                .Where(candidate =>
                    lastByRun.TryGetValue(candidate.RunId, out var last)
                    && last.Failed
                    && string.Equals(last.OwnerId, candidate.OwnerId, StringComparison.Ordinal)
                )
                .Select(static candidate => candidate.RunId),
        ];

        if (ids.Length == 0)
        {
            return 0;
        }

        var noneOpen =
            $" AND NOT EXISTS (SELECT 1 FROM {attempts.Sql} AS open_attempt"
            + $" WHERE open_attempt.{attempts.RunId} = {rows.Table.Sql}.{rows.Table.Id}"
            + $" AND open_attempt.{attempts.EndedAt} IS NULL)";
        var affected = await _UpdateSweptRowsAsync(session, rows, ids, assign, noneOpen).ConfigureAwait(false);

        if (affected > 0)
        {
            await _CloseMovedAttemptsAsync(session, rows, ids, end).ConfigureAwait(false);
        }

        return affected;
    }

    // The rows a sweep arm would move, with the holder of each one's lease: the owner its attempt ran under.
    private static async Task<List<(Guid RunId, string? OwnerId)>> _ReadSweepCandidatesAsync(
        JobsSession session,
        SweptRows rows
    )
    {
        await using var query = session.Command(
            $"SELECT {rows.Table.Id}, {rows.Table.LeaseHolder} FROM {rows.Table.Sql} WHERE {rows.Filter}"
        );

        return await query
            .Bind(rows.Bind)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (row.Guid(), row.NullableString());
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    private async Task<int> _UpdateSweptRowsAsync(
        JobsSession session,
        SweptRows rows,
        Guid[] ids,
        Action<JobsRowSet> assign,
        string? condition
    )
    {
        var affected = 0;

        foreach (var chunk in ids.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, rows.Table);
            assign(set);

            await using var update = session.Command(
                $"""
                UPDATE {rows.Table.Sql}
                SET {set.Assignments()}
                WHERE {rows.Filter} AND {set.InIds(rows.Table.Id, chunk)}{condition}
                """
            );
            set.Bind(update);
            affected += await update.Bind(rows.Bind).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return affected;
    }

    // Closes the open attempts of the rows among ids that are no longer running, and returns those rows.
    private async Task<List<Guid>> _CloseMovedAttemptsAsync(
        JobsSession session,
        SweptRows rows,
        Guid[] ids,
        JobAttemptEnd end
    )
    {
        List<Guid> moved = [];

        foreach (var chunk in ids.Chunk(_IdChunkSize))
        {
            await using var query = session.Command(
                $"""
                SELECT {rows.Table.Id}
                FROM {rows.Table.Sql}
                WHERE {Dialect.InList(rows.Table.Id, "ids", SqlColumnType.Guid)}
                    AND {rows.Table.Status} <> {_Literal(JobStatus.InProgress)}
                """
            );
            moved.AddRange(
                await query
                    .Ids("ids", chunk)
                    .ReadAsync(static reader => reader.GetGuid(0), CancellationToken.None)
                    .ConfigureAwait(false)
            );
        }

        await JobsAttemptLedger
            .CloseAsync(
                session,
                rows.Attempts,
                [.. moved.Select(static id => (id, (string?)null))],
                end,
                insertWhenMissing: false,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        return moved;
    }
}
