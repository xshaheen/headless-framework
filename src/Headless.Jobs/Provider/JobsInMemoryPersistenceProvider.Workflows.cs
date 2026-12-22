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
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        Argument.IsNotNull(staticCompensations);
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
                    node.ExecutionTime,
                    node.JoinId,
                    node.JoinPolicy
                );

                _RejectKeyedParent(node.ParentId);
                _RejectFanOutAttach(node, addedToStoredParent: false);
                if (!seen.Add(node.Id) || _timeJobs.ContainsKey(node.Id))
                {
                    return Task.FromResult<TimeJobDueTimeSeedResult>(default);
                }
            }

            var now = _timeProvider.GetUtcNow();
            DateTime? storeUtcNow = null;
            if (seeder is not null)
            {
                storeUtcNow = now.UtcDateTime;
                TimeJobDueTimeSeeding.Apply([root, completionJob], seeder, storeUtcNow.Value);
            }

            // Stamp EligibleAt on the root workflow step (waits are never roots; gated descendants stay null).
            if (!JobContract.IsReservedWorkflowFunction(root.Function))
            {
                root.EligibleAt = _ComputeEligibleAt(root, now);
            }

            var replacedExpired = _ValidateAndReserveWorkflowSignalsLocked(instance.Id, root, flattened, now);

            var storedInstance = _CloneWorkflowInstance(instance);
            storedInstance.Revision = 1;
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

            if (staticCompensations.Count > 0)
            {
                var clones = new List<JobCompensationDescriptorEntity>(staticCompensations.Count);
                for (var i = 0; i < staticCompensations.Count; i++)
                {
                    var clone = staticCompensations[i].Clone();
                    clone.CreatedAt = now;
                    clones.Add(clone);
                }

                _workflowCompensations[storedInstance.Id] = clones;
            }

            _RecordWorkflowEventLocked(
                storedInstance.Id,
                revision: 1,
                JobWorkflowEventKind.Enqueued,
                JobWorkflowStatus.Running,
                endReason: null,
                now
            );

            return Task.FromResult(
                new TimeJobDueTimeSeedResult
                {
                    StoreUtcNow = storeUtcNow,
                    AffectedRows = committed,
                    ReplacedExpiredSignalReplies = replacedExpired.Count > 0 ? replacedExpired : null,
                }
            );
        }
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (!_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                return Task.FromResult<JobWorkflowRun?>(null);
            }

            var now = _timeProvider.GetUtcNow();
            var stepCounts = new Dictionary<JobStatus, int>();
            var compensationStepCounts = new Dictionary<JobStatus, int>();
            var hasActiveRollbackLease = false;

            if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
            {
                foreach (var memberId in memberIds.Keys)
                {
                    if (
                        !_timeJobs.TryGetValue(memberId, out var member)
                        || JobContract.IsWorkflowCompletionFunction(member.Function)
                    )
                    {
                        continue;
                    }

                    if (member.IsCompensationJob)
                    {
                        compensationStepCounts[member.Status] =
                            compensationStepCounts.GetValueOrDefault(member.Status) + 1;
                        if (!ChainRunConditionRules.IsTerminal(member.Status) || _IsLeaseLive(member.Lease, now))
                        {
                            hasActiveRollbackLease = true;
                        }
                    }
                    else
                    {
                        stepCounts[member.Status] = stepCounts.GetValueOrDefault(member.Status) + 1;
                    }
                }
            }

            var descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
            var allFailedUndoIds = new List<Guid>();
            var waived = new List<JobWorkflowWaivedCompensation>();

            for (var i = 0; i < descriptors.Count; i++)
            {
                var d = descriptors[i];
                if (d.State == JobCompensationDescriptorState.Skipped && d.UndoJobId is { } waivedUndoId)
                {
                    waived.Add(
                        new JobWorkflowWaivedCompensation
                        {
                            StepId = d.StepId,
                            CompensationJobId = waivedUndoId,
                            Ordinal = d.Ordinal,
                            Function = d.Function,
                            Actor = d.WaivedBy ?? string.Empty,
                            Reason = d.WaivedReason ?? string.Empty,
                            WaivedAt = d.WaivedAt ?? d.CreatedAt,
                        }
                    );
                }
                else if (
                    d.State == JobCompensationDescriptorState.Scheduled
                    && d.UndoJobId is { } undoId
                    && _timeJobs.TryGetValue(undoId, out var undoJob)
                    && _IsUndoFailed(undoJob)
                )
                {
                    allFailedUndoIds.Add(undoId);
                }
            }

            allFailedUndoIds.Sort();
            waived.Sort(
                static (a, b) =>
                {
                    var stepCompare = a.StepId.CompareTo(b.StepId);
                    return stepCompare != 0 ? stepCompare : a.Ordinal.CompareTo(b.Ordinal);
                }
            );

            var totalFailed = allFailedUndoIds.Count;
            var hasMoreFailed = totalFailed > JobValueLimits.DefaultMaxFailedCompensationsInSummary;
            var boundedFailedIds = hasMoreFailed
                ? allFailedUndoIds.GetRange(0, JobValueLimits.DefaultMaxFailedCompensationsInSummary)
                : allFailedUndoIds;

            var hasUnfinishedForwardMember =
                stepCounts.GetValueOrDefault(JobStatus.Idle)
                    + stepCounts.GetValueOrDefault(JobStatus.Queued)
                    + stepCounts.GetValueOrDefault(JobStatus.InProgress)
                > 0;

            var actions = JobWorkflowActions.None;
            if (
                instance.Status == JobWorkflowStatus.Running
                && instance.EndReason is null
                && hasUnfinishedForwardMember
            )
            {
                actions |= JobWorkflowActions.Cancel;
            }
            else if (instance.Status == JobWorkflowStatus.CompensationFailed && !hasActiveRollbackLease)
            {
                actions |= JobWorkflowActions.Resolve;
                if (totalFailed > 0)
                {
                    actions |= JobWorkflowActions.ResumeCompensation | JobWorkflowActions.SkipCompensation;
                }
            }

            return Task.FromResult<JobWorkflowRun?>(
                new JobWorkflowRun
                {
                    Id = instance.Id,
                    Name = instance.Name,
                    RootFunction = instance.RootFunction,
                    Status = instance.Status,
                    Revision = instance.Revision,
                    EndReason = instance.EndReason,
                    TenantId = instance.TenantId,
                    CorrelationId = instance.CorrelationId,
                    CreatedAt = instance.CreatedAt,
                    CompletedAt = instance.CompletedAt,
                    PurgeAfter = instance.PurgeAfter,
                    StepCounts = stepCounts,
                    CompensationStepCounts = compensationStepCounts,
                    FailedCompensationJobIds = boundedFailedIds,
                    TotalFailedCompensationCount = totalFailed,
                    HasMoreFailedCompensations = hasMoreFailed,
                    WaivedCompensations = waived,
                    AvailableActions = actions,
                }
            );
        }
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

            return Task.FromResult(
                _DrainWorkflowForTerminationLocked(
                    workflowId,
                    JobWorkflowEndReason.Cancellation,
                    _timeProvider.GetUtcNow()
                )
            );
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
            var forwardProjections = new List<WorkflowMemberProjection>();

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

                    if (!member.IsCompensationJob)
                    {
                        forwardProjections.Add(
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
            }

            if (instance.Status == JobWorkflowStatus.Running)
            {
                var outcome = JobWorkflowOutcomeEvaluator.Evaluate(instance.EndReason, forwardProjections);
                var descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
                var hasArmedPending =
                    outcome != JobWorkflowStatus.Succeeded
                    && descriptors.Exists(static d => d.IsArmed && d.State == JobCompensationDescriptorState.Pending);

                if (hasArmedPending)
                {
                    var endReason = instance.EndReason
                        ?? (
                            outcome == JobWorkflowStatus.Cancelled
                                ? JobWorkflowEndReason.Cancellation
                                : JobWorkflowEndReason.Failure
                        );
                    var plan = JobWorkflowCompensationPlanner.PlanNextRound(forwardProjections, descriptors);

                    if (plan.HasInvariantViolation)
                    {
                        var settled = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
                        if (!settled.Wrote)
                        {
                            return Task.FromResult(WorkflowCompletionResult.Lost);
                        }

                        _CloseWorkflowOpenSignalKeysLocked(workflowId, now);
                        _WriteSettledCompletionRowLocked(completionJob, settled.Next, now);

                        var failedComp = _CloneWorkflowInstance(instance);
                        failedComp.Status = JobWorkflowStatus.CompensationFailed;
                        failedComp.EndReason = endReason;
                        failedComp.Revision = instance.Revision + 1;
                        failedComp.ChangedAt = _NextChangeMarker();
                        _workflowInstances[workflowId] = failedComp;

                        _RecordWorkflowEventLocked(
                            workflowId,
                            failedComp.Revision,
                            JobWorkflowEventKind.CompensationFailed,
                            JobWorkflowStatus.CompensationFailed,
                            endReason,
                            now,
                            diagnostics: plan.InvariantDiagnostic
                        );

                        return Task.FromResult(new WorkflowCompletionResult { Settled = true });
                    }

                    var released = RowLeaseRules.Release(completionJob.Lease, completionRow.Generation, now);
                    if (!released.Wrote)
                    {
                        return Task.FromResult(WorkflowCompletionResult.Lost);
                    }

                    _CloseWorkflowOpenSignalKeysLocked(workflowId, now);

                    var compensating = _CloneWorkflowInstance(instance);
                    compensating.Status = JobWorkflowStatus.Compensating;
                    compensating.EndReason = endReason;
                    compensating.CurrentCompensationRound = 1;
                    compensating.Revision = instance.Revision + 1;
                    compensating.ChangedAt = _NextChangeMarker();
                    _workflowInstances[workflowId] = compensating;

                    _PublishCompensationRoundJobsLocked(compensating, plan.ReadyDescriptors, round: 1, now);

                    var rearmedCompletion = _CloneTicker(completionJob);
                    rearmedCompletion.Lease = released.Next;
                    rearmedCompletion.Status = JobStatus.Idle;
                    rearmedCompletion.ExecutionTime = now.UtcDateTime;
                    rearmedCompletion.RetryCount = 0;
                    rearmedCompletion.UpdatedAt = now;
                    rearmedCompletion.ChangedAt = _NextChangeMarker();
                    _timeJobs[completionRow.Key] = rearmedCompletion;
                    _SyncReconcileCandidate(rearmedCompletion);

                    _RecordWorkflowEventLocked(
                        workflowId,
                        compensating.Revision,
                        JobWorkflowEventKind.CompensationStarted,
                        JobWorkflowStatus.Compensating,
                        endReason,
                        now,
                        compensationRound: 1
                    );

                    return Task.FromResult(
                        new WorkflowCompletionResult
                        {
                            Settled = false,
                            PublishedCompensationRound = 1,
                            WakeScheduler = true,
                        }
                    );
                }

                var settledFinal = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
                if (!settledFinal.Wrote)
                {
                    return Task.FromResult(WorkflowCompletionResult.Lost);
                }

                _WriteSettledCompletionRowLocked(completionJob, settledFinal.Next, now);

                var finished = _CloneWorkflowInstance(instance);
                finished.Status = outcome;
                finished.EndReason = outcome switch
                {
                    JobWorkflowStatus.Succeeded => null,
                    JobWorkflowStatus.Cancelled => instance.EndReason ?? JobWorkflowEndReason.Cancellation,
                    JobWorkflowStatus.Failed => instance.EndReason ?? JobWorkflowEndReason.Failure,
                    _ => instance.EndReason,
                };
                finished.CompletedAt = now;
                finished.PurgeAfter = finished.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
                finished.Revision = instance.Revision + 1;
                finished.ChangedAt = _NextChangeMarker();
                _workflowInstances[workflowId] = finished;
                _SyncPurgeIndex(finished, workflowId);

                // Close any remaining Reserved/Armed keys when the workflow ends in a status retry cannot reopen
                // (Succeeded or Cancelled). Failed workflows keep Reserved keys so future retry can reopen them.
                if (outcome != JobWorkflowStatus.Failed)
                {
                    _CloseWorkflowOpenSignalKeysLocked(workflowId, now);
                }

                _RecordWorkflowEventLocked(
                    workflowId,
                    finished.Revision,
                    JobWorkflowEventKind.Completed,
                    outcome,
                    finished.EndReason,
                    now
                );

                return Task.FromResult(
                    new WorkflowCompletionResult
                    {
                        InstanceTransitioned = true,
                        Settled = true,
                        FinalStatus = outcome,
                        RootFunction = finished.RootFunction,
                    }
                );
            }

            if (instance.Status == JobWorkflowStatus.Compensating)
            {
                // Verify the completion row's fence BEFORE mutating any descriptor state so a stale completion attempt
                // never leaks Completed mutations into live store reads.
                if (RowLeaseRules.Judge(completionJob.Lease, completionRow.Generation, now) != LeaseFenceStatus.Current)
                {
                    return Task.FromResult(WorkflowCompletionResult.Lost);
                }

                var descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
                var newlyCompleted = new List<JobCompensationDescriptorEntity>();
                Guid? firstFailedUndoId = null;
                string? firstFailedDiagnostic = null;

                for (var i = 0; i < descriptors.Count; i++)
                {
                    var d = descriptors[i];
                    if (d.State != JobCompensationDescriptorState.Scheduled || d.UndoJobId is not { } undoId)
                    {
                        continue;
                    }

                    if (!_timeJobs.TryGetValue(undoId, out var undoJob))
                    {
                        firstFailedUndoId ??= undoId;
                        firstFailedDiagnostic ??= $"Undo job '{undoId:D}' is missing.";
                        continue;
                    }

                    if (undoJob.Status is JobStatus.Succeeded or JobStatus.DueDone)
                    {
                        newlyCompleted.Add(d);
                    }
                    else
                    {
                        firstFailedUndoId ??= undoId;
                        firstFailedDiagnostic ??=
                            $"{undoJob.Function} ({undoId:D}): {undoJob.FailureFingerprint ?? undoJob.Status.ToString()}";
                    }
                }

                if (firstFailedUndoId is not null)
                {
                    var settled = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
                    if (!settled.Wrote)
                    {
                        return Task.FromResult(WorkflowCompletionResult.Lost);
                    }

                    foreach (var completedDescriptor in newlyCompleted)
                    {
                        completedDescriptor.State = JobCompensationDescriptorState.Completed;
                    }

                    _WriteSettledCompletionRowLocked(completionJob, settled.Next, now);

                    var failedInstance = _CloneWorkflowInstance(instance);
                    failedInstance.Status = JobWorkflowStatus.CompensationFailed;
                    failedInstance.Revision = instance.Revision + 1;
                    failedInstance.ChangedAt = _NextChangeMarker();
                    _workflowInstances[workflowId] = failedInstance;

                    _RecordWorkflowEventLocked(
                        workflowId,
                        failedInstance.Revision,
                        JobWorkflowEventKind.CompensationFailed,
                        JobWorkflowStatus.CompensationFailed,
                        failedInstance.EndReason,
                        now,
                        compensationRound: failedInstance.CurrentCompensationRound,
                        targetJobId: firstFailedUndoId,
                        diagnostics: firstFailedDiagnostic
                    );

                    return Task.FromResult(new WorkflowCompletionResult { Settled = true });
                }

                // Plan using a read-only view where newly completed descriptors are treated as Completed,
                // committing the in-place state change only once the lease fence confirms the transition.
                var newlyCompletedIds = newlyCompleted.Select(static d => d.Id).ToHashSet();
                List<JobCompensationDescriptorEntity> planningDescriptors =
                    newlyCompletedIds.Count == 0
                        ? descriptors
                        :
                        [
                            .. descriptors.Select(d =>
                                newlyCompletedIds.Contains(d.Id)
                                    ? new JobCompensationDescriptorEntity
                                    {
                                        Id = d.Id,
                                        WorkflowId = d.WorkflowId,
                                        StepId = d.StepId,
                                        Ordinal = d.Ordinal,
                                        IsStatic = d.IsStatic,
                                        IsArmed = d.IsArmed,
                                        State = JobCompensationDescriptorState.Completed,
                                        Function = d.Function,
                                        ContractVersion = d.ContractVersion,
                                        OperationKey = d.OperationKey,
                                        RequestDigest = d.RequestDigest,
                                    }
                                    : d
                            ),
                        ];

                var nextPlan = JobWorkflowCompensationPlanner.PlanNextRound(forwardProjections, planningDescriptors);

                if (nextPlan.IsComplete)
                {
                    var settled = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
                    if (!settled.Wrote)
                    {
                        return Task.FromResult(WorkflowCompletionResult.Lost);
                    }

                    foreach (var completedDescriptor in newlyCompleted)
                    {
                        completedDescriptor.State = JobCompensationDescriptorState.Completed;
                    }

                    _WriteSettledCompletionRowLocked(completionJob, settled.Next, now);

                    var compensated = _CloneWorkflowInstance(instance);
                    compensated.Status = JobWorkflowStatus.Compensated;
                    compensated.CompletedAt = now;
                    compensated.PurgeAfter = compensated.RetentionSeconds is { } seconds
                        ? now.AddSeconds(seconds)
                        : null;
                    compensated.Revision = instance.Revision + 1;
                    compensated.ChangedAt = _NextChangeMarker();
                    _workflowInstances[workflowId] = compensated;
                    _SyncPurgeIndex(compensated, workflowId);

                    _RecordWorkflowEventLocked(
                        workflowId,
                        compensated.Revision,
                        JobWorkflowEventKind.Completed,
                        JobWorkflowStatus.Compensated,
                        compensated.EndReason,
                        now,
                        compensationRound: compensated.CurrentCompensationRound
                    );

                    return Task.FromResult(
                        new WorkflowCompletionResult
                        {
                            InstanceTransitioned = true,
                            Settled = true,
                            FinalStatus = JobWorkflowStatus.Compensated,
                            RootFunction = compensated.RootFunction,
                        }
                    );
                }

                if (nextPlan.HasInvariantViolation)
                {
                    var settled = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
                    if (!settled.Wrote)
                    {
                        return Task.FromResult(WorkflowCompletionResult.Lost);
                    }

                    foreach (var completedDescriptor in newlyCompleted)
                    {
                        completedDescriptor.State = JobCompensationDescriptorState.Completed;
                    }

                    _WriteSettledCompletionRowLocked(completionJob, settled.Next, now);

                    var incident = _CloneWorkflowInstance(instance);
                    incident.Status = JobWorkflowStatus.CompensationFailed;
                    incident.Revision = instance.Revision + 1;
                    incident.ChangedAt = _NextChangeMarker();
                    _workflowInstances[workflowId] = incident;

                    _RecordWorkflowEventLocked(
                        workflowId,
                        incident.Revision,
                        JobWorkflowEventKind.CompensationFailed,
                        JobWorkflowStatus.CompensationFailed,
                        incident.EndReason,
                        now,
                        compensationRound: incident.CurrentCompensationRound,
                        diagnostics: nextPlan.InvariantDiagnostic
                    );

                    return Task.FromResult(new WorkflowCompletionResult { Settled = true });
                }

                var releasedNext = RowLeaseRules.Release(completionJob.Lease, completionRow.Generation, now);
                if (!releasedNext.Wrote)
                {
                    return Task.FromResult(WorkflowCompletionResult.Lost);
                }

                foreach (var completedDescriptor in newlyCompleted)
                {
                    completedDescriptor.State = JobCompensationDescriptorState.Completed;
                }

                var nextRound = instance.CurrentCompensationRound + 1;
                var updatedComp = _CloneWorkflowInstance(instance);
                updatedComp.CurrentCompensationRound = nextRound;
                updatedComp.Revision = instance.Revision + 1;
                updatedComp.ChangedAt = _NextChangeMarker();
                _workflowInstances[workflowId] = updatedComp;

                var readyIds = nextPlan.ReadyDescriptors.Select(static d => d.Id).ToHashSet();
                var realReadyDescriptors = descriptors.Where(d => readyIds.Contains(d.Id)).ToList();
                _PublishCompensationRoundJobsLocked(updatedComp, realReadyDescriptors, nextRound, now);

                var rearmed = _CloneTicker(completionJob);
                rearmed.Lease = releasedNext.Next;
                rearmed.Status = JobStatus.Idle;
                rearmed.ExecutionTime = now.UtcDateTime;
                rearmed.RetryCount = 0;
                rearmed.UpdatedAt = now;
                rearmed.ChangedAt = _NextChangeMarker();
                _timeJobs[completionRow.Key] = rearmed;
                _SyncReconcileCandidate(rearmed);

                _RecordWorkflowEventLocked(
                    workflowId,
                    updatedComp.Revision,
                    JobWorkflowEventKind.CompensationRoundPublished,
                    JobWorkflowStatus.Compensating,
                    updatedComp.EndReason,
                    now,
                    compensationRound: nextRound
                );

                return Task.FromResult(
                    new WorkflowCompletionResult
                    {
                        Settled = false,
                        PublishedCompensationRound = nextRound,
                        WakeScheduler = true,
                    }
                );
            }

            // Already in a terminal or parked status (e.g., CompensationFailed, Succeeded, etc.): settle completion cleanly.
            var settledOther = RowLeaseRules.Settle(completionJob.Lease, completionRow.Generation, now);
            if (!settledOther.Wrote)
            {
                return Task.FromResult(WorkflowCompletionResult.Lost);
            }

            _WriteSettledCompletionRowLocked(completionJob, settledOther.Next, now);

            return Task.FromResult(new WorkflowCompletionResult { Settled = true });
        }
    }

    private void _WriteSettledCompletionRowLocked(
        TTimeJob completionJob,
        RowLeaseSnapshot settledLease,
        DateTimeOffset now
    )
    {
        var settledRow = _CloneTicker(completionJob);
        settledRow.Lease = settledLease;
        settledRow.Status = JobStatus.Succeeded;
        settledRow.ExecutedAt = now;
        settledRow.UpdatedAt = now;
        settledRow.ChangedAt = _NextChangeMarker();
        _timeJobs[completionJob.Id] = settledRow;

        _CloseAttempt(
            _timeJobAttempts,
            completionJob.Id,
            completionJob.Lease.Holder,
            new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = now.UtcDateTime },
            insertWhenMissing: true
        );
        _SyncReconcileCandidate(settledRow);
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
            && instance.Status.IsFinal()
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
            Revision = instance.Revision,
            EndReason = instance.EndReason,
            CurrentCompensationRound = instance.CurrentCompensationRound,
            TenantId = instance.TenantId,
            CorrelationId = instance.CorrelationId,
            RetentionSeconds = instance.RetentionSeconds,
            PurgeAfter = instance.PurgeAfter,
            CreatedAt = instance.CreatedAt,
            CompletedAt = instance.CompletedAt,
            ChangedAt = instance.ChangedAt,
        };
    }
}
