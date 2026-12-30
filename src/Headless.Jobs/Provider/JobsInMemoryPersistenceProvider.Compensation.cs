// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider
{
    // All collections below are guarded by _keyedOperations so multi-row workflow transitions publish atomically.
    private readonly Dictionary<Guid, List<JobCompensationDescriptorEntity>> _workflowCompensations = [];
    private readonly Dictionary<Guid, List<JobWorkflowEventEntity>> _workflowEvents = [];

    // Incremental dispatch-grace index: (EligibleAt, JobId) for runnable workflow members (forward & undo; never waits
    // or completion rows), so SweepExpiredWorkflowDispatchGraceAsync reads only expired candidates in O(batch log N).
    private readonly Lock _dispatchGraceIndexLock = new();
    private readonly SortedSet<(DateTimeOffset EligibleAt, Guid JobId)> _dispatchGraceByEligibleAt = [];
    private readonly Dictionary<Guid, DateTimeOffset> _dispatchGraceEntries = [];

    // Incremental purge index: (PurgeAfter, WorkflowId) for final workflows with retention configured,
    // so PurgeExpiredWorkflowsAsync reads only expired workflows in O(batch log N) instead of scanning all instances.
    private readonly SortedSet<(DateTimeOffset PurgeAfter, Guid WorkflowId)> _purgeByPurgeAfter = [];
    private readonly Dictionary<Guid, DateTimeOffset> _purgeIndexedAt = [];
    private int _purgeIndexCount;

    // Incremental deadline index: (DeadlineAt, WorkflowId) for Running, undecided workflows with a deadline,
    // so GetNextWorkflowDeadlineAsync and ClaimExpiredWorkflowCompletionsAsync read only the earliest/due prefix
    // without scanning _workflowInstances under _keyedOperations.
    private readonly SortedSet<(DateTimeOffset DeadlineAt, Guid WorkflowId)> _deadlineByDeadlineAt = [];
    private readonly Dictionary<Guid, DateTimeOffset> _deadlineIndexedAt = [];

    private void _SyncDeadlineIndex(JobWorkflowInstanceEntity? instance, Guid workflowId)
    {
        var eligible =
            instance is not null
            && instance.Status == JobWorkflowStatus.Running
            && instance.EndReason is null
            && instance.DeadlineAt is not null;

        if (eligible)
        {
            var target = instance!.DeadlineAt!.Value;
            if (_deadlineIndexedAt.TryGetValue(workflowId, out var existing))
            {
                if (existing == target)
                {
                    return;
                }

                _deadlineByDeadlineAt.Remove((existing, workflowId));
            }

            _deadlineIndexedAt[workflowId] = target;
            _deadlineByDeadlineAt.Add((target, workflowId));
        }
        else if (_deadlineIndexedAt.Remove(workflowId, out var existing))
        {
            _deadlineByDeadlineAt.Remove((existing, workflowId));
        }
    }

    private DateTimeOffset? _GetEarliestWorkflowDeadlineLocked(DateTimeOffset now)
    {
        if (_deadlineByDeadlineAt.Count == 0)
        {
            return null;
        }

        DateTimeOffset? earliest = null;

        // Seek future deadlines directly so past-due backed-off workflows cannot hide a nearer upcoming deadline.
        if (now < DateTimeOffset.MaxValue)
        {
            foreach (
                var (futureDeadline, futureWorkflowId) in _deadlineByDeadlineAt.GetViewBetween(
                    (now.AddTicks(1), Guid.Empty),
                    (DateTimeOffset.MaxValue, Guid.AllBitsSet)
                )
            )
            {
                if (earliest is { } best && futureDeadline >= best)
                {
                    break;
                }

                if (
                    !_workflowInstances.TryGetValue(futureWorkflowId, out var futureInstance)
                    || futureInstance.Status != JobWorkflowStatus.Running
                    || futureInstance.EndReason is not null
                    || futureInstance.DeadlineAt != futureDeadline
                )
                {
                    continue;
                }

                var candidate = futureDeadline;
                var completion = _FindWorkflowCompletionLocked(futureWorkflowId);
                if (completion is { RetryCount: > 0, ScheduledAt: { } retryDue } && retryDue > candidate)
                {
                    candidate = retryDue;
                }

                if (candidate > now && (earliest is null || candidate < earliest.Value))
                {
                    earliest = candidate;
                }
            }
        }

        // Check past-due deadlines whose completion row is waiting in future retry backoff.
        foreach (
            var (deadlineAt, workflowId) in _deadlineByDeadlineAt.GetViewBetween(
                (DateTimeOffset.MinValue, Guid.Empty),
                (now, Guid.AllBitsSet)
            )
        )
        {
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
            if (
                completion is { RetryCount: > 0, ScheduledAt: { } retryDue }
                && retryDue > now
                && (earliest is null || retryDue < earliest.Value)
            )
            {
                earliest = retryDue;
            }
        }

        return earliest;
    }

    private void _SyncPurgeIndex(JobWorkflowInstanceEntity? instance, Guid workflowId)
    {
        var eligible = instance is not null && instance.Status.IsFinal() && instance.PurgeAfter is not null;

        if (eligible)
        {
            var target = instance!.PurgeAfter!.Value;
            if (_purgeIndexedAt.TryGetValue(workflowId, out var existing))
            {
                if (existing == target)
                {
                    return;
                }

                _purgeByPurgeAfter.Remove((existing, workflowId));
            }

            _purgeIndexedAt[workflowId] = target;
            _purgeByPurgeAfter.Add((target, workflowId));
            Volatile.Write(ref _purgeIndexCount, _purgeByPurgeAfter.Count);
        }
        else if (_purgeIndexedAt.Remove(workflowId, out var existing))
        {
            _purgeByPurgeAfter.Remove((existing, workflowId));
            Volatile.Write(ref _purgeIndexCount, _purgeByPurgeAfter.Count);
        }
    }

    private void _SyncDispatchGraceIndex(TimeJobEntity? job, Guid jobId)
    {
        lock (_dispatchGraceIndexLock)
        {
            var eligible =
                job is not null
                && job.WorkflowId is not null
                && job.EligibleAt is not null
                && !job.CancelRequested
                && job.Status is JobStatus.Idle or JobStatus.Queued
                && !JobContract.IsReservedWorkflowFunction(job.Function);

            if (eligible)
            {
                var target = job!.EligibleAt!.Value;
                if (_dispatchGraceEntries.TryGetValue(jobId, out var existing))
                {
                    if (existing == target)
                    {
                        return;
                    }

                    _dispatchGraceByEligibleAt.Remove((existing, jobId));
                }

                _dispatchGraceEntries[jobId] = target;
                _dispatchGraceByEligibleAt.Add((target, jobId));
            }
            else if (_dispatchGraceEntries.Remove(jobId, out var existing))
            {
                _dispatchGraceByEligibleAt.Remove((existing, jobId));
            }
        }
    }

    private DateTimeOffset? _GetEarliestDispatchGraceDeadline(DateTimeOffset now)
    {
        lock (_dispatchGraceIndexLock)
        {
            if (_dispatchGraceByEligibleAt.Count == 0)
            {
                return null;
            }

            foreach (var (eligibleAt, jobId) in _dispatchGraceByEligibleAt)
            {
                if (
                    !_timeJobs.TryGetValue(jobId, out var job)
                    || job.CancelRequested
                    || job.Status is not (JobStatus.Idle or JobStatus.Queued)
                    || _IsLeaseLive(job.Lease, now)
                    || _IsInRetryBackoff(job, now)
                )
                {
                    continue;
                }

                var deadline = JobContract.SafeAddOffset(eligibleAt, _workflowDispatchGrace);
                if (deadline > now)
                {
                    return deadline;
                }
            }

            return null;
        }
    }

    private static bool _IsInRetryBackoff(TimeJobEntity job, DateTimeOffset now) =>
        job.RetryCount > 0 && job.ScheduledAt is { } due && due > now;

    private static bool _IsIncompatibleBackedOff(TimeJobEntity job, DateTimeOffset now) =>
        job.IncompatibleBackoffUntil is { } until && until > now;

    private static DateTimeOffset _ComputeEligibleAt(TimeJobEntity job, DateTimeOffset now)
    {
        if (job.ScheduledAt is { } due)
        {
            return due > now ? due : now;
        }

        return now;
    }

    private void _RecordWorkflowEventLocked(
        Guid workflowId,
        long revision,
        JobWorkflowEventKind kind,
        JobWorkflowStatus status,
        JobWorkflowEndReason? endReason,
        DateTimeOffset occurredAt,
        int? compensationRound = null,
        Guid? targetJobId = null,
        string? actor = null,
        string? reason = null,
        string? diagnostics = null
    )
    {
        if (!_workflowEvents.TryGetValue(workflowId, out var events))
        {
            events = [];
            _workflowEvents[workflowId] = events;
        }

        events.Add(
            new JobWorkflowEventEntity
            {
                WorkflowId = workflowId,
                Revision = revision,
                Kind = kind,
                Status = status,
                EndReason = endReason,
                CompensationRound = compensationRound,
                TargetJobId = targetJobId,
                Actor = actor,
                Reason = reason,
                Diagnostics = _BoundDiagnostics(diagnostics),
                OccurredAt = occurredAt,
            }
        );
    }

    private static string? _BoundDiagnostics(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= JobWorkflowEventEntity.DiagnosticsMaxLength
            ? value
            : value[..JobWorkflowEventEntity.DiagnosticsMaxLength];
    }

    public Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        FencedRow<Guid> stepRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stepRow);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            if (
                !_timeJobs.TryGetValue(stepRow.Key, out var step)
                || step.WorkflowId != workflowId
                || step.IsCompensationJob
                || !_IsCurrentRun(step.Status, step.Lease, stepRow.Generation, now)
            )
            {
                return Task.FromResult(JobCompensationArmOutcome.FenceLost);
            }

            if (!_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                return Task.FromResult(JobCompensationArmOutcome.FenceLost);
            }

            if (instance.EndReason == JobWorkflowEndReason.Deadline)
            {
                return Task.FromResult(JobCompensationArmOutcome.DeadlineExpired);
            }

            if (step.CancelRequested)
            {
                return Task.FromResult(JobCompensationArmOutcome.FenceLost);
            }

            if (
                instance.Status == JobWorkflowStatus.Running
                && instance.EndReason is null
                && instance.DeadlineAt is { } deadlineAt
                && now >= deadlineAt
            )
            {
                return Task.FromResult(JobCompensationArmOutcome.DeadlineExpired);
            }

            if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
            {
                return Task.FromResult(JobCompensationArmOutcome.FenceLost);
            }

            if (!_workflowCompensations.TryGetValue(workflowId, out var descriptors))
            {
                return Task.FromResult(JobCompensationArmOutcome.AlreadyArmed);
            }

            for (var i = 0; i < descriptors.Count; i++)
            {
                var descriptor = descriptors[i];
                if (descriptor.StepId == stepRow.Key && descriptor.IsStatic)
                {
                    if (descriptor.IsArmed)
                    {
                        return Task.FromResult(JobCompensationArmOutcome.AlreadyArmed);
                    }

                    descriptor.IsArmed = true;
                    descriptor.ArmedAt = now;
                    return Task.FromResult(JobCompensationArmOutcome.Armed);
                }
            }

            return Task.FromResult(JobCompensationArmOutcome.AlreadyArmed);
        }
    }

    public Task<JobCompensationRegistrationResult> RegisterWorkflowCompensationAsync(
        JobCompensationRegistrationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();

            if (
                !_timeJobs.TryGetValue(request.StepId, out var step)
                || step.WorkflowId != request.WorkflowId
                || step.IsCompensationJob
                || !_IsCurrentRun(step.Status, step.Lease, request.ClaimGeneration, now)
                || (request.ClaimOwner is not null && !_IsHeldBy(step.Lease, request.ClaimOwner))
            )
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult { Outcome = JobCompensationRegistrationOutcome.FenceLost }
                );
            }

            if (!_workflowInstances.TryGetValue(request.WorkflowId, out var instance))
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult { Outcome = JobCompensationRegistrationOutcome.FenceLost }
                );
            }

            if (instance.EndReason == JobWorkflowEndReason.Deadline)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.DeadlineExpired,
                    }
                );
            }

            if (step.CancelRequested)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult { Outcome = JobCompensationRegistrationOutcome.FenceLost }
                );
            }

            if (
                instance.Status == JobWorkflowStatus.Running
                && instance.EndReason is null
                && instance.DeadlineAt is { } deadlineAt
                && now >= deadlineAt
            )
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.DeadlineExpired,
                    }
                );
            }

            if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult { Outcome = JobCompensationRegistrationOutcome.FenceLost }
                );
            }

            if (!_workflowCompensations.TryGetValue(request.WorkflowId, out var descriptors))
            {
                descriptors = [];
                _workflowCompensations[request.WorkflowId] = descriptors;
            }

            var stepCount = 0;
            // Ordinal 0 is reserved for static compensations; dynamic registrations start at 1.
            var maxOrdinal = 0;
            long totalWorkflowBytes = 0;

            for (var i = 0; i < descriptors.Count; i++)
            {
                var existing = descriptors[i];
                totalWorkflowBytes += existing.RequestPayloadBytes;

                if (existing.StepId != request.StepId)
                {
                    continue;
                }

                stepCount++;
                if (existing.Ordinal > maxOrdinal)
                {
                    maxOrdinal = existing.Ordinal;
                }

                if (
                    string.Equals(existing.Function, request.Function, StringComparison.Ordinal)
                    && existing.HasExplicitOperationKey == request.HasExplicitOperationKey
                    && string.Equals(existing.OperationKey, request.OperationKey, StringComparison.Ordinal)
                )
                {
                    if (_MatchesRegistration(existing, request))
                    {
                        if (!existing.IsArmed)
                        {
                            existing.IsArmed = true;
                            existing.ArmedAt = now;
                        }

                        return Task.FromResult(
                            new JobCompensationRegistrationResult
                            {
                                Outcome = JobCompensationRegistrationOutcome.Replayed,
                            }
                        );
                    }

                    return Task.FromResult(
                        new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.Conflict,
                            Message =
                                $"Conflicting compensation registration for step '{request.StepId:D}', function '{request.Function}': payload or frozen policy differs from the existing registration.",
                        }
                    );
                }
            }

            if (stepCount >= request.MaxCompensationsPerStep)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                        Message = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Step '{request.StepId:D}' already has the maximum of {request.MaxCompensationsPerStep} compensation descriptors."
                        ),
                    }
                );
            }

            if (descriptors.Count >= request.MaxCompensationsPerWorkflow)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                        Message = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Workflow '{request.WorkflowId:D}' already has the maximum of {request.MaxCompensationsPerWorkflow} compensation descriptors."
                        ),
                    }
                );
            }

            if (totalWorkflowBytes + request.RequestPayloadBytes > request.MaxWorkflowCompensationBytes)
            {
                return Task.FromResult(
                    new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                        Message = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Workflow '{request.WorkflowId:D}' compensation descriptors would exceed the maximum of {request.MaxWorkflowCompensationBytes} bytes."
                        ),
                    }
                );
            }

            var nextOrdinal = maxOrdinal + 1;
            descriptors.Add(
                new JobCompensationDescriptorEntity
                {
                    Id = _guidGenerator.Create(),
                    WorkflowId = request.WorkflowId,
                    StepId = request.StepId,
                    Ordinal = nextOrdinal,
                    IsStatic = false,
                    IsArmed = true,
                    ArmedAt = now,
                    Function = request.Function,
                    ContractVersion = request.ContractVersion,
                    HasExplicitOperationKey = request.HasExplicitOperationKey,
                    OperationKey = request.OperationKey,
                    Request = request.Request?.ToArray(),
                    RequestDigest = request.RequestDigest,
                    RequestPayloadBytes = request.RequestPayloadBytes,
                    Description = request.Description,
                    Retries = request.Retries,
                    RetryDelays = request.RetryDelays?.ToArray(),
                    Culture = request.Culture,
                    UICulture = request.UICulture,
                    AttemptTimeoutTicks = request.AttemptTimeoutTicks,
                    State = JobCompensationDescriptorState.Pending,
                    CreatedAt = now,
                }
            );

            return Task.FromResult(
                new JobCompensationRegistrationResult { Outcome = JobCompensationRegistrationOutcome.Registered }
            );
        }
    }

    private static bool _MatchesRegistration(
        JobCompensationDescriptorEntity existing,
        JobCompensationRegistrationRequest request
    )
    {
        if (
            !string.Equals(existing.ContractVersion, request.ContractVersion, StringComparison.Ordinal)
            || !string.Equals(existing.RequestDigest, request.RequestDigest, StringComparison.Ordinal)
            || existing.Retries != request.Retries
            || existing.AttemptTimeoutTicks != request.AttemptTimeoutTicks
            || !string.Equals(existing.Description, request.Description, StringComparison.Ordinal)
            || !string.Equals(existing.Culture, request.Culture, StringComparison.Ordinal)
            || !string.Equals(existing.UICulture, request.UICulture, StringComparison.Ordinal)
        )
        {
            return false;
        }

        if (existing.RetryDelays is null && request.RetryDelays is null)
        {
            return true;
        }

        if (existing.RetryDelays is null || request.RetryDelays is null)
        {
            return false;
        }

        return existing.RetryDelays.AsSpan().SequenceEqual(request.RetryDelays);
    }

    // Shared drain used by CancelWorkflowAsync and deadline adjudication inside CompleteWorkflowAsync.
    // Stages member transitions and verifies any completion row fence before mutating live store maps so readers
    // never observe a partial transition.
    private WorkflowCancellationResult _DrainWorkflowForTerminationLocked(
        Guid workflowId,
        JobWorkflowEndReason endReason,
        DateTimeOffset now,
        FencedRow<Guid>? fencedCompletionRow = null
    )
    {
        if (!_workflowInstances.TryGetValue(workflowId, out var instance))
        {
            return WorkflowCancellationResult.Refused;
        }

        if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
        {
            return WorkflowCancellationResult.Refused;
        }

        if (
            endReason == JobWorkflowEndReason.Cancellation
            && instance.DeadlineAt is { } deadlineAt
            && now >= deadlineAt
        )
        {
            return WorkflowCancellationResult.Refused;
        }

        // Verify the completion fence BEFORE mutating any member or instance row when driven from
        // CompleteWorkflowAsync so a lost fence leaves the store untouched.
        var completionJob = _FindWorkflowCompletionLocked(workflowId);
        if (fencedCompletionRow is { } fencedRow)
        {
            if (
                completionJob is null
                || completionJob.Id != fencedRow.Key
                || RowLeaseRules.Judge(completionJob.Lease, fencedRow.Generation, now) != LeaseFenceStatus.Current
            )
            {
                return WorkflowCancellationResult.Refused;
            }
        }

        var unfinishedCount = 0;
        var activeRemaining = 0;
        List<Guid> cancelledIds = [];
        var forwardProjections = new List<WorkflowMemberProjection>();

        if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            var orderedIds = memberIds.Keys.Order().ToArray();

            foreach (var memberId in orderedIds)
            {
                // Re-read and compare-and-swap each member through _TryUpdateTimeJob so concurrent non-keyed writers
                // (retry reschedule, graceful release, interrupted settle, skip) are never overwritten and cluster-slot
                // indexes stay consistent.
                while (_timeJobs.TryGetValue(memberId, out var member))
                {
                    if (JobContract.IsWorkflowCompletionFunction(member.Function))
                    {
                        completionJob = member;
                        break;
                    }

                    if (member.IsCompensationJob)
                    {
                        break;
                    }

                    if (member.Status == JobStatus.Idle)
                    {
                        var updated = _CloneTicker(member);
                        updated.CancelRequested = true;
                        updated.CancelRequestedAt = member.CancelRequestedAt ?? now;
                        updated.Status = JobStatus.Cancelled;
                        updated.ExecutedAt = now;
                        updated.AttemptStartedAt = null;
                        updated.Lease = _Revoked(member.Lease);
                        updated.UpdatedAt = now;
                        updated.ChangedAt = _NextChangeMarker();

                        if (!_TryUpdateTimeJob(memberId, updated, member))
                        {
                            continue;
                        }

                        _SyncReconcileCandidate(updated);
                        unfinishedCount++;
                        cancelledIds.Add(memberId);
                        member = updated;
                    }
                    else if (member.Status is JobStatus.Queued or JobStatus.InProgress)
                    {
                        var cancelAt = member.CancelRequestedAt ?? now;
                        var cancelCutoff = JobContract.SafeAddOffset(cancelAt, _workflowCancellationGrace);
                        var updated = _CloneTicker(member);
                        updated.CancelRequested = true;
                        updated.CancelRequestedAt = cancelAt;
                        if (
                            member.Lease.State == RowLeaseState.Active
                            && (member.Lease.ExpiresAt is null || member.Lease.ExpiresAt > cancelCutoff)
                        )
                        {
                            updated.Lease = member.Lease with { ExpiresAt = cancelCutoff };
                        }

                        updated.UpdatedAt = now;
                        updated.ChangedAt = _NextChangeMarker();

                        if (!_TryUpdateTimeJob(memberId, updated, member))
                        {
                            continue;
                        }

                        _SyncReconcileCandidate(updated);
                        unfinishedCount++;
                        activeRemaining++;
                        member = updated;
                    }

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
                    break;
                }
            }
        }

        if (unfinishedCount == 0)
        {
            return WorkflowCancellationResult.Refused;
        }

        // Close all open signal keys atomically with the drain.
        _CloseWorkflowOpenSignalKeysLocked(workflowId, now);

        var updatedInstance = _CloneWorkflowInstance(instance);
        updatedInstance.EndReason = endReason;
        updatedInstance.ChangedAt = _NextChangeMarker();

        if (activeRemaining > 0)
        {
            updatedInstance.Revision = instance.Revision + 1;
            _workflowInstances[workflowId] = updatedInstance;
            _SyncDeadlineIndex(updatedInstance, workflowId);

            _RecordWorkflowEventLocked(
                workflowId,
                updatedInstance.Revision,
                endReason == JobWorkflowEndReason.Deadline
                    ? JobWorkflowEventKind.DeadlineExceeded
                    : JobWorkflowEventKind.CancelRequested,
                updatedInstance.Status,
                endReason,
                now
            );

            _ReleaseCompletionForDrainLocked(
                completionJob,
                workflowId,
                fencedCompletionRow,
                rearmForCompensation: false,
                now
            );

            return new WorkflowCancellationResult { Accepted = true, CancelledIds = cancelledIds };
        }

        // Everything drained immediately: adjudicate outcome (either start Compensating Round 1 or finalize).
        var descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
        var hasArmedPending = descriptors.Exists(static d =>
            d.IsArmed && d.State == JobCompensationDescriptorState.Pending
        );

        if (hasArmedPending)
        {
            var plan = JobWorkflowCompensationPlanner.PlanNextRound(forwardProjections, descriptors);
            if (plan.HasInvariantViolation)
            {
                updatedInstance.Status = JobWorkflowStatus.CompensationFailed;
                updatedInstance.Revision = instance.Revision + 1;
                _workflowInstances[workflowId] = updatedInstance;
                _SyncDeadlineIndex(updatedInstance, workflowId);
                _SettleCompletionForDrainLocked(completionJob, fencedCompletionRow, now);

                _RecordWorkflowEventLocked(
                    workflowId,
                    updatedInstance.Revision,
                    JobWorkflowEventKind.CompensationFailed,
                    JobWorkflowStatus.CompensationFailed,
                    endReason,
                    now,
                    diagnostics: plan.InvariantDiagnostic
                );

                return new WorkflowCancellationResult
                {
                    Accepted = true,
                    CancelledIds = cancelledIds,
                    InstanceTransitioned = true,
                };
            }

            updatedInstance.Status = JobWorkflowStatus.Compensating;
            updatedInstance.CurrentCompensationRound = 1;
            updatedInstance.Revision = instance.Revision + 1;
            _workflowInstances[workflowId] = updatedInstance;
            _SyncDeadlineIndex(updatedInstance, workflowId);

            _PublishCompensationRoundJobsLocked(updatedInstance, plan.ReadyDescriptors, round: 1, now);
            _ReleaseCompletionForDrainLocked(
                completionJob,
                workflowId,
                fencedCompletionRow,
                rearmForCompensation: true,
                now
            );

            _RecordWorkflowEventLocked(
                workflowId,
                updatedInstance.Revision,
                JobWorkflowEventKind.CompensationStarted,
                JobWorkflowStatus.Compensating,
                endReason,
                now,
                compensationRound: 1
            );

            return new WorkflowCancellationResult
            {
                Accepted = true,
                CancelledIds = cancelledIds,
                InstanceTransitioned = true,
                PublishedCompensationRound = 1,
                WakeScheduler = true,
            };
        }

        var finalStatus =
            endReason == JobWorkflowEndReason.Cancellation ? JobWorkflowStatus.Cancelled : JobWorkflowStatus.Failed;

        updatedInstance.Status = finalStatus;
        updatedInstance.CompletedAt = now;
        updatedInstance.PurgeAfter = updatedInstance.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
        updatedInstance.Revision = instance.Revision + 1;
        _workflowInstances[workflowId] = updatedInstance;
        _SyncDeadlineIndex(updatedInstance, workflowId);
        _SyncPurgeIndex(updatedInstance, workflowId);
        _SettleCompletionForDrainLocked(completionJob, fencedCompletionRow, now);

        _RecordWorkflowEventLocked(
            workflowId,
            updatedInstance.Revision,
            JobWorkflowEventKind.Completed,
            finalStatus,
            endReason,
            now
        );

        return new WorkflowCancellationResult
        {
            Accepted = true,
            CancelledIds = cancelledIds,
            InstanceTransitioned = true,
            FinalStatus = finalStatus,
            RootFunction = updatedInstance.RootFunction,
        };
    }

    private void _PublishCompensationRoundJobsLocked(
        JobWorkflowInstanceEntity instance,
        IReadOnlyList<JobCompensationDescriptorEntity> readyDescriptors,
        int round,
        DateTimeOffset now
    )
    {
        for (var i = 0; i < readyDescriptors.Count; i++)
        {
            var descriptor = readyDescriptors[i];
            var stepName = _timeJobs.TryGetValue(descriptor.StepId, out var forwardStep) ? forwardStep.StepName : null;
            var undoJobId = _guidGenerator.Create();
            var undoJob = new TimeJobEntity
            {
                Id = undoJobId,
                Function = descriptor.Function,
                ContractVersion = descriptor.ContractVersion,
                Request = descriptor.Request?.ToArray(),
                Description = descriptor.Description,
                Retries = descriptor.Retries,
                RetryDelays = descriptor.RetryDelays?.ToArray(),
                OnNodeDeath = NodeDeathPolicy.Retry,
                TenantId = instance.TenantId,
                CorrelationId = instance.CorrelationId,
                CausationId = descriptor.StepId.ToString("D"),
                Culture = descriptor.Culture,
                UICulture = descriptor.UICulture,
                WorkflowId = instance.Id,
                ParentId = null,
                StepName = stepName,
                CompensationForStepId = descriptor.StepId,
                CompensationOrdinal = descriptor.Ordinal,
                CompensationRound = round,
                CompensationAttemptTimeoutTicks = descriptor.AttemptTimeoutTicks,
                Status = JobStatus.Idle,
                ScheduledAt = now,
                EligibleAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                ChangedAt = _NextChangeMarker(),
            };

            Ensure.True(_TryAddTimeJob(undoJobId, undoJob), "Expected new compensation undo job id to be unique.");
            _SyncReconcileCandidate(undoJob);

            descriptor.State = JobCompensationDescriptorState.Scheduled;
            descriptor.UndoJobId = undoJobId;
        }
    }

    private void _ReleaseCompletionForDrainLocked(
        TimeJobEntity? completionJob,
        Guid workflowId,
        FencedRow<Guid>? fencedCompletionRow,
        bool rearmForCompensation,
        DateTimeOffset now
    )
    {
        if (fencedCompletionRow is { } fencedRow && completionJob is not null)
        {
            _ReleaseAndRearmCompletionRowLocked(completionJob.Id, fencedRow.Generation, now);
        }
        else if (rearmForCompensation)
        {
            _RearmCompletionRowLocked(completionJob, now);
        }
        else
        {
            _BringFutureWorkflowCompletionForward(workflowId, now);
        }
    }

    // Leaves a row whose lease is no longer the caller's alone: whoever claimed it since runs the completion again.
    private void _ReleaseAndRearmCompletionRowLocked(Guid completionJobId, long generation, DateTimeOffset now)
    {
        while (_timeJobs.TryGetValue(completionJobId, out var current))
        {
            var released = RowLeaseRules.Release(current.Lease, generation, now);
            if (!released.Wrote)
            {
                return;
            }

            var waitingRow = _CloneTicker(current);
            waitingRow.Lease = released.Next;
            waitingRow.Status = JobStatus.Idle;
            waitingRow.ScheduledAt = now;
            waitingRow.RetryCount = 0;
            waitingRow.UpdatedAt = now;
            waitingRow.ChangedAt = _NextChangeMarker();
            if (_TryUpdateTimeJob(current.Id, waitingRow, current))
            {
                _SyncReconcileCandidate(waitingRow);
                return;
            }
        }
    }

    private void _SettleCompletionForDrainLocked(
        TimeJobEntity? completionJob,
        FencedRow<Guid>? fencedCompletionRow,
        DateTimeOffset now
    )
    {
        if (fencedCompletionRow is { } fencedRow && completionJob is not null)
        {
            while (_timeJobs.TryGetValue(completionJob.Id, out var current))
            {
                var settled = RowLeaseRules.Settle(current.Lease, fencedRow.Generation, now);
                if (!settled.Wrote)
                {
                    return;
                }

                if (_TryWriteSettledCompletionRowLocked(current, settled.Next, now))
                {
                    return;
                }
            }
        }
        else
        {
            _SettleCompletionRowDirectLocked(completionJob, now);
        }
    }

    private void _RearmCompletionRowLocked(TimeJobEntity? completionJob, DateTimeOffset now)
    {
        if (completionJob is null)
        {
            return;
        }

        while (_timeJobs.TryGetValue(completionJob.Id, out var current))
        {
            var rearmed = _CloneTicker(current);
            rearmed.Status = JobStatus.Idle;
            rearmed.ScheduledAt = now;
            rearmed.RetryCount = 0;
            rearmed.ExecutedAt = null;
            rearmed.ExceptionMessage = null;
            rearmed.FailureFingerprint = null;
            rearmed.Lease = _Revoked(current.Lease);
            rearmed.UpdatedAt = now;
            rearmed.ChangedAt = _NextChangeMarker();
            if (_TryUpdateTimeJob(current.Id, rearmed, current))
            {
                _SyncReconcileCandidate(rearmed);
                return;
            }
        }
    }

    private void _SettleCompletionRowDirectLocked(TimeJobEntity? completionJob, DateTimeOffset now)
    {
        if (completionJob is null)
        {
            return;
        }

        while (_timeJobs.TryGetValue(completionJob.Id, out var current) && current.Status != JobStatus.Succeeded)
        {
            var settled = _CloneTicker(current);
            settled.Status = JobStatus.Succeeded;
            settled.ExecutedAt = now;
            settled.Lease = _Revoked(current.Lease);
            settled.UpdatedAt = now;
            settled.ChangedAt = _NextChangeMarker();
            if (_TryUpdateTimeJob(current.Id, settled, current))
            {
                _SyncReconcileCandidate(settled);
                return;
            }
        }
    }

    public Task<WorkflowRepairResult> ResumeWorkflowCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_TryValidateRepairPreconditionsLocked(
                    workflowId,
                    repair,
                    callerTenantId,
                    rejectCrossTenant,
                    out var instance,
                    out var completionJob,
                    out var descriptors
                )
            )
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            var failedUndos = new List<TimeJobEntity>();
            foreach (var descriptor in descriptors)
            {
                if (
                    descriptor.State == JobCompensationDescriptorState.Scheduled
                    && descriptor.UndoJobId is { } undoId
                    && _timeJobs.TryGetValue(undoId, out var undoJob)
                    && _IsUndoFailed(undoJob)
                )
                {
                    failedUndos.Add(undoJob);
                }
            }

            if (failedUndos.Count == 0)
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            var now = _timeProvider.GetUtcNow();
            failedUndos.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            var diagnosticParts = new List<string>(failedUndos.Count);
            foreach (var undo in failedUndos)
            {
                diagnosticParts.Add(
                    $"{undo.Id:D} ({undo.Function}): {undo.FailureFingerprint ?? undo.Status.ToString()}"
                );

                while (_timeJobs.TryGetValue(undo.Id, out var current) && _IsUndoFailed(current))
                {
                    var reset = _CloneTicker(current);
                    reset.Status = JobStatus.Idle;
                    reset.RetryCount = 0;
                    reset.ExceptionMessage = null;
                    reset.FailureFingerprint = null;
                    reset.SkippedReason = null;
                    reset.ExecutedAt = null;
                    reset.AttemptStartedAt = null;
                    reset.CancelRequested = false;
                    reset.CancelRequestedAt = null;
                    reset.IncompatibleBackoffUntil = null;
                    reset.Lease = _Revoked(current.Lease);
                    reset.ScheduledAt = now;
                    reset.EligibleAt = now;
                    reset.UpdatedAt = now;
                    reset.ChangedAt = _NextChangeMarker();
                    if (_TryUpdateTimeJob(current.Id, reset, current))
                    {
                        _SyncReconcileCandidate(reset);
                        break;
                    }
                }
            }

            var updated = _CloneWorkflowInstance(instance);
            updated.Status = JobWorkflowStatus.Compensating;
            updated.Revision = instance.Revision + 1;
            updated.ChangedAt = _NextChangeMarker();
            _workflowInstances[workflowId] = updated;

            _RearmCompletionRowLocked(completionJob, now);

            _RecordWorkflowEventLocked(
                workflowId,
                updated.Revision,
                JobWorkflowEventKind.CompensationResumed,
                JobWorkflowStatus.Compensating,
                updated.EndReason,
                now,
                compensationRound: updated.CurrentCompensationRound,
                actor: repair.Actor,
                reason: repair.Reason,
                diagnostics: "Archived failures: " + string.Join("; ", diagnosticParts)
            );

            return Task.FromResult(new WorkflowRepairResult { Accepted = true, WakeScheduler = true });
        }
    }

    public Task<WorkflowRepairResult> SkipWorkflowCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_TryValidateRepairPreconditionsLocked(
                    workflowId,
                    repair,
                    callerTenantId,
                    rejectCrossTenant,
                    out var instance,
                    out var completionJob,
                    out var descriptors
                )
            )
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            JobCompensationDescriptorEntity? targetDescriptor = null;
            var remainingOtherFailures = 0;

            foreach (var descriptor in descriptors)
            {
                if (
                    descriptor.State != JobCompensationDescriptorState.Scheduled
                    || descriptor.UndoJobId is not { } undoId
                    || !_timeJobs.TryGetValue(undoId, out var undoJob)
                    || !_IsUndoFailed(undoJob)
                )
                {
                    continue;
                }

                if (undoId == compensationJobId)
                {
                    targetDescriptor = descriptor;
                }
                else
                {
                    remainingOtherFailures++;
                }
            }

            if (targetDescriptor is null)
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            var now = _timeProvider.GetUtcNow();
            targetDescriptor.State = JobCompensationDescriptorState.Skipped;
            targetDescriptor.WaivedBy = repair.Actor;
            targetDescriptor.WaivedReason = repair.Reason;
            targetDescriptor.WaivedAt = now;

            var updated = _CloneWorkflowInstance(instance);
            updated.Revision = instance.Revision + 1;
            updated.ChangedAt = _NextChangeMarker();

            var wake = false;
            if (remainingOtherFailures == 0)
            {
                updated.Status = JobWorkflowStatus.Compensating;
                _RearmCompletionRowLocked(completionJob, now);
                wake = true;
            }

            _workflowInstances[workflowId] = updated;

            _RecordWorkflowEventLocked(
                workflowId,
                updated.Revision,
                JobWorkflowEventKind.CompensationSkipped,
                updated.Status,
                updated.EndReason,
                now,
                compensationRound: updated.CurrentCompensationRound,
                targetJobId: compensationJobId,
                actor: repair.Actor,
                reason: repair.Reason
            );

            return Task.FromResult(new WorkflowRepairResult { Accepted = true, WakeScheduler = wake });
        }
    }

    public Task<WorkflowRepairResult> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_TryValidateRepairPreconditionsLocked(
                    workflowId,
                    repair,
                    callerTenantId,
                    rejectCrossTenant,
                    out var instance,
                    out var completionJob,
                    out var descriptors
                )
            )
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            var now = _timeProvider.GetUtcNow();
            foreach (var descriptor in descriptors)
            {
                if (
                    descriptor.State
                    is JobCompensationDescriptorState.Pending
                        or JobCompensationDescriptorState.Scheduled
                )
                {
                    descriptor.State = JobCompensationDescriptorState.Resolved;
                }
            }

            var updated = _CloneWorkflowInstance(instance);
            updated.Status = JobWorkflowStatus.Resolved;
            updated.CompletedAt = now;
            updated.PurgeAfter = updated.RetentionSeconds is { } seconds ? now.AddSeconds(seconds) : null;
            updated.Revision = instance.Revision + 1;
            updated.ChangedAt = _NextChangeMarker();
            _workflowInstances[workflowId] = updated;
            _SyncPurgeIndex(updated, workflowId);

            _SettleCompletionRowDirectLocked(completionJob, now);

            _RecordWorkflowEventLocked(
                workflowId,
                updated.Revision,
                JobWorkflowEventKind.WorkflowResolved,
                JobWorkflowStatus.Resolved,
                updated.EndReason,
                now,
                compensationRound: updated.CurrentCompensationRound,
                actor: repair.Actor,
                reason: repair.Reason
            );

            return Task.FromResult(
                new WorkflowRepairResult
                {
                    Accepted = true,
                    FinalStatus = JobWorkflowStatus.Resolved,
                    RootFunction = updated.RootFunction,
                }
            );
        }
    }

    // Test seams: invoked inside RetryWorkflowAsync (while holding _keyedOperations) right before any mutation is
    // published or after a staged row is published, allowing deterministic atomicity and sweep-race tests.
    internal Action? OnRetryWorkflowBeforePublish { get; set; }

    internal Action<Guid>? OnRetryWorkflowAfterRowPublish { get; set; }

    public Task<WorkflowRepairResult> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        // A recurring workflow is judged under its definition's lock, which is taken before _keyedOperations.
        var cronJobId = _workflowInstances.TryGetValue(workflowId, out var owned) ? owned.CronJobId : null;

        if (cronJobId is not { } definitionId)
        {
            return Task.FromResult(_RetryWorkflow(workflowId, repair, callerTenantId, rejectCrossTenant));
        }

        lock (_GetCronDefinitionLock(definitionId))
        {
            if (_RetryWouldOverlap(definitionId))
            {
                return Task.FromResult(WorkflowRepairResult.Refused);
            }

            return Task.FromResult(_RetryWorkflow(workflowId, repair, callerTenantId, rejectCrossTenant));
        }
    }

    private bool _RetryWouldOverlap(Guid definitionId)
    {
        return _cronJobs.TryGetValue(definitionId, out var definition)
            && CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
            && (
                _cronOccurrences.Values.Any(x => x.CronJobId == definitionId && CronOverlapRule.IsUnfinished(x.Status))
                || _HasUnfinishedRecurringWorkflow(definitionId)
            );
    }

    private WorkflowRepairResult _RetryWorkflow(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant
    )
    {
        lock (_keyedOperations)
        {
            if (!_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                return WorkflowRepairResult.Refused;
            }

            if (!JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant))
            {
                return WorkflowRepairResult.Refused;
            }

            if (instance.Revision != repair.ExpectedRevision)
            {
                return WorkflowRepairResult.Refused;
            }

            var now = _timeProvider.GetUtcNow();
            var plan = _PlanWorkflowRetryLocked(workflowId, instance, now, out var completionJob, out var forwardById);

            if (!plan.CanRetry || completionJob is null)
            {
                return WorkflowRepairResult.Refused;
            }

            var frontierSet = new HashSet<Guid>(plan.FrontierRootIds);
            var selectedSet = new HashSet<Guid>(plan.SelectedIds);
            var stagedJobs = new List<(TimeJobEntity Original, TimeJobEntity Staged)>(plan.SelectedIds.Count + 2);

            for (var i = 0; i < plan.SelectedIds.Count; i++)
            {
                var id = plan.SelectedIds[i];
                var original = forwardById[id];
                var reset = _CloneTicker(original);
                _ClearRuntimeFieldsForWorkflowRetry(reset, original.Lease, now);

                if (frontierSet.Contains(id))
                {
                    reset.ScheduledAt = now;
                    reset.EligibleAt = now;
                }
                else if (JobContract.IsWorkflowWaitFunction(original.Function))
                {
                    reset.ScheduledAt = null;
                    reset.EligibleAt = null;
                }
                else if (original.AuthoredScheduledAt is { } authored)
                {
                    reset.ScheduledAt = authored > now ? authored : now;
                    reset.EligibleAt = null;
                }
                else if (original.JoinId is not null || original.JoinPolicy is not null)
                {
                    reset.ScheduledAt = now;
                    reset.EligibleAt = null;
                }
                else
                {
                    reset.ScheduledAt = null;
                    reset.EligibleAt = null;
                }

                stagedJobs.Add((original, reset));
            }

            // Advance the root change token even when the root step itself is untouched and outside the reset set.
            if (!selectedSet.Contains(workflowId) && forwardById.TryGetValue(workflowId, out var rootRow))
            {
                stagedJobs.Add((rootRow, _CloneTicker(rootRow)));
            }

            var resetCompletion = _CloneTicker(completionJob);
            _ClearRuntimeFieldsForWorkflowRetry(resetCompletion, completionJob.Lease, now);
            resetCompletion.ScheduledAt = now;
            resetCompletion.EligibleAt = null;
            stagedJobs.Add((completionJob, resetCompletion));

            var updatedInstance = _CloneWorkflowInstance(instance);
            updatedInstance.Status = JobWorkflowStatus.Running;
            updatedInstance.EndReason = null;
            updatedInstance.CompletedAt = null;
            updatedInstance.PurgeAfter = null;
            updatedInstance.Revision = instance.Revision + 1;

            var diagnostics = string.Create(
                CultureInfo.InvariantCulture,
                $"Reset {plan.SelectedIds.Count} step(s) from {plan.FrontierRootIds.Count} frontier root(s)."
            );

            // Publish parents before children and only index reconcile candidates after every staged row is live so
            // no reader can ever observe a reset child beside an old terminal parent.
            stagedJobs.Sort(
                (a, b) =>
                {
                    var depthA = _DepthInWorkflow(a.Staged, forwardById);
                    var depthB = _DepthInWorkflow(b.Staged, forwardById);
                    var cmp = depthA.CompareTo(depthB);
                    return cmp != 0 ? cmp : a.Staged.Id.CompareTo(b.Staged.Id);
                }
            );

            // Stage complete: allow fault injection before touching any shared dictionary or index.
            OnRetryWorkflowBeforePublish?.Invoke();

            updatedInstance.ChangedAt = _NextChangeMarker();
            _workflowInstances[workflowId] = updatedInstance;
            _SyncPurgeIndex(updatedInstance, workflowId);
            _SyncDeadlineIndex(updatedInstance, workflowId);

            for (var i = 0; i < stagedJobs.Count; i++)
            {
                var (original, staged) = stagedJobs[i];
                staged.ChangedAt = _NextChangeMarker();
                Ensure.True(
                    _TryUpdateTimeJob(staged.Id, staged, original),
                    "Expected workflow retry row to remain unchanged while holding _keyedOperations."
                );
                OnRetryWorkflowAfterRowPublish?.Invoke(staged.Id);
            }

            for (var i = 0; i < stagedJobs.Count; i++)
            {
                _SyncReconcileCandidate(stagedJobs[i].Staged);
            }

            _RecordWorkflowEventLocked(
                workflowId,
                updatedInstance.Revision,
                JobWorkflowEventKind.WorkflowRetried,
                JobWorkflowStatus.Running,
                endReason: null,
                now,
                actor: repair.Actor,
                reason: repair.Reason,
                diagnostics: diagnostics
            );

            return new WorkflowRepairResult
            {
                Accepted = true,
                WakeScheduler = true,
                RootFunction = updatedInstance.RootFunction,
            };
        }
    }

    private WorkflowRetryPlan _PlanWorkflowRetryLocked(
        Guid workflowId,
        JobWorkflowInstanceEntity instance,
        DateTimeOffset now,
        out TimeJobEntity? completionJob,
        out Dictionary<Guid, TimeJobEntity> forwardById
    )
    {
        completionJob = null;
        forwardById = [];

        if (instance.Status != JobWorkflowStatus.Failed || instance.EndReason != JobWorkflowEndReason.Failure)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        if (instance.DeadlineAt is { } deadlineAt && now >= deadlineAt)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        if (_workflowCompensations.TryGetValue(workflowId, out var descriptors))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                var d = descriptors[i];
                if (d.IsArmed || d.State != JobCompensationDescriptorState.Pending)
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
                }
            }
        }

        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        var retryMembers = new List<WorkflowRetryMember>(memberIds.Count);
        Dictionary<Guid, JobSignalKeyState>? signalStates = null;

        foreach (var memberId in memberIds.Keys)
        {
            if (!_timeJobs.TryGetValue(memberId, out var member))
            {
                continue;
            }

            if (JobContract.IsWorkflowCompletionFunction(member.Function))
            {
                if (!ChainRunConditionRules.IsTerminal(member.Status) || _IsLeaseLive(member.Lease, now))
                {
                    return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.NonTerminalMember);
                }

                completionJob = member;
                continue;
            }

            if (member.IsCompensationJob)
            {
                return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
            }

            if (!ChainRunConditionRules.IsTerminal(member.Status) || _IsLeaseLive(member.Lease, now))
            {
                return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.NonTerminalMember);
            }

            forwardById[member.Id] = member;
            retryMembers.Add(
                new WorkflowRetryMember
                {
                    Id = member.Id,
                    ParentId = member.ParentId,
                    RunCondition = member.RunCondition,
                    JoinId = member.JoinId,
                    JoinPolicy = member.JoinPolicy,
                    Status = member.Status,
                    SkippedReason = member.SkippedReason,
                    FailureFingerprint = member.FailureFingerprint,
                    Function = member.Function,
                    WaitArmedAt = member.WaitArmedAt,
                }
            );

            if (JobContract.IsWorkflowWaitFunction(member.Function))
            {
                signalStates ??= [];
                if (
                    _signalKeyByOwner.TryGetValue(member.Id, out var keyId)
                    && _signalKeys.TryGetValue(keyId, out var keyRow)
                )
                {
                    signalStates[member.Id] = keyRow.State;
                }
            }
        }

        if (completionJob is null || retryMembers.Count == 0)
        {
            return WorkflowRetryPlan.Refused(WorkflowRetryRefusalReason.EmptySelection);
        }

        return JobWorkflowOutcomeEvaluator.PlanRetry(retryMembers, signalStates);
    }

    private static int _DepthInWorkflow(TimeJobEntity row, Dictionary<Guid, TimeJobEntity> forwardById)
    {
        if (JobContract.IsWorkflowCompletionFunction(row.Function))
        {
            return int.MaxValue;
        }

        var depth = 0;
        var current = row;
        while (current.ParentId is { } parentId && forwardById.TryGetValue(parentId, out var parent) && depth < 1024)
        {
            depth++;
            current = parent;
        }

        return depth;
    }

    private static void _ClearRuntimeFieldsForWorkflowRetry(
        TimeJobEntity row,
        RowLeaseSnapshot previousLease,
        DateTimeOffset now
    )
    {
        row.Status = JobStatus.Idle;
        row.CancelRequested = false;
        row.CancelRequestedAt = null;
        row.ExecutedAt = null;
        row.ElapsedMilliseconds = 0;
        row.AttemptStartedAt = null;
        row.ProgressPercent = null;
        row.ProgressMessage = null;
        row.ProgressUpdatedAt = null;
        row.ExceptionMessage = null;
        row.FailureFingerprint = null;
        row.SkippedReason = null;
        row.SelectedDecisionPath = null;
        row.WaitArmedAt = null;
        row.RetryCount = 0;
        row.IncompatibleBackoffUntil = null;
        row.Lease = _RevokedClearedHolder(previousLease);
        row.UpdatedAt = now;
    }

    private static RowLeaseSnapshot _RevokedClearedHolder(RowLeaseSnapshot lease) =>
        lease with
        {
            State = lease.Generation > 0 ? RowLeaseState.Revoked : RowLeaseState.Idle,
            Holder = null,
            ExpiresAt = null,
            TakeoverCount = 0,
        };

    private bool _TryValidateRepairPreconditionsLocked(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        out JobWorkflowInstanceEntity instance,
        out TimeJobEntity? completionJob,
        out List<JobCompensationDescriptorEntity> descriptors
    )
    {
        completionJob = null;
        descriptors = [];

        if (!_workflowInstances.TryGetValue(workflowId, out instance!))
        {
            return false;
        }

        if (!JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant))
        {
            return false;
        }

        if (instance.Status != JobWorkflowStatus.CompensationFailed || instance.Revision != repair.ExpectedRevision)
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            foreach (var memberId in memberIds.Keys)
            {
                if (!_timeJobs.TryGetValue(memberId, out var member))
                {
                    continue;
                }

                if (JobContract.IsWorkflowCompletionFunction(member.Function))
                {
                    completionJob = member;
                    continue;
                }

                if (
                    member.IsCompensationJob
                    && (!ChainRunConditionRules.IsTerminal(member.Status) || _IsLeaseLive(member.Lease, now))
                )
                {
                    return false;
                }
            }
        }

        descriptors = _workflowCompensations.GetValueOrDefault(workflowId) ?? [];
        return true;
    }

    private static bool _IsUndoFailed(TimeJobEntity undoJob) =>
        ChainRunConditionRules.IsTerminal(undoJob.Status)
        && undoJob.Status is not (JobStatus.Succeeded or JobStatus.DueDone);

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
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_workflowInstances.TryGetValue(workflowId, out var instance)
                || !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
            )
            {
                return Task.FromResult<IReadOnlyList<JobWorkflowEvent>?>(null);
            }

            if (!_workflowEvents.TryGetValue(workflowId, out var events))
            {
                return Task.FromResult<IReadOnlyList<JobWorkflowEvent>?>((IReadOnlyList<JobWorkflowEvent>)[]);
            }

            var cursor = afterRevision ?? 0L;
            var page = events
                .Where(e => e.Revision > cursor)
                .OrderBy(static e => e.Revision)
                .Take(limit)
                .Select(static e => e.ToEvent())
                .ToArray();

            return Task.FromResult<IReadOnlyList<JobWorkflowEvent>?>(page);
        }
    }

    public Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        FencedRow<Guid> row,
        TimeSpan backoff,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();

            while (_timeJobs.TryGetValue(row.Key, out var job))
            {
                if (
                    job.WorkflowId is null
                    || job.CancelRequested
                    || !_IsCurrentRun(job.Status, job.Lease, row.Generation, now)
                )
                {
                    return Task.FromResult(false);
                }

                var released = RowLeaseRules.Release(job.Lease, row.Generation, now);
                if (!released.Wrote)
                {
                    return Task.FromResult(false);
                }

                var updated = _CloneTicker(job);
                updated.Status = JobStatus.Idle;
                updated.Lease = released.Next;
                updated.AttemptStartedAt = null;
                updated.IncompatibleBackoffUntil = JobContract.SafeAddOffset(now, backoff);
                // Deliberately keep EligibleAt intact and do not charge RetryCount.
                // If an untimed child was claimed with an incompatible root, stamp ScheduledAt and EligibleAt so the
                // dispatch-grace sweep sees it.
                updated.ScheduledAt ??= now;

                updated.EligibleAt ??= now;
                updated.UpdatedAt = now;
                updated.ChangedAt = _NextChangeMarker();

                if (_TryUpdateTimeJob(row.Key, updated, job))
                {
                    _SyncReconcileCandidate(updated);
                    return Task.FromResult(true);
                }
            }

            return Task.FromResult(false);
        }
    }

    public Task<WorkflowDispatchGraceSweepResult> SweepExpiredWorkflowDispatchGraceAsync(
        TimeSpan dispatchGrace,
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        List<(Guid JobId, string? Holder, JobAttemptEnd End)>? attemptsToClose = null;
        WorkflowDispatchGraceSweepResult result;

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            var cutoff = now - dispatchGrace;
            var candidates = new List<Guid>(Math.Min(maxBatchSize, 64));
            List<Guid>? staleIndexIds = null;

            lock (_dispatchGraceIndexLock)
            {
                foreach (var (eligibleAt, jobId) in _dispatchGraceByEligibleAt)
                {
                    if (eligibleAt > cutoff)
                    {
                        break;
                    }

                    if (
                        !_timeJobs.TryGetValue(jobId, out var peekJob)
                        || peekJob.WorkflowId is null
                        || peekJob.EligibleAt is not { } currentEligible
                        || currentEligible != eligibleAt
                        || peekJob.CancelRequested
                        || peekJob.Status is not (JobStatus.Idle or JobStatus.Queued)
                        || JobContract.IsReservedWorkflowFunction(peekJob.Function)
                    )
                    {
                        (staleIndexIds ??= []).Add(jobId);
                        continue;
                    }

                    // Skip rows currently protected by a live lease or retry backoff without spending the batch budget,
                    // so a single live queued row cannot starve overdue unleased rows behind it.
                    if (_IsLeaseLive(peekJob.Lease, now) || _IsInRetryBackoff(peekJob, now))
                    {
                        continue;
                    }

                    candidates.Add(jobId);
                    if (candidates.Count >= maxBatchSize)
                    {
                        break;
                    }
                }
            }

            if (staleIndexIds is not null)
            {
                foreach (var staleId in staleIndexIds)
                {
                    _SyncDispatchGraceIndex(_timeJobs.TryGetValue(staleId, out var cur) ? cur : null, staleId);
                }
            }

            if (candidates.Count == 0)
            {
                return Task.FromResult(default(WorkflowDispatchGraceSweepResult));
            }

            var failedIds = new List<Guid>();
            var joinFanOutIds = new HashSet<Guid>();
            var workflowIds = new HashSet<Guid>();

            foreach (var jobId in candidates)
            {
                if (
                    _FailUnclaimedMemberLocked(jobId, dispatchGrace, cutoff, now)
                    is not var (failed, workflowId, holder)
                )
                {
                    continue;
                }

                _SyncReconcileCandidate(failed);
                (attemptsToClose ??= []).Add(
                    (
                        jobId,
                        holder,
                        new JobAttemptEnd
                        {
                            Outcome = JobAttemptOutcome.Failed,
                            EndedAt = now,
                            ExceptionMessage = failed.ExceptionMessage,
                            FailureFingerprint = JobFailureFingerprints.DispatchGraceExpired,
                        }
                    )
                );

                _SettleUntimedChildrenOfEndedRow(jobId, now);
                failedIds.Add(jobId);
                workflowIds.Add(workflowId);

                if (failed is { JoinId: not null, ParentId: { } fanOutId })
                {
                    joinFanOutIds.Add(fanOutId);
                }
            }

            result = new WorkflowDispatchGraceSweepResult
            {
                FailedCount = failedIds.Count,
                FailedMemberIds = failedIds,
                AffectedJoinFanOutIds = [.. joinFanOutIds],
                AffectedWorkflowIds = [.. workflowIds],
            };
        }

        // Release _keyedOperations before taking _attemptsLock so attempt cleanup stays off the keyed lock.
        if (attemptsToClose is not null)
        {
            foreach (var (jobId, holder, end) in attemptsToClose)
            {
                _CloseAttempt(_timeJobAttempts, jobId, holder, end, insertWhenMissing: true);
            }
        }

        return Task.FromResult(result);
    }

    // Returns the failed row with its workflow and the holder its last lease had, or null for a member that no longer
    // qualifies. A claim doesn't take _keyedOperations, so one can land between the read and the write: the row is then
    // read again instead of overwritten.
    private (TimeJobEntity Failed, Guid WorkflowId, string? Holder)? _FailUnclaimedMemberLocked(
        Guid jobId,
        TimeSpan dispatchGrace,
        DateTimeOffset cutoff,
        DateTimeOffset now
    )
    {
        while (_timeJobs.TryGetValue(jobId, out var job))
        {
            if (
                job.WorkflowId is not { } workflowId
                || job.EligibleAt is not { } eligibleAt
                || eligibleAt > cutoff
                || job.CancelRequested
                || job.Status is not (JobStatus.Idle or JobStatus.Queued)
                || JobContract.IsReservedWorkflowFunction(job.Function)
                || _IsLeaseLive(job.Lease, now)
                || _IsInRetryBackoff(job, now)
            )
            {
                _SyncDispatchGraceIndex(job, jobId);
                return null;
            }

            var failed = _CloneTicker(job);
            failed.Status = JobStatus.Failed;
            failed.ExecutedAt = now;
            failed.ExceptionMessage =
                $"Workflow member '{job.Function}' was not claimed within the configured dispatch grace ({dispatchGrace}).";
            failed.FailureFingerprint = JobFailureFingerprints.DispatchGraceExpired;
            failed.Lease = _Revoked(job.Lease);
            failed.AttemptStartedAt = null;
            failed.IncompatibleBackoffUntil = null;
            failed.UpdatedAt = now;
            failed.ChangedAt = _NextChangeMarker();

            if (_TryUpdateTimeJob(jobId, failed, job))
            {
                return (failed, workflowId, job.Lease.Holder);
            }
        }

        _SyncDispatchGraceIndex(job: null, jobId);
        return null;
    }

    public Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        // Fast-path when no workflow in memory carries a retention stamp: zero lock acquisition.
        if (Volatile.Read(ref _purgeIndexCount) == 0)
        {
            return Task.FromResult(default(WorkflowPurgeResult));
        }

        var purged = new List<Guid>(Math.Min(maxBatchSize, 64));
        var maxScanned = (int)Math.Clamp((long)maxBatchSize * 4, 200, int.MaxValue);
        var scanned = 0;
        (DateTimeOffset PurgeAfter, Guid WorkflowId)? cursor = null;

        // Acquire _keyedOperations per workflow rather than across the entire batch so concurrent scheduling is never
        // blocked behind a large purge, and always remove attempts outside _keyedOperations to keep lock order intact.
        while (purged.Count < maxBatchSize && scanned < maxScanned)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Guid? purgedWorkflowId = null;
            List<Guid>? removedJobIds = null;
            var hasMore = false;

            lock (_keyedOperations)
            {
                var now = _timeProvider.GetUtcNow();
                if (cursor is { } prevCursor && prevCursor.PurgeAfter > now)
                {
                    break;
                }

                var view = cursor is { } after
                    ? _purgeByPurgeAfter.GetViewBetween(after, (now, Guid.AllBitsSet))
                    : _purgeByPurgeAfter;

                (DateTimeOffset PurgeAfter, Guid WorkflowId)? nextEntry = null;
                List<Guid>? stalePurgeIds = null;

                foreach (var entry in view)
                {
                    if (cursor is { } prev && entry == prev)
                    {
                        continue;
                    }

                    if (entry.PurgeAfter > now)
                    {
                        break;
                    }

                    if (
                        !_workflowInstances.TryGetValue(entry.WorkflowId, out var instance)
                        || !instance.Status.IsFinal()
                        || instance.PurgeAfter is not { } currentPurgeAfter
                        || currentPurgeAfter != entry.PurgeAfter
                    )
                    {
                        (stalePurgeIds ??= []).Add(entry.WorkflowId);
                        continue;
                    }

                    nextEntry = entry;
                    break;
                }

                if (stalePurgeIds is not null)
                {
                    for (var i = 0; i < stalePurgeIds.Count; i++)
                    {
                        var staleId = stalePurgeIds[i];
                        _SyncPurgeIndex(_workflowInstances.TryGetValue(staleId, out var cur) ? cur : null, staleId);
                    }
                }

                if (nextEntry is { } target)
                {
                    hasMore = true;
                    scanned++;
                    cursor = target;

                    if (
                        _workflowInstances.TryGetValue(target.WorkflowId, out var instance)
                        && instance.Status.IsFinal()
                        && instance.PurgeAfter is { } currentPurgeAfter
                        && currentPurgeAfter <= now
                        && _CanPurgeWorkflowMembersLocked(target.WorkflowId, now)
                    )
                    {
                        removedJobIds = _PurgeWorkflowLocked(target.WorkflowId, now);
                        purgedWorkflowId = target.WorkflowId;
                    }
                }
            }

            if (removedJobIds is not null)
            {
                for (var i = 0; i < removedJobIds.Count; i++)
                {
                    _RemoveAttempts(_timeJobAttempts, removedJobIds[i]);
                }
            }

            if (purgedWorkflowId is { } id)
            {
                purged.Add(id);
            }

            if (!hasMore)
            {
                break;
            }
        }

        return Task.FromResult(
            purged.Count == 0
                ? default
                : new WorkflowPurgeResult { PurgedCount = purged.Count, PurgedWorkflowIds = purged }
        );
    }

    internal void MutateWorkflowMemberForTest(Guid workflowId, Action<TimeJobEntity> mutate)
    {
        lock (_keyedOperations)
        {
            if (_workflowMembers.TryGetValue(workflowId, out var members))
            {
                foreach (var memberId in members.Keys)
                {
                    if (
                        _timeJobs.TryGetValue(memberId, out var job)
                        && !JobContract.IsWorkflowCompletionFunction(job.Function)
                    )
                    {
                        var clone = _CloneTicker(job);
                        mutate(clone);
                        _TryReplaceTimeJobRow(memberId, clone, job);
                        return;
                    }
                }
            }
        }
    }

    internal void SetWorkflowPurgeAfterForTest(Guid workflowId, DateTimeOffset? purgeAfter)
    {
        lock (_keyedOperations)
        {
            if (_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                var updated = _CloneWorkflowInstance(instance);
                updated.PurgeAfter = purgeAfter;
                _workflowInstances[workflowId] = updated;
                _SyncPurgeIndex(updated, workflowId);
            }
        }
    }

    internal void SetWorkflowDeadlineAtForTest(Guid workflowId, DateTimeOffset? deadlineAt)
    {
        lock (_keyedOperations)
        {
            if (_workflowInstances.TryGetValue(workflowId, out var instance))
            {
                var updated = _CloneWorkflowInstance(instance);
                updated.DeadlineAt = deadlineAt;
                _workflowInstances[workflowId] = updated;
                _SyncDeadlineIndex(updated, workflowId);
            }
        }
    }

    internal void SetTimeJobScheduledAtForTest(Guid jobId, DateTimeOffset scheduledAt)
    {
        lock (_keyedOperations)
        {
            if (_timeJobs.TryGetValue(jobId, out var job))
            {
                var clone = _CloneTicker(job);
                clone.ScheduledAt = scheduledAt;
                if (clone.WaitArmedAt is not null && clone.WaitTimeoutTicks is { } timeoutTicks)
                {
                    clone.WaitArmedAt = scheduledAt - TimeSpan.FromTicks(timeoutTicks);
                }

                _TryReplaceTimeJobRow(jobId, clone, job);
            }
        }
    }

    private bool _CanPurgeWorkflowMembersLocked(Guid workflowId, DateTimeOffset now)
    {
        if (!_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            return true;
        }

        foreach (var memberId in memberIds.Keys)
        {
            if (!_timeJobs.TryGetValue(memberId, out var job))
            {
                continue;
            }

            if (
                !ChainRunConditionRules.IsTerminal(job.Status)
                || (job.Lease.State == RowLeaseState.Active && job.Lease.ExpiresAt > now)
                || job.BusinessKey is not null
            )
            {
                return false;
            }
        }

        return true;
    }

    private List<Guid> _PurgeWorkflowLocked(Guid workflowId, DateTimeOffset now)
    {
        var removedIds = new List<Guid>();

        if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
        {
            var ids = memberIds.Keys.ToArray();
            for (var i = 0; i < ids.Length; i++)
            {
                var memberId = ids[i];
                if (!_TryRemoveTimeJobLocked(memberId, out var removed))
                {
                    continue;
                }

                removedIds.Add(memberId);
                _reconcileCandidates.TryRemove(memberId, out _);

                if (removed.ParentId.HasValue)
                {
                    _RemoveChildIndex(removed.ParentId.Value, removed.Id);
                }
            }
        }

        _DetachSignalKeysForDeletedWorkflowsLocked([workflowId], now);

        _workflowInstances.TryRemove(workflowId, out _);
        _SyncPurgeIndex(instance: null, workflowId);
        _SyncDeadlineIndex(instance: null, workflowId);
        _workflowMembers.TryRemove(workflowId, out _);
        _workflowCompensations.Remove(workflowId);
        _workflowEvents.Remove(workflowId);

        return removedIds;
    }

    public Task<IReadOnlyList<JobWorkflowListItem>> GetWorkflowsAsync(
        JobWorkflowStatus? status,
        int limit,
        DateTimeOffset? afterCreatedAt = null,
        Guid? afterId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var query = _workflowInstances.Values.AsEnumerable();
            if (status is { } filter)
            {
                query = query.Where(x => x.Status == filter);
            }

            if (afterCreatedAt is { } cursorCreated && afterId is { } cursorId)
            {
                query = query.Where(x =>
                    x.CreatedAt < cursorCreated || (x.CreatedAt == cursorCreated && x.Id.CompareTo(cursorId) < 0)
                );
            }

            var items = query
                .OrderByDescending(static x => x.CreatedAt)
                .ThenByDescending(static x => x.Id)
                .Take(limit)
                .Select(instance =>
                {
                    var descriptors = _workflowCompensations.GetValueOrDefault(instance.Id) ?? [];
                    var failedCount = 0;
                    var waivedCount = 0;

                    for (var i = 0; i < descriptors.Count; i++)
                    {
                        var desc = descriptors[i];
                        if (desc.State == JobCompensationDescriptorState.Skipped)
                        {
                            waivedCount++;
                        }
                        else if (
                            desc.State == JobCompensationDescriptorState.Scheduled
                            && desc.UndoJobId is { } undoId
                            && _timeJobs.TryGetValue(undoId, out var undoJob)
                            && _IsUndoFailed(undoJob)
                        )
                        {
                            failedCount++;
                        }
                    }

                    return new JobWorkflowListItem
                    {
                        Id = instance.Id,
                        Name = instance.Name,
                        RootFunction = instance.RootFunction,
                        Status = instance.Status,
                        EndReason = instance.EndReason,
                        DeadlineAt = instance.DeadlineAt,
                        Revision = instance.Revision,
                        TenantId = instance.TenantId,
                        CorrelationId = instance.CorrelationId,
                        CreatedAt = instance.CreatedAt,
                        CompletedAt = instance.CompletedAt,
                        ChangedAt = instance.ChangedAt,
                        CurrentCompensationRound = instance.CurrentCompensationRound,
                        FailedCompensationCount = failedCount,
                        WaivedCompensationCount = waivedCount,
                    };
                })
                .ToArray();

            return Task.FromResult<IReadOnlyList<JobWorkflowListItem>>(items);
        }
    }

    public Task<JobRunCount> CountWorkflowsByStatusAsync(
        JobWorkflowStatus status,
        int cap = JobRunCount.DefaultCap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(cap);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            long count = 0;
            foreach (var instance in _workflowInstances.Values)
            {
                if (instance.Status == status)
                {
                    count++;
                    if (count > cap)
                    {
                        break;
                    }
                }
            }

            return Task.FromResult(JobRunCount.Of(count, cap));
        }
    }

    public Task<IReadOnlyList<JobWorkflowCompensationItem>> GetWorkflowCompensationsAsync(
        Guid workflowId,
        bool failedOnly,
        int limit,
        Guid? afterStepId = null,
        int? afterOrdinal = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (!_workflowCompensations.TryGetValue(workflowId, out var descriptors))
            {
                return Task.FromResult<IReadOnlyList<JobWorkflowCompensationItem>>([]);
            }

            IEnumerable<JobCompensationDescriptorEntity> query = descriptors
                .OrderBy(static d => d.StepId)
                .ThenBy(static d => d.Ordinal);

            if (afterStepId is { } cursorStep && afterOrdinal is { } cursorOrdinal)
            {
                query = query.Where(d =>
                    d.StepId.CompareTo(cursorStep) > 0 || (d.StepId == cursorStep && d.Ordinal > cursorOrdinal)
                );
            }

            var results = new List<JobWorkflowCompensationItem>(Math.Min(limit, descriptors.Count));

            foreach (var d in query)
            {
                TimeJobEntity? undoJob = null;
                if (d.UndoJobId is { } undoId)
                {
                    _timeJobs.TryGetValue(undoId, out undoJob);
                }

                if (failedOnly)
                {
                    if (
                        d.State != JobCompensationDescriptorState.Scheduled
                        || undoJob is null
                        || !_IsUndoFailed(undoJob)
                    )
                    {
                        continue;
                    }
                }

                var stepName = _timeJobs.TryGetValue(d.StepId, out var forwardStep) ? forwardStep.StepName : null;

                results.Add(
                    new JobWorkflowCompensationItem
                    {
                        DescriptorId = d.Id,
                        WorkflowId = d.WorkflowId,
                        StepId = d.StepId,
                        StepName = stepName,
                        UndoJobId = d.UndoJobId,
                        Ordinal = d.Ordinal,
                        Round = undoJob?.CompensationRound,
                        IsStatic = d.IsStatic,
                        IsArmed = d.IsArmed,
                        Function = d.Function,
                        ContractVersion = d.ContractVersion,
                        State = d.State,
                        UndoStatus = undoJob?.Status,
                        Retries = d.Retries,
                        RetryCount = undoJob?.RetryCount ?? 0,
                        FailureFingerprint = undoJob?.FailureFingerprint,
                        ExceptionMessage = undoJob?.ExceptionMessage,
                        WaivedBy = d.WaivedBy,
                        WaivedReason = d.WaivedReason,
                        WaivedAt = d.WaivedAt,
                        CreatedAt = d.CreatedAt,
                        ExecutedAt = undoJob?.ExecutedAt,
                    }
                );

                if (results.Count >= limit)
                {
                    break;
                }
            }

            return Task.FromResult<IReadOnlyList<JobWorkflowCompensationItem>>(results);
        }
    }
}
