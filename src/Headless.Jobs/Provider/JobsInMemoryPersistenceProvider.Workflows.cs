// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider<TTimeJob, TCronJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private readonly ConcurrentDictionary<Guid, JobWorkflowInstanceEntity> _workflowInstances = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, byte>> _workflowMembers = new();

    private void _AddWorkflowMemberIndex(Guid workflowId, Guid memberId)
    {
        var members = _workflowMembers.GetOrAdd(workflowId, static _ => new ConcurrentDictionary<Guid, byte>());
        members.TryAdd(memberId, 0);
    }

    private void _RemoveWorkflowMemberIndex(Guid workflowId, Guid memberId)
    {
        if (!_workflowMembers.TryGetValue(workflowId, out var members))
        {
            return;
        }

        members.TryRemove(memberId, out _);

        if (members.IsEmpty)
        {
            _workflowMembers.TryRemove(workflowId, out _);
        }
    }

    private bool _WorkflowCompletionAllowsClaim(TTimeJob job)
    {
        if (!JobContract.IsWorkflowCompletionFunction(job.Function))
        {
            return true;
        }

        if (job.WorkflowId is not { } workflowId)
        {
            return false;
        }

        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return true;
        }

        foreach (var memberId in memberIds.Keys)
        {
            if (memberId == job.Id)
            {
                continue;
            }

            if (_timeJobs.TryGetValue(memberId, out var member) && !ChainRunConditionRules.IsTerminal(member.Status))
            {
                return false;
            }
        }

        return true;
    }

    public Task<TimeJobDueTimeSeedResult> AddWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        TTimeJob completionJob,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(root);
            var flattened = new List<TTimeJob>();
            _CollectSubtree(root, parentId: null, flattened);
            flattened.Add(completionJob);

            if (_workflowInstances.ContainsKey(instance.Id))
            {
                return Task.FromResult<TimeJobDueTimeSeedResult>(default);
            }

            var seen = new HashSet<Guid>(flattened.Count);
            foreach (var node in flattened)
            {
                JobContract.ValidateName(node.Function);
                JobContract.ValidateVersion(node.ContractVersion);
                if (node.StepName is not null)
                {
                    JobContract.ValidateName(node.StepName);
                }

                if ((node.ResultName is null) != (node.ResultVersion is null))
                {
                    throw new InvalidOperationException(
                        $"Workflow step '{node.Function}' must specify both ResultName and ResultVersion or neither."
                    );
                }

                if (node.ResultName is not null)
                {
                    JobContract.ValidateName(node.ResultName);
                    JobContract.ValidateVersion(node.ResultVersion!);
                }

                if (node.SelectedDecisionPath is not null)
                {
                    throw new InvalidOperationException(
                        $"Workflow step '{node.Function}' cannot supply SelectedDecisionPath at enqueue."
                    );
                }

                if (node.DecisionPath is not null)
                {
                    JobContract.ValidateName(node.DecisionPath);
                }

                if (node.DeclaredDecisionPaths is { } declaredPaths)
                {
                    if (declaredPaths.Length == 0)
                    {
                        throw new InvalidOperationException(
                            $"Workflow decider '{node.Function}' must declare at least one decision path."
                        );
                    }

                    var seenPaths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var path in declaredPaths)
                    {
                        var validated = JobContract.ValidateName(path);
                        if (!seenPaths.Add(validated))
                        {
                            throw new InvalidOperationException(
                                $"Workflow decider '{node.Function}' declares duplicate decision path '{validated}'."
                            );
                        }
                    }
                }

                _RejectKeyedParent(node.ParentId);
                _RejectFanOutAttach(node, addedToStoredParent: false);
                if (!seen.Add(node.Id) || _timeJobs.ContainsKey(node.Id))
                {
                    return Task.FromResult<TimeJobDueTimeSeedResult>(default);
                }
            }

            DateTime? storeUtcNow = null;
            if (seeder is not null)
            {
                storeUtcNow = _timeProvider.GetUtcNow().UtcDateTime;
                TimeJobDueTimeSeeding.Apply([root, completionJob], seeder, storeUtcNow.Value);
            }

            var storedInstance = _CloneWorkflowInstance(instance);
            storedInstance.ChangedAt = _NextChangeMarker();
            if (!_workflowInstances.TryAdd(storedInstance.Id, storedInstance))
            {
                return Task.FromResult<TimeJobDueTimeSeedResult>(default);
            }

            var committed = _CommitValidatedSubtrees(flattened);
            if (committed == 0)
            {
                _workflowInstances.TryRemove(storedInstance.Id, out _);
                return Task.FromResult<TimeJobDueTimeSeedResult>(default);
            }

            return Task.FromResult(
                new TimeJobDueTimeSeedResult { StoreUtcNow = storeUtcNow, AffectedRows = committed }
            );
        }
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_workflowInstances.TryGetValue(workflowId, out var instance))
        {
            return Task.FromResult<JobWorkflowRun?>(null);
        }

        var stepCounts = new Dictionary<JobStatus, int>();
        if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            foreach (var memberId in memberIds.Keys)
            {
                if (
                    _timeJobs.TryGetValue(memberId, out var member)
                    && !JobContract.IsWorkflowCompletionFunction(member.Function)
                )
                {
                    stepCounts[member.Status] = stepCounts.GetValueOrDefault(member.Status) + 1;
                }
            }
        }

        return Task.FromResult<JobWorkflowRun?>(
            new JobWorkflowRun
            {
                Id = instance.Id,
                Name = instance.Name,
                RootFunction = instance.RootFunction,
                Status = instance.Status,
                TenantId = instance.TenantId,
                CorrelationId = instance.CorrelationId,
                CancelRequested = instance.CancelRequested,
                CreatedAt = instance.CreatedAt,
                CompletedAt = instance.CompletedAt,
                StepCounts = stepCounts,
            }
        );
    }

    public Task<JobWorkflowStatus?> GetWorkflowStatusAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<JobWorkflowStatus?>(
            _workflowInstances.TryGetValue(workflowId, out var instance) ? instance.Status : null
        );
    }

    public Task<WorkflowCancellationResult> CancelWorkflowAsync(
        Guid workflowId,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                return Task.FromResult(WorkflowCancellationResult.Refused);
            }

            if (!JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant))
            {
                return Task.FromResult(WorkflowCancellationResult.Refused);
            }

            if (instance.Status != JobWorkflowStatus.Running || instance.CancelRequested)
            {
                return Task.FromResult(WorkflowCancellationResult.Refused);
            }

            var now = _timeProvider.GetUtcNow();
            var lockedCount = 0;
            List<Guid> cancelledIds = [];

            if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
            {
                var orderedIds = memberIds.Keys.Order().ToArray();

                foreach (var memberId in orderedIds)
                {
                    while (true)
                    {
                        if (
                            !_timeJobs.TryGetValue(memberId, out var member)
                            || JobContract.IsWorkflowCompletionFunction(member.Function)
                            || member.Status is not (JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress)
                        )
                        {
                            break;
                        }

                        lockedCount++;

                        if (member.Status == JobStatus.Idle)
                        {
                            var updated = _CloneTicker(member);
                            updated.CancelRequested = true;
                            updated.Status = JobStatus.Cancelled;
                            updated.ExecutedAt = now;
                            updated.Lease = _Revoked(member.Lease);
                            updated.UpdatedAt = now;
                            updated.ChangedAt = _NextChangeMarker();

                            if (!_TryUpdateTimeJob(memberId, updated, member))
                            {
                                lockedCount--;
                                continue;
                            }

                            _SyncReconcileCandidate(updated);
                            cancelledIds.Add(memberId);
                            break;
                        }

                        // Queued or InProgress: stamp CancelRequested if not already set (still counts as unfinished).
                        if (!member.CancelRequested)
                        {
                            var updated = _CloneTicker(member);
                            updated.CancelRequested = true;
                            updated.UpdatedAt = now;
                            updated.ChangedAt = _NextChangeMarker();

                            if (!_TryUpdateTimeJob(memberId, updated, member))
                            {
                                lockedCount--;
                                continue;
                            }

                            _SyncReconcileCandidate(updated);
                        }

                        break;
                    }
                }
            }

            if (lockedCount == 0)
            {
                return Task.FromResult(WorkflowCancellationResult.Refused);
            }

            var updatedInstance = _CloneWorkflowInstance(instance);
            updatedInstance.CancelRequested = true;
            updatedInstance.ChangedAt = _NextChangeMarker();
            _workflowInstances[workflowId] = updatedInstance;

            _BringFutureWorkflowCompletionForward(workflowId, now);

            return Task.FromResult(new WorkflowCancellationResult { Accepted = true, CancelledIds = cancelledIds });
        }
    }

    public Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(completionRow);

        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                return Task.FromResult(WorkflowCompletionResult.Lost);
            }

            if (
                !_timeJobs.TryGetValue(completionRow.Key, out var completionJob)
                || !_IsNonTerminal(completionJob.Status)
            )
            {
                return Task.FromResult(WorkflowCompletionResult.Lost);
            }

            var now = _timeProvider.GetUtcNow();
            var projections = new List<WorkflowMemberProjection>();

            if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
            {
                foreach (var memberId in memberIds.Keys)
                {
                    if (
                        memberId == completionRow.Key
                        || !_timeJobs.TryGetValue(memberId, out var member)
                        || JobContract.IsWorkflowCompletionFunction(member.Function)
                    )
                    {
                        continue;
                    }

                    if (!ChainRunConditionRules.IsTerminal(member.Status))
                    {
                        var released = RowLeaseRules.Release(completionJob.Lease, completionRow.Generation, now);
                        if (!released.Wrote)
                        {
                            return Task.FromResult(WorkflowCompletionResult.Lost);
                        }

                        var waitingRow = _CloneTicker(completionJob);
                        waitingRow.Lease = released.Next;
                        waitingRow.Status = JobStatus.Idle;
                        waitingRow.UpdatedAt = now;
                        waitingRow.ChangedAt = _NextChangeMarker();

                        if (!_TryUpdateTimeJob(completionRow.Key, waitingRow, completionJob))
                        {
                            return Task.FromResult(WorkflowCompletionResult.Lost);
                        }

                        _SyncReconcileCandidate(waitingRow);
                        return Task.FromResult(WorkflowCompletionResult.Waiting);
                    }

                    projections.Add(
                        new WorkflowMemberProjection
                        {
                            Id = member.Id,
                            ParentId = member.ParentId,
                            RunCondition = member.RunCondition,
                            JoinId = member.JoinId,
                            JoinPolicy = member.JoinPolicy,
                            Status = member.Status,
                        }
                    );
                }
            }

            var settled = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
            if (!settled.Wrote)
            {
                return Task.FromResult(WorkflowCompletionResult.Lost);
            }

            var outcome = JobWorkflowOutcomeEvaluator.Evaluate(instance.CancelRequested, projections);

            var settledRow = _CloneTicker(completionJob);
            settledRow.Lease = settled.Next;
            settledRow.Status = JobStatus.Succeeded;
            settledRow.ExecutedAt = now;
            settledRow.UpdatedAt = now;
            settledRow.ChangedAt = _NextChangeMarker();

            if (!_TryUpdateTimeJob(completionRow.Key, settledRow, completionJob))
            {
                return Task.FromResult(WorkflowCompletionResult.Lost);
            }

            _CloseAttempt(
                _timeJobAttempts,
                completionRow.Key,
                completionJob.Lease.Holder,
                new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = now.UtcDateTime },
                insertWhenMissing: true
            );
            _SyncReconcileCandidate(settledRow);

            var transitioned = false;
            if (instance.Status == JobWorkflowStatus.Running)
            {
                var finished = _CloneWorkflowInstance(instance);
                finished.Status = outcome;
                finished.CompletedAt = now;
                finished.PurgeAfter = finished.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
                finished.ChangedAt = _NextChangeMarker();
                _workflowInstances[workflowId] = finished;
                transitioned = true;
            }

            return Task.FromResult(
                new WorkflowCompletionResult
                {
                    InstanceTransitioned = transitioned,
                    Settled = true,
                    FinalStatus = transitioned ? outcome : null,
                    RootFunction = transitioned ? instance.RootFunction : null,
                }
            );
        }
    }

    public Task<DateTime?> ReleaseWorkflowCompletionAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
            {
                return Task.FromResult<DateTime?>(null);
            }

            TTimeJob? completionJob = null;
            foreach (var memberId in memberIds.Keys)
            {
                if (
                    _timeJobs.TryGetValue(memberId, out var member)
                    && JobContract.IsWorkflowCompletionFunction(member.Function)
                )
                {
                    completionJob = member;
                    break;
                }
            }

            if (
                completionJob is null
                || completionJob.Status != JobStatus.Idle
                || !_WorkflowCompletionAllowsClaim(completionJob)
            )
            {
                return Task.FromResult<DateTime?>(null);
            }

            var now = _timeProvider.GetUtcNow();
            var updated = _CloneTicker(completionJob);
            updated.ExecutionTime = now.UtcDateTime;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            if (_TryUpdateTimeJob(completionJob.Id, updated, completionJob))
            {
                _SyncReconcileCandidate(updated);
                return Task.FromResult<DateTime?>(now.UtcDateTime);
            }

            return Task.FromResult<DateTime?>(null);
        }
    }

    // Re-stamps a ready Idle completion row to now (past or future) inside a cascade-recovery sweep so the main peek
    // picks it up promptly once the final stranded descendants are skipped.
    private void _ReleaseReadyWorkflowCompletion(Guid workflowId, DateTimeOffset now)
    {
        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return;
        }

        foreach (var memberId in memberIds.Keys)
        {
            if (
                _timeJobs.TryGetValue(memberId, out var member)
                && JobContract.IsWorkflowCompletionFunction(member.Function)
                && member.Status == JobStatus.Idle
                && _WorkflowCompletionAllowsClaim(member)
            )
            {
                var updated = _CloneTicker(member);
                updated.ExecutionTime = now.UtcDateTime;
                updated.Lease = _Revoked(member.Lease);
                updated.UpdatedAt = now;
                updated.ChangedAt = _NextChangeMarker();
                if (_TryUpdateTimeJob(member.Id, updated, member))
                {
                    _SyncReconcileCandidate(updated);
                }

                break;
            }
        }
    }

    // Brings a future completion row's due time forward to store now inside a cancel transaction so a crash before
    // the post-commit release cannot strand a future-scheduled workflow Running until its original start time.
    private void _BringFutureWorkflowCompletionForward(Guid workflowId, DateTimeOffset now)
    {
        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return;
        }

        foreach (var memberId in memberIds.Keys)
        {
            if (
                _timeJobs.TryGetValue(memberId, out var member)
                && JobContract.IsWorkflowCompletionFunction(member.Function)
                && member.Status == JobStatus.Idle
                && member.ExecutionTime is { } due
                && due > now.UtcDateTime
            )
            {
                var updated = _CloneTicker(member);
                updated.ExecutionTime = now.UtcDateTime;
                updated.UpdatedAt = now;
                updated.ChangedAt = _NextChangeMarker();
                if (_TryUpdateTimeJob(member.Id, updated, member))
                {
                    _SyncReconcileCandidate(updated);
                }

                break;
            }
        }
    }

    private bool _IsFinishedWorkflowWithinHighWater(Guid workflowId, DateTime highWaterMark)
    {
        return _workflowInstances.TryGetValue(workflowId, out var instance)
            && instance.Status != JobWorkflowStatus.Running
            && instance.ChangedAt <= highWaterMark;
    }

    private static JobWorkflowInstanceEntity _CloneWorkflowInstance(JobWorkflowInstanceEntity instance)
    {
        return new JobWorkflowInstanceEntity
        {
            Id = instance.Id,
            Name = instance.Name,
            RootFunction = instance.RootFunction,
            Status = instance.Status,
            TenantId = instance.TenantId,
            CorrelationId = instance.CorrelationId,
            CancelRequested = instance.CancelRequested,
            RetentionSeconds = instance.RetentionSeconds,
            PurgeAfter = instance.PurgeAfter,
            CreatedAt = instance.CreatedAt,
            CompletedAt = instance.CompletedAt,
            ChangedAt = instance.ChangedAt,
        };
    }
}
