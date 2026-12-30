// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Provider;

// Operator requeue for the in-memory provider: a Failed, Cancelled, or Skipped time job or cron occurrence returns to
// Idle under the same locks that keyed scheduling and cron materialization hold, so the refusal checks stay true until
// the write lands.
internal sealed partial class JobsInMemoryPersistenceProvider
{
    public Task<JobRequeueOutcome> RequeueTimeJobAsync(
        Guid jobId,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueTimeJobAsync(jobId, expectedChangedAt: null, traceParent, cancellationToken);
    }

    // An Operation passes the marker its scope read returned, so a row changed since then is not requeued again.
    private Task<JobRequeueOutcome> _RequeueTimeJobAsync(
        Guid jobId,
        DateTimeOffset? expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken
    )
    {
        // The keyed-operations lock is what keyed scheduling holds while it reads and supersedes a generation, so the
        // current-generation check and the write below cannot interleave with a supersede.
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_timeJobs.TryGetValue(jobId, out var job) || JobContract.IsWorkflowCompletionFunction(job.Function))
            {
                return Task.FromResult(JobRequeueOutcome.NotFound);
            }

            var refusal = JobRequeueRules.RefuseTimeJob(
                job.Status,
                job.WorkflowId is not null || job.ParentId is not null || _GetChildrenIds(jobId).Length != 0,
                job.BusinessKey,
                job.IsCurrentGeneration
            );
            if (refusal is { } refused)
            {
                return Task.FromResult(refused);
            }

            if (expectedChangedAt is { } expected && job.ChangedAt != expected)
            {
                return Task.FromResult(JobRequeueOutcome.Conflict);
            }

            var now = _timeProvider.GetUtcNow();
            var updated = _CloneTicker(job);
            updated.Status = JobStatus.Idle;
            updated.RetryCount = 0;
            updated.ExceptionMessage = null;
            updated.FailureFingerprint = null;
            updated.SkippedReason = null;
            updated.SelectedDecisionPath = null;
            updated.Lease = _Revoked(updated.Lease);
            updated.ExecutedAt = null;
            updated.ElapsedMilliseconds = 0;
            // A requeue is a new run, so the old run's progress would misreport it.
            updated.ProgressPercent = null;
            updated.ProgressMessage = null;
            updated.ProgressUpdatedAt = null;
            updated.CancelRequested = false;
            updated.CancelRequestedAt = null;
            updated.ScheduledAt = now;
            updated.TraceParent = traceParent;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            if (!_TryUpdateTimeJob(jobId, updated, job))
            {
                return Task.FromResult(JobRequeueOutcome.Conflict);
            }

            _SyncReconcileCandidate(updated);
            return Task.FromResult(JobRequeueOutcome.Requeued);
        }
    }

    public Task<JobRequeueOutcome> RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueCronJobOccurrenceAsync(occurrenceId, expectedChangedAt: null, traceParent, cancellationToken);
    }

    private Task<JobRequeueOutcome> _RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        DateTimeOffset? expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_cronOccurrences.TryGetValue(occurrenceId, out var observed))
        {
            return Task.FromResult(JobRequeueOutcome.NotFound);
        }

        if (
            observed.IsWorkflowOccurrence
            || (_cronJobs.TryGetValue(observed.CronJobId, out var owner) && owner.WorkflowTemplate is not null)
        )
        {
            return Task.FromResult(JobRequeueOutcome.RecurringWorkflow);
        }

        if (JobRequeueRules.RefuseCronJobOccurrence(observed.Status) is { } refused)
        {
            return Task.FromResult(refused);
        }

        // The per-definition lock is the materialization mutex: every new occurrence of the definition is created
        // under it, so the overlap and instant checks below stay true until the write lands.
        lock (_GetCronDefinitionLock(observed.CronJobId))
        {
            if (!_cronOccurrences.TryGetValue(occurrenceId, out var current))
            {
                return Task.FromResult(JobRequeueOutcome.NotFound);
            }

            if (JobRequeueRules.RefuseCronJobOccurrence(current.Status) is not null)
            {
                return Task.FromResult(JobRequeueOutcome.Conflict);
            }

            if (expectedChangedAt is { } expected && current.ChangedAt != expected)
            {
                return Task.FromResult(JobRequeueOutcome.Conflict);
            }

            // An occurrence whose definition is gone has no overlap rule to check and nothing to run it against, so it
            // is refused the same way the relational store refuses it when the definition row cannot be locked.
            var cronJobId = current.CronJobId;
            if (!_cronJobs.TryGetValue(cronJobId, out var definition))
            {
                return Task.FromResult(JobRequeueOutcome.NotFound);
            }

            if (definition.WorkflowTemplate is not null)
            {
                return Task.FromResult(JobRequeueOutcome.RecurringWorkflow);
            }

            if (
                CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
                && _cronOccurrences.Values.Any(x =>
                    x.CronJobId == cronJobId && x.Id != occurrenceId && CronOverlapRule.IsUnfinished(x.Status)
                )
            )
            {
                return Task.FromResult(JobRequeueOutcome.Overlap);
            }

            // The occurrence keeps its instant, and an instant may hold only one live row.
            var scheduledAt = current.ScheduledAt;
            if (
                _cronOccurrences.Values.Any(x =>
                    x.CronJobId == cronJobId
                    && x.Id != occurrenceId
                    && x.ScheduledAt == scheduledAt
                    && CronOverlapRule.IsUnfinished(x.Status)
                )
            )
            {
                return Task.FromResult(JobRequeueOutcome.Conflict);
            }

            var now = _timeProvider.GetUtcNow();
            var updated = _CloneCronOccurrence(current);
            updated.Status = JobStatus.Idle;
            updated.RetryCount = 0;
            updated.ExceptionMessage = null;
            updated.FailureFingerprint = null;
            updated.SkippedReason = null;
            updated.Disposition = CronOccurrenceDisposition.Accounted;
            updated.Lease = _Revoked(updated.Lease);
            updated.ExecutedAt = null;
            updated.ElapsedMilliseconds = 0;
            // A requeue is a new run, so the old run's progress would misreport it.
            updated.ProgressPercent = null;
            updated.ProgressMessage = null;
            updated.ProgressUpdatedAt = null;
            updated.TraceParent = traceParent;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            return Task.FromResult(
                _TryUpdateCronOccurrence(occurrenceId, updated, current)
                    ? JobRequeueOutcome.Requeued
                    : JobRequeueOutcome.Conflict
            );
        }
    }
}
