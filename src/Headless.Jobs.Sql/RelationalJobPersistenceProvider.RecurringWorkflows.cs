// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;

namespace Headless.Jobs;

/// <summary>Recurring workflows: a firing writes the workflow and the occurrence that records it in one transaction.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<RecurringWorkflowRunNowResult> MaterializeRunNowRecurringWorkflowAsync(
        CronJobOccurrenceEntity occurrence,
        RecurringWorkflowRun workflow,
        long expectedScheduleRevision,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(occurrence);
        Argument.IsNotNull(workflow);
        var write = _PrepareRecurringWorkflowWrite(workflow);

        return _runner.TransactionAsync(
            "jobs.run-now-workflow",
            async (session, ct) =>
            {
                // The definition's row lock is the materialization mutex the overlap rule relies on.
                var storeNow = await _CronHoldDefinitionAsync(session, occurrence.CronJobId, ct).ConfigureAwait(false);
                var definition = storeNow is null
                    ? null
                    : await _CronReadByIdAsync(session, occurrence.CronJobId, ct).ConfigureAwait(false);

                if (definition?.WorkflowTemplate is null || definition.ScheduleRevision != expectedScheduleRevision)
                {
                    return new RecurringWorkflowRunNowResult
                    {
                        Outcome = RecurringWorkflowRunNowOutcome.DefinitionChanged,
                    };
                }

                if (
                    CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
                    && (
                        await _CronHasUnfinishedAsync(session, definition.Id, except: null, ct).ConfigureAwait(false)
                        || await _HasUnfinishedRecurringWorkflowAsync(session, definition.Id, ct).ConfigureAwait(false)
                    )
                )
                {
                    return new RecurringWorkflowRunNowResult { Outcome = RecurringWorkflowRunNowOutcome.Overlap };
                }

                var now = storeNow!.Value;
                occurrence.ScheduledAt = now;
                occurrence.OnNodeDeath = definition.OnNodeDeath;
                occurrence.SnapshotContract(definition);
                _MarkWorkflowReceipt(occurrence, workflow, now);

                if (
                    !await JobsCronOccurrenceInsert
                        .TryInsertAsync(
                            session,
                            occurrence,
                            rejectAccountedInstant: false,
                            stampDatabaseTimes: false,
                            ct
                        )
                        .ConfigureAwait(false)
                )
                {
                    throw new InvalidOperationException($"Cron occurrence '{occurrence.Id}' already exists.");
                }

                await _StartRecurringWorkflowAsync(session, write, ct).ConfigureAwait(false);

                return new RecurringWorkflowRunNowResult
                {
                    Outcome = RecurringWorkflowRunNowOutcome.Started,
                    StartedAt = now,
                };
            },
            cancellationToken
        );
    }

    public Task<bool> HasUnfinishedRecurringWorkflowAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.has-unfinished-recurring-workflow",
            (session, ct) => _HasUnfinishedRecurringWorkflowAsync(session, cronJobId, ct),
            cancellationToken
        );
    }

    private WorkflowWrite _PrepareRecurringWorkflowWrite(RecurringWorkflowRun workflow)
    {
        return _PrepareWorkflowWrite(
            workflow.Instance,
            workflow.Root,
            workflow.CompletionJob,
            workflow.CompensationDescriptors,
            workflow.DeadlineDuration,
            workflow.Seeder
        );
    }

    private async Task _StartRecurringWorkflowAsync(
        JobsSession session,
        WorkflowWrite write,
        CancellationToken cancellationToken
    )
    {
        var result = await _InsertWorkflowAsync(session, write, cancellationToken).ConfigureAwait(false);

        if (result.AffectedRows == 0)
        {
            throw new InvalidOperationException($"Workflow '{write.Instance.Id}' could not be stored.");
        }
    }

    // The receipt records a firing that already happened; no node ever claims it.
    private static void _MarkWorkflowReceipt(
        CronJobOccurrenceEntity occurrence,
        RecurringWorkflowRun workflow,
        DateTimeOffset at
    )
    {
        occurrence.Status = JobStatus.Succeeded;
        occurrence.ExecutedAt = at;
        occurrence.UpdatedAt = at;
        occurrence.CorrelationId = workflow.Root.CorrelationId;
        occurrence.IsWorkflowOccurrence = true;
        occurrence.WorkflowInstanceId = workflow.Instance.Id;
    }

    // Never READPAST: a row another transaction holds is unfinished until that transaction says otherwise, so the read
    // waits for it.
    private async Task<bool> _HasUnfinishedRecurringWorkflowAsync(
        JobsSession session,
        Guid cronJobId,
        CancellationToken cancellationToken
    )
    {
        var instances = Tables.WorkflowInstances;
        var jobs = Tables.TimeJobs;
        var instanceHint = JobsSqlHints.Seek(Tables, instances.CronJobIdIndex);
        var jobHint = JobsSqlHints.Seek(Tables, jobs.WorkflowIdIndex);
        var unfinished = string.Join(
            ", ",
            JobsEnumText<JobWorkflowStatus>.Literal(JobWorkflowStatus.Running),
            JobsEnumText<JobWorkflowStatus>.Literal(JobWorkflowStatus.Compensating),
            JobsEnumText<JobWorkflowStatus>.Literal(JobWorkflowStatus.CompensationFailed)
        );

        // A final workflow can still have a member finishing, such as one running when it was cancelled.
        await using var command = session.Command(
            $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM {instances.Sql} i {instanceHint}
                WHERE i.{instances.CronJobId} = @cronJobId AND i.{instances.Status} IN ({unfinished})
            ) OR EXISTS (
                SELECT 1 FROM {instances.Sql} i {instanceHint}
                INNER JOIN {jobs.Sql} t {jobHint} ON t.{jobs.WorkflowId} = i.{instances.Id}
                WHERE i.{instances.CronJobId} = @cronJobId AND t.{jobs.Status} NOT IN ({JobsTerminalStatuses.All})
            ) THEN 1 ELSE 0 END
            """
        );
        var rows = await command
            .Guid("cronJobId", cronJobId)
            .ReadAsync(static reader => new JobsRowReader(reader).Int32() == 1, cancellationToken)
            .ConfigureAwait(false);

        return rows.Count != 0 && rows[0];
    }
}
