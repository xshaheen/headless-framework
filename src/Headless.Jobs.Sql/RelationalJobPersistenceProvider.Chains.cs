// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.SqlTypes;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Parented time jobs: releasing and skipping children once their parent ends.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    // One statement names at most this many rows.
    private const int _IdChunkSize = 500;

    private const string _EndedOutsideExecutorReason =
        "Parent job ended outside the executor and did not satisfy the job run condition.";

    private const string _AncestorEndedOutsideExecutorReason =
        "Ancestor job was skipped after its parent ended outside the executor.";

    private const string _AncestorSkippedReason =
        "Ancestor job was skipped after its parent's run condition did not match.";

    /// <summary>Test seam: runs inside the pruning transaction once rows transition to <c>Skipped</c>.</summary>
    internal Func<IReadOnlyCollection<Guid>, CancellationToken, Task>? OnPrunedRowsSkipped { get; set; }

    /// <summary>Test seam: runs between the reading of mismatched children and the statement that skips them.</summary>
    internal Func<Task>? OnBeforeReconcileMismatchSkipAsync { get; set; }

    /// <summary>
    /// Test seam: runs after the stranded-child search and before that sweep locks or writes a row.
    /// </summary>
    internal Func<Task>? OnBeforeSettleStrandedUntimedChildrenAsync { get; set; }

    // What an UPDATE that skips rows re-judges, so a commit between the candidate read and the write cannot discard a
    // row that no longer qualifies.
    private enum SkipGuard
    {
        None = 0,
        StrandedUntimedUngated = 1,
        SkippedParentDescendant = 2,
        SkippedParentGatedOrUntimedDescendant = 3,
        ParentTerminalRunConditionMismatched = 4,
    }

    // Closing signal keys comes last in the lock order, so callers that hold more work close them themselves.
    private async Task _OnPrunedRowsSkippedAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> skippedJobIds,
        bool closeSignalKeys,
        CancellationToken cancellationToken
    )
    {
        if (skippedJobIds.Count == 0)
        {
            return;
        }

        if (closeSignalKeys)
        {
            await _CloseSignalKeysForClosingSkippedRowsAsync(session, skippedJobIds, cancellationToken)
                .ConfigureAwait(false);
        }

        if (OnPrunedRowsSkipped is { } hook)
        {
            await hook(skippedJobIds, cancellationToken).ConfigureAwait(false);
        }
    }

    // Releases the children a cancelled parent's run condition accepts and skips the rest with their subtrees. Returns
    // the skipped rows.
    private async Task<List<Guid>> _ApplyCancelledParentRunConditionsAsync(
        JobsSession session,
        Guid[] parentIds,
        bool closeSignalKeys,
        CancellationToken cancellationToken
    )
    {
        if (parentIds.Length == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        var accepted = _RunConditionList(
            RunCondition.OnCancelled,
            RunCondition.OnFailureOrCancelled,
            RunCondition.OnAnyCompletedStatus
        );
        var untimedChildren = $"{table.Status} = {_Literal(JobStatus.Idle)} AND {table.ScheduledAt} IS NULL";
        var release = JobsRowSet.For(Tables, table);
        release.Now(table.ScheduledAt).EndLease(table, RowLeaseState.Revoked).Now(table.UpdatedAt);

        await using (
            var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {release.Assignments()}
                WHERE {release.InIds(table.ParentId, parentIds)} AND {untimedChildren}
                    AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'
                    AND {table.RunCondition} IN ({accepted})
                """
            )
        )
        {
            release.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var rejected = await _ReadIdsAsync(
                session,
                $"""
                {Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid)} AND {untimedChildren}
                    AND ({table.RunCondition} IS NULL OR {table.RunCondition} NOT IN ({accepted}))
                """,
                command => command.Ids("parentIds", parentIds),
                cancellationToken
            )
            .ConfigureAwait(false);

        var skipped = await _SkipSubtreesAsync(
                session,
                rejected,
                ChainRunConditionRules.ParentCancelledSkipReason,
                ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                SkipGuard.None,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (skipped.Count > 0)
        {
            if (closeSignalKeys)
            {
                await _CloseSignalKeysForJobsAsync(session, skipped, cancellationToken).ConfigureAwait(false);
            }

            await _OnPrunedRowsSkippedAsync(session, skipped, closeSignalKeys: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return skipped;
    }

    // Settles the untimed children of rows that ended outside the executor. The executor runs or skips a parent's
    // untimed children in-process once the parent's terminal write lands, so a parent that ends any other way leaves
    // them Idle with no due time, which no claim selects. A gated child gets a due time on the database clock, so it
    // waits behind the parent-terminal gate like a timed child; a child the gate does not hold would run without
    // waiting, so it is skipped with its subtree. Cancellation is not observed: the parent has already ended.
    private async Task _SettleUntimedChildrenOfEndedRowsAsync(
        JobsSession session,
        Guid[] endedIds,
        List<Guid>? deferredSkipped = null
    )
    {
        if (endedIds.Length == 0)
        {
            return;
        }

        var table = Tables.TimeJobs;
        var untimedChildren =
            $"{table.Status} = {_Literal(JobStatus.Idle)} AND {table.ScheduledAt} IS NULL"
            + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'";
        var release = JobsRowSet.For(Tables, table);
        release.Now(table.ScheduledAt).EndLease(table, RowLeaseState.Revoked).Now(table.UpdatedAt);

        await using (
            var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {release.Assignments()}
                WHERE {release.InIds(table.ParentId, endedIds)} AND {untimedChildren}
                    AND {table.RunCondition} IN ({_GatedRunConditions})
                """
            )
        )
        {
            release.Bind(update);
            await update.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var ungated = await _ReadIdsAsync(
                session,
                $"""
                {Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid)} AND {untimedChildren}
                    AND ({table.RunCondition} IS NULL OR {table.RunCondition} = {_Literal(RunCondition.InProgress)})
                """,
                command => command.Ids("parentIds", endedIds),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        var skipped = await _SkipSubtreesAsync(
                session,
                ungated,
                _EndedOutsideExecutorReason,
                _AncestorEndedOutsideExecutorReason,
                SkipGuard.None,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        if (skipped.Count == 0)
        {
            return;
        }

        deferredSkipped?.AddRange(skipped);
        await _OnPrunedRowsSkippedAsync(session, skipped, deferredSkipped is null, CancellationToken.None)
            .ConfigureAwait(false);
    }

    // Settles any Idle untimed child of a terminal parent whose claim lapsed or was released: once the parent's
    // terminal write lands, the executor stops renewing waiting children's leases, so a failed skip write or a refused
    // child start can strand one Idle while its owner stays alive. A child holding a live lease is left to its owner,
    // and a never-claimed row (such as a node below the maximum chain depth) is never promoted.
    //
    // The sweep already holds the rows its earlier statements wrote, so on SQL Server a statement that waits for
    // another transaction's row deadlocks. Every read here skips locked rows and leaves them to the next sweep, and
    // only the rows read are written.
    internal async Task SettleStrandedUntimedChildrenAsync(JobsSession session, List<Guid> deferredSkipped)
    {
        var table = Tables.TimeJobs;
        var stranded =
            $"{table.Status} = {_Literal(JobStatus.Idle)} AND {table.ScheduledAt} IS NULL"
            + $" AND {table.ParentId} IS NOT NULL AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
            + $" AND {table.LeaseState} <> {_LeaseStateLiteral(RowLeaseState.Idle)} AND {AcquirePredicateSql.NotLive(table)}";
        List<(Guid Id, Guid ParentId, RunCondition? RunCondition)> candidates;

        await using (
            var search = session.Command(
                $"SELECT {table.Id}, {table.ParentId}, {table.RunCondition} FROM {table.Sql} "
                    + $"{JobsSqlHints.SkipLocked(Tables)} WHERE {stranded}"
            )
        )
        {
            candidates = await search
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return (row.Guid(), row.Guid(), row.NullableEnum<RunCondition>());
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return;
        }

        HashSet<Guid> terminalParents = [];

        foreach (var parents in candidates.Select(static row => row.ParentId).Distinct().Chunk(_IdChunkSize))
        {
            await using var lookup = session.Command(
                $"SELECT {table.Id} FROM {table.Sql} {JobsSqlHints.SkipLocked(Tables, table.PrimaryKey)} "
                    + $"WHERE {Dialect.InList(table.Id, "parentIds", SqlColumnType.Guid)} "
                    + $"AND {table.Status} IN ({JobsTerminalStatuses.All})"
            );
            terminalParents.UnionWith(
                await lookup
                    .Ids("parentIds", parents)
                    .ReadAsync(static reader => reader.GetGuid(0), CancellationToken.None)
                    .ConfigureAwait(false)
            );
        }

        var settleable = candidates.Where(row => terminalParents.Contains(row.ParentId)).ToList();

        if (settleable.Count == 0)
        {
            return;
        }

        // Writers take the rows in primary key order, which SQL Server sorts unlike .NET.
        settleable = Tables.IsSqlServer
            ? [.. settleable.OrderBy(static row => new SqlGuid(row.Id))]
            : [.. settleable.OrderBy(static row => row.Id)];

        if (OnBeforeSettleStrandedUntimedChildrenAsync is { } beforeSettle)
        {
            await beforeSettle().ConfigureAwait(false);
        }

        if (Tables.IsSqlServer)
        {
            // The searches lock nothing, so another node's sweep can return the same rows. Lock them before the writes,
            // skipping the ones it holds, so no write below waits for it. The lock is exclusive from the start: a
            // reader holding a shared lock on a row would otherwise block the upgrade while it waits for a row this
            // sweep already wrote.
            HashSet<Guid> locked = [];

            foreach (var ids in settleable.Select(static row => row.Id).Chunk(_IdChunkSize))
            {
                await using var claim = session.Command(
                    $"SELECT {table.Id} FROM {table.Sql} "
                        + $"WITH (INDEX({table.PrimaryKey}), FORCESEEK, XLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK) "
                        + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
                );
                locked.UnionWith(
                    await claim
                        .Ids("ids", ids)
                        .ReadAsync(static reader => reader.GetGuid(0), CancellationToken.None)
                        .ConfigureAwait(false)
                );
            }

            settleable = [.. settleable.Where(row => locked.Contains(row.Id))];
        }

        // SQL Server reads a small table from end to end for a list of ids, and waits on every row another transaction
        // holds. One id per statement is always a seek.
        var idsPerStatement = Tables.IsSqlServer ? 1 : _IdChunkSize;
        Guid[] gated =
        [
            .. settleable
                .Where(static row => row.RunCondition is not (null or RunCondition.InProgress))
                .Select(static row => row.Id),
        ];
        Guid[] ungated =
        [
            .. settleable
                .Where(static row => row.RunCondition is null or RunCondition.InProgress)
                .Select(static row => row.Id),
        ];

        if (gated.Length > 0)
        {
            var storeNow = await _StoreNowAsync(session, CancellationToken.None).ConfigureAwait(false);

            foreach (var ids in gated.Chunk(idsPerStatement))
            {
                var release = JobsRowSet.For(Tables, table);
                release.Now(table.ScheduledAt);
                release.Expression(
                    table.EligibleAt,
                    $"CASE WHEN {table.WorkflowId} IS NOT NULL"
                        + $" AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
                        + $" AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'"
                        + $" THEN COALESCE({table.EligibleAt}, {release.Parameter((command, name) => command.Instant(name, storeNow))})"
                        + $" ELSE {table.EligibleAt} END"
                );
                release.EndLease(table, RowLeaseState.Abandoned).Now(table.UpdatedAt);

                // The write judges the row and its parent again, so a workflow retry that committed after the search
                // keeps its child untimed.
                await using var update = session.Command(
                    $"""
                    UPDATE {table.Sql}
                    SET {release.Assignments()}
                    WHERE {_IdsFilter(release, ids)} AND {stranded} AND {table.RunCondition} IN ({_GatedRunConditions})
                        AND {_ParentIs(JobsTerminalStatuses.All, SkippingParentLockHint)}
                    """
                );
                release.Bind(update);
                await update.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        List<Guid> skipped = [];

        foreach (var ids in ungated.Chunk(idsPerStatement))
        {
            skipped.AddRange(
                await _SkipIdleRowsAsync(
                        session,
                        ids,
                        ChainRunConditionRules.RunConditionMismatchReason,
                        RowLeaseState.Abandoned,
                        excludeLiveLeases: true,
                        SkipGuard.StrandedUntimedUngated,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false)
            );
        }

        if (skipped.Count == 0)
        {
            return;
        }

        var collected = new List<Guid>(skipped);
        await _CascadeSkipSubtreeAsync(
                session,
                [.. skipped],
                _AncestorSkippedReason,
                excludeUngatedTimed: false,
                collected,
                CancellationToken.None,
                idsPerStatement
            )
            .ConfigureAwait(false);
        deferredSkipped.AddRange(collected);
        await _OnPrunedRowsSkippedAsync(session, collected, closeSignalKeys: false, CancellationToken.None)
            .ConfigureAwait(false);
    }

    // Skips the given Idle rows and every Idle descendant of the ones that moved. Returns exactly the rows moved.
    private async Task<List<Guid>> _SkipSubtreesAsync(
        JobsSession session,
        Guid[] rootIds,
        string reason,
        string cascadeReason,
        SkipGuard guard,
        CancellationToken cancellationToken
    )
    {
        var skipped = await _SkipIdleRowsAsync(
                session,
                rootIds,
                reason,
                RowLeaseState.Revoked,
                excludeLiveLeases: false,
                guard,
                cancellationToken
            )
            .ConfigureAwait(false);
        var collected = new List<Guid>(skipped);

        if (skipped.Length > 0)
        {
            await _CascadeSkipSubtreeAsync(
                    session,
                    skipped,
                    cascadeReason,
                    excludeUngatedTimed: false,
                    collected,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return collected;
    }

    // Skips a whole subtree below already-skipped roots, one level at a time. Returns the rows it skipped.
    private async Task<int> _CascadeSkipSubtreeAsync(
        JobsSession session,
        Guid[] rootIds,
        string reason,
        bool excludeUngatedTimed,
        List<Guid> collected,
        CancellationToken cancellationToken,
        int idsPerSkip = _IdChunkSize
    )
    {
        var table = Tables.TimeJobs;
        var filter = excludeUngatedTimed ? $" AND {GatedOrUntimed}" : string.Empty;
        var skipped = 0;
        var frontier = rootIds;

        while (frontier.Length != 0)
        {
            var children = new List<Guid>();

            foreach (var parents in frontier.Chunk(_IdChunkSize))
            {
                children.AddRange(
                    await _ReadIdsAsync(
                            session,
                            $"{Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid)} AND {table.Status} = {_Literal(JobStatus.Idle)}{filter}",
                            command => command.Ids("parentIds", parents),
                            cancellationToken,
                            // A scan for children waits on every row another transaction holds.
                            JobsSqlHints.Seek(Tables, table.ParentIdIndex)
                        )
                        .ConfigureAwait(false)
                );
            }

            if (children.Count == 0)
            {
                break;
            }

            List<Guid> moved = [with(children.Count)];

            foreach (var ids in children.Chunk(idsPerSkip))
            {
                moved.AddRange(
                    await _SkipIdleRowsAsync(
                            session,
                            ids,
                            reason,
                            RowLeaseState.Revoked,
                            excludeLiveLeases: false,
                            excludeUngatedTimed
                                ? SkipGuard.SkippedParentGatedOrUntimedDescendant
                                : SkipGuard.SkippedParentDescendant,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                );
            }

            frontier = [.. moved];
            skipped += frontier.Length;
            collected.AddRange(frontier);
        }

        return skipped;
    }

    // Moves Idle rows to Skipped and returns exactly the rows these statements moved.
    private async Task<Guid[]> _SkipIdleRowsAsync(
        JobsSession session,
        Guid[] jobIds,
        string reason,
        RowLeaseState endState,
        bool excludeLiveLeases,
        SkipGuard guard,
        CancellationToken cancellationToken
    )
    {
        if (jobIds.Length == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        var live = excludeLiveLeases ? $" AND {AcquirePredicateSql.NotLive(table)}" : string.Empty;
        var guarded = guard switch
        {
            SkipGuard.StrandedUntimedUngated => $" AND {table.ScheduledAt} IS NULL AND {table.ParentId} IS NOT NULL"
                + $" AND {table.LeaseState} <> {_LeaseStateLiteral(RowLeaseState.Idle)}"
                + $" AND ({table.RunCondition} IS NULL OR {table.RunCondition} = {_Literal(RunCondition.InProgress)})"
                + $" AND {_ParentIs(JobsTerminalStatuses.All, SkippingParentLockHint)}",
            SkipGuard.SkippedParentDescendant =>
                $" AND {table.ParentId} IS NOT NULL AND {_ParentIs(_Literal(JobStatus.Skipped), ParentLockHint)}",
            SkipGuard.SkippedParentGatedOrUntimedDescendant => $" AND {table.ParentId} IS NOT NULL AND {GatedOrUntimed}"
                + $" AND {_ParentIs(_Literal(JobStatus.Skipped), ParentLockHint)}",
            SkipGuard.ParentTerminalRunConditionMismatched =>
                $" AND {table.ParentId} IS NOT NULL AND {_ParentRunConditionMismatched(ParentLockHint)}",
            _ => string.Empty,
        };
        var output = Tables.IsSqlServer ? $"OUTPUT inserted.{table.Id}" : string.Empty;
        var returning = Tables.IsSqlServer ? string.Empty : $"RETURNING {table.Id}";
        var moved = new List<Guid>(jobIds.Length);

        foreach (var chunk in jobIds.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            set.Expression(table.Status, _Literal(JobStatus.Skipped))
                .Now(table.ExecutedAt)
                .EndLease(table, endState)
                .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
                .Now(table.UpdatedAt);

            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                {output}
                WHERE {_IdsFilter(set, chunk)} AND {table.Status} = {_Literal(JobStatus.Idle)}{live}{guarded}
                {returning}
                """
            );
            set.Bind(update);
            moved.AddRange(
                await update.ReadAsync(static reader => reader.GetGuid(0), cancellationToken).ConfigureAwait(false)
            );
        }

        return [.. moved];
    }

    // One id is compared for equality, which SQL Server seeks; a list of one can still be read by a scan.
    private string _IdsFilter(JobsRowSet set, Guid[] ids)
    {
        return Tables.IsSqlServer && ids.Length == 1
            ? set.IsId(Tables.TimeJobs.Id, ids[0])
            : set.InIds(Tables.TimeJobs.Id, ids);
    }

    // Brings a future-dated completion row forward inside the caller's cancel transaction, so a crash before the
    // post-commit release cannot strand a cancelled future workflow.
    private async Task _BringFutureWorkflowCompletionsForwardAsync(
        JobsSession session,
        HashSet<Guid> workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Count == 0)
        {
            return;
        }

        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table);
        set.Now(table.ScheduledAt).Now(table.UpdatedAt);

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {set.InIds(table.WorkflowId, workflowIds)}
                AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'
                AND {table.Status} = {_Literal(JobStatus.Idle)}
                AND ({table.ScheduledAt} IS NULL OR {table.ScheduledAt} > {SqlDialectTokens.Now})
            """
        );
        set.Bind(update);
        await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> ApplyParentTerminalRunConditionsAsync(
        Guid? parentId,
        CancellationToken cancellationToken = default
    )
    {
        // Probed before a transaction opens: most completing jobs have no timed children at all.
        var (shouldReconcile, earlyWake) = await _runner
            .ReadAsync(
                "jobs.probe-parent-terminal",
                (session, ct) => _ProbeParentTerminalAsync(session, parentId, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!shouldReconcile)
        {
            return earlyWake;
        }

        return await _runner
            .TransactionAsync(
                "jobs.reconcile-parent-terminal",
                (session, ct) => _ReconcileParentTerminalAsync(session, parentId, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<(bool ShouldReconcile, DateTimeOffset? EarlyWake)> _ProbeParentTerminalAsync(
        JobsSession session,
        Guid? parentId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        if (parentId is not { } target)
        {
            var terminal = _ParentIs(
                $"{JobsTerminalStatuses.Succeeded}, {_Literal(JobStatus.Failed)}, {_Literal(JobStatus.Cancelled)}"
            );
            var any = await _ExistsAsync(
                    session,
                    $"""
                    {ReconcileCandidates} AND ({terminal}
                        OR ({table.WorkflowId} IS NULL AND {_ParentIs(_Literal(JobStatus.Skipped))}))
                    """,
                    bind: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return (any, null);
        }

        // One indexed seek covers both a child to reconcile and a settled wait child, whose successors may be due.
        await using var command = session.Command(
            $"""
            SELECT {table.Status}
            FROM {table.Sql}
            WHERE {table.ParentId} = @parentId
                AND (({ReconcileCandidates})
                    OR ({table.Status} = {_Literal(
                JobStatus.Succeeded
            )} AND {table.Function} = '{JobContract.WorkflowWaitFunction}'))
            """
        );
        var statuses = await command
            .Guid("parentId", target)
            .ReadAsync(static reader => new JobsRowReader(reader).Enum<JobStatus>(), cancellationToken)
            .ConfigureAwait(false);

        if (statuses.Count == 0)
        {
            return (false, null);
        }

        if (!statuses.Contains(JobStatus.Idle))
        {
            var wake = await _FindEarliestWakeUnderSucceededWaitsAsync(session, target, cancellationToken)
                .ConfigureAwait(false);

            return (false, wake);
        }

        return (true, null);
    }

    // For every Idle timed child, or unarmed wait, whose parent reached a terminal state: a matching run condition
    // releases it, and any other skips it with its subtree. Unbounded on purpose, because a parent that ended must
    // have all its children settled. Returns the earliest due time among the released children.
    private async Task<DateTimeOffset?> _ReconcileParentTerminalAsync(
        JobsSession session,
        Guid? parentId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        // The all-parents pass leaves workflow children of skipped parents to the bounded interrupted-cascade sweep.
        var restriction = parentId is null
            ? $"({table.WorkflowId} IS NULL OR NOT ({_ParentIs(_Literal(JobStatus.Skipped))}))"
            : $"{table.ParentId} = @parentId";
        var candidates = $"{ReconcileCandidates} AND {restriction}";
        var gate = TimedChildGateSql.Build(Tables, string.Empty);

        // Every completion holds exclusive locks on the rows and index entries it has just written. A SQL Server read
        // that walks the table or an index ordered by status or due time waits on another completion's entries while
        // that one waits on these, so each read below names the index that keeps it to its own rows. The all-parents
        // search has no parent to seek by, and the updates cannot take a hint on their target.
        var parentsById = JobsSqlHints.Seek(Tables, table.PrimaryKey);
        var childSeek = parentId is null ? string.Empty : JobsSqlHints.Seek(Tables, table.ParentIdIndex);
        var childRestriction = parentId is null
            ? $"({table.WorkflowId} IS NULL OR NOT ({_ParentIs(_Literal(JobStatus.Skipped), parentsById)}))"
            : restriction;
        var childCandidates = $"{ReconcileCandidates} AND {childRestriction}";
        var gateById = TimedChildGateSql.Build(Tables, parentsById);
        var joinGate = JoinGroupGateSql.Build(Tables, string.Empty);
        var joinGateByJoin = JoinGroupGateSql.Build(Tables, JobsSqlHints.Seek(Tables, table.JoinIdIndex));

        void bindParent(JobsCommand command)
        {
            if (parentId is { } id)
            {
                command.Guid("parentId", id);
            }
        }

        // Selected directly rather than as "terminal minus matching": a matching child can be claimed and handed back
        // between two reads, and a forward retry can move parent and child back to Idle. So both the skip and the
        // release statements judge the parent again.
        var mismatched = await _ReadMismatchedAsync(
                session,
                $"{childCandidates} AND {_ParentRunConditionMismatched(parentsById)}",
                bindParent,
                cancellationToken,
                childSeek
            )
            .ConfigureAwait(false);
        List<(Guid Id, string Function, DateTimeOffset? ScheduledAt)> matching;

        await using (
            var query = session.Command(
                $"SELECT {table.Id}, {table.Function}, {table.ScheduledAt} FROM {table.Sql} {childSeek} "
                    + $"WHERE {childCandidates} {gateById}"
            )
        )
        {
            bindParent(query);
            matching = await query
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return (row.Guid(), row.String(), row.NullableInstant());
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        List<Guid>? deferredSkipped = null;

        if (mismatched.Count != 0)
        {
            var skipped = await _SkipMismatchedAsync(session, mismatched, cancellationToken).ConfigureAwait(false);

            if (skipped.Count > 0)
            {
                // Signal keys come last in the lock order, so they close after every job write and wait arming below.
                deferredSkipped = skipped;
            }
        }

        if (matching.Count == 0)
        {
            if (deferredSkipped is not null)
            {
                await _OnPrunedRowsSkippedAsync(session, deferredSkipped, closeSignalKeys: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            return parentId is { } waitParent
                ? await _FindEarliestWakeUnderSucceededWaitsAsync(session, waitParent, cancellationToken)
                    .ConfigureAwait(false)
                : null;
        }

        // A past-due matching child is stamped to the database clock, so the staleness-filtered main peek claims it
        // promptly instead of the slow fallback; a future one keeps its time. A fan-out branch is released only by its
        // own fan-out node's reconcile, while a completed join is also reconciled by the all-parents pass, so a crash
        // after the last branch cannot strand it. An existing EligibleAt is kept, so a repeated pass never resets a
        // workflow member's dispatch-grace clock.
        Guid[] matchingIds = [.. matching.Select(static child => child.Id)];
        var ownBranchesOnly = parentId is null ? $" AND {table.JoinId} IS NULL" : string.Empty;
        var releasable =
            $"{candidates} AND {Dialect.InList(table.Id, "matching", SqlColumnType.Guid)}"
            + $" AND {table.ScheduledAt} IS NOT NULL{ownBranchesOnly} {gate} {joinGate}";

        void bindReleasable(JobsCommand command)
        {
            bindParent(command);
            command.Ids("matching", matchingIds);
        }

        var releaseNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var release = JobsRowSet.For(Tables, table);
        release.Now(table.ScheduledAt);
        release.Expression(
            table.EligibleAt,
            $"CASE WHEN {table.WorkflowId} IS NOT NULL AND {table.EligibleAt} IS NULL"
                + $" AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
                + $" THEN {release.Parameter((command, name) => command.Instant(name, releaseNow))}"
                + $" ELSE {table.EligibleAt} END"
        );
        release.EndLease(table, RowLeaseState.Revoked).Now(table.UpdatedAt);

        // The all-parents pass repeats, and a child stays a candidate until claimed. The scheduler's peek reaches one
        // second back and its claim compares UpdatedAt, so a stamp inside that second makes the claim lose while also
        // keeping the child too young for the fallback sweep. A child written within the last second is left alone;
        // SQLite's coarser clock makes that bound reach one second further back.
        var settledOnly = parentId is null
            ? $" AND ({table.ScheduledAt} <= @peekStart OR {table.ChangedAt} <= @changedBefore)"
            : string.Empty;

        await using (
            var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {release.Assignments()}
                WHERE {releasable} AND {table.ScheduledAt} <= {SqlDialectTokens.Now}
                    AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'{settledOnly}
                """
            )
        )
        {
            release.Bind(update);
            bindReleasable(update);

            if (parentId is null)
            {
                update.Instant("peekStart", releaseNow.AddSeconds(-1));
                update.Instant("changedBefore", releaseNow.AddSeconds(-2));
            }

            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        // The children this pass may release, read by primary key a chunk at a time. The same reads by the update's
        // filter would let SQL Server walk the due-time index into the entries of other parents' children.
        var ownChildren = parentId is null ? $"{table.JoinId} IS NULL" : $"{table.ParentId} = @parentId";
        var releasableById =
            $"{ReconcileCandidates} AND {ownChildren} AND {table.ScheduledAt} IS NOT NULL {gateById} {joinGateByJoin}";

        async Task<List<(Guid Id, DateTimeOffset Due)>> readMatchingDueAsync(string condition)
        {
            var rows = new List<(Guid Id, DateTimeOffset Due)>(matchingIds.Length);

            foreach (var ids in matchingIds.Chunk(_IdChunkSize))
            {
                rows.AddRange(
                    await _ReadDueAsync(
                            session,
                            $"{condition} AND {Dialect.InList(table.Id, "matching", SqlColumnType.Guid)}",
                            command =>
                            {
                                bindParent(command);
                                command.Ids("matching", ids);
                            },
                            cancellationToken,
                            parentsById
                        )
                        .ConfigureAwait(false)
                );
            }

            return rows;
        }

        // A future-dated workflow member keeps its ScheduledAt and takes it as EligibleAt, so dispatch grace counts
        // from when it actually became claimable.
        var future = await readMatchingDueAsync(
                $"""
                {releasableById} AND {table.WorkflowId} IS NOT NULL AND {table.EligibleAt} IS NULL
                    AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'
                    AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                """
            )
            .ConfigureAwait(false);

        foreach (var (id, due) in future)
        {
            await _StampEligibleAsync(session, id, due, releaseNow, gate, cancellationToken).ConfigureAwait(false);
        }

        // Timed fan-out branches of a fan-out whose release callback never ran are recovered here, without moving
        // their ScheduledAt.
        if (parentId is null)
        {
            var strandedBranches = await readMatchingDueAsync(
                    $"""
                    {ReconcileCandidates} AND {table.JoinId} IS NOT NULL AND {table.WorkflowId} IS NOT NULL
                        AND {table.EligibleAt} IS NULL AND {table.ScheduledAt} IS NOT NULL
                        AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'
                        AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                        {joinGateByJoin}
                    """
                )
                .ConfigureAwait(false);

            foreach (var (id, due) in strandedBranches)
            {
                await _StampEligibleAsync(session, id, due, releaseNow, gate, cancellationToken).ConfigureAwait(false);
            }
        }

        // Matching unarmed waits are armed and the deferred keys closed in one pass, after every job row lock.
        Guid[] unarmedWaits =
        [
            .. matching
                .Where(static child => child.ScheduledAt is null && JobContract.IsWorkflowWaitFunction(child.Function))
                .Select(static child => child.Id),
        ];
        DateTimeOffset? armedWake = null;

        if (unarmedWaits.Length > 0)
        {
            armedWake = await _ArmMatchingWaitsAsync(
                    session,
                    unarmedWaits,
                    additionalClosingSkippedIds: deferredSkipped,
                    directCloseJobIds: null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (deferredSkipped is not null)
        {
            await _OnPrunedRowsSkippedAsync(
                    session,
                    deferredSkipped,
                    closeSignalKeys: unarmedWaits.Length == 0,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // The minimum is taken here: ORDER BY or MIN would let SQL Server answer from the due-time index.
        DateTimeOffset? earliest = null;

        foreach (var (_, due) in await readMatchingDueAsync(releasableById).ConfigureAwait(false))
        {
            earliest = _Earlier(earliest, due);
        }

        earliest = _Earlier(earliest, armedWake);

        if (parentId is { } parentWithWait)
        {
            var successorWake = await _FindEarliestWakeUnderSucceededWaitsAsync(
                    session,
                    parentWithWait,
                    cancellationToken
                )
                .ConfigureAwait(false);
            earliest = _Earlier(earliest, successorWake);
        }

        return earliest;
    }

    private async Task<List<Guid>> _SkipMismatchedAsync(
        JobsSession session,
        List<(Guid Id, RunCondition? RunCondition)> mismatched,
        CancellationToken cancellationToken
    )
    {
        if (OnBeforeReconcileMismatchSkipAsync is { } beforeSkip)
        {
            await beforeSkip().ConfigureAwait(false);
        }

        var skipped = new List<Guid>(mismatched.Count);

        skipped.AddRange(
            await _SkipSubtreesAsync(
                    session,
                    [
                        .. mismatched
                            .Where(static row => row.RunCondition == RunCondition.OnDecision)
                            .Select(static row => row.Id),
                    ],
                    ChainRunConditionRules.DecisionPathNotSelectedReason,
                    ChainRunConditionRules.DecisionDescendantSkippedReason,
                    SkipGuard.ParentTerminalRunConditionMismatched,
                    cancellationToken
                )
                .ConfigureAwait(false)
        );
        skipped.AddRange(
            await _SkipSubtreesAsync(
                    session,
                    [
                        .. mismatched
                            .Where(static row => row.RunCondition != RunCondition.OnDecision)
                            .Select(static row => row.Id),
                    ],
                    ChainRunConditionRules.RunConditionMismatchReason,
                    _AncestorSkippedReason,
                    SkipGuard.ParentTerminalRunConditionMismatched,
                    cancellationToken
                )
                .ConfigureAwait(false)
        );

        return skipped;
    }

    private async Task _StampEligibleAsync(
        JobsSession session,
        Guid id,
        DateTimeOffset due,
        DateTimeOffset releaseNow,
        string gate,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {table.EligibleAt} = @eligibleAt, {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
            WHERE {table.Id} = @id AND {table.Status} = {_Literal(JobStatus.Idle)} AND {table.EligibleAt} IS NULL {gate}
            """
        );
        await update
            .Guid("id", id)
            .Instant("eligibleAt", due < releaseNow ? releaseNow : due)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    // The successors of an already-settled wait were armed inside the parent's transaction, so their wake is not among
    // the children this reconcile releases.
    private async Task<DateTimeOffset?> _FindEarliestWakeUnderSucceededWaitsAsync(
        JobsSession session,
        Guid parentId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var frontier = await _ReadIdsAsync(
                session,
                $"{table.ParentId} = @parentId AND {table.Function} = '{JobContract.WorkflowWaitFunction}' AND {table.Status} = {_Literal(JobStatus.Succeeded)}",
                command => command.Guid("parentId", parentId),
                cancellationToken,
                // A finishing parent runs these inside its transaction, so they seek its own children only.
                JobsSqlHints.Seek(Tables, table.ParentIdIndex)
            )
            .ConfigureAwait(false);
        DateTimeOffset? earliest = null;

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && frontier.Length > 0; hop++)
        {
            var parents = frontier;
            await using var command = session.Command(
                $"""
                SELECT {table.Id}, {table.Function}, {table.Status}, {table.ScheduledAt}
                FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.ParentIdIndex)}
                WHERE {Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid)}
                """
            );
            var children = await command
                .Ids("parentIds", parents)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return (
                            Id: row.Guid(),
                            Function: row.String(),
                            Status: row.Enum<JobStatus>(),
                            ScheduledAt: row.NullableInstant()
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            var next = new List<Guid>();

            foreach (var (id, function, status, scheduledAt) in children)
            {
                if (JobContract.IsWorkflowWaitFunction(function) && status == JobStatus.Succeeded)
                {
                    next.Add(id);
                }
                else if (status == JobStatus.Idle)
                {
                    earliest = _Earlier(earliest, scheduledAt);
                }
            }

            frontier = [.. next];
        }

        return earliest;
    }

    public Task<DateTimeOffset?> ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default)
    {
        // Nothing repeats a lost release before the next fallback pass. Starting over is safe: an idle join gets a
        // later due time and keeps the instant it became eligible, and a join claimed in between matches nothing.
        return _runner.StatementAsync(
            "jobs.release-completed-join",
            (session, ct) => _ReleaseCompletedJoinAsync(session, fanOutId, ct),
            cancellationToken
        );
    }

    private async Task<DateTimeOffset?> _ReleaseCompletedJoinAsync(
        JobsSession session,
        Guid fanOutId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var gate = TimedChildGateSql.Build(Tables, string.Empty);
        var joinGate = JoinGroupGateSql.Build(Tables, string.Empty);
        var join =
            $"{ReconcileCandidates} AND {table.ParentId} = @fanOutId AND {table.JoinPolicy} IS NOT NULL {gate} {joinGate}";
        var joinNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var release = JobsRowSet.For(Tables, table);
        release.Now(table.ScheduledAt);
        release.Expression(
            table.EligibleAt,
            $"CASE WHEN {table.WorkflowId} IS NOT NULL"
                + $" THEN COALESCE({table.EligibleAt}, {release.Parameter((command, name) => command.Instant(name, joinNow))})"
                + $" ELSE {table.EligibleAt} END"
        );
        release.EndLease(table, RowLeaseState.Revoked).Now(table.UpdatedAt);

        // One statement, so the group check and the stamp see the same rows.
        await using (
            var update = session.Command(
                $"UPDATE {table.Sql} SET {release.Assignments()} WHERE {join} AND {table.ScheduledAt} <= {SqlDialectTokens.Now}"
            )
        )
        {
            release.Bind(update);
            await update.Guid("fanOutId", fanOutId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var future = await _ReadDueAsync(
                session,
                $"{join} AND {table.WorkflowId} IS NOT NULL AND {table.EligibleAt} IS NULL AND {table.ScheduledAt} IS NOT NULL",
                command => command.Guid("fanOutId", fanOutId),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (future.Count > 0)
        {
            await _StampEligibleAsync(
                    session,
                    future[0].Id,
                    future[0].Due,
                    joinNow,
                    $"{gate} {joinGate}",
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await using var query = session.Command($"SELECT {table.ScheduledAt} FROM {table.Sql} WHERE {join}");

        return await query
            .Guid("fanOutId", fanOutId)
            .ReadFirstAsync(static reader => new JobsRowReader(reader).NullableInstant(), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> SkipStrandedTimedChildrenAsync(CancellationToken cancellationToken = default)
    {
        var table = Tables.TimeJobs;

        // The candidates are only the mismatched rows: this path never releases, so matching children must not keep
        // opening a transaction or fill the page it takes.
        var candidates =
            $"{ReconcileCandidates} AND ({table.WorkflowId} IS NULL OR NOT ({_ParentIs(_Literal(JobStatus.Skipped))}))"
            + $" AND {_ParentRunConditionMismatched(string.Empty)}";
        var any = await _runner
            .ReadAsync(
                "jobs.probe-stranded-timed",
                (session, ct) => _ExistsAsync(session, candidates, bind: null, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!any)
        {
            return 0;
        }

        // Only the selection is bounded. The cascade below is not: a half-finished one would strand untimed
        // descendants under a skipped ancestor with no path that selects them again.
        return await _runner
            .TransactionAsync(
                "jobs.skip-stranded-timed",
                async (session, ct) =>
                {
                    var mismatched = await _ReadMismatchedAsync(
                            session,
                            $"{candidates} ORDER BY {table.ScheduledAt}, {table.Id} {Dialect.Limit("limit")}",
                            command => command.Int32("limit", JobsClaimDefaults.MaxClaimBatchSize),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (mismatched.Count == 0)
                    {
                        return 0;
                    }

                    var skipped = await _SkipMismatchedAsync(session, mismatched, ct).ConfigureAwait(false);
                    await _OnPrunedRowsSkippedAsync(session, skipped, closeSignalKeys: true, ct).ConfigureAwait(false);

                    return skipped.Count;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<int> CascadeSkipDescendantsAsync(
        Guid[] skippedParentIds,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(skippedParentIds);
        Argument.IsNotNullOrWhiteSpace(reason);

        if (skippedParentIds.Length == 0)
        {
            return 0;
        }

        var table = Tables.TimeJobs;
        var hasIdleChildren = await _runner
            .ReadAsync(
                "jobs.probe-skip-cascade",
                async (session, ct) =>
                {
                    foreach (var parents in skippedParentIds.Chunk(_IdChunkSize))
                    {
                        if (
                            await _ExistsAsync(
                                    session,
                                    $"{Dialect.InList(table.ParentId, "parentIds", SqlColumnType.Guid)} AND {table.Status} = {_Literal(JobStatus.Idle)} AND {GatedOrUntimed}",
                                    command => command.Ids("parentIds", parents),
                                    ct
                                )
                                .ConfigureAwait(false)
                        )
                        {
                            return true;
                        }
                    }

                    return false;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!hasIdleChildren)
        {
            return 0;
        }

        return await _runner
            .TransactionAsync(
                "jobs.skip-cascade",
                async (session, ct) =>
                {
                    var collected = new List<Guid>();
                    var skipped = await _CascadeSkipSubtreeAsync(
                            session,
                            skippedParentIds,
                            reason,
                            excludeUngatedTimed: true,
                            collected,
                            ct
                        )
                        .ConfigureAwait(false);
                    await _OnPrunedRowsSkippedAsync(session, collected, closeSignalKeys: true, ct)
                        .ConfigureAwait(false);

                    return skipped;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<int> FinishInterruptedSkipCascadesAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        var table = Tables.TimeJobs;

        // Ungated timed rows run independently of a skipped parent, and a row with a live lease belongs to a worker
        // that is still finishing its own skip.
        var candidates =
            $"{table.Status} = {_Literal(JobStatus.Idle)} AND {table.ParentId} IS NOT NULL AND {GatedOrUntimed}"
            + $" AND {AcquirePredicateSql.NotLive(table)} AND {_ParentIs(_Literal(JobStatus.Skipped))}";
        var any = await _runner
            .ReadAsync(
                "jobs.probe-interrupted-cascade",
                (session, ct) => _ExistsAsync(session, candidates, bind: null, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!any)
        {
            return 0;
        }

        return await _runner
            .TransactionAsync(
                "jobs.finish-interrupted-cascade",
                (session, ct) => _FinishInterruptedCascadesAsync(session, candidates, maxBatchSize, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<int> _FinishInterruptedCascadesAsync(
        JobsSession session,
        string candidates,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var total = 0;
        var collected = new List<Guid>();
        var workflows = new HashSet<Guid>();

        while (total < maxBatchSize)
        {
            List<(Guid Id, Guid? WorkflowId)> found;

            await using (
                var query = session.Command(
                    $"SELECT {table.Id}, {table.WorkflowId} FROM {table.Sql} WHERE {candidates} ORDER BY {table.Id} {Dialect.Limit("limit")}"
                )
            )
            {
                found = await query
                    .Int32("limit", maxBatchSize - total)
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return (row.Guid(), row.NullableGuid());
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            if (found.Count == 0)
            {
                break;
            }

            var skipped = await _SkipIdleRowsAsync(
                    session,
                    [.. found.Select(static row => row.Id)],
                    ChainRunConditionRules.InterruptedCascadeSkippedReason,
                    RowLeaseState.Revoked,
                    excludeLiveLeases: true,
                    SkipGuard.SkippedParentGatedOrUntimedDescendant,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (skipped.Length == 0)
            {
                break;
            }

            total += skipped.Length;
            collected.AddRange(skipped);
            var moved = skipped.ToHashSet();

            foreach (var (id, workflowId) in found)
            {
                if (workflowId is { } value && moved.Contains(id))
                {
                    workflows.Add(value);
                }
            }
        }

        if (collected.Count == 0)
        {
            return total;
        }

        var completionGate = WorkflowCompletionGateSql.Build(Tables, string.Empty);

        foreach (var chunk in workflows.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            set.Now(table.ScheduledAt).EndLease(table, RowLeaseState.Revoked).Now(table.UpdatedAt);

            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                WHERE {set.InIds(table.WorkflowId, chunk)}
                    AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'
                    AND {table.Status} = {_Literal(JobStatus.Idle)}
                    {completionGate}
                """
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        // Signal keys come last in the lock order, after the completion rows.
        await _OnPrunedRowsSkippedAsync(session, collected, closeSignalKeys: true, cancellationToken)
            .ConfigureAwait(false);

        return total;
    }

    // An Idle timed or unarmed-wait child whose run condition waits for its parent to end.
    private string ReconcileCandidates =>
        $"{Tables.TimeJobs.Status} = {_Literal(JobStatus.Idle)}"
        + $" AND ({Tables.TimeJobs.ScheduledAt} IS NOT NULL OR {Tables.TimeJobs.Function} = '{JobContract.WorkflowWaitFunction}')"
        + $" AND {Tables.TimeJobs.ParentId} IS NOT NULL AND {Tables.TimeJobs.RunCondition} IN ({_GatedRunConditions})";

    // A row that does not run on its own: it has no due time, or its run condition waits for the parent to end.
    private string GatedOrUntimed =>
        $"({Tables.TimeJobs.ScheduledAt} IS NULL OR ({Tables.TimeJobs.RunCondition} IS NOT NULL"
        + $" AND {Tables.TimeJobs.RunCondition} <> {_Literal(RunCondition.InProgress)}))";

    // SQL Server reads the parent with a lock under snapshot isolation too, so a guard never trusts an older version.
    // The seek keeps that lookup from scanning into rows other transactions hold.
    private string ParentLockHint =>
        Tables.IsSqlServer ? $"WITH (INDEX({Tables.TimeJobs.PrimaryKey}), FORCESEEK, READCOMMITTEDLOCK)" : string.Empty;

    // The stranded sweep holds the child while it checks, so it skips a locked parent and leaves the child to the next
    // pass rather than waiting for it.
    private string SkippingParentLockHint =>
        Tables.IsSqlServer
            ? $"WITH (INDEX({Tables.TimeJobs.PrimaryKey}), FORCESEEK, READPAST, ROWLOCK, READCOMMITTEDLOCK)"
            : string.Empty;

    // The parent's columns are renamed, so the unqualified outer references can only bind to the child row.
    private string _ParentIs(string statuses, string hint = "")
    {
        var table = Tables.TimeJobs;

        return $"EXISTS (SELECT 1 FROM (SELECT {table.Id} AS skip_parent_id, {table.Status} AS skip_parent_status FROM {table.Sql} {hint}) AS skip_parent WHERE skip_parent.skip_parent_id = {table.ParentId} AND skip_parent.skip_parent_status IN ({statuses}))";
    }

    // The parent ended in a state the child's run condition rejects.
    private string _ParentRunConditionMismatched(string hint)
    {
        var table = Tables.TimeJobs;
        var succeeded = $"skip_parent.skip_parent_status IN ({JobsTerminalStatuses.Succeeded})";
        var failed = $"skip_parent.skip_parent_status = {_Literal(JobStatus.Failed)}";
        var cancelled = $"skip_parent.skip_parent_status = {_Literal(JobStatus.Cancelled)}";

        return $"""
            EXISTS (SELECT 1 FROM (SELECT {table.Id} AS skip_parent_id, {table.Status} AS skip_parent_status, {table.SelectedDecisionPath} AS skip_parent_selected_path FROM {table.Sql} {hint}) AS skip_parent
                    WHERE skip_parent.skip_parent_id = {table.ParentId}
                      AND skip_parent.skip_parent_status IN ({JobsTerminalStatuses.All})
                      AND NOT (
                          ({table.RunCondition} = {_Literal(RunCondition.OnSuccess)} AND {succeeded})
                          OR ({table.RunCondition} = {_Literal(RunCondition.OnFailure)} AND {failed})
                          OR ({table.RunCondition} = {_Literal(RunCondition.OnCancelled)} AND {cancelled})
                          OR ({table.RunCondition} = {_Literal(
                RunCondition.OnFailureOrCancelled
            )} AND ({failed} OR {cancelled}))
                          OR ({table.RunCondition} = {_Literal(
                RunCondition.OnAnyCompletedStatus
            )} AND ({succeeded} OR {failed} OR {cancelled}))
                          OR ({table.RunCondition} = {_Literal(
                RunCondition.OnDecision
            )} AND {table.DecisionPath} IS NOT NULL
                              AND skip_parent.skip_parent_selected_path IS NOT NULL AND {succeeded}
                              AND skip_parent.skip_parent_selected_path = {table.DecisionPath})))
            """;
    }

    private Task<bool> _ExistsAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        return _AnyAsync(
            session,
            $"SELECT 1 WHERE EXISTS (SELECT 1 FROM {Tables.TimeJobs.Sql} WHERE {condition})",
            bind,
            cancellationToken
        );
    }

    private static async Task<bool> _AnyAsync(
        JobsSession session,
        string sql,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        await using var command = session.Command(sql);

        return await command.Bind(bind).AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    // The ids of the time jobs that satisfy a condition.
    private async Task<Guid[]> _ReadIdsAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken,
        string tableHint = ""
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command($"SELECT {table.Id} FROM {table.Sql} {tableHint} WHERE {condition}");
        var ids = await command
            .Bind(bind)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        return [.. ids];
    }

    private async Task<List<(Guid Id, DateTimeOffset Due)>> _ReadDueAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        CancellationToken cancellationToken,
        string tableHint = ""
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ScheduledAt} FROM {table.Sql} {tableHint} WHERE {condition}"
        );

        return await command
            .Bind(bind)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (row.Guid(), row.Instant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<List<(Guid Id, RunCondition? RunCondition)>> _ReadMismatchedAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        CancellationToken cancellationToken,
        string tableHint = ""
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.RunCondition} FROM {table.Sql} {tableHint} WHERE {condition}"
        );

        return await command
            .Bind(bind)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (row.Guid(), row.NullableEnum<RunCondition>());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static DateTimeOffset? _Earlier(DateTimeOffset? current, DateTimeOffset? candidate)
    {
        return candidate is { } value && (current is null || value < current) ? value : current;
    }
}
