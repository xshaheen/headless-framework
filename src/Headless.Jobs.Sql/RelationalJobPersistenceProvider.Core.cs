// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Time jobs: reads, ordinary writes, and the writes of the attempt that holds a row's lease.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<TimeJobEntity?> GetTimeJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.get-time-job",
            async (session, ct) =>
            {
                var table = Tables.TimeJobs;
                TimeJobEntity? job;

                await using (
                    var command = session.Command(
                        $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.Id} = @id AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
                    )
                )
                {
                    job = await command.Guid("id", id).ReadFirstAsync(JobsRows.TimeJob, ct).ConfigureAwait(false);
                }

                if (job is null)
                {
                    return null;
                }

                await using var children = session.Command(
                    $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.ParentId} = @id"
                );

                foreach (
                    var child in await children.Guid("id", id).ReadAsync(JobsRows.TimeJob, ct).ConfigureAwait(false)
                )
                {
                    child.Parent = job;
                    job.Children.Add(child);
                }

                return job;
            },
            cancellationToken
        );
    }

    public async Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default)
    {
        var branches = await _runner
            .ReadAsync(
                "jobs.get-join-branches",
                async (session, ct) =>
                {
                    var table = Tables.TimeJobs;
                    await using var command = session.Command(
                        $"SELECT {table.Id}, {table.Function}, {table.Status} FROM {table.Sql} WHERE {table.JoinId} = @joinId"
                    );

                    return await command
                        .Guid("joinId", joinId)
                        .ReadAsync(
                            static reader =>
                            {
                                var row = new JobsRowReader(reader);

                                return new JobJoinBranch(row.Guid(), row.String(), row.Enum<JobStatus>());
                            },
                            ct
                        )
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // Ordered here rather than by the engine, because each engine orders GUIDs its own way.
        return [.. branches.OrderBy(static branch => branch.Id)];
    }

    public async Task<int> AddTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        var result = await _AddTimeJobsAsync(jobs, seeder: null, cancellationToken).ConfigureAwait(false);

        return result.AffectedRows;
    }

    public Task<TimeJobDueTimeSeedResult> AddTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(seeder);

        return _AddTimeJobsAsync(jobs, seeder, cancellationToken);
    }

    private Task<TimeJobDueTimeSeedResult> _AddTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        var (rows, hasParentReferences) = _PrepareOrdinaryInsert(jobs);
        var restoreDueTimes = _CaptureDueTimes(rows);

        Task<TimeJobDueTimeSeedResult> insert(JobsSession session, CancellationToken ct)
        {
            restoreDueTimes();

            return _InsertOrdinaryTimeJobsAsync(session, jobs, rows, hasParentReferences, seeder, ct);
        }

        // The parent guard and the insert must see the same rows, and a batch of several statements must be atomic.
        return hasParentReferences || rows.Count > JobsRowInserts.MaxRowsPerStatement
            ? _runner.TransactionAsync("jobs.add-time-jobs", insert, cancellationToken)
            : _runner.StatementAsync("jobs.add-time-jobs", insert, cancellationToken);
    }

    // Shared by the autonomous and the enlisted insert, so both refuse the same graphs.
    private (List<TimeJobEntity> Rows, bool HasParentReferences) _PrepareOrdinaryInsert(TimeJobEntity[] jobs)
    {
        Argument.IsNotNull(jobs);

        foreach (var job in jobs)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(job);
            _RejectCallerWorkflowMetadata(job);
        }

        var hasParentReferences = jobs.Any(static job =>
            job.ParentId is not null || job.Parent is not null || job.Children is { Count: > 0 }
        );

        return (_FlattenGraph(jobs), hasParentReferences);
    }

    // A replayed attempt must hand the seeder what the caller passed, not what the failed attempt seeded.
    private static Action _CaptureDueTimes(List<TimeJobEntity> rows)
    {
        var authored = rows.Select(static row => row.ScheduledAt).ToArray();

        return () =>
        {
            for (var index = 0; index < authored.Length; index++)
            {
                rows[index].ScheduledAt = authored[index];
            }
        };
    }

    private async Task<TimeJobDueTimeSeedResult> _InsertOrdinaryTimeJobsAsync(
        JobsSession session,
        TimeJobEntity[] roots,
        List<TimeJobEntity> rows,
        bool hasParentReferences,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        DateTimeOffset? storeNow = null;

        // Read inside the retried operation, so a retry re-anchors the due times at the attempt that writes them.
        if (seeder is not null)
        {
            var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
            TimeJobDueTimeSeeding.Apply(roots, seeder, now);
            storeNow = now;
        }

        if (hasParentReferences)
        {
            await _GuardParentReferencesAsync(session, rows, added: rows, cancellationToken).ConfigureAwait(false);
        }

        await session.InsertTimeJobsAsync(rows, cancellationToken).ConfigureAwait(false);

        return new TimeJobDueTimeSeedResult { StoreNow = storeNow, AffectedRows = rows.Count };
    }

    private static void _RejectCallerWorkflowMetadata(TimeJobEntity job)
    {
        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(job);

        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                throw _ReusedChainInstance();
            }

            if (JobContract.IsWorkflowCompletionFunction(current.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            if (current.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(current))
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            foreach (var child in current.Children)
            {
                pending.Push(child);
            }
        }
    }

    // The flattening walk would write a cycle as rows that are each other's parent, which no claim can ever release.
    private static JobValidationException _ReusedChainInstance() =>
        new("A time-job chain cannot contain cycles or reuse one child instance.");

    // Every row of the graphs, each parent before its children, with missing keys assigned and parent links filled the
    // way the navigation properties describe them.
    private List<TimeJobEntity> _FlattenGraph(TimeJobEntity[] roots)
    {
        var rows = new List<TimeJobEntity>(roots.Length);
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<TimeJobEntity>(roots);

        while (pending.TryDequeue(out var job))
        {
            if (!visited.Add(job))
            {
                continue;
            }

            if (job.Id == Guid.Empty)
            {
                job.Id = guidGenerator.Create();
            }

            rows.Add(job);

            foreach (var child in job.Children)
            {
                child.ParentId = job.Id;
                pending.Enqueue(child);
            }
        }

        var byId = new Dictionary<Guid, TimeJobEntity>(rows.Count);

        foreach (var row in rows)
        {
            if (row.Parent is { } parent)
            {
                row.ParentId = parent.Id;
            }

            byId.TryAdd(row.Id, row);
        }

        // A batch larger than one statement needs every parent stored before the statement that references it.
        return [.. rows.OrderBy(depth)];

        int depth(TimeJobEntity row)
        {
            var levels = 0;

            while (row.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent) && levels < rows.Count)
            {
                row = parent;
                levels++;
            }

            return levels;
        }
    }

    private async Task _GuardParentReferencesAsync(
        JobsSession session,
        List<TimeJobEntity> written,
        List<TimeJobEntity> added,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var parentIds = written.Where(static row => row.ParentId.HasValue).Select(static row => row.ParentId!.Value);
        var parents = parentIds.Distinct().ToArray();
        await JobsKeyLock
            .AcquireRunsAsync(session, written.Select(static row => row.Id).Concat(parents), cancellationToken)
            .ConfigureAwait(false);

        if (parents.Length == 0)
        {
            return;
        }

        // A fan-out group is written whole at enqueue: nothing hangs under a stored branch or join, and a group row
        // written now must have its fan-out node in the same write, not stored, or no join would wait for it.
        var groupParents = added
            .Where(static row => row.ParentId.HasValue && (row.JoinId.HasValue || row.JoinPolicy.HasValue))
            .Select(static row => row.ParentId!.Value)
            .ToHashSet();

        await using var command = session.Command(
            $"""
            SELECT {table.Id}, {table.BusinessKey}, {table.WorkflowId}, {table.JoinId}, {table.JoinPolicy}
            FROM {table.Sql}
            WHERE {Dialect.InList(table.Id, "parentIds", SqlColumnType.Guid)}
            """
        );
        var stored = await command
            .Ids("parentIds", parents)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (
                        Id: row.Guid(),
                        BusinessKey: row.NullableString(),
                        WorkflowId: row.NullableGuid(),
                        JoinId: row.NullableGuid(),
                        JoinPolicy: row.NullableEnum<JoinPolicy>()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (stored.Exists(static parent => parent.BusinessKey is not null))
        {
            throw new InvalidOperationException(
                "An ordinary job cannot attach to a retained keyed parent. Keyed JobWorkflow scheduling is unsupported."
            );
        }

        if (stored.Exists(static parent => parent.WorkflowId is not null))
        {
            throw TimeJobEditGuard.WorkflowAttachRefused();
        }

        if (
            stored.Exists(parent =>
                parent.JoinId is not null || parent.JoinPolicy is not null || groupParents.Contains(parent.Id)
            )
        )
        {
            throw TimeJobEditGuard.FanOutAttachRefused();
        }
    }

    public async Task<int> UpdateTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(jobs);

        if (jobs.Length == 0)
        {
            return 0;
        }

        // Noted before the graph walk assigns keys: a row that arrives without one is new and is inserted.
        var unkeyed = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        foreach (var root in jobs)
        {
            var pending = new Stack<TimeJobEntity>();
            var seen = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
            pending.Push(root);

            while (pending.TryPop(out var current))
            {
                if (!seen.Add(current))
                {
                    throw _ReusedChainInstance();
                }

                if (current.Id == Guid.Empty)
                {
                    unkeyed.Add(current);
                }

                foreach (var child in current.Children)
                {
                    pending.Push(child);
                }
            }
        }

        var rows = _FlattenGraph(jobs);

        foreach (var candidate in rows)
        {
            JobIntentFingerprint.RejectOrdinaryMetadata(candidate);

            if (JobContract.IsWorkflowCompletionFunction(candidate.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            var isNew = unkeyed.Contains(candidate);

            if (isNew && candidate.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (
                isNew
                    ? TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(candidate)
                    : TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(candidate)
            )
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }
        }

        var added = rows.Where(unkeyed.Contains).ToList();
        var modified = rows.Where(row => !unkeyed.Contains(row)).ToList();
        var editedIds = jobs.Select(static job => job.Id).Distinct().ToArray();

        var stamps = await _runner
            .TransactionAsync(
                "jobs.update-time-jobs",
                async (session, ct) =>
                {
                    await _GuardParentReferencesAsync(session, rows, added, ct).ConfigureAwait(false);

                    var stored = await _ReadTimeJobsByIdAsync(session, [.. rows.Select(static row => row.Id)], ct)
                        .ConfigureAwait(false);
                    _RejectImmutableRows(stored, rows);

                    var released = await _ReleaseEditedTimeJobsAsync(session, editedIds, modified, stored, ct)
                        .ConfigureAwait(false);

                    // Replaced work must not resume from the old work's checkpoints.
                    var workReplacedIds = modified
                        .Where(candidate =>
                            stored.TryGetValue(candidate.Id, out var row)
                            && (
                                !string.Equals(row.Function, candidate.Function, StringComparison.Ordinal)
                                || !string.Equals(
                                    row.ContractVersion,
                                    candidate.ContractVersion,
                                    StringComparison.Ordinal
                                )
                                || !row.Request.AsSpan().SequenceEqual(candidate.Request)
                            )
                        )
                        .Select(static candidate => candidate.Id)
                        .ToArray();

                    await session.InsertTimeJobsAsync(added, ct).ConfigureAwait(false);

                    foreach (var candidate in modified)
                    {
                        await _SaveEditedTimeJobAsync(session, candidate, ct).ConfigureAwait(false);
                    }

                    await _DeleteOwnerCheckpointsAsync(session, JobValueOwnerKind.TimeJob, workReplacedIds, ct)
                        .ConfigureAwait(false);

                    return released;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // Applied only after the commit, so a replayed attempt starts from the values the caller passed.
        foreach (var candidate in modified)
        {
            if (!stamps.TryGetValue(candidate.Id, out var updatedAt))
            {
                continue;
            }

            if (editedIds.Contains(candidate.Id))
            {
                candidate.Status = JobStatus.Idle;
            }

            candidate.Lease = _Revoked(candidate.Lease);
            candidate.UpdatedAt = updatedAt;
        }

        return rows.Count;
    }

    /// <summary>
    /// The statement an ordinary edit writes a row with. Ownership, lineage, the scheduling trace context, fan-out and
    /// workflow membership are fixed at enqueue, and the run state belongs to the scheduler, so none of them is assigned.
    /// </summary>
    internal static string UpdateTimeJobSql(JobsRelationalTables tables)
    {
        var table = tables.TimeJobs;
        string[] columns =
        [
            table.Function,
            table.ContractVersion,
            table.Description,
            table.InitIdentifier,
            table.Request,
            table.ScheduledAt,
            table.AuthoredScheduledAt,
            table.OnNodeDeath,
            table.Retries,
            table.RetryDelays,
            table.ParentId,
            table.RunCondition,
            table.SignalName,
            table.SignalVersion,
            table.SignalOccurrence,
            table.WaitTimeoutTicks,
            table.HasDirectWaitChild,
            table.HasStaticCompensation,
            table.CompensationForStepId,
            table.CompensationOrdinal,
            table.CompensationRound,
            table.CompensationAttemptTimeoutTicks,
            table.RequestedScheduledAt,
            table.SchedulePolicyName,
        ];
        var assignments = string.Join(
            ", ",
            columns.Select(
                static (column, index) => string.Create(CultureInfo.InvariantCulture, $"{column} = @edit{index}")
            )
        );

        return $"UPDATE {table.Sql} SET {assignments}, {table.ChangedAt} = {tables.Dialect.NextChangeMarker(table.ChangedAt)} WHERE {table.Id} = @id";
    }

    private async Task _SaveEditedTimeJobAsync(
        JobsSession session,
        TimeJobEntity job,
        CancellationToken cancellationToken
    )
    {
        // The parameter numbers follow the column order of UpdateTimeJobSql.
        await using var command = session.Command(UpdateTimeJobSql(Tables));
        await command
            .Guid("id", job.Id)
            .Text("edit0", JobContract.ValidateName(job.Function))
            .Text("edit1", JobContract.ValidateVersion(job.ContractVersion))
            .Text("edit2", job.Description)
            .Text("edit3", job.InitIdentifier)
            .Binary("edit4", job.Request)
            .Instant("edit5", job.ScheduledAt)
            .Instant("edit6", job.AuthoredScheduledAt)
            .Enum<NodeDeathPolicy>("edit7", job.OnNodeDeath)
            .Int32("edit8", job.Retries)
            .Delays("edit9", job.RetryDelays)
            .Guid("edit10", job.ParentId)
            .Enum("edit11", job.RunCondition)
            .Text("edit12", job.SignalName)
            .Text("edit13", job.SignalVersion)
            .Text("edit14", job.SignalOccurrence)
            .Int64("edit15", job.WaitTimeoutTicks)
            .Bool("edit16", job.HasDirectWaitChild)
            .Bool("edit17", job.HasStaticCompensation)
            .Guid("edit18", job.CompensationForStepId)
            .Int32("edit19", job.CompensationOrdinal)
            .Int32("edit20", job.CompensationRound)
            .Int64("edit21", job.CompensationAttemptTimeoutTicks)
            .Instant("edit22", job.RequestedScheduledAt)
            .Text("edit23", job.SchedulePolicyName)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Dictionary<Guid, TimeJobEntity>> _ReadTimeJobsByIdAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
        );
        var rows = await command.Ids("ids", ids).ReadAsync(JobsRows.TimeJob, cancellationToken).ConfigureAwait(false);

        return rows.ToDictionary(static row => row.Id);
    }

    private static void _RejectImmutableRows(Dictionary<Guid, TimeJobEntity> stored, List<TimeJobEntity> candidates)
    {
        if (stored.Values.Any(static row => JobContract.IsWorkflowCompletionFunction(row.Function)))
        {
            throw TimeJobEditGuard.WorkflowCompletionRowRefused();
        }

        if (stored.Values.Any(static row => row.WorkflowId is not null))
        {
            throw TimeJobEditGuard.WorkflowMemberEditRefused();
        }

        if (stored.Values.Any(static row => row.BusinessKey is not null))
        {
            throw new InvalidOperationException(
                "Ordinary updates, resets, and retries cannot mutate retained keyed jobs. Use generation-fenced keyed control."
            );
        }

        // A stored branch or join keeps its parent and run condition and stays timed: the join's claim finds its group
        // by those columns, and an untimed row would run in-tree with its parent instead of waiting for the group.
        foreach (var candidate in candidates)
        {
            if (stored.TryGetValue(candidate.Id, out var row) && TimeJobEditGuard.ChangesFanOutShape(row, candidate))
            {
                throw TimeJobEditGuard.FanOutShapeRefused();
            }
        }
    }

    // Lets an edit through only on rows no node has started, and releases any claim on them in the same transaction.
    // Each statement fences its own predicate, so a count short of the rows asked for means a row is running, finished,
    // or owned by other work; throwing rolls the whole edit back. Returns each released row's new UpdatedAt, which is
    // the exact-match token a claim compares and so comes from the statement clock.
    private async Task<Dictionary<Guid, DateTimeOffset>> _ReleaseEditedTimeJobsAsync(
        JobsSession session,
        Guid[] editedIds,
        List<TimeJobEntity> modified,
        Dictionary<Guid, TimeJobEntity> stored,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var storeNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var released = await _ReleaseEditedRowsAsync(
                session,
                editedIds,
                $"(({table.Status} = {_Literal(JobStatus.Idle)} AND {table.LeaseState} <> {_ActiveLease}) OR {table.Status} = {_Literal(JobStatus.Queued)})",
                toIdle: true,
                storeNow,
                holder: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (released != editedIds.Length)
        {
            throw TimeJobEditGuard.Refused();
        }

        var byId = modified.ToDictionary(static candidate => candidate.Id);
        var descendants = new List<(Guid Id, string? RootOwner)>();

        foreach (var candidate in modified)
        {
            if (!editedIds.Contains(candidate.Id))
            {
                // Read before the release cleared it: a pre-claimed root's loaded children carry this owner.
                var root = stored[_EditedRootOf(candidate, byId, editedIds)].Lease;
                descendants.Add((candidate.Id, root.State == RowLeaseState.Active ? root.Holder : null));
            }
        }

        foreach (var group in descendants.GroupBy(static descendant => descendant.RootOwner, StringComparer.Ordinal))
        {
            var ids = group.Select(static descendant => descendant.Id).ToArray();
            var heldByRootOwner = group.Key is null
                ? $"{table.LeaseHolder} IS NULL"
                : $"{table.LeaseHolder} = @rootOwner";
            var cleared = await _ReleaseEditedRowsAsync(
                    session,
                    ids,
                    $"{table.Status} = {_Literal(JobStatus.Idle)} AND ({table.LeaseState} <> {_ActiveLease} OR {heldByRootOwner})",
                    toIdle: false,
                    storeNow,
                    group.Key,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (cleared != ids.Length)
            {
                throw TimeJobEditGuard.Refused();
            }
        }

        Guid[] stampedIds = [.. editedIds, .. descendants.Select(static descendant => descendant.Id)];
        await using var query = session.Command(
            $"SELECT {table.Id}, {table.UpdatedAt} FROM {table.Sql} WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
        );
        var stamps = await query
            .Ids("ids", stampedIds)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (Id: row.Guid(), UpdatedAt: row.Instant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return stamps.ToDictionary(static stamp => stamp.Id, static stamp => stamp.UpdatedAt);
    }

    private async Task<int> _ReleaseEditedRowsAsync(
        JobsSession session,
        Guid[] ids,
        string editable,
        bool toIdle,
        DateTimeOffset storeNow,
        string? holder,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table).EndLease(table, RowLeaseState.Revoked);

        if (toIdle)
        {
            set.Expression(table.Status, _Literal(JobStatus.Idle));
        }

        // SQLite's clock is coarse enough to repeat, so its stamp also advances past the one a claim may have read.
        if (Tables.IsSqlite)
        {
            set.Expression(table.UpdatedAt, Dialect.NextChangeMarker(table.UpdatedAt));
        }
        else
        {
            set.Value(table.UpdatedAt, (command, name) => command.Instant(name, storeNow));
        }

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {set.InIds(table.Id, ids)} AND {table.WorkflowId} IS NULL AND {editable}
            """
        );
        set.Bind(update);

        if (holder is not null)
        {
            update.Text("rootOwner", holder);
        }

        return await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    // The in-memory mirror of ending a lease, so the caller's copy matches the row the statement wrote.
    private static RowLeaseSnapshot _Revoked(RowLeaseSnapshot lease)
    {
        return lease.State == RowLeaseState.Active
            ? lease with
            {
                State = RowLeaseState.Revoked,
                TakeoverCount = 0,
            }
            : lease;
    }

    private static Guid _EditedRootOf(TimeJobEntity descendant, Dictionary<Guid, TimeJobEntity> byId, Guid[] editedIds)
    {
        var current = descendant;

        while (current.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent))
        {
            if (editedIds.Contains(parentId))
            {
                return parentId;
            }

            current = parent;
        }

        return editedIds[0];
    }

    public Task<byte[]> GetTimeJobRequestAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _ReadRequestAsync(
            "jobs.get-time-job-request",
            Tables.TimeJobs.Sql,
            Tables.TimeJobs.Id,
            id,
            cancellationToken
        );
    }

    // Both run tables name their payload and key columns alike.
    private async Task<byte[]> _ReadRequestAsync(
        string operation,
        string table,
        string idColumn,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        return await _runner
            .ReadAsync(
                operation,
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"SELECT {Tables.TimeJobs.Request} FROM {table} WHERE {idColumn} = @id"
                    );

                    return await command
                        .Guid("id", id)
                        .ReadFirstAsync(static reader => new JobsRowReader(reader).NullableBinary(), ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            ?? [];
    }

    public Task<CancelledReleasedTimeJob[]> ReleaseAcquiredTimeJobsAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return Task.FromResult(Array.Empty<CancelledReleasedTimeJob>());
        }

        // Key order, so two writers over the same rows lock them in the same order and cannot deadlock.
        var ordered = rows.DistinctBy(static row => row.Key).OrderBy(static row => row.Key).ToArray();

        return _runner.TransactionAsync(
            "jobs.release-time-jobs",
            (session, ct) => _ReleaseAcquiredTimeJobsAsync(session, ordered, ct),
            cancellationToken
        );
    }

    private async Task<CancelledReleasedTimeJob[]> _ReleaseAcquiredTimeJobsAsync(
        JobsSession session,
        FencedRow<Guid>[] rows,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        var current = await _FenceCurrentAsync(session, leases, rows, cancellationToken).ConfigureAwait(false);

        if (current.Count == 0)
        {
            return [];
        }

        await using var query = session.Command(
            $"""
            SELECT {table.Id}, {table.Function}, {table.ParentId}, {table.WorkflowId}, {table.JoinId}, {table.RetryCount}
            FROM {table.Sql}
            WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.Status} = {_Literal(
                JobStatus.Queued
            )}
            """
        );
        var queued = await query
            .Ids("ids", [.. current.Select(static row => row.Key)])
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new CancelledReleasedTimeJob
                    {
                        Id = row.Guid(),
                        Function = row.String(),
                        ParentId = row.NullableGuid(),
                        WorkflowId = row.NullableGuid(),
                        JoinId = row.NullableGuid(),
                        RetryCount = row.Int32(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        var byId = queued.ToDictionary(static row => row.Id);
        var cancelled = new List<CancelledReleasedTimeJob>();
        var notCancelled = JobsClaimedWrite.NotCancelledWorkflowOrGroupCondition(Tables);

        foreach (var row in current)
        {
            if (!byId.TryGetValue(row.Key, out var job))
            {
                continue;
            }

            var release = JobsRowSet.For(Tables, table);
            release.Expression(table.Status, _Literal(JobStatus.Idle)).Now(table.UpdatedAt);
            var released = await FencedRows
                .ReleaseAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    row,
                    release.ToWrite(notCancelled),
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);

            // The lease is still this claim's, so only the cancellation condition refused the release.
            if (released.IsAccepted || released.Before?.Status != LeaseFenceStatus.Current)
            {
                continue;
            }

            var settle = JobsRowSet.For(Tables, table);
            settle.Expression(table.Status, _Literal(JobStatus.Cancelled)).Now(table.ExecutedAt).Now(table.UpdatedAt);
            var settled = await FencedRows
                .SettleAsync(leases, session.Connection, session.Transaction, row, settle.ToWrite(), cancellationToken)
                .ConfigureAwait(false);

            if (settled == LeaseSettlementStatus.Settled)
            {
                cancelled.Add(job);
            }
        }

        if (cancelled.Count != 0)
        {
            await _SettleUntimedChildrenOfEndedRowsAsync(session, [.. cancelled.Select(static job => job.Id)])
                .ConfigureAwait(false);
            await _CloseSignalKeysForJobsAsync(
                    session,
                    [
                        .. cancelled
                            .Where(static job => JobContract.IsWorkflowWaitFunction(job.Function))
                            .Select(static job => job.Id),
                    ],
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return [.. cancelled];
    }

    // Locks each row in turn and keeps the ones whose lease this claim still holds.
    private static async Task<List<FencedRow<Guid>>> _FenceCurrentAsync(
        JobsSession session,
        FencedRowTable<Guid> leases,
        FencedRow<Guid>[] rows,
        CancellationToken cancellationToken
    )
    {
        var current = new List<FencedRow<Guid>>(rows.Length);

        foreach (var row in rows)
        {
            var addressed = JobsClaimedWrite.On(leases, row);
            var fence = await FencedRows
                .FenceAsync(leases, session.Connection, session.Transaction!, addressed, cancellationToken)
                .ConfigureAwait(false);

            if (fence == LeaseFenceStatus.Current)
            {
                current.Add(addressed);
            }
        }

        return current;
    }

    public Task<JobStatus?> ReleaseInProgressTimeJobAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A graceful stop hands back a run whose handler never started, so it closes an open attempt but never inserts
        // one.
        return _EndInterruptedTimeJobAsync(
            row,
            NodeDeathPolicy.Retry,
            reason: null,
            retryAfter: null,
            closeAttempt: settled =>
                settled == JobStatus.Cancelled
                    ? _StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason: null)
                    : _StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
            insertAttemptWhenMissing: false
        );
    }

    public Task<JobStatus?> SettleInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        string reason,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(reason);
        Argument.IsPositiveOrZero(retryAfter);
        cancellationToken.ThrowIfCancellationRequested();

        // The row settles by its own OnNodeDeath. A running row's policy cannot change under the run (an ordinary edit
        // refuses InProgress rows), so the policy read here is the one the run started with.
        return _EndInterruptedTimeJobAsync(
            row,
            policy: null,
            reason,
            retryAfter,
            closeAttempt: settled => _SettledAttemptEnd(settled, reason),
            insertAttemptWhenMissing: true
        );
    }

    public Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        return RescheduleTimeJobRetryAsync(row, retryCount, retryAfter, failedAttempt: null, cancellationToken);
    }

    public Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        JobAttemptEnd? failedAttempt,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsPositiveOrZero(retryCount);
        Argument.IsPositiveOrZero(retryAfter);
        cancellationToken.ThrowIfCancellationRequested();

        // The delay is added to the database clock inside the fenced statement, so a skewed node clock cannot move the
        // retry's due time. The failed attempt closes in the same transaction, since a deferred retry runs no other
        // write that records it.
        return _EndInterruptedTimeJobAsync(
            row,
            NodeDeathPolicy.Retry,
            reason: null,
            retryAfter,
            closeAttempt: settled =>
                settled == JobStatus.Cancelled
                    ? _StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason: null)
                    : failedAttempt ?? _StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
            insertAttemptWhenMissing: true,
            retryCount,
            failedAttempt?.FailureFingerprint
        );
    }

    // Reads the running row's policy, then ends the run through the transition that policy calls for. The read and the
    // write need no shared lock: the write is fenced on the generation, and while that generation is current only this
    // run can move the row. The run's attempt closes in the write's transaction, with the end built from the status the
    // write left. Cancellation is not observed: a run that is ending must not be left half ended.
    private Task<JobStatus?> _EndInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        NodeDeathPolicy? policy,
        string? reason,
        TimeSpan? retryAfter,
        Func<JobStatus, JobAttemptEnd> closeAttempt,
        bool insertAttemptWhenMissing,
        int? retryCount = null,
        string? failureFingerprint = null
    )
    {
        return _runner.TransactionAsync(
            "jobs.end-time-job-run",
            async (session, ct) =>
            {
                var table = Tables.TimeJobs;
                (NodeDeathPolicy OnNodeDeath, string? Holder) running;

                await using (
                    var query = session.Command(
                        $"""
                        SELECT {table.OnNodeDeath}, {table.LeaseHolder}
                        FROM {table.Sql}
                        WHERE {table.Id} = @id AND {table.LeaseGeneration} = @generation
                            AND {table.Status} = {_Literal(JobStatus.InProgress)}
                        """
                    )
                )
                {
                    var found = await query
                        .Guid("id", row.Key)
                        .Int64("generation", row.Generation)
                        .ReadAsync(
                            static reader =>
                            {
                                var values = new JobsRowReader(reader);

                                return (values.Enum<NodeDeathPolicy>(), values.NullableString());
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    if (found.Count == 0)
                    {
                        return (JobStatus?)null;
                    }

                    running = found[0];
                }

                var effective = policy ?? running.OnNodeDeath;
                var set = JobsRowSet.For(Tables, table);

                if (retryCount is { } count)
                {
                    set.Value(table.RetryCount, (command, name) => command.Int32(name, count));
                }

                var fingerprint =
                    effective == NodeDeathPolicy.MarkFailed
                        ? JobFailureFingerprints.InterruptedByShutdown
                        : failureFingerprint;

                if (fingerprint is not null)
                {
                    set.Value(table.FailureFingerprint, (command, name) => command.Text(name, fingerprint));
                }

                var actual = await JobsClaimedWrite
                    .EndInterruptedAsync(
                        session,
                        table,
                        row,
                        effective,
                        set,
                        reason ?? string.Empty,
                        retryAfter,
                        settleCancelledWorkflowOrGroup: true,
                        ct
                    )
                    .ConfigureAwait(false);

                // The executor keeps a settled row's children for the next owner, but a row settled Failed, Skipped, or
                // Cancelled has none: it is never claimed again.
                if (actual is JobStatus.Failed or JobStatus.Skipped or JobStatus.Cancelled)
                {
                    await _SettleUntimedChildrenOfEndedRowsAsync(session, [row.Key]).ConfigureAwait(false);

                    if (actual == JobStatus.Cancelled)
                    {
                        await _CloseSignalKeysForJobsAsync(session, [row.Key], ct).ConfigureAwait(false);
                    }
                }

                if (actual is { } settled)
                {
                    await JobsAttemptLedger
                        .CloseAsync(
                            session,
                            Tables.TimeJobAttempts,
                            [(row.Key, running.Holder)],
                            closeAttempt(settled),
                            insertAttemptWhenMissing,
                            ct
                        )
                        .ConfigureAwait(false);
                }

                return actual;
            },
            CancellationToken.None
        );
    }

    public async Task<int> UpdateTimeJobAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        // Completion fence: only the attempt the claim granted may write onto the row. A sweep, cancel, or edit that
        // already transitioned the row ended that lease in the same statement, so a node that is actually alive is
        // refused here instead of clobbering their result.
        if (functionContext.ClaimedRow is not { } row)
        {
            return 0;
        }

        var endedAttempt = _EndedAttempt(functionContext);
        var isSuccess =
            functionContext.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && functionContext.Status is JobStatus.Succeeded or JobStatus.DueDone;

        if (isSuccess && functionContext.WorkflowId is not null && functionContext.HasDirectWaitChild != false)
        {
            var armed = await _TryUpdateWorkflowStepWithWaitArmingAsync(
                    functionContext,
                    row,
                    endedAttempt,
                    needsValues: true,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (armed is { } settled)
            {
                return settled;
            }
        }

        Task<ClaimedWriteOutcome> write(JobsSession session, CancellationToken ct) =>
            JobsClaimedWrite.ApplyAsync(
                session,
                Tables.TimeJobs,
                row,
                functionContext,
                JobsExecutionWrites.TimeJob(Tables, functionContext, timeProvider.GetUtcNow()),
                ct
            );

        if (endedAttempt is null && !isSuccess)
        {
            return await _runner
                .StatementAsync(
                    "jobs.update-time-job",
                    async (session, ct) =>
                        await write(session, ct).ConfigureAwait(false) != ClaimedWriteOutcome.Rejected ? 1 : 0,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await _runner
            .TransactionAsync(
                "jobs.settle-time-job",
                async (session, ct) =>
                {
                    var outcome = await write(session, ct).ConfigureAwait(false);

                    // Only a fresh transition persists step results, clears checkpoints, or closes attempts; a
                    // replayed settlement acknowledges without repeating them.
                    if (outcome == ClaimedWriteOutcome.Applied)
                    {
                        await _ApplySettlementAsync(
                                session,
                                Tables.TimeJobAttempts,
                                JobValueOwnerKind.TimeJob,
                                functionContext,
                                endedAttempt,
                                isSuccess,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    return outcome != ClaimedWriteOutcome.Rejected ? 1 : 0;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _ApplySettlementAsync(
        JobsSession session,
        JobAttemptsTable attempts,
        JobValueOwnerKind ownerKind,
        JobExecutionState state,
        JobAttemptEnd? endedAttempt,
        bool isSuccess,
        CancellationToken cancellationToken
    )
    {
        if (endedAttempt is not null)
        {
            await JobsAttemptLedger
                .CloseAsync(
                    session,
                    attempts,
                    [(state.JobId, state.ClaimOwner)],
                    endedAttempt,
                    insertWhenMissing: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (isSuccess)
        {
            var pending = state.PropertiesToUpdate.Contains(nameof(JobExecutionState.PendingStepResult))
                ? state.PendingStepResult
                : null;
            await _ApplySuccessValuesAsync(session, ownerKind, state.JobId, pending, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task<Guid[]> UpdateTimeJobsWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        return _ApplyClaimedWritesAsync(
            rows,
            functionContext,
            Tables.TimeJobs,
            () => JobsExecutionWrites.TimeJob(Tables, functionContext, timeProvider.GetUtcNow()),
            startGuard: null,
            onApplied: functionContext.Status == JobStatus.Skipped
                ? (session, ids, ct) => _OnPrunedRowsSkippedAsync(session, ids, closeSignalKeys: true, ct)
                : null,
            cancellationToken
        );
    }

    // Every unified write is fenced on each row's claim generation. A start also needs the live identity to still be
    // the claim owner, so duplicate same-owner scheduler wrappers cannot restart a running row.
    private Task<Guid[]> _ApplyClaimedWritesAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState state,
        IJobsLeasedTable table,
        Func<JobsRowSet> render,
        Func<JobsSession, Guid[], CancellationToken, Task<bool>>? startGuard,
        Func<JobsSession, IReadOnlyCollection<Guid>, CancellationToken, Task>? onApplied,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(rows);

        if (rows.Length == 0 || state.ClaimOwner is not { Length: > 0 } owner)
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        var startsExecution = _StartsExecution(state);

        if (startsExecution && !_IsLiveOwner(owner))
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        // A start the guard must hold its locks for shares one transaction with the writes.
        var guard = startsExecution ? startGuard : null;

        // Key order, so two writers over the same rows lock them in the same order and cannot deadlock.
        var ordered = rows.DistinctBy(static row => row.Key).OrderBy(static row => row.Key).ToArray();

        async Task<Guid[]> write(JobsSession session, CancellationToken ct)
        {
            if (
                guard is not null
                && !await guard(session, [.. ordered.Select(static row => row.Key)], ct).ConfigureAwait(false)
            )
            {
                return [];
            }

            var updated = new List<Guid>(ordered.Length);
            var freshlyApplied = new List<Guid>(ordered.Length);
            // One state applies to every row, so it is rendered, and its instant read, once.
            var set = render();

            foreach (var row in ordered)
            {
                var outcome = await JobsClaimedWrite
                    .ApplyAsync(session, table, row, state, set, ct)
                    .ConfigureAwait(false);

                if (outcome == ClaimedWriteOutcome.Rejected)
                {
                    continue;
                }

                updated.Add(row.Key);

                if (outcome == ClaimedWriteOutcome.Applied)
                {
                    freshlyApplied.Add(row.Key);
                }
            }

            if (onApplied is not null && freshlyApplied.Count != 0)
            {
                await onApplied(session, freshlyApplied, ct).ConfigureAwait(false);
            }

            return [.. updated];
        }

        // One row needs no shared transaction: the transition commits on its own.
        return ordered.Length == 1 && guard is null && onApplied is null
            ? _runner.StatementAsync("jobs.write-claimed-row", write, cancellationToken)
            : _runner.TransactionAsync("jobs.write-claimed-rows", write, cancellationToken);
    }

    public Task<JobLeaseRenewalResult> RenewTimeJobLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        bool slideDescendants = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        return _runner.StatementWithinAsync(
            "jobs.renew-time-job",
            LeaseRenewalInterval,
            async (session, ct) =>
            {
                if (!_IsLiveOwner(claimOwner))
                {
                    return JobLeaseRenewalResult.Lost;
                }

                var result = await JobsClaimedWrite
                    .RenewRunningAsync(
                        session,
                        Tables.TimeJobs,
                        row,
                        LeaseDuration,
                        readCancellation: true,
                        ct,
                        WorkflowCancellationGrace,
                        timeProvider.GetUtcNow()
                    )
                    .ConfigureAwait(false);

                if (result.Renewed && slideDescendants)
                {
                    await JobsSubtreeLeaseWalk
                        .SlideClaimedDescendantsAsync(session, row, claimOwner, MaxChainDepth, ct)
                        .ConfigureAwait(false);
                }

                return result;
            },
            cancellationToken
        );
    }

    public Task<bool> UpdateTimeJobProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.TimeJobs;

        return _WriteProgressAsync(
            table,
            row,
            progress,
            (table.ProgressPercent, table.ProgressMessage, table.ProgressUpdatedAt, table.UpdatedAt),
            cancellationToken
        );
    }

    private Task<bool> _WriteProgressAsync(
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        JobProgress progress,
        (string Percent, string Message, string ProgressUpdatedAt, string UpdatedAt) columns,
        CancellationToken cancellationToken
    )
    {
        return _runner.StatementAsync(
            "jobs.write-progress",
            (session, ct) =>
            {
                var set = JobsRowSet.For(Tables, table);
                set.Value(columns.Percent, (command, name) => command.Double(name, progress.Percent))
                    .Value(columns.Message, (command, name) => command.Text(name, progress.Message))
                    .Now(columns.ProgressUpdatedAt)
                    .Now(columns.UpdatedAt);

                return JobsClaimedWrite.WriteRunningAsync(session, table, row, set, ct);
            },
            cancellationToken
        );
    }

    public Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.get-active-owners",
            async (session, ct) =>
            {
                var owners = await session
                    .Command($"{holders(Tables.TimeJobs)} UNION {holders(Tables.CronJobOccurrences)}")
                    .ReadAsync(static reader => reader.GetString(0), ct)
                    .ConfigureAwait(false);

                return owners.ToArray();
            },
            cancellationToken
        );

        string holders(IJobsLeasedTable table) =>
            $"SELECT {table.LeaseHolder} FROM {table.Sql} {JobsSqlHints.SkipLocked(Tables)}"
            + $" WHERE {table.LeaseState} = {_ActiveLease} AND {table.LeaseHolder} IS NOT NULL"
            + $" AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)})";
    }
}
