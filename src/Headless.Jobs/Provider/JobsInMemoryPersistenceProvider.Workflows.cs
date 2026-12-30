// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider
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

    private bool _WorkflowCompletionAllowsClaim(TimeJobEntity job)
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
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        Argument.IsNotNull(staticCompensations);
        JobContract.ValidateWorkflowDeadlinePair(deadlineDuration, instance.DeadlineAt);

        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            _AddWorkflow(instance, root, completionJob, staticCompensations, deadlineDuration, seeder)
        );
    }

    private TimeJobDueTimeSeedResult _AddWorkflow(
        JobWorkflowInstanceEntity instance,
        TimeJobEntity root,
        TimeJobEntity completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder
    )
    {
        lock (_keyedOperations)
        {
            JobIntentFingerprint.RejectOrdinaryMutation(root);
            var flattened = new List<TimeJobEntity>();
            _CollectSubtree(root, parentId: null, flattened);
            flattened.Add(completionJob);

            if (_workflowInstances.ContainsKey(instance.Id))
            {
                return default;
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
                    node.ScheduledAt,
                    node.JoinId,
                    node.JoinPolicy
                );

                _RejectKeyedParent(node.ParentId);
                _RejectFanOutAttach(node, addedToStoredParent: false);
                if (!seen.Add(node.Id) || _timeJobs.ContainsKey(node.Id))
                {
                    return default;
                }
            }

            var now = _timeProvider.GetUtcNow();
            var persistedDeadlineAt = JobContract.ResolveWorkflowDeadlineAt(deadlineDuration, instance.DeadlineAt, now);
            instance.DeadlineAt = persistedDeadlineAt;

            DateTimeOffset? storeNow = null;
            if (seeder is not null)
            {
                storeNow = now;
                TimeJobDueTimeSeeding.Apply([root, completionJob], seeder, storeNow.Value);
            }

            // Stamp EligibleAt on the root workflow step (waits are never roots; gated descendants stay null).
            if (!JobContract.IsReservedWorkflowFunction(root.Function))
            {
                root.EligibleAt = _ComputeEligibleAt(root, now);
            }

            // A workflow stored already ended never waits, so it holds no signal key another workflow could need.
            var replacedExpired =
                instance.Status == JobWorkflowStatus.Skipped
                    ? []
                    : _ValidateAndReserveWorkflowSignalsLocked(instance.Id, root, flattened, now);

            var storedInstance = _CloneWorkflowInstance(instance);
            storedInstance.Revision = 1;
            storedInstance.ChangedAt = _NextChangeMarker();
            if (!_workflowInstances.TryAdd(storedInstance.Id, storedInstance))
            {
                return default;
            }

            var committed = _CommitValidatedSubtrees(flattened);
            if (committed == 0)
            {
                _workflowInstances.TryRemove(storedInstance.Id, out _);
                return default;
            }

            _SyncDeadlineIndex(storedInstance, storedInstance.Id);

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
                storedInstance.Status,
                storedInstance.EndReason,
                now
            );

            return new TimeJobDueTimeSeedResult
            {
                StoreNow = storeNow,
                AffectedRows = committed,
                ReplacedExpiredSignalReplies = replacedExpired.Count > 0 ? replacedExpired : null,
                WorkflowDeadlineAt = persistedDeadlineAt,
            };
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
            var pastDeadline = instance.DeadlineAt is { } deadlineAt && now >= deadlineAt;
            if (
                instance.Status == JobWorkflowStatus.Running
                && instance.EndReason is null
                && !pastDeadline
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
            else if (
                instance.Status == JobWorkflowStatus.Failed
                && instance.EndReason == JobWorkflowEndReason.Failure
                && !pastDeadline
                && compensationStepCounts.Count == 0
                && _PlanWorkflowRetryLocked(workflowId, instance, now, out _, out _).CanRetry
                && !(instance.CronJobId is { } definitionId && _RetryWouldOverlap(definitionId))
            )
            {
                actions |= JobWorkflowActions.Retry;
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
                    DeadlineAt = instance.DeadlineAt,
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

        lock (_keyedOperations)
        {
            return Task.FromResult<JobWorkflowStatus?>(
                _workflowInstances.TryGetValue(workflowId, out var instance) ? instance.Status : null
            );
        }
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
            var forwardMembers = new List<TimeJobEntity>();
            var forwardProjections = new List<WorkflowMemberProjection>();
            var hasUnfinished = false;
            var hasUnfinishedForward = false;
            var hasUnfinishedCompensation = false;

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

                    if (!member.IsCompensationJob)
                    {
                        forwardMembers.Add(member);
                    }

                    if (!ChainRunConditionRules.IsTerminal(member.Status))
                    {
                        hasUnfinished = true;
                        if (member.IsCompensationJob)
                        {
                            hasUnfinishedCompensation = true;
                        }
                        else
                        {
                            hasUnfinishedForward = true;
                        }

                        continue;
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
                                SkippedReason = member.SkippedReason,
                                ExecutedAt = member.ExecutedAt,
                            }
                        );
                    }
                }
            }

            if (hasUnfinished)
            {
                if (
                    hasUnfinishedForward
                    && instance.Status == JobWorkflowStatus.Running
                    && instance.EndReason is null
                    && instance.DeadlineAt is { } deadlineAt
                    && now >= deadlineAt
                )
                {
                    if (
                        RowLeaseRules.Judge(completionJob.Lease, completionRow.Generation, now)
                        != LeaseFenceStatus.Current
                    )
                    {
                        return Task.FromResult(WorkflowCompletionResult.Lost);
                    }

                    // If every remaining non-terminal forward member is an unreachable Idle dead branch (e.g., an
                    // untaken Catch or Decision branch whose parent already finished cleanly before the deadline),
                    // prune those dead branches as Skipped and evaluate the real forward work instead of failing
                    // an already-succeeded workflow as Deadline.
                    var unreachableDeadBranches = !hasUnfinishedCompensation
                        ? JobWorkflowOutcomeEvaluator.FindAllUnreachableIdleForwardMembers(
                            forwardMembers,
                            static m => m.Id,
                            static m => m.ParentId,
                            static m => m.RunCondition,
                            static m => m.DecisionPath,
                            static m => m.SelectedDecisionPath,
                            static m => m.Status
                        )
                        : null;

                    if (unreachableDeadBranches is not null)
                    {
                        var prunedAll = true;
                        foreach (var (deadId, skipReason) in unreachableDeadBranches)
                        {
                            if (!_timeJobs.TryGetValue(deadId, out var deadMember))
                            {
                                continue;
                            }

                            if (deadMember.Status == JobStatus.Idle)
                            {
                                var skipped = _CloneTicker(deadMember);
                                skipped.Status = JobStatus.Skipped;
                                skipped.SkippedReason = skipReason;
                                skipped.ExecutedAt = now;
                                skipped.AttemptStartedAt = null;
                                skipped.Lease = _Revoked(deadMember.Lease);
                                skipped.UpdatedAt = now;
                                skipped.ChangedAt = _NextChangeMarker();
                                if (!_TryUpdateTimeJob(deadId, skipped, deadMember))
                                {
                                    prunedAll = false;
                                    break;
                                }

                                _SyncReconcileCandidate(skipped);
                                if (JobContract.IsWorkflowWaitFunction(skipped.Function))
                                {
                                    _CloseSignalKeysForJobsLocked([deadId], now);
                                }

                                forwardProjections.Add(
                                    new WorkflowMemberProjection
                                    {
                                        Id = skipped.Id,
                                        ParentId = skipped.ParentId,
                                        RunCondition = skipped.RunCondition,
                                        JoinId = skipped.JoinId,
                                        JoinPolicy = skipped.JoinPolicy,
                                        Status = skipped.Status,
                                        SkippedReason = skipped.SkippedReason,
                                        ExecutedAt = skipped.ExecutedAt,
                                    }
                                );
                            }
                            else if (!ChainRunConditionRules.IsTerminal(deadMember.Status))
                            {
                                prunedAll = false;
                                break;
                            }
                            else
                            {
                                forwardProjections.Add(
                                    new WorkflowMemberProjection
                                    {
                                        Id = deadMember.Id,
                                        ParentId = deadMember.ParentId,
                                        RunCondition = deadMember.RunCondition,
                                        JoinId = deadMember.JoinId,
                                        JoinPolicy = deadMember.JoinPolicy,
                                        Status = deadMember.Status,
                                        SkippedReason = deadMember.SkippedReason,
                                        ExecutedAt = deadMember.ExecutedAt,
                                    }
                                );
                            }
                        }

                        if (prunedAll)
                        {
                            hasUnfinished = false;
                        }
                    }

                    if (hasUnfinished)
                    {
                        var drained = _DrainWorkflowForTerminationLocked(
                            workflowId,
                            JobWorkflowEndReason.Deadline,
                            now,
                            fencedCompletionRow: completionRow
                        );

                        if (!drained.Accepted)
                        {
                            return Task.FromResult(WorkflowCompletionResult.Lost);
                        }

                        return Task.FromResult(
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
                }

                if (hasUnfinished)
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
            }

            if (instance.Status == JobWorkflowStatus.Running)
            {
                var (outcome, resolvedEndReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
                    instance.EndReason,
                    instance.DeadlineAt,
                    forwardProjections
                );
                var descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
                var hasArmedPending =
                    outcome != JobWorkflowStatus.Succeeded
                    && descriptors.Exists(static d => d.IsArmed && d.State == JobCompensationDescriptorState.Pending);

                if (hasArmedPending)
                {
                    var endReason = resolvedEndReason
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
                        _SyncDeadlineIndex(failedComp, workflowId);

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
                    _SyncDeadlineIndex(compensating, workflowId);

                    _PublishCompensationRoundJobsLocked(compensating, plan.ReadyDescriptors, round: 1, now);

                    _ReleaseAndRearmCompletionRowLocked(completionRow.Key, completionRow.Generation, now);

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
                finished.EndReason = resolvedEndReason;
                finished.CompletedAt = now;
                finished.PurgeAfter = finished.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
                finished.Revision = instance.Revision + 1;
                finished.ChangedAt = _NextChangeMarker();
                _workflowInstances[workflowId] = finished;
                _SyncDeadlineIndex(finished, workflowId);
                _SyncPurgeIndex(finished, workflowId);

                // Close any remaining Reserved/Armed keys when the workflow ends in a status retry cannot reopen
                // (Succeeded, Cancelled, or Failed due to Deadline — expired workflows cannot be retried).
                if (outcome != JobWorkflowStatus.Failed || resolvedEndReason == JobWorkflowEndReason.Deadline)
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
                    _SyncDeadlineIndex(compensated, workflowId);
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

                _ReleaseAndRearmCompletionRowLocked(completionRow.Key, completionRow.Generation, now);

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
        TimeJobEntity completionJob,
        RowLeaseSnapshot settledLease,
        DateTimeOffset now
    )
    {
        // Every write to a running completion row holds _keyedOperations, so this compare-and-swap cannot lose.
        _ = _TryWriteSettledCompletionRowLocked(completionJob, settledLease, now);
    }

    private bool _TryWriteSettledCompletionRowLocked(
        TimeJobEntity completionJob,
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
        if (!_TryUpdateTimeJob(completionJob.Id, settledRow, completionJob))
        {
            return false;
        }

        _CloseAttempt(
            _timeJobAttempts,
            completionJob.Id,
            completionJob.Lease.Holder,
            new JobAttemptEnd { Outcome = JobAttemptOutcome.Succeeded, EndedAt = now },
            insertWhenMissing: true
        );
        _SyncReconcileCandidate(settledRow);
        return true;
    }

    public Task<DateTimeOffset?> ReleaseWorkflowCompletionAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            TimeJobEntity? completionJob = null;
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
                return Task.FromResult<DateTimeOffset?>(null);
            }

            var now = _timeProvider.GetUtcNow();
            var updated = _CloneTicker(completionJob);
            updated.ScheduledAt = now;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            if (_TryUpdateTimeJob(completionJob.Id, updated, completionJob))
            {
                _SyncReconcileCandidate(updated);
                return Task.FromResult<DateTimeOffset?>(now);
            }

            return Task.FromResult<DateTimeOffset?>(null);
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
                updated.ScheduledAt = now;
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
                && member.ScheduledAt is { } due
                && due > now
            )
            {
                var updated = _CloneTicker(member);
                updated.ScheduledAt = now;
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

    private bool _IsFinishedWorkflowWithinHighWater(Guid workflowId, DateTimeOffset highWaterMark)
    {
        return _workflowInstances.TryGetValue(workflowId, out var instance)
            && instance.Status.IsFinal()
            && instance.ChangedAt <= highWaterMark;
    }

    // Takes _keyedOperations inside the definition lock. Nothing takes a definition lock while holding
    // _keyedOperations, so the order cannot invert.
    private bool _HasUnfinishedRecurringWorkflow(Guid cronJobId)
    {
        lock (_keyedOperations)
        {
            foreach (var instance in _workflowInstances.Values)
            {
                if (instance.CronJobId != cronJobId)
                {
                    continue;
                }

                if (!instance.Status.IsFinal())
                {
                    return true;
                }

                // A final workflow can still have a member finishing, such as one running when it was cancelled.
                if (
                    _workflowMembers.TryGetValue(instance.Id, out var memberIds)
                    && memberIds.Keys.Any(id =>
                        _timeJobs.TryGetValue(id, out var member) && !ChainRunConditionRules.IsTerminal(member.Status)
                    )
                )
                {
                    return true;
                }
            }

            return false;
        }
    }

    // Caller holds the definition lock, so the workflow and its receipt publish under one materialization mutex.
    private void _StartRecurringWorkflow(
        CronJobOccurrenceEntity receipt,
        RecurringWorkflowRun workflow,
        DateTimeOffset storeNow
    )
    {
        var seeded = _AddWorkflow(
            workflow.Instance,
            workflow.Root,
            workflow.CompletionJob,
            workflow.CompensationDescriptors,
            workflow.DeadlineDuration,
            workflow.Seeder
        );

        if (seeded.AffectedRows == 0)
        {
            throw new InvalidOperationException($"Workflow '{workflow.Instance.Id}' could not be stored.");
        }

        workflow.MarkReceipt(receipt, storeNow);
    }

    private static JobWorkflowInstanceEntity _CloneWorkflowInstance(JobWorkflowInstanceEntity instance)
    {
        return new JobWorkflowInstanceEntity
        {
            Id = instance.Id,
            CronJobId = instance.CronJobId,
            Name = instance.Name,
            RootFunction = instance.RootFunction,
            Status = instance.Status,
            Revision = instance.Revision,
            EndReason = instance.EndReason,
            DeadlineAt = instance.DeadlineAt,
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

    public Task<WorkflowDeadlinePeek> GetNextWorkflowDeadlineAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            const int maxFutureScanEntries = 256;
            var now = _timeProvider.GetUtcNow();
            if (_deadlineByDeadlineAt.Count == 0)
            {
                return Task.FromResult(new WorkflowDeadlinePeek { StoreNow = now });
            }

            DateTimeOffset? earliestWakeAt = null;
            var futureScanned = 0;

            // Scan all past-due entries (deadlineAt <= now) so backed-off or active-leased past-due peers never
            // starve a ready expired workflow; bound only future entries beyond now.
            foreach (var (deadlineAt, workflowId) in _deadlineByDeadlineAt)
            {
                if (deadlineAt > now && ++futureScanned > maxFutureScanEntries)
                {
                    break;
                }

                // Since _deadlineByDeadlineAt is ordered ascending by DeadlineAt, once DeadlineAt >= earliestWakeAt
                // no later workflow can have max(DeadlineAt, ScheduledAt) < earliestWakeAt.
                if (earliestWakeAt is { } currentBest && deadlineAt >= currentBest)
                {
                    break;
                }

                if (
                    !_workflowInstances.TryGetValue(workflowId, out var instance)
                    || instance.Status != JobWorkflowStatus.Running
                    || instance.EndReason is not null
                    || instance.DeadlineAt != deadlineAt
                )
                {
                    continue;
                }

                var completion = _FindWorkflowCompletionLocked(workflowId);
                if (completion is null || !_CanClaimExpiredCompletion(completion, now))
                {
                    continue;
                }

                var backedOff = completion.RetryCount > 0 && completion.ScheduledAt is { } retryDue && retryDue > now;

                if (!backedOff)
                {
                    if (deadlineAt <= now)
                    {
                        return Task.FromResult(
                            new WorkflowDeadlinePeek
                            {
                                StoreNow = now,
                                NextWakeAt = now,
                                HasDueExpired = true,
                            }
                        );
                    }

                    var candidateAt = deadlineAt;
                    if (earliestWakeAt is null || candidateAt < earliestWakeAt.Value)
                    {
                        earliestWakeAt = candidateAt;
                    }

                    // Every subsequent entry has DeadlineAt >= this non-backed-off entry, so we can stop.
                    break;
                }

                var effectiveAt =
                    completion.ScheduledAt!.Value > deadlineAt ? completion.ScheduledAt.Value : deadlineAt;

                if (earliestWakeAt is null || effectiveAt < earliestWakeAt.Value)
                {
                    earliestWakeAt = effectiveAt;
                }
            }

            return Task.FromResult(
                new WorkflowDeadlinePeek
                {
                    StoreNow = now,
                    NextWakeAt = earliestWakeAt,
                    HasDueExpired = false,
                }
            );
        }
    }

    public async IAsyncEnumerable<TimeJobEntity> ClaimExpiredWorkflowCompletionsAsync(
        int maxBatchSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        List<TimeJobEntity> claimed = [];

        lock (_keyedOperations)
        {
            if (_deadlineByDeadlineAt.Count > 0)
            {
                var now = _timeProvider.GetUtcNow();

                foreach (var (deadlineAt, workflowId) in _deadlineByDeadlineAt)
                {
                    if (claimed.Count >= maxBatchSize || deadlineAt > now)
                    {
                        break;
                    }

                    if (
                        !_workflowInstances.TryGetValue(workflowId, out var instance)
                        || instance.Status != JobWorkflowStatus.Running
                        || instance.EndReason is not null
                        || instance.DeadlineAt != deadlineAt
                    )
                    {
                        continue;
                    }

                    var completion = _FindWorkflowCompletionLocked(workflowId);
                    if (completion is null || !_CanClaimExpiredCompletion(completion, now))
                    {
                        continue;
                    }

                    // Respect stored store-error retry backoff so backed-off rows neither spin nor starve peers.
                    if (completion.RetryCount > 0 && completion.ScheduledAt is { } retryDue && retryDue > now)
                    {
                        continue;
                    }

                    if (!_TryGrantForJob(completion, now, out var granted))
                    {
                        continue;
                    }

                    var updated = _CloneTicker(completion);
                    updated.Lease = granted;
                    updated.Status = JobStatus.Queued;
                    updated.UpdatedAt = now;
                    updated.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(completion.Id, updated, completion))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(updated);
                    claimed.Add(_ForQueueTimeJobs(updated));
                }
            }
        }

        foreach (var item in claimed)
        {
            yield return item;
        }

        await Task.CompletedTask.ConfigureAwait(false);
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
        cancellationToken.ThrowIfCancellationRequested();

        Guid[] result;
        DateTimeOffset settledAt;
        List<(Guid JobId, string? Holder)>? attemptsToClose = null;

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            settledAt = now;
            if (
                !_workflowInstances.TryGetValue(workflowId, out var instance)
                || instance.DeadlineAt is not { } deadlineAt
                || now < deadlineAt
            )
            {
                return Task.FromResult(Array.Empty<Guid>());
            }

            var allRows = new List<FencedRow<Guid>>(leasedDescendants.Length + 1) { row };
            allRows.AddRange(leasedDescendants);
            allRows.Sort(static (a, b) => a.Key.CompareTo(b.Key));

            var settledIds = new List<Guid>(allRows.Count);
            foreach (var target in allRows)
            {
                if (
                    !_timeJobs.TryGetValue(target.Key, out var job)
                    || job.WorkflowId != workflowId
                    || job.IsCompensationJob
                    || JobContract.IsWorkflowCompletionFunction(job.Function)
                    || ChainRunConditionRules.IsTerminal(job.Status)
                )
                {
                    continue;
                }

                var settled = RowLeaseRules.Settle(job.Lease, target.Generation, now);
                if (!settled.Wrote)
                {
                    continue;
                }

                var cancelled = _CloneTicker(job);
                cancelled.Status = JobStatus.Cancelled;
                cancelled.CancelRequested = true;
                cancelled.CancelRequestedAt = job.CancelRequestedAt ?? now;
                cancelled.ExecutedAt = now;
                cancelled.AttemptStartedAt = null;
                cancelled.Lease = settled.Next;
                cancelled.UpdatedAt = now;
                cancelled.ChangedAt = _NextChangeMarker();

                if (_TryUpdateTimeJob(job.Id, cancelled, job))
                {
                    _SyncReconcileCandidate(cancelled);
                    settledIds.Add(job.Id);
                    (attemptsToClose ??= []).Add((job.Id, job.Lease.Holder));
                    if (JobContract.IsWorkflowWaitFunction(job.Function))
                    {
                        _CloseSignalKeysForJobsLocked([job.Id], now);
                    }
                }
            }

            if (settledIds.Count > 0)
            {
                _BringFutureWorkflowCompletionForward(workflowId, now);
                _ReleaseReadyWorkflowCompletion(workflowId, now);
            }

            result = [.. settledIds];
        }

        // Outside _keyedOperations: _attemptsLock is never taken while holding _keyedOperations.
        // insertWhenMissing: false closes an attempt already opened (e.g. before static compensation arming) without
        // fabricating an attempt for pre-execution or retry-backoff settles.
        if (attemptsToClose is not null)
        {
            var attemptEnd = _StoreAttemptEnd(JobAttemptOutcome.Cancelled, settledAt, "Workflow deadline elapsed.");
            foreach (var (jobId, holder) in attemptsToClose)
            {
                _CloseAttempt(_timeJobAttempts, jobId, holder, attemptEnd, insertWhenMissing: false);
            }
        }

        return Task.FromResult(result);
    }

    private TimeJobEntity? _FindWorkflowCompletionLocked(Guid workflowId)
    {
        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return null;
        }

        foreach (var memberId in memberIds.Keys)
        {
            if (
                _timeJobs.TryGetValue(memberId, out var member)
                && JobContract.IsWorkflowCompletionFunction(member.Function)
            )
            {
                return member;
            }
        }

        return null;
    }

    private static bool _CanClaimExpiredCompletion(TimeJobEntity completion, DateTimeOffset now) =>
        completion.Status == JobStatus.Idle
        || (completion.Status == JobStatus.Queued && !_IsLeaseLive(completion.Lease, now));

    private bool _WorkflowDeadlineAllowsClaim(TimeJobEntity job, DateTimeOffset now)
    {
        if (
            job.WorkflowId is not { } workflowId
            || job.IsCompensationJob
            || JobContract.IsWorkflowCompletionFunction(job.Function)
        )
        {
            return true;
        }

        return !_workflowInstances.TryGetValue(workflowId, out var instance)
            || instance.DeadlineAt is not { } deadlineAt
            || now < deadlineAt;
    }

    private bool _IsWorkflowDeadlineExpiredLocked(Guid workflowId, DateTimeOffset now) =>
        _workflowInstances.TryGetValue(workflowId, out var instance)
        && instance.DeadlineAt is { } deadlineAt
        && now >= deadlineAt;
}
