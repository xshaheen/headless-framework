// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

/// <summary>Skipping a job or workflow root that missed its maximum lateness before its first attempt.</summary>
internal sealed partial class JobsInMemoryPersistenceProvider
{
    public Task<bool> SettleMaxLatenessExpiredJobAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNull(leasedDescendants);
        cancellationToken.ThrowIfCancellationRequested();

        if (_HasTimeJobAttempt(row.Key))
        {
            return Task.FromResult(false);
        }

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();

            if (
                !_timeJobs.TryGetValue(row.Key, out var job)
                || job.Status != JobStatus.InProgress
                || !_IsPastMaxLateness(job, now)
            )
            {
                return Task.FromResult(false);
            }

            // An ended or deadline-expired workflow belongs to that ending: skipping only its root would strand it.
            JobWorkflowInstanceEntity? instance = null;
            if (
                job.WorkflowId == job.Id
                && _workflowInstances.TryGetValue(job.Id, out instance)
                && (
                    instance is not { Status: JobWorkflowStatus.Running, EndReason: null } || instance.DeadlineAt <= now
                )
            )
            {
                return Task.FromResult(false);
            }

            var settled = RowLeaseRules.Settle(job.Lease, row.Generation, now);
            if (
                !settled.Wrote
                || !_TrySkipLocked(job, settled.Next, ChainRunConditionRules.MaxLatenessExceededReason, now)
            )
            {
                return Task.FromResult(false);
            }

            if (instance is not null)
            {
                _SkipWorkflowLocked(instance, job.Id, leasedDescendants, now);
            }

            return Task.FromResult(true);
        }
    }

    private static bool _IsPastMaxLateness(TimeJobEntity job, DateTimeOffset now) =>
        job is { MaxLatenessTicks: { } ticks, RetryCount: 0, CancelRequested: false, ScheduledAt: { } due }
        && now - due > TimeSpan.FromTicks(ticks);

    private bool _TrySkipLocked(TimeJobEntity job, RowLeaseSnapshot lease, string reason, DateTimeOffset now)
    {
        var skipped = _CloneTicker(job);
        skipped.Status = JobStatus.Skipped;
        skipped.SkippedReason = reason;
        skipped.ExecutedAt = now;
        skipped.AttemptStartedAt = null;
        skipped.Lease = lease;
        skipped.UpdatedAt = now;
        skipped.ChangedAt = _NextChangeMarker();

        if (!_TryUpdateTimeJob(job.Id, skipped, job))
        {
            return false;
        }

        _SyncReconcileCandidate(skipped);
        return true;
    }

    // Nothing has run, so no compensation is armed: the workflow ends here without a completion claim.
    private void _SkipWorkflowLocked(
        JobWorkflowInstanceEntity instance,
        Guid workflowId,
        FencedRow<Guid>[] leasedDescendants,
        DateTimeOffset now
    )
    {
        var generations = leasedDescendants.ToDictionary(static row => row.Key, static row => row.Generation);
        var memberIds = _workflowMembers.TryGetValue(workflowId, out var members) ? members.Keys.ToArray() : [];

        foreach (var memberId in memberIds)
        {
            if (!_timeJobs.TryGetValue(memberId, out var member) || ChainRunConditionRules.IsTerminal(member.Status))
            {
                continue;
            }

            if (JobContract.IsWorkflowCompletionFunction(member.Function))
            {
                _WriteSettledCompletionRowLocked(member, _Revoked(member.Lease), now);
                continue;
            }

            // A live lease left on a settled row would hold back purge and erasure until it lapsed.
            var lease = _Revoked(member.Lease);
            if (generations.TryGetValue(memberId, out var generation))
            {
                var settled = RowLeaseRules.Settle(member.Lease, generation, now);
                lease = settled.Wrote ? settled.Next : lease;
            }

            _ = _TrySkipLocked(member, lease, ChainRunConditionRules.AncestorSkippedReason, now);
        }

        _CloseWorkflowOpenSignalKeysLocked(workflowId, now);

        var finished = _CloneWorkflowInstance(instance);
        finished.Status = JobWorkflowStatus.Skipped;
        finished.EndReason = JobWorkflowEndReason.MaxLateness;
        finished.CompletedAt = now;
        finished.PurgeAfter = finished.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
        finished.Revision = instance.Revision + 1;
        finished.ChangedAt = _NextChangeMarker();
        _workflowInstances[workflowId] = finished;
        _SyncDeadlineIndex(finished, workflowId);
        _SyncPurgeIndex(finished, workflowId);

        _RecordWorkflowEventLocked(
            workflowId,
            finished.Revision,
            JobWorkflowEventKind.Completed,
            JobWorkflowStatus.Skipped,
            JobWorkflowEndReason.MaxLateness,
            now
        );
    }
}
