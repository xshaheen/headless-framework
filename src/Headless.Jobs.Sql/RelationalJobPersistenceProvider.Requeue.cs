// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Operator requeue of a Failed, Cancelled, or Skipped run.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<JobRequeueOutcome> RequeueTimeJobAsync(
        Guid jobId,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueTimeJobAsync(jobId, expectedChangedAt: null, traceParent, cancellationToken);
    }

    public Task<JobRequeueOutcome> RequeueTimeJobIfUnchangedAsync(
        Guid jobId,
        DateTimeOffset expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueTimeJobAsync(jobId, expectedChangedAt, traceParent, cancellationToken);
    }

    public Task<JobRequeueOutcome> RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueCronJobOccurrenceAsync(occurrenceId, expectedChangedAt: null, traceParent, cancellationToken);
    }

    public Task<JobRequeueOutcome> RequeueCronJobOccurrenceIfUnchangedAsync(
        Guid occurrenceId,
        DateTimeOffset expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueCronJobOccurrenceAsync(occurrenceId, expectedChangedAt, traceParent, cancellationToken);
    }

    private async Task<JobRequeueOutcome> _RequeueTimeJobAsync(
        Guid jobId,
        DateTimeOffset? expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var hasChild =
            $"EXISTS (SELECT 1 FROM {table.Sql} AS child WHERE child.{table.ParentId} = {table.Sql}.{table.Id})";

        // One statement carries every eligibility rule, so a concurrent requeue, keyed supersede, or claim can only
        // make it match no row. The due time is re-stamped on the database clock in the same statement: the main peek
        // ignores rows older than a second, and the store is the clock it compares.
        var affected = await _runner
            .StatementAsync(
                "jobs.requeue-time-job",
                async (session, ct) =>
                {
                    var set = JobsRowSet.For(Tables, table);
                    set.Expression(table.Status, _Literal(JobStatus.Idle))
                        .Expression(table.RetryCount, "0")
                        .Null(table.ExceptionMessage)
                        .Null(table.FailureFingerprint)
                        .Null(table.SkippedReason)
                        .Null(table.SelectedDecisionPath)
                        .EndLease(table, RowLeaseState.Revoked)
                        .Null(table.ExecutedAt)
                        .Expression(table.ElapsedMilliseconds, "0")
                        // A requeue is a new run, so the old run's progress would misreport it.
                        .Null(table.ProgressPercent)
                        .Null(table.ProgressMessage)
                        .Null(table.ProgressUpdatedAt)
                        .Expression(table.CancelRequested, Tables.False)
                        .Null(table.CancelRequestedAt)
                        .Now(table.ScheduledAt)
                        // The requeue is the new cause, so the rerun links to the requeue request.
                        .Value(table.TraceParent, (command, name) => command.Text(name, traceParent))
                        .Now(table.UpdatedAt);
                    var marker = expectedChangedAt is null ? string.Empty : $" AND {table.ChangedAt} = @marker";

                    await using var update = session.Command(
                        $"""
                        UPDATE {table.Sql}
                        SET {set.Assignments()}
                        WHERE {table.Id} = @id
                            AND {table.Status} IN ({_RequeueableStatuses})
                            AND {table.WorkflowId} IS NULL AND {table.ParentId} IS NULL AND NOT {hasChild}
                            AND ({table.BusinessKey} IS NULL OR {table.IsCurrentGeneration} = {Tables.True}){marker}
                        """
                    );
                    set.Bind(update);

                    if (expectedChangedAt is { } expected)
                    {
                        update.Instant("marker", expected);
                    }

                    return await update.Guid("id", jobId).ExecuteAsync(ct).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (affected == 1)
        {
            return JobRequeueOutcome.Requeued;
        }

        // Nothing moved; the row is read back only to name the refusal.
        var rows = await _runner
            .ReadAsync(
                "jobs.read-requeue-refusal",
                async (session, ct) =>
                {
                    await using var query = session.Command(
                        $"""
                        SELECT {table.Status},
                            CASE WHEN {table.WorkflowId} IS NOT NULL OR {table.ParentId} IS NOT NULL OR {hasChild}
                                THEN 1 ELSE 0 END,
                            {table.BusinessKey}, {table.IsCurrentGeneration}
                        FROM {table.Sql}
                        WHERE {table.Id} = @id AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                        """
                    );

                    return await query
                        .Guid("id", jobId)
                        .ReadAsync(
                            static reader =>
                            {
                                var row = new JobsRowReader(reader);

                                return (
                                    Status: row.Enum<JobStatus>(),
                                    IsChainMember: row.Int32() == 1,
                                    BusinessKey: row.NullableString(),
                                    IsCurrentGeneration: row.NullableBoolean()
                                );
                            },
                            ct
                        )
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return JobRequeueOutcome.NotFound;
        }

        var (status, isChainMember, businessKey, isCurrentGeneration) = rows[0];

        return JobRequeueRules.RefuseTimeJob(status, isChainMember, businessKey, isCurrentGeneration)
            ?? JobRequeueOutcome.Conflict;
    }

    // An Operation passes the marker its scope read returned, and the final write carries it, so a row written since
    // then is not requeued again.
    private async Task<JobRequeueOutcome> _RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        DateTimeOffset? expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var observed = await _runner
            .ReadAsync(
                "jobs.read-requeue-occurrence",
                async (session, ct) =>
                {
                    await using var query = session.Command(
                        $"""
                        SELECT {table.Status}, {table.CronJobId}, {table.ScheduledAt}, {table.ChangedAt}, {table.IsWorkflowOccurrence}
                        FROM {table.Sql}
                        WHERE {table.Id} = @id
                        """
                    );

                    return await query
                        .Guid("id", occurrenceId)
                        .ReadAsync(
                            static reader =>
                            {
                                var row = new JobsRowReader(reader);

                                return (
                                    Status: row.Enum<JobStatus>(),
                                    CronJobId: row.Guid(),
                                    ScheduledAt: row.Instant(),
                                    ChangedAt: row.Instant(),
                                    IsWorkflow: row.Boolean()
                                );
                            },
                            ct
                        )
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (observed.Count == 0)
        {
            return JobRequeueOutcome.NotFound;
        }

        var (status, cronJobId, scheduledAt, changedAt, isWorkflow) = observed[0];

        // Requeueing would run the root step alone; a workflow is retried as a whole or run again.
        if (isWorkflow)
        {
            return JobRequeueOutcome.RecurringWorkflow;
        }

        if (JobRequeueRules.RefuseCronJobOccurrence(status) is { } refused)
        {
            return refused;
        }

        if (expectedChangedAt is { } expected && changedAt != expected)
        {
            return JobRequeueOutcome.Conflict;
        }

        return await _runner
            .TransactionAsync(
                "jobs.requeue-cron-occurrence",
                async (session, ct) =>
                {
                    var definitions = Tables.CronJobs;

                    // Every occurrence producer takes the definition's row lock first, so holding it through commit
                    // keeps the checks below true until the write. A no-op write takes it, with no change marker.
                    await using (
                        var definitionLock = session.Command(
                            $"""
                            UPDATE {definitions.Sql}
                            SET {definitions.ScheduleRevision} = {definitions.ScheduleRevision}
                            WHERE {definitions.Id} = @id
                            """
                        )
                    )
                    {
                        if (await definitionLock.Guid("id", cronJobId).ExecuteAsync(ct).ConfigureAwait(false) == 0)
                        {
                            return JobRequeueOutcome.NotFound;
                        }
                    }

                    CronOverlapPolicy onOverlap;

                    await using (
                        var query = session.Command(
                            $"SELECT {definitions.OnOverlap}, {definitions.WorkflowTemplateHash} FROM {definitions.Sql} WHERE {definitions.Id} = @id"
                        )
                    )
                    {
                        var policies = await query
                            .Guid("id", cronJobId)
                            .ReadAsync(
                                static reader =>
                                {
                                    var row = new JobsRowReader(reader);

                                    return (Overlap: row.Enum<CronOverlapPolicy>(), Workflow: row.NullableString());
                                },
                                ct
                            )
                            .ConfigureAwait(false);

                        if (policies[0].Workflow is not null)
                        {
                            return JobRequeueOutcome.RecurringWorkflow;
                        }

                        onOverlap = policies[0].Overlap;
                    }

                    List<DateTimeOffset> siblings;

                    await using (
                        var query = session.Command(
                            $"""
                            SELECT {table.ScheduledAt}
                            FROM {table.Sql}
                            WHERE {table.CronJobId} = @cronJobId AND {table.Id} <> @id
                                AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(
                                JobStatus.Queued
                            )}, {_Literal(JobStatus.InProgress)})
                            """
                        )
                    )
                    {
                        siblings = await query
                            .Guid("cronJobId", cronJobId)
                            .Guid("id", occurrenceId)
                            .ReadAsync(static reader => new JobsRowReader(reader).Instant(), ct)
                            .ConfigureAwait(false);
                    }

                    if (CronOverlapRule.ForbidsOverlap(onOverlap) && siblings.Count != 0)
                    {
                        return JobRequeueOutcome.Overlap;
                    }

                    // The occurrence keeps its instant, which the filtered unique index allows to only one live row.
                    if (siblings.Contains(scheduledAt))
                    {
                        return JobRequeueOutcome.Conflict;
                    }

                    var set = JobsRowSet.For(Tables, table);
                    set.Expression(table.Status, _Literal(JobStatus.Idle))
                        .Expression(table.RetryCount, "0")
                        .Null(table.ExceptionMessage)
                        .Null(table.FailureFingerprint)
                        .Null(table.SkippedReason)
                        .Value(table.Disposition, static (command, name) =>
                            command.Enum(name, CronOccurrenceDisposition.Accounted)
                        )
                        .Null(table.ExecutedAt)
                        .Expression(table.ElapsedMilliseconds, "0")
                        .Null(table.ProgressPercent)
                        .Null(table.ProgressMessage)
                        .Null(table.ProgressUpdatedAt)
                        .Value(table.TraceParent, (command, name) => command.Text(name, traceParent))
                        .Now(table.UpdatedAt);
                    var marker = expectedChangedAt is null ? string.Empty : $" AND {table.ChangedAt} = @marker";

                    await using var update = session.Command(
                        $"""
                        UPDATE {table.Sql}
                        SET {set.Assignments()}
                        WHERE {table.Id} = @id AND {table.Status} IN ({_RequeueableStatuses}){marker}
                        """
                    );
                    set.Bind(update);

                    if (expectedChangedAt is { } compared)
                    {
                        update.Instant("marker", compared);
                    }

                    // No row means another requeue moved it after the read above and this one lost.
                    return await update.Guid("id", occurrenceId).ExecuteAsync(ct).ConfigureAwait(false) == 0
                        ? JobRequeueOutcome.Conflict
                        : JobRequeueOutcome.Requeued;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The statuses JobRequeueRules.IsRequeueableStatus accepts.
    private static readonly string _RequeueableStatuses =
        $"{_Literal(JobStatus.Failed)}, {_Literal(JobStatus.Cancelled)}, {_Literal(JobStatus.Skipped)}";
}
