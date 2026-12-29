// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// Workflow deadlines: when the scheduler next has to look, claiming the completion job of an overdue workflow, and
/// settling a member whose claim outlived the deadline.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    // Retry backoff lives on the completion row, so the peek reads only this many of the earliest backed-off ones.
    private const int _MaxBackedOffDeadlinePeekScan = 64;

    public async Task<WorkflowDeadlinePeek> GetNextWorkflowDeadlineAsync(CancellationToken cancellationToken = default)
    {
        return await _runner
            .ReadAsync("jobs.peek-workflow-deadline", _PeekWorkflowDeadlineAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    public async IAsyncEnumerable<TimeJobEntity> ClaimExpiredWorkflowCompletionsAsync(
        int maxBatchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        var claimed = await _runner
            .TransactionAsync(
                "jobs.claim-expired-completions",
                (session, ct) => _ClaimExpiredCompletionsAsync(session, maxBatchSize, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var job in claimed)
        {
            yield return job;
        }
    }

    public Task<Guid[]> SettleDeadlineExpiredMemberAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNull(leasedDescendants);

        return _runner.TransactionAsync(
            "jobs.settle-deadline-expired-member",
            (session, ct) => _SettleDeadlineExpiredMemberAsync(session, row, leasedDescendants, workflowId, ct),
            cancellationToken
        );
    }

    #region Peek

    private async Task<WorkflowDeadlinePeek> _PeekWorkflowDeadlineAsync(
        JobsSession session,
        CancellationToken cancellationToken
    )
    {
        var sql = Tables.IsSqlServer ? _SqlServerDeadlinePeek() : _DeadlinePeek();

        await using var command = session.Command(sql);

        if (Tables.IsSqlite)
        {
            command.Instant("now", timeProvider.GetUtcNow());
        }

        var rows = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (Now: row.Instant(), ReadyDue: row.NullableInstant(), BackedOffDue: row.NullableInstant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return WorkflowDeadlinePeek.None;
        }

        var (now, readyDue, backedOffDue) = rows[0];

        if (readyDue <= now)
        {
            return new WorkflowDeadlinePeek
            {
                StoreNow = now,
                NextWakeAt = now,
                HasDueExpired = true,
            };
        }

        return new WorkflowDeadlinePeek
        {
            StoreNow = now,
            NextWakeAt =
                backedOffDue is not null && (readyDue is null || backedOffDue < readyDue) ? backedOffDue : readyDue,
            HasDueExpired = false,
        };
    }

    // The completion rows nobody is running, joined to the running workflows that carry a deadline.
    private string _DeadlineCompletionSource(string workflow, string job, string workflowHint, string jobHint)
    {
        var instances = Tables.WorkflowInstances;
        var table = Tables.TimeJobs;
        var join = Tables.IsSqlServer ? "INNER LOOP JOIN" : "INNER JOIN";

        return $"""
            FROM {instances.Sql} AS {workflow} {workflowHint}
            {join} {table.Sql} AS {job} {jobHint}
                ON {job}.{table.WorkflowId} = {workflow}.{instances.Id}
               AND {job}.{table.Function} = '{JobContract.WorkflowCompletionFunction}'
            """;
    }

    private string _DeadlineCompletionIdle(string workflow, string job, string now)
    {
        var instances = Tables.WorkflowInstances;
        var table = Tables.TimeJobs;

        return $"""
            {workflow}.{instances.Status} = {_Literal(JobWorkflowStatus.Running)}
            AND {workflow}.{instances.EndReason} IS NULL
            AND {workflow}.{instances.DeadlineAt} IS NOT NULL
            AND ({job}.{table.Status} = {_Literal(JobStatus.Idle)}
                 OR ({job}.{table.Status} = {_Literal(JobStatus.Queued)}
                     AND NOT ({job}.{table.LeaseState} = {_ActiveLease} AND {job}.{table.LeaseExpiresAt} > {now})))
            """;
    }

    private string _DeadlineCompletionNotBackedOff(string job, string now)
    {
        var table = Tables.TimeJobs;

        return $"({job}.{table.RetryCount} = 0 OR {job}.{table.ScheduledAt} IS NULL OR {job}.{table.ScheduledAt} <= {now})";
    }

    private string _DeadlineCompletionBackedOff(string job, string now)
    {
        var table = Tables.TimeJobs;

        return $"{job}.{table.RetryCount} > 0 AND {job}.{table.ScheduledAt} IS NOT NULL AND {job}.{table.ScheduledAt} > {now}";
    }

    // One statement for PostgreSQL and SQLite: the earliest deadline that is claimable now or later, and, when none is
    // due, the earliest moment a backed-off completion becomes claimable.
    private string _DeadlinePeek()
    {
        var instances = Tables.WorkflowInstances;
        var table = Tables.TimeJobs;
        // Named directly: a statement with its own WITH clause cannot also carry the dialect's clock token, which adds one.
        var clock = Tables.IsSqlite ? "@now" : "clock_timestamp()";
        var greatest = Tables.IsSqlite ? "MAX" : "GREATEST";
        const string now = "(SELECT now FROM clock)";
        const string ready = "(SELECT due FROM ready)";

        return $"""
            WITH clock AS (SELECT {clock} AS now),
            ready AS (
                SELECT wf.{instances.DeadlineAt} AS due
                {_DeadlineCompletionSource("wf", "t", string.Empty, string.Empty)}
                WHERE {_DeadlineCompletionIdle("wf", "t", now)}
                  AND {_DeadlineCompletionNotBackedOff("t", now)}
                ORDER BY wf.{instances.DeadlineAt}, wf.{instances.Id}
                LIMIT 1
            ),
            backed_off AS (
                SELECT MIN({greatest}(sub.deadline_at, sub.scheduled_at)) AS due
                FROM (
                    SELECT wf2.{instances.DeadlineAt} AS deadline_at, t2.{table.ScheduledAt} AS scheduled_at
                    {_DeadlineCompletionSource("wf2", "t2", string.Empty, string.Empty)}
                    WHERE ({ready} IS NULL OR {ready} > {now})
                      AND {_DeadlineCompletionIdle("wf2", "t2", now)}
                      AND ({ready} IS NULL OR wf2.{instances.DeadlineAt} < {ready})
                      AND {_DeadlineCompletionBackedOff("t2", now)}
                    ORDER BY wf2.{instances.DeadlineAt}, wf2.{instances.Id}
                    LIMIT {_MaxBackedOffDeadlinePeekScan.ToString(CultureInfo.InvariantCulture)}
                ) AS sub
            )
            SELECT clock.now, {ready}, (SELECT due FROM backed_off)
            FROM clock;
            """;
    }

    // READPAST skips a workflow, and a completion row, that an open transaction holds, and the seek keeps the lookup off
    // the other jobs' rows. The completion this peek's scheduler has just claimed locks its row and then the workflow's
    // deadline index entry, which the peek holds during the lookup, so a lookup that waits deadlocks with it.
    private string _SqlServerDeadlinePeek()
    {
        var instances = Tables.WorkflowInstances;
        var table = Tables.TimeJobs;
        var skipLocked = JobsSqlHints.SkipLocked(Tables);
        var byWorkflow = JobsSqlHints.SkipLocked(Tables, table.WorkflowIdIndex);
        const string now = SqlDialectTokens.Now;

        return $"""
            DECLARE @readyDue datetimeoffset(7) = NULL;
            DECLARE @backedOffDue datetimeoffset(7) = NULL;

            SELECT TOP (1) @readyDue = wf.{instances.DeadlineAt}
            {_DeadlineCompletionSource("wf", "t", skipLocked, byWorkflow)}
            WHERE {_DeadlineCompletionIdle("wf", "t", now)}
              AND {_DeadlineCompletionNotBackedOff("t", now)}
            ORDER BY wf.{instances.DeadlineAt}, wf.{instances.Id};

            IF @readyDue IS NULL OR @readyDue > {now}
            BEGIN
                SELECT @backedOffDue = MIN(
                    CASE WHEN sub.scheduled_at > sub.deadline_at THEN sub.scheduled_at ELSE sub.deadline_at END
                )
                FROM (
                    SELECT TOP ({_MaxBackedOffDeadlinePeekScan.ToString(CultureInfo.InvariantCulture)})
                        wf2.{instances.DeadlineAt} AS deadline_at, t2.{table.ScheduledAt} AS scheduled_at
                    {_DeadlineCompletionSource("wf2", "t2", skipLocked, byWorkflow)}
                    WHERE {_DeadlineCompletionIdle("wf2", "t2", now)}
                      AND (@readyDue IS NULL OR wf2.{instances.DeadlineAt} < @readyDue)
                      AND {_DeadlineCompletionBackedOff("t2", now)}
                    ORDER BY wf2.{instances.DeadlineAt}, wf2.{instances.Id}
                ) AS sub;
            END

            SELECT {now}, @readyDue, @backedOffDue;
            """;
    }

    #endregion

    #region Claim

    private async Task<List<TimeJobEntity>> _ClaimExpiredCompletionsAsync(
        JobsSession session,
        int maxBatchSize,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var candidateIds = await _SelectExpiredCompletionIdsAsync(session, maxBatchSize, cancellationToken)
            .ConfigureAwait(false);

        if (candidateIds.Count == 0)
        {
            return [];
        }

        var table = Tables.TimeJobs;
        var instances = Tables.WorkflowInstances;
        var now = Tables.IsSqlite ? "@deadlineNow" : SqlDialectTokens.Now;
        var hostNow = Tables.IsSqlite ? timeProvider.GetUtcNow() : default;
        var hint = Tables.IsSqlServer ? "WITH (NOLOCK)" : string.Empty;

        // The grant re-checks everything the selection saw, so two nodes or a concurrent cancellation never both win.
        var condition =
            $"({table.Status} = {_Literal(JobStatus.Idle)} OR {table.Status} = {_Literal(JobStatus.Queued)}) "
            + $"AND {table.Function} = '{JobContract.WorkflowCompletionFunction}' "
            + $"AND ({table.RetryCount} = 0 OR {table.ScheduledAt} IS NULL OR {table.ScheduledAt} <= {now}) "
            + $"AND EXISTS (SELECT 1 FROM {instances.Sql} AS wf_exp {hint} "
            + $"WHERE wf_exp.{instances.Id} = {table.WorkflowId} "
            + $"AND wf_exp.{instances.Status} = {_Literal(JobWorkflowStatus.Running)} "
            + $"AND wf_exp.{instances.EndReason} IS NULL "
            + $"AND wf_exp.{instances.DeadlineAt} IS NOT NULL "
            + $"AND wf_exp.{instances.DeadlineAt} <= {now})";

        var granted = await JobsLeaseGrant
            .GrantAsync(
                session,
                table,
                candidateIds,
                condition,
                deadline: null,
                LeaseDuration,
                owner,
                reclaimOwn: false,
                supersededBefore: null,
                assignments: $"{table.Status} = {_Literal(JobStatus.Queued)}, {table.UpdatedAt} = {SqlDialectTokens.Now}",
                Tables.IsSqlite ? command => command.Instant("deadlineNow", hostNow) : null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return [];
        }

        var stored = await _ReadTimeJobsByIdAsync(
                session,
                [.. granted.Select(static grant => grant.Id)],
                cancellationToken
            )
            .ConfigureAwait(false);
        var grants = granted.ToDictionary(static grant => grant.Id);
        var claimed = new List<TimeJobEntity>(granted.Count);

        // In candidate order: the earliest deadline first.
        foreach (var id in candidateIds)
        {
            if (!grants.TryGetValue(id, out var grant) || !stored.TryGetValue(id, out var job))
            {
                continue;
            }

            job.Status = JobStatus.Queued;
            job.Lease = new RowLeaseSnapshot(
                grant.Generation,
                RowLeaseState.Active,
                grant.ExpiresAt,
                owner,
                grant.TakeoverCount
            );
            claimed.Add(job);
        }

        return claimed;
    }

    private async Task<List<Guid>> _SelectExpiredCompletionIdsAsync(
        JobsSession session,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var instances = Tables.WorkflowInstances;
        var table = Tables.TimeJobs;
        var now = Tables.IsSqlServer ? SqlDialectTokens.Now : "(SELECT now FROM clock)";
        var where = $"""
            WHERE {_DeadlineCompletionIdle("wf", "t", now)}
              AND wf.{instances.DeadlineAt} <= {now}
              AND {_DeadlineCompletionNotBackedOff("t", now)}
            ORDER BY wf.{instances.DeadlineAt}, wf.{instances.Id}
            """;

        // The completion row is locked here and skipped when held, so two nodes never select the same one.
        var sql = Tables.IsSqlServer
            ? $"""
                SELECT TOP (@limit) t.{table.Id}
                FROM {instances.Sql} AS wf WITH (READPAST, READCOMMITTEDLOCK)
                INNER JOIN {table.Sql} AS t WITH (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                    ON t.{table.WorkflowId} = wf.{instances.Id}
                   AND t.{table.Function} = '{JobContract.WorkflowCompletionFunction}'
                {where};
                """
            : $"""
                WITH clock AS (SELECT {(Tables.IsSqlite ? "@now" : "clock_timestamp()")} AS now)
                SELECT t.{table.Id}
                {_DeadlineCompletionSource("wf", "t", string.Empty, string.Empty)}
                {where}
                LIMIT @limit {(Tables.IsSqlite ? string.Empty : "FOR UPDATE OF t SKIP LOCKED")};
                """;

        await using var command = session.Command(sql);

        if (Tables.IsSqlite)
        {
            command.Instant("now", timeProvider.GetUtcNow());
        }

        return await command
            .Int32("limit", maxBatchSize)
            .ReadAsync(static reader => new JobsRowReader(reader).Guid(), cancellationToken)
            .ConfigureAwait(false);
    }

    #endregion

    #region Settle

    // Cancels the overdue step and the untimed descendants claimed with it, each under its own lease.
    private async Task<Guid[]> _SettleDeadlineExpiredMemberAsync(
        JobsSession session,
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (instance?.DeadlineAt is not { } deadlineAt || now < deadlineAt)
        {
            return [];
        }

        var rows = new Dictionary<Guid, FencedRow<Guid>>(leasedDescendants.Length + 1) { [row.Key] = row };

        foreach (var descendant in leasedDescendants)
        {
            rows.TryAdd(descendant.Key, descendant);
        }

        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        var settledIds = new List<Guid>(rows.Count);

        // In id order, the order every writer of several members takes them in.
        foreach (var target in rows.Values.OrderBy(static target => target.Key))
        {
            var set = JobsRowSet.For(Tables, table);
            var at = set.Parameter((command, name) => command.Instant(name, now));
            set.Expression(table.Status, _Literal(JobStatus.Cancelled))
                .Expression(table.CancelRequested, Tables.True)
                .Null(table.AttemptStartedAt)
                .Expression(table.ExecutedAt, at)
                .Expression(table.UpdatedAt, at)
                .Expression(table.CancelRequestedAt, $"COALESCE({table.CancelRequestedAt}, {at})");
            var workflow = set.Parameter((command, name) => command.Guid(name, workflowId));
            var condition =
                $"{table.WorkflowId} = {workflow} AND {table.CompensationForStepId} IS NULL "
                + $"AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}' "
                + $"AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, "
                + $"{_Literal(JobStatus.InProgress)})";

            var settlement = await FencedRows
                .SettleAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    JobsClaimedWrite.On(leases, target),
                    set.ToWrite(condition),
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (settlement.IsAccepted)
            {
                settledIds.Add(target.Key);
            }
        }

        if (settledIds.Count == 0)
        {
            return [];
        }

        // Closes an attempt the run had already opened, without inventing one for a step that never started.
        await JobsAttemptLedger
            .CloseAsync(
                session,
                Tables.TimeJobAttempts,
                settledIds.ConvertAll(static id => (RunId: id, OwnerId: (string?)null)),
                new JobAttemptEnd
                {
                    Outcome = JobAttemptOutcome.Cancelled,
                    EndedAt = now,
                    ExceptionMessage = "Workflow deadline elapsed.",
                },
                insertWhenMissing: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        await _BringCompletionForwardAndReleaseAsync(session, workflowId, now, cancellationToken).ConfigureAwait(false);
        await _CloseSignalKeysForJobsAsync(session, settledIds, cancellationToken).ConfigureAwait(false);

        return [.. settledIds];
    }

    #endregion
}
