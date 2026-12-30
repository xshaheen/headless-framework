// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>Workflow instances: enqueue, reads, completion, and the sweeps over their members and records.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _WorkflowSnapshotAttempts = 5;

    /// <summary>Test seam: runs after a cancellation locked the instance and before it locks the members.</summary>
    internal Func<int, Task>? OnCancelWorkflowBeforeMemberLock { get; set; }

    public Task<TimeJobDueTimeSeedResult> AddWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        var write = _PrepareWorkflowWrite(instance, root, completionJob, staticCompensations, deadlineDuration, seeder);

        var restoreDueTimes = _CaptureDueTimes(write.Rows);

        return _runner.TransactionAsync(
            "jobs.add-workflow",
            (session, ct) =>
            {
                restoreDueTimes();

                return _InsertWorkflowAsync(session, write, ct);
            },
            cancellationToken
        );
    }

    public async Task<TimeJobDueTimeSeedResult> WriteWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        var write = _PrepareWorkflowWrite(instance, root, completionJob, staticCompensations, deadlineDuration, seeder);
        _ValidateResource(relationalResource);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        return await _InsertWorkflowAsync(session, write, cancellationToken).ConfigureAwait(false);
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.get-workflow",
            (session, ct) => _ReadWorkflowRunAsync(session, workflowId, ct),
            cancellationToken
        );
    }

    public Task<JobWorkflowStatus?> GetWorkflowStatusAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.ReadAsync(
            "jobs.get-workflow-status",
            async (session, ct) =>
            {
                var table = Tables.WorkflowInstances;
                await using var command = session.Command(
                    $"SELECT {table.Status} FROM {table.Sql} WHERE {table.Id} = @id"
                );

                return await command
                    .Guid("id", workflowId)
                    .ReadFirstAsync<JobWorkflowStatus?>(
                        static reader => new JobsRowReader(reader).Enum<JobWorkflowStatus>(),
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<WorkflowCancellationResult> CancelWorkflowAsync(
        Guid workflowId,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        var attempts = 0;

        return _WorkflowWriteAsync(
            "jobs.cancel-workflow",
            async (session, ct) =>
            {
                var result = await _DrainWorkflowAsync(
                        session,
                        new WorkflowDrain(workflowId, JobWorkflowEndReason.Cancellation, attempts++)
                        {
                            CallerTenantId = callerTenantId,
                            RejectCrossTenant = rejectCrossTenant,
                        },
                        ct
                    )
                    .ConfigureAwait(false);

                return new WriteVerdict<WorkflowCancellationResult>(result.Accepted, result);
            },
            cancellationToken
        );
    }

    public Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(completionRow);

        return _WorkflowWriteAsync(
            "jobs.complete-workflow",
            (session, ct) => _CompleteWorkflowAsync(session, completionRow, workflowId, ct),
            cancellationToken
        );
    }

    public Task<DateTimeOffset?> ReleaseWorkflowCompletionAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.StatementAsync(
            "jobs.release-workflow-completion",
            async (session, ct) =>
            {
                var now = await _StoreNowAsync(session, ct).ConfigureAwait(false);

                if (await _ReleaseReadyCompletionAsync(session, workflowId, now, ct).ConfigureAwait(false) == 0)
                {
                    return (DateTimeOffset?)null;
                }

                return now;
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        return _runner.ReadAsync<IReadOnlyList<JobWorkflowEvent>?>(
            "jobs.get-workflow-events",
            async (session, ct) =>
            {
                var instance = await _ReadWorkflowInstanceAsync(session, workflowId, ct).ConfigureAwait(false);

                if (
                    instance is null
                    || !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return null;
                }

                var events = Tables.WorkflowEvents;
                var (top, take) = Tables.IsSqlServer
                    ? ("TOP (@limit) ", string.Empty)
                    : (string.Empty, " LIMIT @limit");
                await using var command = session.Command(
                    $"SELECT {top}{events.ColumnList} FROM {events.Sql} WHERE {events.WorkflowId} = @workflowId "
                        + $"AND {events.Revision} > @after ORDER BY {events.Revision}{take}"
                );
                var rows = await command
                    .Guid("workflowId", workflowId)
                    .Int64("after", afterRevision ?? 0)
                    .Int32("limit", limit)
                    .ReadAsync(JobsRows.WorkflowEvent, ct)
                    .ConfigureAwait(false);

                return [.. rows.Select(static row => row.ToEvent())];
            },
            cancellationToken
        );
    }

    public Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        FencedRow<Guid> row,
        TimeSpan backoff,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.TransactionAsync(
            "jobs.backoff-workflow-member",
            async (session, ct) =>
            {
                var table = Tables.TimeJobs;
                var leases = Tables.TimeJobLeases;
                var set = JobsRowSet.For(Tables, table);
                var until = set.NowPlusSql(backoff);

                // The claim predicates end a backoff on the database clock. A workflow member's eligibility belongs to
                // the store clock instead, which the dispatch-grace sweep compares it with.
                var sqliteNow = _SqliteStoreNow();
                var eligibleAt = sqliteNow is { } now
                    ? set.Parameter((command, name) => command.Instant(name, now))
                    : SqlDialectTokens.Now;

                set.Expression(table.Status, _Literal(JobStatus.Idle))
                    .Null(table.AttemptStartedAt)
                    .Expression(table.IncompatibleBackoffUntil, until)
                    .Expression(table.ScheduledAt, $"COALESCE({table.ScheduledAt}, {SqlDialectTokens.Now})")
                    .Expression(table.EligibleAt, $"COALESCE({table.EligibleAt}, {eligibleAt})")
                    .Expression(table.UpdatedAt, SqlDialectTokens.Now);

                var released = await FencedRows
                    .ReleaseAsync<Guid, bool>(
                        leases,
                        session.Connection,
                        session.Transaction,
                        JobsClaimedWrite.On(leases, row),
                        set.ToWrite($"{table.WorkflowId} IS NOT NULL AND {table.CancelRequested} = {Tables.False}"),
                        static (_, _) => ValueTask.FromResult(true),
                        ct
                    )
                    .ConfigureAwait(false);

                return released.IsAccepted;
            },
            cancellationToken
        );
    }

    public Task<WorkflowDispatchGraceSweepResult> SweepExpiredWorkflowDispatchGraceAsync(
        TimeSpan dispatchGrace,
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositiveOrZero(dispatchGrace);
        Argument.IsPositive(maxBatchSize);

        return _runner.TransactionAsync(
            "jobs.sweep-workflow-dispatch-grace",
            (session, ct) => _SweepDispatchGraceAsync(session, dispatchGrace, maxBatchSize, ct),
            cancellationToken
        );
    }

    public async Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        // Skipped candidates do not count toward the batch, so the scan is bounded apart from the purge count.
        var maxScanned = (int)Math.Clamp((long)maxBatchSize * 4, 200, int.MaxValue);
        var startedAt = timeProvider.GetTimestamp();
        var purged = new List<Guid>();
        var scanned = 0;
        var attempted = 0;
        WorkflowPurgeCandidate? cursor = null;

        while (purged.Count < maxBatchSize && scanned < maxScanned)
        {
            var pageSize = Math.Min(maxBatchSize - purged.Count, maxScanned - scanned);
            var candidates = await _ReadPurgeCandidatesAsync(cursor, pageSize, cancellationToken).ConfigureAwait(false);
            var budgetExceeded = false;

            foreach (var candidate in candidates)
            {
                if (
                    attempted > 0
                    && timeProvider.GetElapsedTime(startedAt) >= JobValueLimits.DefaultWorkflowPurgePassTimeBudget
                )
                {
                    budgetExceeded = true;

                    break;
                }

                attempted++;
                scanned++;
                cursor = candidate;

                try
                {
                    if (await _PurgeWorkflowAsync(candidate, cancellationToken).ConfigureAwait(false))
                    {
                        purged.Add(candidate.Id);
                    }
                }
#pragma warning disable CA1031 // One workflow's constraint or data fault must not stop the later ones from draining.
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    // An outage or a timeout ends the pass, so a stalled store is not asked once per candidate.
                    if (_AbortsPurgePass(exception, cancellationToken))
                    {
                        throw;
                    }

                    logger.WorkflowPurgeRowFailed(exception, candidate.Id);
                }
            }

            if (budgetExceeded || candidates.Count < pageSize)
            {
                break;
            }
        }

        return purged.Count == 0
            ? default
            : new WorkflowPurgeResult { PurgedCount = purged.Count, PurgedWorkflowIds = purged };
    }

    #region Transactions that can refuse

    // Runs a write that can find, after it already wrote, that it must refuse. The refusal rolls the writes back and
    // still returns its result.
    private async Task<T> _WorkflowWriteAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<WriteVerdict<T>>> body,
        CancellationToken cancellationToken
    )
    {
        var refused = default(T);

        try
        {
            return await _runner
                .TransactionAsync(
                    operation,
                    async (session, ct) =>
                    {
                        var verdict = await body(session, ct).ConfigureAwait(false);

                        if (verdict.Commit)
                        {
                            return verdict.Result;
                        }

                        refused = verdict.Result;

                        throw new WorkflowWriteRefusedException();
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (WorkflowWriteRefusedException)
        {
            return refused!;
        }
    }

    #endregion

    #region Enqueue

    private WorkflowWrite _PrepareWorkflowWrite(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        JobContract.ValidateWorkflowDeadlinePair(deadlineDuration, instance.DeadlineAt);
        JobIntentFingerprint.RejectOrdinaryMutation(root);

        var rows = _FlattenGraph([root, completionJob]);

        foreach (var node in rows)
        {
            ChainRunConditionRules.ValidateWorkflowStepMetadata(
                node.Function,
                node.StepName,
                node.ResultName,
                node.ResultVersion,
                node.SelectedDecisionPath,
                node.DecisionPath,
                node.DeclaredDecisionPaths,
                static message => new InvalidOperationException(message),
                node.SignalName,
                node.SignalVersion,
                node.SignalOccurrence,
                node.WaitTimeoutTicks,
                node.WaitArmedAt,
                node.ScheduledAt,
                node.JoinId,
                node.JoinPolicy
            );
        }

        var waits = ChainRunConditionRules.CollectAndValidateWorkflowWaits(
            root,
            [.. rows.Where(row => !ReferenceEquals(row, completionJob))]
        );

        // The deadline is kept as authored, because each attempt of the write resolves it against its own clock.
        return new WorkflowWrite(
            instance,
            instance.DeadlineAt,
            deadlineDuration,
            root,
            completionJob,
            rows,
            waits,
            staticCompensations ?? [],
            seeder
        );
    }

    // Takes no row lock: every row is new, and the signal keys a wait reserves are serialized by their key locks.
    private async Task<TimeJobDueTimeSeedResult> _InsertWorkflowAsync(
        JobsSession session,
        WorkflowWrite write,
        CancellationToken cancellationToken
    )
    {
        var instance = write.Instance;
        var root = write.Root;
        DateTimeOffset? storeNow = null;
        DateTimeOffset now;

        if (write.Seeder is { } seeder)
        {
            now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
            TimeJobDueTimeSeeding.Apply([root, write.CompletionJob], seeder, now);
            storeNow = now;
        }
        else
        {
            now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        }

        instance.DeadlineAt = JobContract.ResolveWorkflowDeadlineAt(
            write.DeadlineDuration,
            write.AuthoredDeadlineAt,
            now
        );
        instance.Revision = 1;
        // A workflow its schedule policy skipped is stored already ended, with the reason the manager gave it.
        instance.EndReason = instance.Status == JobWorkflowStatus.Skipped ? instance.EndReason : null;
        instance.CurrentCompensationRound = 0;

        if (!JobContract.IsReservedWorkflowFunction(root.Function))
        {
            // The caller may write the time with any offset, and PostgreSQL stores only offset zero.
            root.EligibleAt = root.ScheduledAt is { } due && due > now ? due.ToUniversalTime() : now;
        }

        var (replaced, reservedKeys) = await _ReserveWorkflowSignalKeysAsync(
                session,
                instance.Id,
                instance.Status == JobWorkflowStatus.Skipped ? [] : write.Waits,
                cancellationToken
            )
            .ConfigureAwait(false);

        await _InsertWorkflowInstanceAsync(session, instance, cancellationToken).ConfigureAwait(false);

        if (write.Rows.Exists(static row => row.ParentId is not null))
        {
            await _GuardParentReferencesAsync(session, write.Rows, added: write.Rows, cancellationToken)
                .ConfigureAwait(false);
        }

        await session.InsertTimeJobsAsync(write.Rows, cancellationToken).ConfigureAwait(false);

        foreach (var descriptor in write.StaticCompensations)
        {
            descriptor.CreatedAt = now;
            await _InsertCompensationDescriptorAsync(session, descriptor, cancellationToken).ConfigureAwait(false);
        }

        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = instance.Id,
                    Revision = 1,
                    Kind = JobWorkflowEventKind.Enqueued,
                    Status = instance.Status,
                    EndReason = instance.EndReason,
                    OccurredAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new TimeJobDueTimeSeedResult
        {
            StoreNow = storeNow,
            // The instance and its first event, then everything written beside them.
            AffectedRows = 2 + write.Rows.Count + write.StaticCompensations.Count + reservedKeys,
            ReplacedExpiredSignalReplies = replaced.Count > 0 ? replaced : null,
            WorkflowDeadlineAt = instance.DeadlineAt,
        };
    }

    // Takes the key locks in ordinal order, refuses a key already in use before writing anything, then attaches each
    // live early reply, replaces each expired one, and reserves the rest. No step relies on a unique violation, which
    // would poison a caller's PostgreSQL transaction.
    private async Task<(List<ExpiredUnmatchedSignalReply> Replaced, int Written)> _ReserveWorkflowSignalKeysAsync(
        JobsSession session,
        Guid workflowId,
        List<TimeJobEntity> waits,
        CancellationToken cancellationToken
    )
    {
        var replaced = new List<ExpiredUnmatchedSignalReply>();

        if (waits.Count == 0)
        {
            return (replaced, 0);
        }

        var targets = waits
            .Select(static wait =>
                (
                    Key: new SignalKeyName(
                        JobContract.CanonicalScopeKey(wait.TenantId),
                        wait.SignalName!,
                        wait.SignalOccurrence!
                    ),
                    Wait: wait
                )
            )
            .OrderBy(static target => target.Key.ScopeKey, StringComparer.Ordinal)
            .ThenBy(static target => target.Key.SignalName, StringComparer.Ordinal)
            .ThenBy(static target => target.Key.Occurrence, StringComparer.Ordinal)
            .ToArray();

        await JobsKeyLock
            .AcquireSignalKeysAsync(
                session,
                targets.Select(static target => (target.Key.ScopeKey, target.Key.SignalName, target.Key.Occurrence)),
                cancellationToken
            )
            .ConfigureAwait(false);

        var existing = new HashSet<SignalKeyName>();

        foreach (var (key, _) in targets)
        {
            var probe = await _ProbeSignalKeyAsync(session, key, cancellationToken).ConfigureAwait(false);

            if (probe is not { } found)
            {
                continue;
            }

            if (found.State != JobSignalKeyState.Unmatched)
            {
                throw new InvalidOperationException(
                    $"Signal key '{key.SignalName}' occurrence '{key.Occurrence}' is already reserved or used in scope '{key.ScopeKey}'."
                );
            }

            existing.Add(key);
        }

        // One instant for both statements, so attach and delete partition the replies even if the clock steps back.
        var now =
            existing.Count == 0 ? default : await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var written = 0;

        foreach (var (key, wait) in targets)
        {
            if (existing.Contains(key))
            {
                if (
                    await _AttachEarlyReplyAsync(session, key, workflowId, wait, now, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    written++;

                    continue;
                }

                if (
                    await _DeleteExpiredEarlyReplyAsync(session, key, now, cancellationToken).ConfigureAwait(false) is
                    { } expired
                )
                {
                    replaced.Add(expired);
                    written++;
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
                        TenantId = wait.TenantId,
                        OwnerJobId = wait.Id,
                        WorkflowId = workflowId,
                        ExpectedVersion = wait.SignalVersion,
                        State = JobSignalKeyState.Reserved,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            written++;
        }

        return (replaced, written);
    }

    private async Task<bool> _AttachEarlyReplyAsync(
        JobsSession session,
        SignalKeyName key,
        Guid workflowId,
        TimeJobEntity wait,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        await using var update = session.Command(
            $"UPDATE {table.Sql} SET {table.State} = {_Literal(JobSignalKeyState.Reserved)}, "
                + $"{table.OwnerJobId} = @ownerJobId, {table.WorkflowId} = @workflowId, "
                + $"{table.ExpectedVersion} = @expectedVersion, {table.EarlyReplyExpiresAt} = NULL "
                + $"WHERE {_SignalKeyIs()} AND {table.State} = {_Literal(JobSignalKeyState.Unmatched)} "
                + $"AND {table.OwnerJobId} IS NULL AND {table.EarlyReplyExpiresAt} > @now"
        );
        _BindSignalKey(update, key);

        return await update
                .Guid("ownerJobId", wait.Id)
                .Guid("workflowId", workflowId)
                .Text("expectedVersion", wait.SignalVersion)
                .Instant("now", now)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false) == 1;
    }

    private async Task<ExpiredUnmatchedSignalReply?> _DeleteExpiredEarlyReplyAsync(
        JobsSession session,
        SignalKeyName key,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SignalKeys;
        string[] columns = [table.SignalName, table.Occurrence, table.TenantId, table.PayloadVersion, table.ReceivedAt];
        var condition =
            $"{_SignalKeyIs()} AND {table.State} = {_Literal(JobSignalKeyState.Unmatched)} "
            + $"AND {table.OwnerJobId} IS NULL AND {table.EarlyReplyExpiresAt} <= @now";
        var sql = Tables.IsSqlServer
            ? $"DELETE FROM {table.Sql} OUTPUT {string.Join(", ", columns.Select(static column => "deleted." + column))} "
                + $"WHERE {condition}"
            : $"DELETE FROM {table.Sql} WHERE {condition} RETURNING {string.Join(", ", columns)}";

        await using var command = session.Command(sql);
        _BindSignalKey(command, key);
        var rows = await command
            .Instant("now", now)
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

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task _InsertWorkflowInstanceAsync(
        JobsSession session,
        JobWorkflowInstanceEntity instance,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.WorkflowInstances;
        await using var insert = session.Command(
            $"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES (@id, @name, @rootFunction, @status, @revision, "
                + "@endReason, @deadlineAt, @round, @tenantId, @correlationId, @retentionSeconds, @purgeAfter, "
                + $"@createdAt, @completedAt, {SqlDialectTokens.Now}, @cronJobId)"
        );
        await insert
            .Guid("id", instance.Id)
            .Text("name", JobContract.ValidateName(instance.Name))
            .Text("rootFunction", JobContract.ValidateName(instance.RootFunction))
            .Enum<JobWorkflowStatus>("status", instance.Status)
            .Int64("revision", instance.Revision)
            .Enum("endReason", instance.EndReason)
            .Instant("deadlineAt", instance.DeadlineAt)
            .Int32("round", instance.CurrentCompensationRound)
            .Text("tenantId", instance.TenantId)
            .Text("correlationId", instance.CorrelationId)
            .Int32("retentionSeconds", instance.RetentionSeconds)
            .Instant("purgeAfter", instance.PurgeAfter)
            .Instant("createdAt", instance.CreatedAt)
            .Instant("completedAt", instance.CompletedAt)
            .Guid("cronJobId", instance.CronJobId)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    #endregion

    #region Reads

    private async Task<JobWorkflowInstanceEntity?> _ReadWorkflowInstanceAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.WorkflowInstances;
        await using var command = session.Command($"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.Id} = @id");

        return await command
            .Guid("id", workflowId)
            .ReadFirstAsync(JobsRows.WorkflowInstance, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<JobWorkflowRun?> _ReadWorkflowRunAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        JobWorkflowRun? run = null;

        // Each statement reads its own snapshot, so the summary is read again until the revision stands still.
        for (var attempt = 0; attempt < _WorkflowSnapshotAttempts; attempt++)
        {
            var instance = await _ReadWorkflowInstanceAsync(session, workflowId, cancellationToken)
                .ConfigureAwait(false);

            if (instance is null)
            {
                return null;
            }

            run = await _ReadWorkflowSummaryAsync(session, instance, cancellationToken).ConfigureAwait(false);

            var current = await _ReadWorkflowInstanceAsync(session, workflowId, cancellationToken)
                .ConfigureAwait(false);

            if (current is null)
            {
                return null;
            }

            if (current.Revision == instance.Revision)
            {
                break;
            }
        }

        return run;
    }

    private async Task<JobWorkflowRun> _ReadWorkflowSummaryAsync(
        JobsSession session,
        JobWorkflowInstanceEntity instance,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var stepCounts = await _CountMembersAsync(
                session,
                instance.Id,
                $"{table.Function} <> '{JobContract.WorkflowCompletionFunction}' AND {table.CompensationForStepId} IS NULL",
                cancellationToken
            )
            .ConfigureAwait(false);
        var undoCounts = await _CountMembersAsync(
                session,
                instance.Id,
                $"{table.CompensationForStepId} IS NOT NULL",
                cancellationToken
            )
            .ConfigureAwait(false);
        var descriptors = await _ReadDescriptorsAsync(
                session,
                $"{Tables.CompensationDescriptors.WorkflowId} = @workflowId",
                command => command.Guid("workflowId", instance.Id),
                includeRequest: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        var armedOrStarted = descriptors.Exists(static descriptor =>
            descriptor.IsArmed || descriptor.State != JobCompensationDescriptorState.Pending
        );

        var scheduledUndoIds = descriptors
            .Where(static d => d.State == JobCompensationDescriptorState.Scheduled && d.UndoJobId.HasValue)
            .Select(static d => d.UndoJobId!.Value)
            .ToArray();
        var failedUndos = await _ReadFailedUndoIdsAsync(session, scheduledUndoIds, cancellationToken)
            .ConfigureAwait(false);
        var waived = descriptors
            .Where(static d =>
                d.State == JobCompensationDescriptorState.Skipped && d.UndoJobId.HasValue && d.WaivedAt.HasValue
            )
            .OrderBy(static d => d.WaivedAt)
            .ThenBy(static d => d.UndoJobId)
            .Select(static d => new JobWorkflowWaivedCompensation
            {
                CompensationJobId = d.UndoJobId!.Value,
                StepId = d.StepId,
                Ordinal = d.Ordinal,
                Function = d.Function,
                Actor = d.WaivedBy ?? string.Empty,
                Reason = d.WaivedReason ?? string.Empty,
                WaivedAt = d.WaivedAt!.Value,
            })
            .ToArray();

        var unfinished =
            stepCounts.GetValueOrDefault(JobStatus.Idle)
                + stepCounts.GetValueOrDefault(JobStatus.Queued)
                + stepCounts.GetValueOrDefault(JobStatus.InProgress)
            > 0;
        var pastDeadline = false;

        if (
            instance.DeadlineAt is { } deadlineAt
            && (
                instance.Status == JobWorkflowStatus.Running
                || (
                    instance.Status == JobWorkflowStatus.Failed
                    && instance.EndReason == JobWorkflowEndReason.Failure
                    && undoCounts.Count == 0
                    && !armedOrStarted
                )
            )
        )
        {
            pastDeadline = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false) >= deadlineAt;
        }

        var canRetry =
            instance is { Status: JobWorkflowStatus.Failed, EndReason: JobWorkflowEndReason.Failure }
            && !pastDeadline
            && !unfinished
            && undoCounts.Count == 0
            && !armedOrStarted
            && await CanOfferWorkflowRetryAsync(session, instance.Id, cancellationToken).ConfigureAwait(false)
            && !await _RetryWouldOverlapAsync(session, instance.Id, holdDefinition: false, cancellationToken)
                .ConfigureAwait(false);
        var actions = instance.Status switch
        {
            JobWorkflowStatus.Running when instance.EndReason is null && !pastDeadline && unfinished =>
                JobWorkflowActions.Cancel,
            JobWorkflowStatus.CompensationFailed when failedUndos.Count > 0 => JobWorkflowActions.ResumeCompensation
                | JobWorkflowActions.SkipCompensation
                | JobWorkflowActions.Resolve,
            JobWorkflowStatus.CompensationFailed => JobWorkflowActions.Resolve,
            JobWorkflowStatus.Failed when canRetry => JobWorkflowActions.Retry,
            _ => JobWorkflowActions.None,
        };

        return new JobWorkflowRun
        {
            Id = instance.Id,
            Name = instance.Name,
            RootFunction = instance.RootFunction,
            Status = instance.Status,
            Revision = instance.Revision,
            EndReason = instance.EndReason,
            DeadlineAt = instance.DeadlineAt,
            TenantId = instance.TenantId,
            CorrelationId = instance.CorrelationId,
            CreatedAt = instance.CreatedAt,
            CompletedAt = instance.CompletedAt,
            PurgeAfter = instance.PurgeAfter,
            StepCounts = stepCounts,
            CompensationStepCounts = undoCounts,
            FailedCompensationJobIds = [.. failedUndos.Take(JobValueLimits.DefaultMaxFailedCompensationsInSummary)],
            TotalFailedCompensationCount = failedUndos.Count,
            HasMoreFailedCompensations = failedUndos.Count > JobValueLimits.DefaultMaxFailedCompensationsInSummary,
            WaivedCompensations = waived,
            AvailableActions = actions,
        };
    }

    private async Task<Dictionary<JobStatus, int>> _CountMembersAsync(
        JobsSession session,
        Guid workflowId,
        string condition,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var hint = JobsSqlHints.Seek(Tables, table.WorkflowIdIndex);
        await using var command = session.Command(
            $"SELECT {table.Status}, COUNT(*) FROM {table.Sql} {hint} WHERE {table.WorkflowId} = @workflowId "
                + $"AND {condition} GROUP BY {table.Status}"
        );
        var rows = await command
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                    (
                        Status: new JobsRowReader(reader).Enum<JobStatus>(),
                        Count: Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.ToDictionary(static row => row.Status, static row => row.Count);
    }

    // The undo jobs that ended without succeeding, in the order rollback scheduled them.
    private async Task<List<Guid>> _ReadFailedUndoIdsAsync(
        JobsSession session,
        Guid[] undoJobIds,
        CancellationToken cancellationToken
    )
    {
        if (undoJobIds.Length == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.CompensationRound}, {table.CompensationOrdinal} FROM {table.Sql} "
                + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.Status} IN "
                + $"({_Literal(JobStatus.Failed)}, {_Literal(JobStatus.Cancelled)}, {_Literal(JobStatus.Skipped)})"
        );
        var rows = await command
            .Ids("ids", undoJobIds)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (Id: row.Guid(), Round: row.NullableInt32() ?? 0, Ordinal: row.NullableInt32() ?? 0);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return
        [
            .. rows.OrderBy(static row => row.Round)
                .ThenBy(static row => row.Ordinal)
                .ThenBy(static row => row.Id)
                .Select(static row => row.Id),
        ];
    }

    #endregion

    #region Completion

    private async Task<WriteVerdict<WorkflowCompletionResult>> _CompleteWorkflowAsync(
        JobsSession session,
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

        if (instance is null)
        {
            return lost();
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var members = await _ReadCompletionMembersAsync(session, workflowId, cancellationToken).ConfigureAwait(false);
        List<Guid> prunedIds = [];

        if (members.Exists(static m => !ChainRunConditionRules.IsTerminal(m.Status)))
        {
            var deadlinePassed =
                instance is { Status: JobWorkflowStatus.Running, EndReason: null }
                && instance.DeadlineAt is { } deadlineAt
                && now >= deadlineAt
                && members.Exists(static m =>
                    m.CompensationForStepId is null && !ChainRunConditionRules.IsTerminal(m.Status)
                );

            if (deadlinePassed)
            {
                var locked = await _LockUnfinishedMembersAsync(session, workflowId, cancellationToken)
                    .ConfigureAwait(false);

                if (locked.Count > 0)
                {
                    // Branches no run condition can still reach are skipped, so a workflow that in fact succeeded is
                    // not failed for its deadline.
                    if (locked.TrueForAll(static m => m.Status == JobStatus.Idle))
                    {
                        prunedIds = await _PruneUnreachableMembersAsync(session, workflowId, now, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (prunedIds.Count == 0)
                    {
                        return await _ExpireWorkflowAsync(session, instance, completionRow, locked, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                members = await _ReadCompletionMembersAsync(session, workflowId, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (members.Exists(static m => !ChainRunConditionRules.IsTerminal(m.Status)))
            {
                if (
                    !await _ReleaseCompletionRowAsync(session, completionRow, dueAt: null, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return lost();
                }

                await _CloseSignalKeysForJobsAsync(session, prunedIds, cancellationToken).ConfigureAwait(false);

                return commit(WorkflowCompletionResult.Waiting);
            }
        }

        return instance.Status switch
        {
            JobWorkflowStatus.Running => await _CompleteRunningWorkflowAsync(
                    session,
                    instance,
                    completionRow,
                    members,
                    prunedIds,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false),
            JobWorkflowStatus.Compensating => await _AdvanceCompensationAsync(
                    session,
                    instance,
                    completionRow,
                    members,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false),
            _ => await _SettleCompletionRowAsync(session, completionRow, cancellationToken).ConfigureAwait(false)
                ? commit(new WorkflowCompletionResult { Settled = true })
                : lost(),
        };

        static WriteVerdict<WorkflowCompletionResult> lost()
        {
            return new(Commit: false, WorkflowCompletionResult.Lost);
        }

        static WriteVerdict<WorkflowCompletionResult> commit(WorkflowCompletionResult result)
        {
            return new(Commit: true, result);
        }
    }

    private async Task<WriteVerdict<WorkflowCompletionResult>> _ExpireWorkflowAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        FencedRow<Guid> completionRow,
        List<UnfinishedMember> lockedMembers,
        CancellationToken cancellationToken
    )
    {
        var drained = await _DrainWorkflowAsync(
                session,
                new WorkflowDrain(instance.Id, JobWorkflowEndReason.Deadline, RetryAttempt: 0)
                {
                    LockedInstance = instance,
                    CompletionRow = completionRow,
                    LockedMembers = lockedMembers,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!drained.Accepted)
        {
            return new(Commit: false, WorkflowCompletionResult.Lost);
        }

        return new(
            Commit: true,
            new WorkflowCompletionResult
            {
                InstanceTransitioned = drained.InstanceTransitioned && drained.FinalStatus is not null,
                Settled = drained.InstanceTransitioned && drained.PublishedCompensationRound is null,
                ReleasedWaiting = !drained.InstanceTransitioned,
                FinalStatus = drained.FinalStatus,
                RootFunction = drained.RootFunction,
                PublishedCompensationRound = drained.PublishedCompensationRound,
                WakeScheduler = drained.WakeScheduler,
                WorkflowChanged = true,
                CancelledMemberIds = drained.CancelledIds,
            }
        );
    }

    private async Task<WriteVerdict<WorkflowCompletionResult>> _CompleteRunningWorkflowAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        FencedRow<Guid> completionRow,
        List<CompletionMember> members,
        List<Guid> prunedIds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var forward = _ForwardProjections(members);
        var (outcome, resolvedEndReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
            instance.EndReason,
            instance.DeadlineAt,
            forward
        );
        // A workflow that succeeded has nothing to roll back, so its descriptors are never read.
        var descriptors =
            outcome == JobWorkflowStatus.Succeeded
                ? []
                : await _ReadWorkflowDescriptorsAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);

        if (descriptors.Exists(static d => d.IsArmed && d.State == JobCompensationDescriptorState.Pending))
        {
            var endReason = resolvedEndReason
                ?? (
                    outcome == JobWorkflowStatus.Cancelled
                        ? JobWorkflowEndReason.Cancellation
                        : JobWorkflowEndReason.Failure
                );
            var plan = JobWorkflowCompensationPlanner.PlanNextRound(forward, descriptors);

            if (plan.HasInvariantViolation)
            {
                if (!await _SettleCompletionRowAsync(session, completionRow, cancellationToken).ConfigureAwait(false))
                {
                    return new(Commit: false, WorkflowCompletionResult.Lost);
                }

                await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);
                await _FailCompensationAsync(
                        session,
                        instance,
                        endReason,
                        now,
                        targetJobId: null,
                        round: null,
                        plan.InvariantDiagnostic,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return new(Commit: true, new WorkflowCompletionResult { Settled = true });
            }

            if (
                !await _ReleaseCompletionRowAsync(session, completionRow, dueAt: now, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return new(Commit: false, WorkflowCompletionResult.Lost);
            }

            await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);
            await _StartCompensationAsync(
                    session,
                    instance,
                    endReason,
                    plan.ReadyDescriptors,
                    _StepNames(members),
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new(
                Commit: true,
                new WorkflowCompletionResult
                {
                    Settled = false,
                    PublishedCompensationRound = 1,
                    WakeScheduler = true,
                }
            );
        }

        if (!await _SettleCompletionRowAsync(session, completionRow, cancellationToken).ConfigureAwait(false))
        {
            return new(Commit: false, WorkflowCompletionResult.Lost);
        }

        var transitioned = await _FinishWorkflowAsync(
                session,
                instance,
                JobWorkflowStatus.Running,
                outcome,
                resolvedEndReason,
                round: null,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A failed workflow keeps its keys open for a retry, unless its deadline ended it.
        if (transitioned && (outcome != JobWorkflowStatus.Failed || resolvedEndReason == JobWorkflowEndReason.Deadline))
        {
            await _CloseSignalKeysForWorkflowAsync(session, instance.Id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _CloseSignalKeysForJobsAsync(session, prunedIds, cancellationToken).ConfigureAwait(false);
        }

        return new(
            Commit: true,
            new WorkflowCompletionResult
            {
                InstanceTransitioned = transitioned,
                Settled = true,
                FinalStatus = transitioned ? outcome : null,
                RootFunction = transitioned ? instance.RootFunction : null,
            }
        );
    }

    private async Task<WriteVerdict<WorkflowCompletionResult>> _AdvanceCompensationAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        FencedRow<Guid> completionRow,
        List<CompletionMember> members,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var descriptors = await _ReadWorkflowDescriptorsAsync(session, instance.Id, cancellationToken)
            .ConfigureAwait(false);
        var membersById = members.ToDictionary(static member => member.Id);
        var completed = new List<Guid>();
        Guid? failedUndoId = null;
        string? diagnostic = null;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.State != JobCompensationDescriptorState.Scheduled || descriptor.UndoJobId is not { } undoId)
            {
                continue;
            }

            if (!membersById.TryGetValue(undoId, out var undo))
            {
                failedUndoId ??= undoId;
                diagnostic ??= $"Undo job '{undoId:D}' is missing.";
            }
            else if (undo.Status is JobStatus.Succeeded or JobStatus.DueDone)
            {
                descriptor.State = JobCompensationDescriptorState.Completed;
                completed.Add(descriptor.Id);
            }
            else
            {
                failedUndoId ??= undoId;
                diagnostic ??= $"{undo.Function} ({undoId:D}): {undo.FailureFingerprint ?? undo.Status.ToString()}";
            }
        }

        var plan = failedUndoId is null
            ? JobWorkflowCompensationPlanner.PlanNextRound(_ForwardProjections(members), descriptors)
            : null;

        if (plan is { IsComplete: false, HasInvariantViolation: false })
        {
            var nextRound = instance.CurrentCompensationRound + 1;

            if (
                !await _ReleaseCompletionRowAsync(session, completionRow, dueAt: now, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return new(Commit: false, WorkflowCompletionResult.Lost);
            }

            await _SetDescriptorStateAsync(
                    session,
                    completed,
                    JobCompensationDescriptorState.Completed,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await _PublishNextCompensationRoundAsync(
                    session,
                    instance,
                    nextRound,
                    plan.ReadyDescriptors,
                    _StepNames(members),
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new(
                Commit: true,
                new WorkflowCompletionResult
                {
                    Settled = false,
                    PublishedCompensationRound = nextRound,
                    WakeScheduler = true,
                }
            );
        }

        if (!await _SettleCompletionRowAsync(session, completionRow, cancellationToken).ConfigureAwait(false))
        {
            return new(Commit: false, WorkflowCompletionResult.Lost);
        }

        await _SetDescriptorStateAsync(session, completed, JobCompensationDescriptorState.Completed, cancellationToken)
            .ConfigureAwait(false);

        if (plan is null || plan.HasInvariantViolation)
        {
            await _FailCompensationAsync(
                    session,
                    instance,
                    instance.EndReason,
                    now,
                    failedUndoId,
                    instance.CurrentCompensationRound,
                    plan is null ? diagnostic : plan.InvariantDiagnostic,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new(Commit: true, new WorkflowCompletionResult { Settled = true });
        }

        var transitioned = await _FinishWorkflowAsync(
                session,
                instance,
                JobWorkflowStatus.Compensating,
                JobWorkflowStatus.Compensated,
                instance.EndReason,
                instance.CurrentCompensationRound,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new(
            Commit: true,
            new WorkflowCompletionResult
            {
                InstanceTransitioned = transitioned,
                Settled = true,
                FinalStatus = transitioned ? JobWorkflowStatus.Compensated : null,
                RootFunction = transitioned ? instance.RootFunction : null,
            }
        );
    }

    // Moves a locked instance into a final status and records it. Returns false when it no longer matched.
    private static async Task<bool> _FinishWorkflowAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        JobWorkflowStatus expectedStatus,
        JobWorkflowStatus finalStatus,
        JobWorkflowEndReason? endReason,
        int? round,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var revision = instance.Revision + 1;

        if (
            !await session
                .UpdateInstanceStateAsync(
                    instance.Id,
                    expectedStatus,
                    finalStatus,
                    endReason,
                    instance.CurrentCompensationRound,
                    revision,
                    finalize: true,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = instance.Id,
                    Revision = revision,
                    Kind = JobWorkflowEventKind.Completed,
                    Status = finalStatus,
                    EndReason = endReason,
                    CompensationRound = round,
                    OccurredAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    private static async Task _FailCompensationAsync(
        JobsSession session,
        LockedWorkflowInstance instance,
        JobWorkflowEndReason? endReason,
        DateTimeOffset now,
        Guid? targetJobId,
        int? round,
        string? diagnostics,
        CancellationToken cancellationToken
    )
    {
        var revision = instance.Revision + 1;

        await session
            .UpdateInstanceStateAsync(
                instance.Id,
                instance.Status,
                JobWorkflowStatus.CompensationFailed,
                endReason,
                instance.CurrentCompensationRound,
                revision,
                finalize: false,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);
        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = instance.Id,
                    Revision = revision,
                    Kind = JobWorkflowEventKind.CompensationFailed,
                    Status = JobWorkflowStatus.CompensationFailed,
                    EndReason = endReason,
                    CompensationRound = round,
                    TargetJobId = targetJobId,
                    Diagnostics = diagnostics,
                    OccurredAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Ends the completion job's claim as succeeded and closes its attempt. Returns false when the claim was lost.
    private async Task<bool> _SettleCompletionRowAsync(
        JobsSession session,
        FencedRow<Guid> completionRow,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        string? holder;

        await using (var query = session.Command($"SELECT {table.LeaseHolder} FROM {table.Sql} WHERE {table.Id} = @id"))
        {
            holder = await query
                .Guid("id", completionRow.Key)
                .ReadFirstAsync(static reader => new JobsRowReader(reader).NullableString(), cancellationToken)
                .ConfigureAwait(false);
        }

        var set = JobsRowSet.For(Tables, table);
        set.Expression(table.Status, _Literal(JobStatus.Succeeded))
            .Null(table.AttemptStartedAt)
            .Now(table.ExecutedAt)
            .Now(table.UpdatedAt);

        var settled = await FencedRows
            .SettleAsync(
                leases,
                session.Connection,
                session.Transaction,
                JobsClaimedWrite.On(leases, completionRow),
                set.ToWrite(),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (settled != LeaseSettlementStatus.Settled)
        {
            return false;
        }

        await JobsAttemptLedger
            .CloseAsync(
                session,
                Tables.TimeJobAttempts,
                [(completionRow.Key, holder)],
                _StoreAttemptEnd(JobAttemptOutcome.Succeeded, reason: null),
                insertWhenMissing: true,
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    // Hands the completion job back. With a due instant it also starts over, for the next rollback round.
    private async Task<bool> _ReleaseCompletionRowAsync(
        JobsSession session,
        FencedRow<Guid> completionRow,
        DateTimeOffset? dueAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        var set = JobsRowSet.For(Tables, table);
        set.Expression(table.Status, _Literal(JobStatus.Idle)).Now(table.UpdatedAt);

        if (dueAt is { } due)
        {
            set.Expression(table.RetryCount, "0")
                .Value(table.ScheduledAt, (command, name) => command.Instant(name, due));
        }

        var released = await FencedRows
            .ReleaseAsync(
                leases,
                session.Connection,
                session.Transaction,
                JobsClaimedWrite.On(leases, completionRow),
                set.ToWrite(),
                cancellationToken
            )
            .ConfigureAwait(false);

        return released == LeaseSettlementStatus.Released;
    }

    private async Task<List<CompletionMember>> _ReadCompletionMembersAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ParentId}, {table.RunCondition}, {table.DecisionPath}, "
                + $"{table.SelectedDecisionPath}, {table.JoinId}, {table.JoinPolicy}, {table.Status}, "
                + $"{table.SkippedReason}, {table.ExecutedAt}, {table.Function}, {table.StepName}, "
                + $"{table.FailureFingerprint}, {table.CompensationForStepId} FROM {table.Sql} "
                + $"WHERE {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
        );

        return await command
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new CompletionMember(
                        Id: row.Guid(),
                        ParentId: row.NullableGuid(),
                        RunCondition: row.NullableEnum<RunCondition>(),
                        DecisionPath: row.NullableString(),
                        SelectedDecisionPath: row.NullableString(),
                        JoinId: row.NullableGuid(),
                        JoinPolicy: row.NullableEnum<JoinPolicy>(),
                        Status: row.Enum<JobStatus>(),
                        SkippedReason: row.NullableString(),
                        ExecutedAt: row.NullableInstant(),
                        Function: row.String(),
                        StepName: row.NullableString(),
                        FailureFingerprint: row.NullableString(),
                        CompensationForStepId: row.NullableGuid()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static List<WorkflowMemberProjection> _ForwardProjections(List<CompletionMember> members)
    {
        return
        [
            .. members
                .Where(static member => member.CompensationForStepId is null)
                .Select(static member => new WorkflowMemberProjection
                {
                    Id = member.Id,
                    ParentId = member.ParentId,
                    RunCondition = member.RunCondition,
                    JoinId = member.JoinId,
                    JoinPolicy = member.JoinPolicy,
                    Status = member.Status,
                    SkippedReason = member.SkippedReason,
                    ExecutedAt = member.ExecutedAt,
                }),
        ];
    }

    private static Dictionary<Guid, string?> _StepNames(List<CompletionMember> members)
    {
        return members.ToDictionary(static member => member.Id, static member => member.StepName);
    }

    // Forward members that have not ended, locked in id order.
    private async Task<List<UnfinishedMember>> _LockUnfinishedMembersAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var hint = Tables.IsSqlServer ? $"WITH (UPDLOCK, INDEX({table.WorkflowIdIndex}), FORCESEEK)" : string.Empty;
        var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.Status}, {table.CancelRequested} FROM {table.Sql} {hint} "
                + $"WHERE {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}' "
                + $"AND {table.CompensationForStepId} IS NULL AND {table.Status} IN ({_Literal(JobStatus.Idle)}, "
                + $"{_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)}) "
                + $"ORDER BY {table.Id} {lockClause}"
        );

        return await command
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new UnfinishedMember(row.Guid(), row.Enum<JobStatus>(), row.Boolean());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Skips the idle branches no run condition can still reach. Their signal keys close after the completion row is
    // written, which keeps the lock order.
    private async Task<List<Guid>> _PruneUnreachableMembersAsync(
        JobsSession session,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var members = await _ReadCompletionMembersAsync(session, workflowId, cancellationToken).ConfigureAwait(false);
        List<CompletionMember> forward = [.. members.Where(static member => member.CompensationForStepId is null)];
        var unreachable = JobWorkflowOutcomeEvaluator.FindAllUnreachableIdleForwardMembers(
            forward,
            static m => m.Id,
            static m => m.ParentId,
            static m => m.RunCondition,
            static m => m.DecisionPath,
            static m => m.SelectedDecisionPath,
            static m => m.Status
        );

        if (unreachable is null)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        var pruned = new List<Guid>(unreachable.Count);

        foreach (var group in unreachable.GroupBy(static member => member.SkipReason, StringComparer.Ordinal))
        {
            foreach (var chunk in group.Select(static member => member.Id).Chunk(_IdChunkSize))
            {
                var reason = group.Key;
                var set = JobsRowSet.For(Tables, table);
                var at = set.Parameter((command, name) => command.Instant(name, now));
                set.Expression(table.Status, _Literal(JobStatus.Skipped))
                    .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
                    .Null(table.AttemptStartedAt)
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
                pruned.AddRange(chunk);
            }
        }

        return pruned;
    }

    #endregion

    #region Dispatch grace

    private async Task<WorkflowDispatchGraceSweepResult> _SweepDispatchGraceAsync(
        JobsSession session,
        TimeSpan dispatchGrace,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var cutoff = now - dispatchGrace;
        var clock = Tables.IsSqlite ? "@now" : SqlDialectTokens.Now;
        // The status and flag literals let each engine match the filtered dispatch-grace index.
        var overdue =
            $"{table.WorkflowId} IS NOT NULL AND {table.EligibleAt} IS NOT NULL AND {table.EligibleAt} <= @cutoff "
            + $"AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}) "
            + $"AND {table.CancelRequested} = {Tables.False} AND {table.SignalName} IS NULL "
            + $"AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}' "
            + $"AND NOT ({table.LeaseState} = {_ActiveLease} AND {table.LeaseExpiresAt} IS NOT NULL "
            + $"AND {table.LeaseExpiresAt} > {clock}) "
            + $"AND NOT ({table.RetryCount} > 0 AND {table.ScheduledAt} IS NOT NULL AND {table.ScheduledAt} > {clock})";

        void bindClock(JobsCommand command)
        {
            command.Instant("cutoff", cutoff);

            if (Tables.IsSqlite)
            {
                command.Instant("now", now);
            }
        }

        var (top, take) = Tables.IsSqlServer ? ("TOP (@take) ", string.Empty) : (string.Empty, " LIMIT @take");
        List<OverdueMember> candidates;

        await using (
            var query = session.Command(
                $"SELECT {top}{table.Id}, {table.WorkflowId}, {table.Function}, {table.JoinId}, {table.ParentId}, "
                    + $"{table.LeaseHolder} FROM {table.Sql} WHERE {overdue} "
                    + $"ORDER BY {table.EligibleAt}, {table.Id}{take}"
            )
        )
        {
            bindClock(query);
            candidates = await query
                .Int32("take", maxBatchSize)
                .ReadAsync(
                    static reader =>
                    {
                        var row = new JobsRowReader(reader);

                        return new OverdueMember(
                            Id: row.Guid(),
                            WorkflowId: row.Guid(),
                            Function: row.String(),
                            JoinId: row.NullableGuid(),
                            ParentId: row.NullableGuid(),
                            LeaseHolder: row.NullableString()
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return default;
        }

        foreach (var workflowId in candidates.Select(static c => c.WorkflowId).Distinct().Order())
        {
            await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);
        }

        var hint = Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
        var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;
        HashSet<Guid> still;

        // The members are locked, and judged again, only after their instances.
        await using (
            var relock = session.Command(
                $"SELECT {table.Id} FROM {table.Sql} {hint} "
                    + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {overdue} "
                    + $"ORDER BY {table.Id} {lockClause}"
            )
        )
        {
            bindClock(relock);
            var locked = await relock
                .Ids("ids", candidates.ConvertAll(static c => c.Id))
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
            still = [.. locked];
        }

        List<OverdueMember> failed = [.. candidates.Where(c => still.Contains(c.Id))];

        if (failed.Count == 0)
        {
            return default;
        }

        var grace = dispatchGrace.ToString("c", CultureInfo.InvariantCulture);

        foreach (var group in failed.GroupBy(static member => member.Function, StringComparer.Ordinal))
        {
            var message =
                $"Workflow member '{group.Key}' was not claimed within the configured dispatch grace ({grace}).";
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, now));
            set.Expression(table.Status, _Literal(JobStatus.Failed))
                .Expression(table.ExecutedAt, at)
                .Value(table.ExceptionMessage, (command, name) => command.Text(name, message))
                .Value(table.FailureFingerprint, static (command, name) =>
                    command.Text(name, JobFailureFingerprints.DispatchGraceExpired)
                )
                .Null(table.AttemptStartedAt)
                .Null(table.IncompatibleBackoffUntil)
                .Expression(table.UpdatedAt, at)
                .EndLease(table, RowLeaseState.Revoked);
            Guid[] ids = [.. group.Select(static member => member.Id)];

            await using (
                var update = session.Command(
                    $"""
                    UPDATE {table.Sql}
                    SET {set.Assignments()}
                    WHERE {set.InIds(table.Id, ids)}
                    """
                )
            )
            {
                set.Bind(update);
                await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }

            await JobsAttemptLedger
                .CloseAsync(
                    session,
                    Tables.TimeJobAttempts,
                    [.. group.Select(static member => (member.Id, member.LeaseHolder))],
                    new JobAttemptEnd
                    {
                        Outcome = JobAttemptOutcome.Failed,
                        EndedAt = now,
                        ExceptionMessage = message,
                        FailureFingerprint = JobFailureFingerprints.DispatchGraceExpired,
                    },
                    insertWhenMissing: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        Guid[] failedIds = [.. failed.Select(static member => member.Id)];
        HashSet<Guid> workflowIds = [.. failed.Select(static member => member.WorkflowId)];
        var deferredSkipped = new List<Guid>();

        await _SettleUntimedChildrenOfEndedRowsAsync(session, failedIds, deferredSkipped).ConfigureAwait(false);
        await _BringFutureWorkflowCompletionsForwardAsync(session, workflowIds, cancellationToken)
            .ConfigureAwait(false);
        await _OnPrunedRowsSkippedAsync(session, deferredSkipped, closeSignalKeys: true, cancellationToken)
            .ConfigureAwait(false);

        return new WorkflowDispatchGraceSweepResult
        {
            FailedCount = failedIds.Length,
            FailedMemberIds = failedIds,
            AffectedJoinFanOutIds =
            [
                .. failed
                    .Where(static member => member.JoinId is not null && member.ParentId is not null)
                    .Select(static member => member.ParentId!.Value)
                    .Distinct(),
            ],
            AffectedWorkflowIds = [.. workflowIds],
        };
    }

    #endregion

    #region Purge

    private Task<List<WorkflowPurgeCandidate>> _ReadPurgeCandidatesAsync(
        WorkflowPurgeCandidate? after,
        int take,
        CancellationToken cancellationToken
    )
    {
        return _runner.ReadAsync(
            "jobs.read-expired-workflows",
            async (session, ct) =>
            {
                var table = Tables.WorkflowInstances;
                var clock = Tables.IsSqlite ? "@now" : SqlDialectTokens.Now;
                var finalStatuses = string.Join(
                    ", ",
                    Enum.GetValues<JobWorkflowStatus>().Where(static status => status.IsFinal()).Select(_Literal)
                );
                var cursor = after is null
                    ? string.Empty
                    : $"AND {table.PurgeAfter} >= @after AND ({table.PurgeAfter} > @after OR {table.Id} > @afterId) ";
                var (top, limit) = Tables.IsSqlServer ? ("TOP (@take) ", string.Empty) : (string.Empty, " LIMIT @take");

                await using var command = session.Command(
                    $"SELECT {top}{table.Id}, {table.Revision}, {table.PurgeAfter} "
                        + $"FROM {table.Sql} {JobsSqlHints.SkipLocked(Tables)} "
                        + $"WHERE {table.PurgeAfter} IS NOT NULL AND {table.PurgeAfter} <= {clock} "
                        + $"AND {table.Status} IN ({finalStatuses}) {cursor}"
                        + $"ORDER BY {table.PurgeAfter}, {table.Id}{limit}"
                );
                command.Int32("take", take);

                if (Tables.IsSqlite)
                {
                    command.Instant("now", timeProvider.GetUtcNow());
                }

                if (after is { } previous)
                {
                    command.Instant("after", previous.PurgeAfter).Guid("afterId", previous.Id);
                }

                return await command
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new WorkflowPurgeCandidate(row.Guid(), row.Int64(), row.Instant());
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    // Deletes one expired workflow in its own transaction, or leaves it whole.
    private Task<bool> _PurgeWorkflowAsync(WorkflowPurgeCandidate candidate, CancellationToken cancellationToken)
    {
        return _runner.TransactionAsync(
            "jobs.purge-workflow",
            async (session, ct) =>
            {
                var instance = await session.LockInstanceAsync(candidate.Id, ct).ConfigureAwait(false);

                if (instance is null || !instance.Status.IsFinal() || instance.Revision != candidate.Revision)
                {
                    return false;
                }

                var now = await _StoreNowAsync(session, ct).ConfigureAwait(false);

                if (instance.PurgeAfter is not { } purgeAfter || purgeAfter > now)
                {
                    return false;
                }

                var members = await _LockPurgeMembersAsync(session, candidate.Id, ct).ConfigureAwait(false);

                if (
                    members.Exists(member =>
                        !ChainRunConditionRules.IsTerminal(member.Status)
                        || (member.LeaseState == RowLeaseState.Active && member.LeaseExpiresAt > now)
                        || member.BusinessKey is not null
                    )
                )
                {
                    logger.WorkflowPurgeSkippedActiveMember(candidate.Id);

                    return false;
                }

                var table = Tables.TimeJobs;
                var hint = Tables.IsSqlServer ? "WITH (UPDLOCK, ROWLOCK)" : string.Empty;
                var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;
                List<Guid> completionIds;

                await using (
                    var command = session.Command(
                        $"SELECT {table.Id} FROM {table.Sql} {hint} WHERE {table.WorkflowId} = @workflowId "
                            + $"AND {table.Function} = '{JobContract.WorkflowCompletionFunction}' {lockClause}"
                    )
                )
                {
                    completionIds = await command
                        .Guid("workflowId", candidate.Id)
                        .ReadAsync(static reader => reader.GetGuid(0), ct)
                        .ConfigureAwait(false);
                }

                // Children go before the parents they reference.
                Guid[] memberIds = [.. _DeepestFirst(members)];

                foreach (var chunk in memberIds.Chunk(_IdChunkSize))
                {
                    await _DeleteTimeJobRowsAsync(session, chunk, ct).ConfigureAwait(false);
                }

                if (completionIds.Count > 0)
                {
                    await _DeleteTimeJobRowsAsync(session, [.. completionIds], ct).ConfigureAwait(false);
                }

                await _DeleteOwnerValuesAsync(session, JobValueOwnerKind.TimeJob, [.. memberIds, .. completionIds], ct)
                    .ConfigureAwait(false);
                await _DeleteWorkflowRecordsAsync(session, [candidate.Id], ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken
        );
    }

    private async Task<List<PurgeMember>> _LockPurgeMembersAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var hint = Tables.IsSqlServer ? $"WITH (UPDLOCK, INDEX({table.WorkflowIdIndex}), FORCESEEK)" : string.Empty;
        var lockClause = Tables.IsPostgreSql ? "FOR UPDATE" : string.Empty;
        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ParentId}, {table.Status}, {table.LeaseState}, {table.LeaseExpiresAt}, "
                + $"{table.BusinessKey} FROM {table.Sql} {hint} WHERE {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}' "
                + $"ORDER BY {table.Id} {lockClause}"
        );

        return await command
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new PurgeMember(
                        Id: row.Guid(),
                        ParentId: row.NullableGuid(),
                        Status: row.Enum<JobStatus>(),
                        LeaseState: (RowLeaseState)row.Int16(),
                        LeaseExpiresAt: row.NullableInstant(),
                        BusinessKey: row.NullableString()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static IEnumerable<Guid> _DeepestFirst(List<PurgeMember> members)
    {
        var byId = members.ToDictionary(static member => member.Id);

        return members.OrderByDescending(depth).Select(static member => member.Id);

        int depth(PurgeMember member)
        {
            var levels = 0;

            while (member.ParentId is { } parentId && byId.TryGetValue(parentId, out var parent) && levels < byId.Count)
            {
                member = parent;
                levels++;
            }

            return levels;
        }
    }

    private static bool _AbortsPurgePass(Exception exception, CancellationToken cancellationToken)
    {
        if (RelationalTransientFaults.IsTransient(exception, cancellationToken))
        {
            return true;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }
        }

        // A client command timeout is not transient, because the statement may still commit, but it still ends the pass.
        return RelationalFaults.FindDatabaseException(exception) is DbException database
            && (
                database.SqlState is "57014" or "55P03"
                || RelationalFaults.GetSqlServerErrorNumbers(database).Contains(-2)
            );
    }

    #endregion

    private readonly record struct WriteVerdict<T>(bool Commit, T Result);

#pragma warning disable CA1032, CA1064, RCS1194 // A private control-flow signal that never leaves the write that throws it.
    private sealed class WorkflowWriteRefusedException : Exception;
#pragma warning restore CA1032, CA1064, RCS1194

    private sealed record WorkflowWrite(
        JobWorkflowInstanceEntity Instance,
        DateTimeOffset? AuthoredDeadlineAt,
        TimeSpan? DeadlineDuration,
        TimeJobEntity Root,
        TimeJobEntity CompletionJob,
        List<TimeJobEntity> Rows,
        List<TimeJobEntity> Waits,
        IReadOnlyList<JobCompensationDescriptorEntity> StaticCompensations,
        TimeJobDueTimeSeeder? Seeder
    );

    private sealed record CompletionMember(
        Guid Id,
        Guid? ParentId,
        RunCondition? RunCondition,
        string? DecisionPath,
        string? SelectedDecisionPath,
        Guid? JoinId,
        JoinPolicy? JoinPolicy,
        JobStatus Status,
        string? SkippedReason,
        DateTimeOffset? ExecutedAt,
        string Function,
        string? StepName,
        string? FailureFingerprint,
        Guid? CompensationForStepId
    );

    private sealed record UnfinishedMember(Guid Id, JobStatus Status, bool CancelRequested);

    private sealed record OverdueMember(
        Guid Id,
        Guid WorkflowId,
        string Function,
        Guid? JoinId,
        Guid? ParentId,
        string? LeaseHolder
    );

    private sealed record WorkflowPurgeCandidate(Guid Id, long Revision, DateTimeOffset PurgeAfter);

    private sealed record PurgeMember(
        Guid Id,
        Guid? ParentId,
        JobStatus Status,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt,
        string? BusinessKey
    );
}

internal static partial class RelationalJobPersistenceProviderLog
{
    [LoggerMessage(
        EventId = 3003,
        EventName = "WorkflowPurgeRowFailed",
        Level = LogLevel.Warning,
        Message = "Skipping expired workflow {WorkflowId} after a non-transient purge error; later expired workflows "
            + "in the pass will still be processed."
    )]
    public static partial void WorkflowPurgeRowFailed(this ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(
        EventId = 3004,
        EventName = "WorkflowPurgeSkippedActiveMember",
        Level = LogLevel.Warning,
        Message = "Skipping expired workflow {WorkflowId} because one of its rows is still non-terminal, holds a live "
            + "lease, or carries a business key."
    )]
    public static partial void WorkflowPurgeSkippedActiveMember(this ILogger logger, Guid workflowId);
}
