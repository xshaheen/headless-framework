// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider<TTimeJob, TCronJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    // Guarded by _keyedOperations so readers and settlement/delete/edit writes observe one consistent snapshot.
    private readonly Dictionary<JobValueKey, JobValueEntity> _jobValues = [];
    private readonly Dictionary<
        (JobValueOwnerKind OwnerKind, Guid OwnerId),
        HashSet<JobValueKey>
    > _jobValueKeysByOwner = [];

    private readonly record struct JobValueKey(
        JobValueOwnerKind OwnerKind,
        Guid OwnerId,
        JobValueKind ValueKind,
        string Name
    );

    public Task<JobStoredStepResult> ReadWorkflowStepResultAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_timeJobs.TryGetValue(readerJobId, out var reader)
                || reader.WorkflowId != workflowId
                || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                || !_workflowMembers.TryGetValue(workflowId, out var memberIds)
            )
            {
                return Task.FromResult(JobStoredStepResult.Unauthorized);
            }

            // Resolve graph anchor: an undo job reads on behalf of the forward step it compensates (inclusive of that
            // step itself and all its predecessors, including reading its own branch group key when compensating a
            // typed fan-out branch).
            var isUndo = reader.CompensationForStepId is not null;
            var anchor = reader;
            if (reader.CompensationForStepId is { } compStepId)
            {
                if (
                    !_timeJobs.TryGetValue(compStepId, out var compensatedStep)
                    || compensatedStep.WorkflowId != workflowId
                )
                {
                    return Task.FromResult(JobStoredStepResult.Unauthorized);
                }

                anchor = compensatedStep;
            }

            // A branch of a typed FanOut(key, ...) — or that branch's own undo — reads its own row via scalar GetStepResultAsync(key).
            if (anchor.JoinId is not null && string.Equals(anchor.ResultName, resultName, StringComparison.Ordinal))
            {
                return Task.FromResult(_ReadAuthorizedStepResultLocked(anchor, resultName));
            }

            // Otherwise, find a unique scalar producer (JoinId == null) with this ResultName.
            TTimeJob? producer = null;
            foreach (var memberId in memberIds.Keys)
            {
                if (
                    _timeJobs.TryGetValue(memberId, out var member)
                    && !JobContract.IsWorkflowCompletionFunction(member.Function)
                    && !member.IsCompensationJob
                    && string.Equals(member.ResultName, resultName, StringComparison.Ordinal)
                )
                {
                    if (member.JoinId is not null)
                    {
                        // Scalar reads cannot select a fan-out group (outside a branch/branch-undo reading its own row above).
                        return Task.FromResult(JobStoredStepResult.Unauthorized);
                    }

                    producer = member;
                    break;
                }
            }

            var authorized =
                producer is not null
                && (
                    (isUndo && producer.Id == anchor.Id) || _IsStrictPredecessorLocked(workflowId, anchor, producer.Id)
                );

            if (!authorized)
            {
                return Task.FromResult(JobStoredStepResult.Unauthorized);
            }

            return Task.FromResult(_ReadAuthorizedStepResultLocked(producer!, resultName));
        }
    }

    public Task<IReadOnlyList<JobStoredJoinBranchResult>> ReadWorkflowJoinBranchResultsAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        int maxTotalPayloadBytes,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);
        Argument.IsPositive(maxTotalPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_timeJobs.TryGetValue(readerJobId, out var reader)
                || reader.WorkflowId != workflowId
                || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                || !_workflowMembers.TryGetValue(workflowId, out var memberIds)
            )
            {
                return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>([]);
            }

            var branches = new List<TTimeJob>();
            Guid? groupJoinId = null;

            foreach (var memberId in memberIds.Keys)
            {
                if (
                    _timeJobs.TryGetValue(memberId, out var member)
                    && !JobContract.IsWorkflowCompletionFunction(member.Function)
                    && member.JoinId is { } joinId
                    && string.Equals(member.ResultName, resultName, StringComparison.Ordinal)
                )
                {
                    if (groupJoinId is null)
                    {
                        groupJoinId = joinId;
                    }
                    else if (groupJoinId.Value != joinId)
                    {
                        continue;
                    }

                    branches.Add(member);
                }
            }

            if (groupJoinId is not { } targetJoinId || branches.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>([]);
            }

            // Authorized for the join itself, any strict descendant of the join, and their authorized undos.
            var anchor = reader;
            if (reader.CompensationForStepId is { } compStepId)
            {
                if (
                    !_timeJobs.TryGetValue(compStepId, out var compensatedStep)
                    || compensatedStep.WorkflowId != workflowId
                )
                {
                    return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>([]);
                }

                anchor = compensatedStep;
            }

            if (anchor.Id != targetJoinId && !_IsStrictPredecessorLocked(workflowId, anchor, targetJoinId))
            {
                return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>([]);
            }

            branches.Sort(static (a, b) => a.Id.CompareTo(b.Id));

            var results = new List<JobStoredJoinBranchResult>(branches.Count);
            long totalPayloadBytes = 0;

            foreach (var branch in branches)
            {
                var key = new JobValueKey(JobValueOwnerKind.TimeJob, branch.Id, JobValueKind.StepResult, resultName);
                _jobValues.TryGetValue(key, out var stored);

                if (stored is not null)
                {
                    totalPayloadBytes += stored.Payload.Length;
                    if (totalPayloadBytes > maxTotalPayloadBytes)
                    {
                        throw new InvalidDataException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Join branch result read for '{resultName}' exceeded the {maxTotalPayloadBytes} byte read cap."
                            )
                        );
                    }
                }

                results.Add(
                    new JobStoredJoinBranchResult
                    {
                        Id = branch.Id,
                        Function = branch.Function,
                        Label = branch.StepName,
                        Status = branch.Status,
                        Version = stored?.Version,
                        Payload = stored?.Payload.ToArray(),
                    }
                );
            }

            return Task.FromResult<IReadOnlyList<JobStoredJoinBranchResult>>(results);
        }
    }

    public Task<JobStoredCheckpoint?> GetJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        string name,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var key = new JobValueKey(ownerKind, ownerId, JobValueKind.Checkpoint, name);
            if (!_jobValues.TryGetValue(key, out var stored))
            {
                return Task.FromResult<JobStoredCheckpoint?>(null);
            }

            return Task.FromResult<JobStoredCheckpoint?>(
                new JobStoredCheckpoint
                {
                    Version = stored.Version,
                    Payload = [.. stored.Payload],
                    SavedAt = stored.SavedAt,
                }
            );
        }
    }

    public Task<bool> SaveJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        int maxKeysPerRow,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);
        JobContract.ValidateVersion(version);
        Argument.IsNotNull(payload);
        Argument.IsPositive(maxKeysPerRow);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            if (!_IsOwnerRunningUnderFenceLocked(ownerKind, ownerId, claimGeneration, now))
            {
                return Task.FromResult(false);
            }

            var key = new JobValueKey(ownerKind, ownerId, JobValueKind.Checkpoint, name);
            if (!_jobValues.ContainsKey(key))
            {
                var existingCount = 0;
                if (_jobValueKeysByOwner.TryGetValue((ownerKind, ownerId), out var ownerKeys))
                {
                    foreach (var entryKey in ownerKeys)
                    {
                        if (entryKey.ValueKind == JobValueKind.Checkpoint)
                        {
                            existingCount++;
                        }
                    }
                }

                if (existingCount >= maxKeysPerRow)
                {
                    throw new InvalidOperationException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Cannot save checkpoint '{name}': row {ownerId:D} already stores the maximum of {maxKeysPerRow} checkpoint keys."
                        )
                    );
                }
            }

            _SetJobValueLocked(
                key,
                new JobValueEntity
                {
                    OwnerKind = ownerKind,
                    OwnerId = ownerId,
                    ValueKind = JobValueKind.Checkpoint,
                    Name = name,
                    Version = version,
                    Payload = [.. payload],
                    SavedAt = now,
                }
            );

            return Task.FromResult(true);
        }
    }

    private JobStoredStepResult _ReadAuthorizedStepResultLocked(TTimeJob producer, string resultName)
    {
        var key = new JobValueKey(JobValueOwnerKind.TimeJob, producer.Id, JobValueKind.StepResult, resultName);
        if (!_jobValues.TryGetValue(key, out var stored))
        {
            return new JobStoredStepResult { Authorized = true, ProducerStatus = producer.Status };
        }

        return new JobStoredStepResult
        {
            Authorized = true,
            ProducerStatus = producer.Status,
            Version = stored.Version,
            Payload = [.. stored.Payload],
            SavedAt = stored.SavedAt,
        };
    }

    internal DateTimeOffset? GetNextScheduledDeadline(DateTimeOffset now)
    {
        DateTimeOffset? earliest = null;

        static void _Consider(ref DateTimeOffset? earliest, DateTimeOffset candidate, DateTimeOffset now)
        {
            if (candidate > now && (earliest is null || candidate < earliest.Value))
            {
                earliest = candidate;
            }
        }

        foreach (var job in _timeJobs.Values)
        {
            if (job.Status == JobStatus.Idle && job.ExecutionTime is { } due)
            {
                _Consider(ref earliest, new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc)), now);
            }

            if (job.Status == JobStatus.Idle && job.IncompatibleBackoffUntil is { } backoffUntil)
            {
                _Consider(ref earliest, backoffUntil, now);
            }

            if (
                job.Status is JobStatus.Queued or JobStatus.InProgress
                && job.Lease.State == RowLeaseState.Active
                && job.Lease.ExpiresAt is { } jobLeaseExpiresAt
            )
            {
                _Consider(ref earliest, jobLeaseExpiresAt, now);
            }
        }

        if (_GetEarliestDispatchGraceDeadline(now) is { } dispatchGraceDeadline)
        {
            _Consider(ref earliest, dispatchGraceDeadline, now);
        }

        lock (_keyedOperations)
        {
            if (_GetEarliestWorkflowDeadlineLocked(now) is { } workflowDeadline)
            {
                _Consider(ref earliest, workflowDeadline, now);
            }
        }

        foreach (var occurrence in _cronOccurrences.Values)
        {
            if (occurrence.Status == JobStatus.Idle)
            {
                _Consider(
                    ref earliest,
                    new DateTimeOffset(DateTime.SpecifyKind(occurrence.ExecutionTime, DateTimeKind.Utc)),
                    now
                );
            }

            if (
                occurrence.Status is JobStatus.Queued or JobStatus.InProgress
                && occurrence.Lease.State == RowLeaseState.Active
                && occurrence.Lease.ExpiresAt is { } occurrenceLeaseExpiresAt
            )
            {
                _Consider(ref earliest, occurrenceLeaseExpiresAt, now);
            }
        }

        foreach (var cron in _cronJobs.Values)
        {
            if (_IsCronDispatchSelectable(cron) && cron.NextDueUtc < DateTime.MaxValue)
            {
                _Consider(
                    ref earliest,
                    new DateTimeOffset(DateTime.SpecifyKind(cron.NextDueUtc, DateTimeKind.Utc)),
                    now
                );
            }
        }

        return earliest;
    }

    private bool _IsStrictPredecessorLocked(Guid workflowId, TTimeJob reader, Guid candidateAncestorId)
    {
        if (reader.Id == candidateAncestorId)
        {
            return false;
        }

        var currentParentId = reader.ParentId;
        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && currentParentId is { } parentId; hop++)
        {
            if (parentId == candidateAncestorId)
            {
                return true;
            }

            if (!_timeJobs.TryGetValue(parentId, out var parent) || parent.WorkflowId != workflowId)
            {
                return false;
            }

            currentParentId = parent.ParentId;
        }

        return false;
    }

    private bool _IsOwnerRunningUnderFenceLocked(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        DateTimeOffset now
    )
    {
        if (ownerKind == JobValueOwnerKind.CronJobOccurrence)
        {
            return _cronOccurrences.TryGetValue(ownerId, out var occurrence)
                && _IsCurrentRun(occurrence.Status, occurrence.Lease, claimGeneration, now);
        }

        return _timeJobs.TryGetValue(ownerId, out var timeJob)
            && _IsCurrentRun(timeJob.Status, timeJob.Lease, claimGeneration, now);
    }

    // Must be called under _keyedOperations when a fresh Succeeded/DueDone transition commits.
    private void _ApplySuccessValuesLocked(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobPendingStepResult? pendingResult,
        DateTimeOffset now
    )
    {
        _RemoveOwnerCheckpointsLocked(ownerKind, ownerId);

        if (pendingResult is not null && ownerKind == JobValueOwnerKind.TimeJob)
        {
            var key = new JobValueKey(JobValueOwnerKind.TimeJob, ownerId, JobValueKind.StepResult, pendingResult.Name);
            // Step results are immutable; only a fresh transition reaches here.
            _SetJobValueLocked(
                key,
                new JobValueEntity
                {
                    OwnerKind = JobValueOwnerKind.TimeJob,
                    OwnerId = ownerId,
                    ValueKind = JobValueKind.StepResult,
                    Name = pendingResult.Name,
                    Version = pendingResult.Version,
                    Payload = [.. pendingResult.Payload],
                    SavedAt = now,
                }
            );
        }
    }

    private void _SetJobValueLocked(JobValueKey key, JobValueEntity entity)
    {
        _jobValues[key] = entity;
        var owner = (key.OwnerKind, key.OwnerId);
        if (!_jobValueKeysByOwner.TryGetValue(owner, out var ownerKeys))
        {
            ownerKeys = [];
            _jobValueKeysByOwner[owner] = ownerKeys;
        }

        ownerKeys.Add(key);
    }

    private void _RemoveOwnerCheckpointsLocked(JobValueOwnerKind ownerKind, Guid ownerId)
    {
        var owner = (ownerKind, ownerId);
        if (!_jobValueKeysByOwner.TryGetValue(owner, out var ownerKeys))
        {
            return;
        }

        List<JobValueKey>? toRemove = null;
        foreach (var key in ownerKeys)
        {
            if (key.ValueKind == JobValueKind.Checkpoint)
            {
                (toRemove ??= []).Add(key);
            }
        }

        if (toRemove is null)
        {
            return;
        }

        foreach (var key in toRemove)
        {
            _jobValues.Remove(key);
            ownerKeys.Remove(key);
        }

        if (ownerKeys.Count == 0)
        {
            _jobValueKeysByOwner.Remove(owner);
        }
    }

    private void _RemoveAllOwnerValuesLocked(JobValueOwnerKind ownerKind, Guid ownerId)
    {
        if (!_jobValueKeysByOwner.Remove((ownerKind, ownerId), out var ownerKeys))
        {
            return;
        }

        foreach (var key in ownerKeys)
        {
            _jobValues.Remove(key);
        }
    }

    private static bool _ReplacesWork(TTimeJob existing, TTimeJob edited)
    {
        if (
            !string.Equals(existing.Function, edited.Function, StringComparison.Ordinal)
            || !string.Equals(existing.ContractVersion, edited.ContractVersion, StringComparison.Ordinal)
        )
        {
            return true;
        }

        var existingRequest = existing.Request;
        var editedRequest = edited.Request;
        if (existingRequest is null && editedRequest is null)
        {
            return false;
        }

        if (existingRequest is null || editedRequest is null)
        {
            return (existingRequest?.Length ?? 0) != (editedRequest?.Length ?? 0);
        }

        return !existingRequest.AsSpan().SequenceEqual(editedRequest);
    }
}
