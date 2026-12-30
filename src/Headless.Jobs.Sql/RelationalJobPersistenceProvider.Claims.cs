// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// The claims: each takes rows for this node and commits before it hands them over, so a claim never joins a caller's
/// transaction.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    // The most candidates one claim or peek considers. Rows past it stay due, so the next pass takes them.
    private const int _ClaimCandidatePageSize = 1000;

    // How often one peek looks for the earliest rows when each time they are taken between its two reads.
    private const int _ClaimMaxPeekReads = 3;

    private static readonly IReadOnlyList<SqlColumnType> _ClaimCandidateTypes =
    [
        SqlColumnType.Guid,
        SqlColumnType.Timestamp,
    ];

    #region Time jobs

    public async IAsyncEnumerable<TimeJobEntity> QueueTimeJobsAsync(
        TimeJobEntity[] timeJobs,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner) || timeJobs.Length == 0)
        {
            yield break;
        }

        var batch = timeJobs.Take(_ClaimCandidatePageSize).ToArray();
        Array.Sort(batch, _CompareClaimCandidates);

        var claim = await _runner
            .TransactionAsync(
                "jobs.claim-time-jobs",
                (session, ct) => _ClaimCandidateTimeJobsAsync(session, batch, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (_metrics.ClaimConflictsEnabled)
        {
            _metrics.ClaimConflicts(
                ClaimStrategyTag,
                JobsClaimConflicts.CountLost(batch, claim.Roots, RunFilter, ClusterConcurrency)
            );
        }

        var claimedIds = claim.Generations.Keys.ToHashSet();

        // The caller keeps its own entities, so the claim writes what it changed onto them.
        foreach (var timeJob in timeJobs)
        {
            if (!claim.Roots.TryGetValue(timeJob.Id, out var root))
            {
                continue;
            }

            timeJob.UpdatedAt = root.UpdatedAt;
            timeJob.Status = JobStatus.Queued;
            TimeJobSubtreeOperations.PruneToClaimedSet(timeJob, claimedIds);
            JobsLeaseGrant.StampClaimedTree(timeJob, claim.Generations, root.ExpiresAt, owner);

            yield return timeJob;
        }
    }

    public async IAsyncEnumerable<TimeJobEntity> QueueTimedOutTimeJobsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        var claim = await _runner
            .TransactionAsync(
                "jobs.claim-timed-out-time-jobs",
                (session, ct) => _ClaimOverdueTimeJobsAsync(session, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (claim.Roots.Count == 0)
        {
            yield break;
        }

        var rootIds = claim.Roots.Keys.ToArray();
        var roots = await _runner
            .ReadAsync(
                "jobs.load-timed-out-time-jobs",
                async (session, ct) =>
                {
                    var table = Tables.TimeJobs;
                    await using var command = session.Command(
                        $"""
                        SELECT {table.ColumnList} FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.PrimaryKey)}
                        WHERE {Dialect.InList(
                            table.Id,
                            "JobsRootIds",
                            SqlColumnType.Guid
                        )} AND {table.LeaseHolder} = @JobsOwner
                        ORDER BY {table.ScheduledAt}, {table.Id}
                        """
                    );
                    var loaded = await command
                        .Ids("JobsRootIds", rootIds)
                        .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
                        .ReadAsync(JobsRows.TimeJob, ct)
                        .ConfigureAwait(false);
                    await _ClaimAttachDescendantsAsync(session, loaded, ct).ConfigureAwait(false);

                    return loaded;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var claimedIds = claim.Generations.Keys.ToHashSet();

        foreach (var root in roots)
        {
            TimeJobSubtreeOperations.PruneToClaimedSet(root, claimedIds);
            JobsLeaseGrant.StampClaimedTree(root, claim.Generations, claim.Roots[root.Id].ExpiresAt, owner);
            root.Status = JobStatus.Queued;

            yield return root;
        }
    }

    public Task<EarliestTimeJobs> GetEarliestTimeJobsAsync(CancellationToken cancellationToken = default)
    {
        // A node without an owner identity cannot claim, so it has nothing to wake for.
        if (!ownerIdentity.TryGetStampOwner(out _))
        {
            return Task.FromResult(EarliestTimeJobs.None);
        }

        return _runner.ReadAsync("jobs.peek-earliest-time-jobs", _ClaimPeekTimeJobsAsync, cancellationToken);
    }

    public Task<TimeJobEntity[]> AcquireImmediateTimeJobsAsync(
        Guid[] ids,
        CancellationToken cancellationToken = default
    )
    {
        return _ClaimImmediateTimeJobsAsync(ids, JobStatus.InProgress, cancellationToken);
    }

    public Task<TimeJobEntity[]> QueueImmediateTimeJobsAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        return _ClaimImmediateTimeJobsAsync(ids, JobStatus.Queued, cancellationToken);
    }

    private async Task<ClaimedTimeJobs> _ClaimCandidateTimeJobsAsync(
        JobsSession session,
        TimeJobEntity[] batch,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var filter = $"""
            {Dialect.InTuples([table.Id, table.UpdatedAt], "JobsRequested", _ClaimCandidateTypes)}
              AND {AcquirePredicateSql.Build(table, "@JobsOwner")}
              AND {AcquirePredicateSql.NotIncompatibleBackedOff(table.IncompatibleBackoffUntil)}
              AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables)}
              AND {_ClaimDuePredicate()}
              {_ClaimTimeJobGates()}
            """;
        var parts = await JobsClaimCluster
            .PlanAsync(
                session,
                ClusterConcurrency,
                RunFilter,
                table.Function,
                batch.Select(static x => x.Function),
                JobsClaimDefaults.MaxClaimBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);
        var roots = new Dictionary<Guid, ClaimedRoot>();

        foreach (var part in parts)
        {
            var candidates = batch.Where(x => part.Matches(x.Function)).ToArray();
            var claimed = 0;
            var offset = 0;

            // Slices keep the earliest candidates first and each tuple list no longer than what is left to claim.
            while (offset < candidates.Length && claimed < part.BatchSize)
            {
                var remaining = part.BatchSize - claimed;
                var slice = candidates.AsSpan(offset, Math.Min(remaining, candidates.Length - offset)).ToArray();
                offset += slice.Length;

                var chunk = await _ClaimTimeRootsAsync(
                        session,
                        filter + part.Filter,
                        table.PrimaryKey,
                        remaining,
                        owner,
                        command =>
                        {
                            foreach (
                                var parameter in Dialect.CreateTupleListParameters(
                                    "JobsRequested",
                                    _ClaimCandidateTypes,
                                    [.. slice.Select(static job => (IReadOnlyList<object>)[job.Id, job.UpdatedAt])]
                                )
                            )
                            {
                                command.DbCommand.Parameters.Add(parameter);
                            }

                            part.Bind?.Invoke(command);
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                claimed += chunk.Count;

                foreach (var root in chunk)
                {
                    roots[root.Id] = root;
                }
            }
        }

        return await _ClaimDescendantsAsync(session, roots, owner, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ClaimedTimeJobs> _ClaimOverdueTimeJobsAsync(
        JobsSession session,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        // Rows older than one second belong to this sweep; younger ones are the scheduler's.
        var filter = $"""
            {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
              AND {table.ScheduledAt} IS NOT NULL
              AND {table.ScheduledAt} <= {Dialect.ShiftBySeconds(SqlDialectTokens.Now, "-1")}
              AND {AcquirePredicateSql.Fallback(table, "@JobsOwner", reclaimOwn: true)}
              AND {AcquirePredicateSql.NotIncompatibleBackedOff(table.IncompatibleBackoffUntil)}
              AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables)}
              {_ClaimTimeJobGates()}
            """;
        var parts = await JobsClaimCluster
            .PlanAsync(
                session,
                ClusterConcurrency,
                RunFilter,
                table.Function,
                candidateFunctions: null,
                JobsClaimDefaults.MaxClaimBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);
        var roots = new Dictionary<Guid, ClaimedRoot>();

        foreach (var part in parts)
        {
            var claimed = await _ClaimTimeRootsAsync(
                    session,
                    filter + part.Filter,
                    table.ClaimableIndex,
                    part.BatchSize,
                    owner,
                    part.Bind,
                    cancellationToken
                )
                .ConfigureAwait(false);

            foreach (var root in claimed)
            {
                roots[root.Id] = root;
            }
        }

        return await _ClaimDescendantsAsync(session, roots, owner, cancellationToken).ConfigureAwait(false);
    }

    // Claims the first rows that pass the filter, skipping rows another claim holds.
    private async Task<List<ClaimedRoot>> _ClaimTimeRootsAsync(
        JobsSession session,
        string filter,
        string index,
        int batchSize,
        string owner,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var scope = JobsLeaseGrant.Scope(Tables.TimeJobLeases);
        var deadline = AcquirePredicateSql.ClampedUndoDeadline(
            Tables,
            Dialect.ShiftByDuration(SqlDialectTokens.Now, $"{scope.Prefix}Duration")
        );
        var set =
            $"{scope.Assignments(deadline)}, {table.UpdatedAt} = {SqlDialectTokens.Now}, "
            + $"{table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}, {table.Status} = {_Literal(JobStatus.Queued)}";
        string[] returning = [.. scope.Returning, table.UpdatedAt];
        string[] orderBy = [Tables.IsPostgreSql ? $"{table.ScheduledAt} NULLS FIRST" : table.ScheduledAt, table.Id];
        var sql = Tables.IsSqlServer
            ? $"""
                WITH candidate AS (
                    SELECT TOP (@JobsBatch) *
                    FROM {table.Sql} WITH (INDEX({index}), FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                    WHERE {filter}
                    ORDER BY {string.Join(", ", orderBy)}
                )
                UPDATE candidate
                SET {set}
                OUTPUT {string.Join(", ", returning.Select(static c => "inserted." + c))};
                """
            : Dialect.Render(new SqlClaimNext(table.Sql, [table.Id], filter, orderBy, set, returning, "JobsBatch"));

        await using var command = session.Command(sql);
        scope.Bind(command.DbCommand, LeaseDuration, owner);
        command
            .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
            .Int32("JobsBatch", batchSize)
            .Bind(_ClaimBindTimeGates)
            .Bind(bind);

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new ClaimedRoot(row.Guid(), row.Int64(), row.Instant(), row.Instant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Leases each claimed root's non-timed subtree in the same transaction, because a run fences every node it executes.
    private async Task<ClaimedTimeJobs> _ClaimDescendantsAsync(
        JobsSession session,
        Dictionary<Guid, ClaimedRoot> roots,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var granted = roots
            .Values.Select(static root => new JobsGrantedRow(
                root.Id,
                root.Generation,
                root.ExpiresAt,
                TakeoverCount: 0
            ))
            .ToArray();
        var claimedByRoot = await JobsSubtreeLeaseWalk
            .LeaseNonTimedDescendantsAsync(
                session,
                granted,
                owner,
                LeaseDuration,
                MaxChainDepth,
                sqliteStoreNow: _SqliteStoreNow(),
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        var generations = claimedByRoot.Values.SelectMany(static claimed => claimed).ToDictionary();

        return new ClaimedTimeJobs(roots, generations);
    }

    private async Task<EarliestTimeJobs> _ClaimPeekTimeJobsAsync(
        JobsSession session,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        // A due row of a limited function with no free slot cannot be claimed, so peeking it would keep the scheduler's
        // wake at now and spin it until the row ages into the fallback sweep.
        var saturated = await JobsClaimCluster
            .SaturatedAsync(session, ClusterConcurrency, cancellationToken)
            .ConfigureAwait(false);

        // Rows older than one second belong to the fallback sweep. The window starts at the earlier of that bound on the
        // database clock and on this node's clock, so neither a node that leads the store nor a stamp taken from a
        // lagging node's clock leaves a due row for the sweep.
        var storeBound = Dialect.ShiftBySeconds(SqlDialectTokens.Now, "-1");
        var window = $"CASE WHEN {storeBound} < @JobsNodeWindowStart THEN {storeBound} ELSE @JobsNodeWindowStart END";
        var nodeWindowStart = timeProvider.GetUtcNow().ToUniversalTime().AddSeconds(-1);
        var filter = $"""
            {table.ScheduledAt} IS NOT NULL
              AND {table.ScheduledAt} >= {window}
              AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
              AND {AcquirePredicateSql.NotLive(table)}
              AND {AcquirePredicateSql.NotIncompatibleBackedOff(table.IncompatibleBackoffUntil)}
              AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables)}
              {_ClaimTimeJobGates()}
              {_ClaimExclude(table.Function, "JobsSaturated", saturated)}
            """;
        var from = JobsSqlHints.PeekSource(Tables, Dialect, table.Sql);

        void _BindPeek(JobsCommand command)
        {
            command.Instant("JobsNodeWindowStart", nodeWindowStart).Bind(_ClaimBindTimeGates);

            if (saturated.Length != 0)
            {
                command.Texts("JobsSaturated", saturated, JobsColumnLengths.Name);
            }
        }

        for (var read = 1; ; read++)
        {
            // The store instant rides on the same statement, so the caller's sleep is measured against the clock that
            // arbitrates the scheduled time. SQLite runs in this process, so its clock is the host's.
            (DateTimeOffset ScheduledAt, DateTimeOffset StoreNow)? earliest;

            await using (
                var command = session.Command(
                    $"""
                    SELECT {table.ScheduledAt}{(Tables.IsSqlite ? "" : ", " + SqlDialectTokens.Now)}
                    FROM {from}
                    WHERE {filter}
                    ORDER BY {table.ScheduledAt}
                    {Dialect.Limit("JobsTake")}
                    """
                )
            )
            {
                _BindPeek(command);
                earliest = await command
                    .Int32("JobsTake", 1)
                    .ReadFirstAsync<(DateTimeOffset, DateTimeOffset)?>(
                        reader =>
                        {
                            var row = new JobsRowReader(reader);
                            var scheduledAt = row.Instant();

                            return (scheduledAt, Tables.IsSqlite ? timeProvider.GetUtcNow() : row.Instant());
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            if (earliest is not var (minScheduledAt, storeNow))
            {
                return EarliestTimeJobs.None;
            }

            // Every row of the earliest pending second, so jobs due together wake the scheduler once.
            var second = minScheduledAt.TruncateToSeconds();
            var bounded = DateTimeOffset.MaxValue - second >= TimeSpan.FromSeconds(1);
            List<TimeJobEntity> jobs;

            await using (
                var command = session.Command(
                    $"""
                    SELECT {table.ColumnList}
                    FROM {from}
                    WHERE {filter}
                      AND {table.ScheduledAt} >= @JobsSecond
                      {(bounded ? $"AND {table.ScheduledAt} < @JobsNextSecond" : "")}
                    ORDER BY {table.ScheduledAt}, {table.Id}
                    {Dialect.Limit("JobsTake")}
                    """
                )
            )
            {
                _BindPeek(command);
                command.Instant("JobsSecond", second).Int32("JobsTake", _ClaimCandidatePageSize);

                if (bounded)
                {
                    command.Instant("JobsNextSecond", second.AddSeconds(1));
                }

                jobs = await command.ReadAsync(JobsRows.TimeJob, cancellationToken).ConfigureAwait(false);
            }

            // The row the first read found can be gone from the second: another node claimed or locked it. No jobs would
            // tell the scheduler that nothing is waiting, so look again for the next one.
            if (jobs.Count != 0 || read == _ClaimMaxPeekReads)
            {
                await _ClaimAttachDescendantsAsync(session, jobs, cancellationToken).ConfigureAwait(false);

                return new EarliestTimeJobs { StoreNow = storeNow, Jobs = [.. jobs] };
            }
        }
    }

    private async Task<TimeJobEntity[]> _ClaimImmediateTimeJobsAsync(
        Guid[]? ids,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (ids is null || ids.Length == 0 || !ownerIdentity.TryGetStampOwner(out var owner))
        {
            return [];
        }

        var table = Tables.TimeJobs;

        // The caller judged these rows due on its own clock. The store's clock decides here, so a node that runs ahead
        // cannot start a scheduled job early through enqueue.
        var candidates = await _runner
            .ReadAsync(
                "jobs.find-immediate-time-jobs",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"""
                        SELECT {table.Id}, {table.UpdatedAt}
                        FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.PrimaryKey)}
                        WHERE {Dialect.InList(table.Id, "JobsIds", SqlColumnType.Guid)}
                          AND {_ClaimDuePredicate()}
                          AND {AcquirePredicateSql.Build(table, "@JobsOwner")}
                          AND {AcquirePredicateSql.NotIncompatibleBackedOff(table.IncompatibleBackoffUntil)}
                          AND {AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(Tables)}
                          {_ClaimExclude(table.Function, "JobsLimited", ClusterConcurrency.LimitedFunctions)}
                          {_ClaimTimeJobGates()}
                        """
                    );

                    return await command
                        .Ids("JobsIds", ids)
                        .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
                        .Bind(_ClaimBindTimeGates)
                        .Bind(_ClaimBindLimited)
                        .ReadAsync(_ReadClaimToken, ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var assignments = $"{table.Status} = {_Literal(status)}, {table.UpdatedAt} = {SqlDialectTokens.Now}";

        if (status == JobStatus.InProgress)
        {
            assignments += $", {table.AttemptStartedAt} = {SqlDialectTokens.Now}";
        }

        // A row can end or move into the future between the candidate read and this write without changing its version
        // token, so the grant repeats the status and due-time checks.
        var condition =
            $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}) AND {_ClaimDuePredicate()} "
            + $"AND {AcquirePredicateSql.NotIncompatibleBackedOff(table.IncompatibleBackoffUntil)} {_ClaimDeadlineGate()}";
        var granted = await _ClaimGrantByTokenAsync(
                "jobs.grant-immediate-time-jobs",
                table,
                table.UpdatedAt,
                candidates,
                condition,
                assignments,
                owner,
                bind: _ClaimBindDeadlineNow,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return [];
        }

        // The grant is durable, so from here on the caller's cancellation is ignored: it would strand every granted row
        // under this node's lease, while a caller that gets the rows can hand them back.
        var claimedByRoot = await _runner
            .StatementAsync(
                "jobs.lease-immediate-descendants",
                (session, ct) =>
                    JobsSubtreeLeaseWalk.LeaseNonTimedDescendantsAsync(
                        session,
                        granted,
                        owner,
                        LeaseDuration,
                        MaxChainDepth,
                        sqliteStoreNow: _SqliteStoreNow(),
                        cancellationToken: ct
                    ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var rootIds = granted.Select(static x => x.Id).ToArray();
        var hasDescendants = claimedByRoot.Values.Any(static claimed => claimed.Count > 1);
        var acquired = await _runner
            .ReadAsync(
                "jobs.load-immediate-time-jobs",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"SELECT {table.ColumnList} FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.PrimaryKey)} "
                            + $"WHERE {Dialect.InList(table.Id, "JobsIds", SqlColumnType.Guid)}"
                    );
                    var roots = await command
                        .Ids("JobsIds", rootIds)
                        .ReadAsync(JobsRows.TimeJob, ct)
                        .ConfigureAwait(false);

                    if (hasDescendants)
                    {
                        await _ClaimAttachDescendantsAsync(session, roots, ct).ConfigureAwait(false);
                    }

                    return roots.ToArray();
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
        var grantsById = granted.ToDictionary(static x => x.Id);

        // The loaded tree can hold nodes the lease walk stopped at; only the claimed set may run.
        foreach (var root in acquired)
        {
            if (claimedByRoot.TryGetValue(root.Id, out var claimed))
            {
                TimeJobSubtreeOperations.PruneToClaimedSet(root, [.. claimed.Keys]);
                JobsLeaseGrant.StampClaimedTree(root, claimed, grantsById[root.Id].ExpiresAt, owner);
            }
        }

        return acquired;
    }

    private async Task _ClaimAttachDescendantsAsync(
        JobsSession session,
        List<TimeJobEntity> roots,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var nodes = roots.ToDictionary(static x => x.Id);
        var frontier = roots
            .Where(static x => !JobContract.IsWorkflowWaitFunction(x.Function))
            .Select(static x => x.Id)
            .ToArray();

        for (var depth = 1; frontier.Length != 0 && depth < MaxChainDepth; depth++)
        {
            // Pinned to the parent index, so the load waits for no job outside these trees. It skips no locked row: a
            // descendant left out would be missing from the tree its root runs.
            await using var command = session.Command(
                $"""
                SELECT {table.ColumnList}
                FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.ParentIdIndex)}
                WHERE {Dialect.InList(table.ParentId, "JobsParentIds", SqlColumnType.Guid)}
                  AND {table.ScheduledAt} IS NULL
                  AND {table.Function} <> '{JobContract.WorkflowWaitFunction}'
                """
            );
            var children = await command
                .Ids("JobsParentIds", frontier)
                .ReadAsync(JobsRows.TimeJob, cancellationToken)
                .ConfigureAwait(false);
            var next = new List<Guid>(children.Count);

            foreach (var child in children)
            {
                if (child.ParentId is { } parentId && nodes.TryGetValue(parentId, out var parent))
                {
                    parent.Children.Add(child);
                    nodes[child.Id] = child;
                    next.Add(child.Id);
                }
            }

            frontier = [.. next];
        }
    }

    // A wait timeout needs an armed due time and gets no early slack, so a signal arriving right before due still wins.
    private string _ClaimDuePredicate()
    {
        var table = Tables.TimeJobs;
        var wait = JobContract.WorkflowWaitFunction;
        var slack = Dialect.ShiftBySeconds(
            SqlDialectTokens.Now,
            JobsDueSlack.Seconds.ToString(CultureInfo.InvariantCulture)
        );

        return $"(({table.Function} = '{wait}' AND {table.ScheduledAt} IS NOT NULL AND {table.ScheduledAt} <= {SqlDialectTokens.Now}) "
            + $"OR ({table.Function} <> '{wait}' AND ({table.ScheduledAt} IS NULL OR {table.ScheduledAt} <= {slack})))";
    }

    // What a time job must also pass to be claimed or peeked, as leading AND clauses.
    private string _ClaimTimeJobGates()
    {
        var table = Tables.TimeJobs;
        var runnable = RunFilter.IsFiltered
            ? $"AND ({table.Function} IN ('{JobContract.WorkflowCompletionFunction}', '{JobContract.WorkflowWaitFunction}') OR {_ClaimRunnableList(table.Function)})"
            : string.Empty;

        return string.Join(
            "\n",
            _ClaimDeadlineGate(),
            TimedChildGateSql.Build(Tables, JobsSqlHints.Seek(Tables, table.PrimaryKey)),
            JoinGroupGateSql.Build(Tables, JobsSqlHints.Seek(Tables, table.JoinIdIndex)),
            WorkflowCompletionGateSql.Build(Tables, JobsSqlHints.Seek(Tables, table.WorkflowIdIndex)),
            runnable
        );
    }

    // A workflow deadline is stamped on the store clock, which on SQLite is the registered time provider: its own
    // clock reads wall time, so a SQLite statement takes the instant as a parameter.
    private string _ClaimDeadlineGate()
    {
        return WorkflowDeadlineGateSql.Build(Tables, nowExpression: Tables.IsSqlite ? "@JobsDeadlineNow" : null);
    }

    private void _ClaimBindDeadlineNow(JobsCommand command)
    {
        if (_SqliteStoreNow() is { } now)
        {
            command.Instant("JobsDeadlineNow", now);
        }
    }

    // The parameters of a time-job statement whose filter carries _ClaimTimeJobGates.
    private void _ClaimBindTimeGates(JobsCommand command)
    {
        command.Bind(_ClaimBindRunnable).Bind(_ClaimBindDeadlineNow);
    }

    #endregion

    #region Cron occurrences

    public async IAsyncEnumerable<CronJobOccurrenceEntity> QueueCronJobOccurrencesAsync(
        (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner) || cronJobOccurrences.Items.Length == 0)
        {
            yield break;
        }

        var (claimed, lost) = await _runner
            .TransactionAsync(
                "jobs.claim-cron-occurrences",
                (session, ct) =>
                    _ClaimInstantOccurrencesAsync(session, cronJobOccurrences.Key, cronJobOccurrences.Items, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        _metrics.ClaimConflicts(ClaimStrategyTag, lost);

        foreach (var occurrence in claimed)
        {
            yield return occurrence;
        }
    }

    public async IAsyncEnumerable<CronJobOccurrenceEntity> QueueTimedOutCronJobOccurrencesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        var wonIds = await _runner
            .TransactionAsync(
                "jobs.claim-timed-out-cron-occurrences",
                (session, ct) => _ClaimOverdueOccurrencesAsync(session, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (wonIds.Count == 0)
        {
            yield break;
        }

        var claimed = await _runner
            .ReadAsync(
                "jobs.load-timed-out-cron-occurrences",
                (session, ct) => _ClaimLoadOccurrencesAsync(session, wonIds, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var occurrence in claimed)
        {
            yield return occurrence;
        }
    }

    public Task<CronJobOccurrenceEntity> GetEarliestAvailableCronOccurrenceAsync(
        Guid[] ids,
        CancellationToken cancellationToken = default
    )
    {
        // A node without an owner identity cannot claim, so it has nothing to peek for.
        if (!ownerIdentity.TryGetStampOwner(out _))
        {
            return Task.FromResult<CronJobOccurrenceEntity>(null!);
        }

        return _runner.ReadAsync(
            "jobs.peek-earliest-cron-occurrence",
            async (session, ct) =>
            {
                var table = Tables.CronJobOccurrences;
                var definitions = Tables.CronJobs;
                var saturated = await JobsClaimCluster
                    .SaturatedAsync(session, ClusterConcurrency, ct)
                    .ConfigureAwait(false);
                var storeBound = Dialect.ShiftBySeconds(SqlDialectTokens.Now, "-1");
                var nodeWindowStart = timeProvider.GetUtcNow().ToUniversalTime().AddSeconds(-1);
                var byDefinition =
                    ids.Length == 0
                        ? string.Empty
                        : $"AND {Dialect.InList(table.CronJobId, "JobsDefinitionIds", SqlColumnType.Guid)}";
                // The definition is joined in the same statement, so a delete cannot fall between the two reads.
                await using var command = session.Command(
                    $"""
                    SELECT {table.ColumnsOf("o")}, {definitions.ColumnsOf("d")}
                    FROM (
                        SELECT {table.ColumnList}
                        FROM {JobsSqlHints.PeekSource(Tables, Dialect, table.Sql)}
                        WHERE {table.ScheduledAt} >= CASE WHEN {storeBound} < @JobsNodeWindowStart THEN {storeBound} ELSE @JobsNodeWindowStart END
                          AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
                          AND {AcquirePredicateSql.NotLive(table)}
                          AND {table.CronJobId} IN (
                              SELECT {definitions.Id} FROM {definitions.Sql} WHERE {definitions.IsPaused} = {Tables.False})
                          {byDefinition}
                          {_ClaimRunnable(table.Function)}
                          {_ClaimExclude(table.Function, "JobsSaturated", saturated)}
                        ORDER BY {table.ScheduledAt}
                        {Dialect.Limit("JobsTake")}
                    ) AS o
                    INNER JOIN {definitions.Sql} AS d ON d.{definitions.Id} = o.{table.CronJobId}
                    """
                );
                command.Instant("JobsNodeWindowStart", nodeWindowStart).Int32("JobsTake", 1).Bind(_ClaimBindRunnable);

                if (ids.Length != 0)
                {
                    command.Ids("JobsDefinitionIds", ids);
                }

                if (saturated.Length != 0)
                {
                    command.Texts("JobsSaturated", saturated, JobsColumnLengths.Name);
                }

                var occurrence = await command
                    .ReadFirstAsync(JobsRows.CronJobOccurrenceWithDefinition, ct)
                    .ConfigureAwait(false);

                return occurrence!;
            },
            cancellationToken
        );
    }

    public Task<CronJobOccurrenceEntity[]> AcquireImmediateCronOccurrencesAsync(
        Guid[] occurrenceIds,
        CancellationToken cancellationToken = default
    )
    {
        return _ClaimImmediateOccurrencesAsync(occurrenceIds, JobStatus.InProgress, cancellationToken);
    }

    public Task<CronJobOccurrenceEntity[]> QueueImmediateCronOccurrencesAsync(
        Guid[] occurrenceIds,
        CancellationToken cancellationToken
    )
    {
        return _ClaimImmediateOccurrencesAsync(occurrenceIds, JobStatus.Queued, cancellationToken);
    }

    private async Task<(List<CronJobOccurrenceEntity> Claimed, int Lost)> _ClaimInstantOccurrencesAsync(
        JobsSession session,
        DateTimeOffset scheduledAt,
        JobManagerDispatchContext[] items,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        string[] limitedFunctions =
        [
            .. items
                .Select(static x => x.FunctionName)
                .Where(ClusterConcurrency.IsLimited)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];
        var freeSlots = await JobsClaimCluster
            .ReserveAsync(session, ClusterConcurrency, limitedFunctions, cancellationToken)
            .ConfigureAwait(false);
        var active = new HashSet<JobManagerDispatchContext>();

        // Definitions are locked in id order, so two nodes claiming the same instant never deadlock on them.
        foreach (var item in items.OrderBy(static x => x.Id))
        {
            if (await _ClaimLockDefinitionAsync(session, item, cancellationToken).ConfigureAwait(false))
            {
                active.Add(item);
            }
        }

        Guid[] newIds = [.. active.Where(static x => x.NextCronOccurrence is null).Select(static x => x.Id)];
        var definitions = await _ClaimReadDefinitionsAsync(session, newIds, cancellationToken).ConfigureAwait(false);
        var claimedIds = new List<Guid>();
        var lost = 0;

        foreach (var item in items.Where(active.Contains))
        {
            var limited = freeSlots.TryGetValue(item.FunctionName, out var slots);
            var lease = !limited || slots > 0;
            Guid? occurrenceId = null;

            if (item.NextCronOccurrence is null)
            {
                // With no free slot the occurrence is still recorded, unleased, for a later claim.
                var occurrence = new CronJobOccurrenceEntity
                {
                    Id = guidGenerator.Create(),
                    Status = lease ? JobStatus.Queued : JobStatus.Idle,
                    ScheduledAt = scheduledAt,
                    CronJobId = item.Id,
                    OnNodeDeath = item.OnNodeDeath,
                    Disposition = CronOccurrenceDisposition.Accounted,
                };
                occurrence.SnapshotContract(definitions[item.Id]);

                if (
                    await JobsCronOccurrenceInsert
                        .TryInsertAsync(
                            session,
                            occurrence,
                            rejectAccountedInstant: true,
                            stampDatabaseTimes: true,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    occurrenceId = occurrence.Id;
                }
            }
            else if (lease)
            {
                occurrenceId = await _ClaimQueueOccurrenceAsync(session, item, scheduledAt, owner, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (lease && occurrenceId is null)
            {
                lost++;
            }

            if (lease && occurrenceId is { } id)
            {
                claimedIds.Add(id);

                if (limited)
                {
                    freeSlots[item.FunctionName] = slots - 1;
                }
            }
        }

        if (claimedIds.Count == 0)
        {
            return ([], lost);
        }

        await JobsLeaseGrant
            .GrantAsync(
                session,
                table,
                claimedIds,
                $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})",
                deadline: null,
                LeaseDuration,
                owner,
                reclaimOwn: true,
                supersededBefore: null,
                $"{table.UpdatedAt} = {SqlDialectTokens.Now}",
                bind: null,
                cancellationToken
            )
            .ConfigureAwait(false);
        var loaded = await _ClaimLoadOccurrencesAsync(session, claimedIds, owner, cancellationToken)
            .ConfigureAwait(false);
        var byId = loaded.ToDictionary(static x => x.Id);

        return ([.. claimedIds.Select(id => byId[id])], lost);
    }

    // A claim fences against a concurrent pause or schedule change by holding the definition's row.
    private async Task<bool> _ClaimLockDefinitionAsync(
        JobsSession session,
        JobManagerDispatchContext item,
        CancellationToken cancellationToken
    )
    {
        var definitions = Tables.CronJobs;
        var hint = Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
        var rowLock = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"""
            SELECT 1
            FROM {definitions.Sql} {hint}
            WHERE {definitions.Id} = @id
              AND {definitions.IsPaused} = {Tables.False}
              AND {definitions.ScheduleRevision} = @revision
              {_ClaimRunnable(definitions.Function)}
            {rowLock}
            """
        );

        return await command
            .Guid("id", item.Id)
            .Int64("revision", item.ScheduleRevision)
            .Bind(_ClaimBindRunnable)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    // Takes an occurrence the scheduler already knows about, when no live attempt holds it.
    private async Task<Guid?> _ClaimQueueOccurrenceAsync(
        JobsSession session,
        JobManagerDispatchContext item,
        DateTimeOffset scheduledAt,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var set =
            $"{table.UpdatedAt} = {SqlDialectTokens.Now}, {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}, "
            + $"{table.Status} = {_Literal(JobStatus.Queued)}, {table.OnNodeDeath} = @onNodeDeath";
        var filter =
            $"{table.Id} = @id AND {table.ScheduledAt} = @scheduledAt AND {AcquirePredicateSql.Build(table, "@JobsOwner")}";

        await using var command = session.Command(
            Dialect.Render(new SqlClaimNext(table.Sql, [table.Id], filter, [table.Id], set, [table.Id]))
        );
        var claimed = await command
            .Guid("id", item.NextCronOccurrence!.Id)
            .Instant("scheduledAt", scheduledAt)
            .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
            .Enum("onNodeDeath", item.OnNodeDeath)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        return claimed.Count == 0 ? null : claimed[0];
    }

    private async Task<List<Guid>> _ClaimOverdueOccurrencesAsync(
        JobsSession session,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var definitions = Tables.CronJobs;
        var scope = JobsLeaseGrant.Scope(Tables.CronOccurrenceLeases);
        var filter = $"""
            {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
              AND {table.ScheduledAt} <= {Dialect.ShiftBySeconds(SqlDialectTokens.Now, "-1")}
              AND {AcquirePredicateSql.Fallback(table, "@JobsOwner", reclaimOwn: false)}
              AND {table.CronJobId} IN (
                  SELECT {definitions.Id}
                  FROM {Dialect.ReadWithoutWaiting(definitions.Sql)}
                  WHERE {definitions.IsPaused} = {Tables.False})
              {_ClaimRunnable(table.Function)}
            """;
        var set =
            $"{scope.Assignments()}, {table.UpdatedAt} = {SqlDialectTokens.Now}, "
            + $"{table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}, {table.Status} = {_Literal(JobStatus.Queued)}";
        var parts = await JobsClaimCluster
            .PlanAsync(
                session,
                ClusterConcurrency,
                RunFilter,
                table.Function,
                candidateFunctions: null,
                JobsClaimDefaults.MaxClaimBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);
        var wonIds = new List<Guid>();

        foreach (var part in parts)
        {
            await using var command = session.Command(
                Dialect.Render(
                    new SqlClaimNext(
                        table.Sql,
                        [table.Id],
                        filter + part.Filter,
                        [table.ScheduledAt, table.Id],
                        set,
                        [table.Id],
                        "JobsBatch"
                    )
                )
            );
            scope.Bind(command.DbCommand, LeaseDuration, owner);
            command
                .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
                .Int32("JobsBatch", part.BatchSize)
                .Bind(_ClaimBindRunnable)
                .Bind(part.Bind);

            wonIds.AddRange(
                await command.ReadAsync(static reader => reader.GetGuid(0), cancellationToken).ConfigureAwait(false)
            );
        }

        return wonIds;
    }

    private async Task<CronJobOccurrenceEntity[]> _ClaimImmediateOccurrencesAsync(
        Guid[]? occurrenceIds,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (occurrenceIds is null || occurrenceIds.Length == 0 || !ownerIdentity.TryGetStampOwner(out var owner))
        {
            return [];
        }

        var table = Tables.CronJobOccurrences;
        var candidates = await _runner
            .ReadAsync(
                "jobs.find-immediate-cron-occurrences",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"""
                        SELECT {table.Id}, {table.UpdatedAt}
                        FROM {table.Sql} {JobsSqlHints.Seek(Tables, table.PrimaryKey)}
                        WHERE {Dialect.InList(table.Id, "JobsIds", SqlColumnType.Guid)}
                          AND {AcquirePredicateSql.Build(table, "@JobsOwner")}
                          {_ClaimRunnable(table.Function)}
                          {_ClaimExclude(table.Function, "JobsLimited", ClusterConcurrency.LimitedFunctions)}
                        """
                    );

                    return await command
                        .Ids("JobsIds", occurrenceIds)
                        .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
                        .Bind(_ClaimBindRunnable)
                        .Bind(_ClaimBindLimited)
                        .ReadAsync(_ReadClaimToken, ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        var granted = await _ClaimGrantByTokenAsync(
                "jobs.grant-immediate-cron-occurrences",
                table,
                table.UpdatedAt,
                candidates,
                // A row can finish between the candidate read and this write without changing its version token.
                condition: $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})",
                $"{table.Status} = {_Literal(status)}, {table.UpdatedAt} = {SqlDialectTokens.Now}",
                owner,
                bind: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return [];
        }

        var grantedIds = granted.Select(static x => x.Id).ToList();

        // The grant is durable, so the caller's cancellation is ignored: a caller that gets the rows can hand them back.
        var acquired = await _runner
            .ReadAsync(
                "jobs.load-immediate-cron-occurrences",
                async (session, ct) =>
                    (await _ClaimLoadOccurrencesAsync(session, grantedIds, owner, ct).ConfigureAwait(false)).ToArray(),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        // Another claim by this node can take a newer generation before the load. Each caller keeps the lease it was
        // granted, so its run is fenced off by that newer claim instead of sharing it.
        var grantsById = granted.ToDictionary(static x => x.Id);

        foreach (var occurrence in acquired)
        {
            var grant = grantsById[occurrence.Id];
            occurrence.Lease = occurrence.Lease with
            {
                Generation = grant.Generation,
                State = RowLeaseState.Active,
                ExpiresAt = grant.ExpiresAt,
                Holder = owner,
                TakeoverCount = grant.TakeoverCount,
            };
        }

        return acquired;
    }

    // Each occurrence with its definition, restricted to rows this node's lease holds. One statement reads both, so a
    // definition deleted meanwhile drops its occurrences and leaves the other leases' rows in the result.
    private async Task<List<CronJobOccurrenceEntity>> _ClaimLoadOccurrencesAsync(
        JobsSession session,
        List<Guid> ids,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var definitions = Tables.CronJobs;
        await using var command = session.Command(
            $"""
            SELECT {table.ColumnsOf("o")}, {definitions.ColumnsOf("d")}
            FROM {table.Sql} AS o {JobsSqlHints.Seek(Tables, table.PrimaryKey)}
            INNER JOIN {definitions.Sql} AS d {JobsSqlHints.Seek(Tables, definitions.PrimaryKey)}
                ON d.{definitions.Id} = o.{table.CronJobId}
            WHERE {Dialect.InList(
                "o." + table.Id,
                "JobsIds",
                SqlColumnType.Guid
            )} AND o.{table.LeaseHolder} = @JobsOwner
            ORDER BY o.{table.ScheduledAt}, o.{table.Id}
            """
        );

        return await command
            .Ids("JobsIds", ids)
            .Text("JobsOwner", owner, JobsColumnLengths.OwnerId)
            .ReadAsync(JobsRows.CronJobOccurrenceWithDefinition, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Dictionary<Guid, CronJobEntity>> _ClaimReadDefinitionsAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var definitions = Tables.CronJobs;
        await using var command = session.Command(
            $"SELECT {definitions.ColumnList} FROM {definitions.Sql} {JobsSqlHints.Seek(Tables, definitions.PrimaryKey)} "
                + $"WHERE {Dialect.InList(definitions.Id, "JobsDefinitionIds", SqlColumnType.Guid)}"
        );
        var rows = await command
            .Ids("JobsDefinitionIds", ids)
            .ReadAsync(JobsRows.CronJob, cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(static x => x.Id);
    }

    #endregion

    #region Shared

    /// <summary>
    /// Grants each candidate that still carries the version it was found at, a bounded number of rows to a statement.
    /// </summary>
    /// <remarks>
    /// Each statement commits on its own, so a claim that ends partway still returns what it was granted: a row left out
    /// stays leased to this node, undispatched, until its lease ends. Cancellation is honored only between statements,
    /// because cancelling one in flight can lose the reply to a grant that already committed.
    /// </remarks>
    private async Task<List<JobsGrantedRow>> _ClaimGrantByTokenAsync(
        string operation,
        IJobsLeasedTable table,
        string versionColumn,
        List<(Guid Id, DateTimeOffset Version)> candidates,
        string? condition,
        string assignments,
        string owner,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        var granted = new List<JobsGrantedRow>(candidates.Count);

        foreach (var chunk in candidates.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            if (granted.Count == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var tokens = string.Join(
                " OR ",
                Enumerable
                    .Range(0, chunk.Length)
                    .Select(i =>
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"({table.Id} = @JobsTokenId{i} AND {versionColumn} = @JobsTokenAt{i})"
                        )
                    )
            );
            var where = condition is null ? $"({tokens})" : $"({tokens}) AND {condition}";

            try
            {
                granted.AddRange(
                    await _runner
                        .StatementAsync(
                            operation,
                            (session, ct) =>
                                JobsLeaseGrant.GrantAsync(
                                    session,
                                    table,
                                    [.. chunk.Select(static x => x.Id)],
                                    where,
                                    deadline: null,
                                    LeaseDuration,
                                    owner,
                                    // A node re-picking a row it claimed but has not started takes a new generation,
                                    // which fences off the earlier dispatch.
                                    reclaimOwn: true,
                                    supersededBefore: null,
                                    assignments,
                                    command =>
                                    {
                                        bind?.Invoke(command);

                                        for (var i = 0; i < chunk.Length; i++)
                                        {
                                            command
                                                .Guid(
                                                    string.Create(CultureInfo.InvariantCulture, $"JobsTokenId{i}"),
                                                    chunk[i].Id
                                                )
                                                .Instant(
                                                    string.Create(CultureInfo.InvariantCulture, $"JobsTokenAt{i}"),
                                                    chunk[i].Version
                                                );
                                        }
                                    },
                                    ct
                                ),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false)
                );
            }
            catch (Exception exception) when (granted.Count > 0)
            {
                logger.LogImmediateClaimStopped(exception, granted.Count, candidates.Count);

                break;
            }
        }

        return granted;
    }

    private static (Guid Id, DateTimeOffset Version) _ReadClaimToken(System.Data.Common.DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return (row.Guid(), row.Instant());
    }

    // SQL Server orders uniqueidentifier values its own way, and the candidates are sliced in the engine's order.
    private int _CompareClaimCandidates(TimeJobEntity left, TimeJobEntity right)
    {
        var byTime = Nullable.Compare(left.ScheduledAt, right.ScheduledAt);

        if (byTime != 0)
        {
            return byTime;
        }

        return Tables.IsSqlServer ? new SqlGuid(left.Id).CompareTo(new SqlGuid(right.Id)) : left.Id.CompareTo(right.Id);
    }

    private string _ClaimRunnableList(string functionColumn)
    {
        return Dialect.InList(
            functionColumn,
            "JobsRunnable",
            SqlColumnType.LookupText(JobsColumnLengths.Name, RunFilter.RunnableFunctions!)
        );
    }

    private string _ClaimRunnable(string functionColumn)
    {
        return RunFilter.IsFiltered ? $"AND {_ClaimRunnableList(functionColumn)}" : string.Empty;
    }

    private void _ClaimBindRunnable(JobsCommand command)
    {
        if (RunFilter.RunnableFunctions is { } runnable)
        {
            command.Texts("JobsRunnable", runnable, JobsColumnLengths.Name);
        }
    }

    private string _ClaimExclude(string functionColumn, string parameter, string[] functions)
    {
        return functions.Length == 0
            ? string.Empty
            : $"AND NOT ({Dialect.InList(functionColumn, parameter, SqlColumnType.LookupText(JobsColumnLengths.Name, functions))})";
    }

    private void _ClaimBindLimited(JobsCommand command)
    {
        if (ClusterConcurrency.HasLimits)
        {
            command.Texts("JobsLimited", ClusterConcurrency.LimitedFunctions, JobsColumnLengths.Name);
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ClaimedRoot(
        Guid Id,
        long Generation,
        DateTimeOffset ExpiresAt,
        DateTimeOffset UpdatedAt
    );

    private sealed record ClaimedTimeJobs(Dictionary<Guid, ClaimedRoot> Roots, Dictionary<Guid, long> Generations);

    #endregion
}

internal static partial class RelationalJobPersistenceProviderClaimsLog
{
    [LoggerMessage(
        EventId = 3005,
        EventName = "ImmediateClaimStopped",
        Level = LogLevel.Warning,
        Message = "An immediate claim stopped after {GrantedCount} of {CandidateCount} rows; the claimed rows are "
            + "returned and the rest stay claimable."
    )]
    internal static partial void LogImmediateClaimStopped(
        this ILogger logger,
        Exception exception,
        int grantedCount,
        int candidateCount
    );
}
