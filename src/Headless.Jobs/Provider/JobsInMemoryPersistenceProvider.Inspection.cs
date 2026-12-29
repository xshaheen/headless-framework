// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

// The inspection reads the dashboard reads do not cover, and payload erasure.
internal sealed partial class JobsInMemoryPersistenceProvider
{
    public Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobIds);
        Argument.IsNotNull(tenant);
        cancellationToken.ThrowIfCancellationRequested();

        var live = new HashSet<Guid>();

        foreach (var id in jobIds)
        {
            var isLive = _timeJobs.TryGetValue(id, out var job)
                ? _IsLiveTimeJob(job, tenant)
                : _cronOccurrences.TryGetValue(id, out var occurrence) && _IsLiveOccurrence(occurrence, tenant);

            if (isLive)
            {
                live.Add(id);
            }
        }

        return Task.FromResult<IReadOnlySet<Guid>>(live);
    }

    public Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(correlationIds);
        Argument.IsNotNull(tenant);
        cancellationToken.ThrowIfCancellationRequested();

        var wanted = correlationIds.ToHashSet(StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);

        foreach (var job in _timeJobs.Values)
        {
            if (job.CorrelationId is { } id && wanted.Contains(id) && _IsLiveTimeJob(job, tenant))
            {
                live.Add(id);
            }
        }

        foreach (var occurrence in _cronOccurrences.Values)
        {
            if (occurrence.CorrelationId is { } id && wanted.Contains(id) && _IsLiveOccurrence(occurrence, tenant))
            {
                live.Add(id);
            }
        }

        return Task.FromResult<IReadOnlySet<string>>(live);
    }

    public Task<KeyedJobSnapshot?> FindKeyedJobAsync(
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            return Task.FromResult(
                _FindCurrent(scope, key) is { } job
                    ? new KeyedJobSnapshot
                    {
                        RunId = job.Id,
                        Function = job.Function,
                        ContractVersion = job.ContractVersion,
                        BusinessKey = key.Value,
                        Generation = job.Generation!.Value,
                        Status = job.Status,
                        ScheduledAt = job.ScheduledAt,
                        ExecutedAt = job.ExecutedAt,
                        TenantId = job.TenantId,
                        CancelRequested = job.CancelRequested,
                    }
                    : null
            );
        }
    }

    public Task<JobPayloadErasureResult> EraseJobPayloadsAsync(
        JobPayloadErasureQuery query,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsInclusiveBetween(query.BatchSize, 1, JobPayloadErasureQuery.MaxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        var jobIds = query.JobIds?.ToHashSet();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            var finishedWorkflows = _FinishedWorkflowsLocked(now);

            // One past the batch proves more remain. Only owners that still hold a payload are selected, so repeated
            // calls move forward.
            var jobs = _timeJobs
                .Values.Where(job =>
                    _IsErasableJob(job, query, jobIds, finishedWorkflows, now) && _HasPayloadLocked(job)
                )
                .OrderBy(static job => job.Id)
                .Take(query.BatchSize + 1)
                .ToArray();

            var requests = 0;
            var values = 0;
            var compensations = 0;
            var lostRace = false;

            foreach (var job in jobs.Take(query.BatchSize))
            {
                if (job.Request is not null)
                {
                    var erased = _CloneTicker(job);
                    erased.Request = null;
                    erased.ChangedAt = _NextChangeMarker();

                    // UpdatedAt stays: erasure must not extend retention or move the row past a cutoff.
                    if (!_TryUpdateTimeJob(job.Id, erased, job))
                    {
                        lostRace = true;

                        continue;
                    }

                    requests++;
                }

                if (_jobValueKeysByOwner.TryGetValue((JobValueOwnerKind.TimeJob, job.Id), out var keys))
                {
                    values += keys.Count;
                    _RemoveAllOwnerValuesLocked(JobValueOwnerKind.TimeJob, job.Id);
                }

                foreach (var descriptor in _CompensationRequestsLocked(job))
                {
                    descriptor.Request = null;
                    compensations++;
                }
            }

            var room = query.BatchSize - Math.Min(jobs.Length, query.BatchSize);
            var replies = _signalKeys
                .Where(pair => _IsErasableReply(pair.Value, query, jobIds, finishedWorkflows))
                .Select(static pair => pair.Key)
                .Order()
                .Take(room + 1)
                .ToArray();
            var signals = 0;

            foreach (var keyId in replies.Take(room))
            {
                _EraseReplyLocked(keyId);
                signals++;
            }

            return Task.FromResult(
                new JobPayloadErasureResult
                {
                    TimeJobRequestsErased = requests,
                    JobValuesDeleted = values,
                    CompensationRequestsErased = compensations,
                    SignalPayloadsErased = signals,
                    HasMore = lostRace || jobs.Length > query.BatchSize || replies.Length > room,
                }
            );
        }
    }

    private static bool _IsLiveStatus(JobStatus status) =>
        status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress;

    private static bool _IsLiveTimeJob(TimeJobEntity job, JobTenantFilter tenant) =>
        _IsLiveStatus(job.Status)
        && !JobContract.IsWorkflowCompletionFunction(job.Function)
        && tenant.Matches(job.TenantId);

    private static bool _IsLiveOccurrence(CronJobOccurrenceEntity occurrence, JobTenantFilter tenant) =>
        _IsLiveStatus(occurrence.Status) && tenant.Matches(occurrence.TenantId);

    // Workflows that reached a final outcome and have no member a node still holds. A compensating or
    // compensation-failed workflow is not final, so its payloads stay for the rollback.
    private HashSet<Guid> _FinishedWorkflowsLocked(DateTimeOffset now)
    {
        var finished = _workflowInstances
            .Values.Where(static instance => instance.Status.IsFinal())
            .Select(static instance => instance.Id)
            .ToHashSet();

        foreach (var job in _timeJobs.Values)
        {
            if (job.WorkflowId is { } workflowId && _IsLeaseLive(job.Lease, now))
            {
                finished.Remove(workflowId);
            }
        }

        return finished;
    }

    private bool _IsErasableJob(
        TimeJobEntity job,
        JobPayloadErasureQuery query,
        HashSet<Guid>? jobIds,
        HashSet<Guid> finishedWorkflows,
        DateTimeOffset now
    )
    {
        if (query.Tenant?.Matches(job.TenantId) == false)
        {
            return false;
        }

        if (
            query.CorrelationId is { } correlationId
            && !string.Equals(job.CorrelationId, correlationId, StringComparison.Ordinal)
        )
        {
            return false;
        }

        // Also asked of a finished workflow's members: a row that can still run keeps its payload whatever its
        // workflow reports.
        if (!ChainRunConditionRules.IsTerminal(job.Status))
        {
            return false;
        }

        DateTimeOffset finishedAt;

        if (job.WorkflowId is { } workflowId)
        {
            if (
                !finishedWorkflows.Contains(workflowId)
                || !_workflowInstances.TryGetValue(workflowId, out var instance)
                || (jobIds?.Contains(workflowId) == false && !jobIds.Contains(job.Id))
            )
            {
                return false;
            }

            finishedAt = instance.CompletedAt ?? instance.ChangedAt;
        }
        else
        {
            if (_IsLeaseLive(job.Lease, now) || jobIds?.Contains(job.Id) == false)
            {
                return false;
            }

            finishedAt = job.ExecutedAt ?? job.UpdatedAt;
        }

        return query.CompletedBefore is not { } before || finishedAt < before;
    }

    private bool _HasPayloadLocked(TimeJobEntity job) =>
        job.Request is not null
        || _jobValueKeysByOwner.ContainsKey((JobValueOwnerKind.TimeJob, job.Id))
        || _CompensationRequestsLocked(job).Any();

    private IEnumerable<JobCompensationDescriptorEntity> _CompensationRequestsLocked(TimeJobEntity job) =>
        job.WorkflowId is { } workflowId && _workflowCompensations.TryGetValue(workflowId, out var descriptors)
            ? descriptors.Where(descriptor => descriptor.StepId == job.Id && descriptor.Request is not null)
            : [];

    private bool _IsErasableReply(
        JobSignalKeyEntity reply,
        JobPayloadErasureQuery query,
        HashSet<Guid>? jobIds,
        HashSet<Guid> finishedWorkflows
    )
    {
        if (
            reply.PendingPayload is null
            || query.Tenant?.Matches(reply.TenantId) == false
            || (query.CompletedBefore is { } before && !(reply.ReceivedAt < before))
        )
        {
            return false;
        }

        // A reply no wait owns has no correlation id and no job identifier, so neither filter can select it.
        if (reply.OwnerJobId is not { } ownerJobId)
        {
            return query.CorrelationId is null && jobIds is null;
        }

        return reply.WorkflowId is { } workflowId
            && finishedWorkflows.Contains(workflowId)
            && (jobIds is null || jobIds.Contains(workflowId) || jobIds.Contains(ownerJobId))
            && (
                query.CorrelationId is not { } correlationId
                || (
                    _timeJobs.TryGetValue(ownerJobId, out var owner)
                    && string.Equals(owner.CorrelationId, correlationId, StringComparison.Ordinal)
                )
            );
    }

    private void _EraseReplyLocked(SignalKeyId keyId)
    {
        var reply = _signalKeys[keyId];

        // An early reply is removed whole, as expiry removes it: a key left with a digest and no payload would accept
        // the same reply again as already stored, and the wait that takes the key would never receive it.
        if (reply is { OwnerJobId: null, State: JobSignalKeyState.Unmatched })
        {
            _UnindexUnmatchedSignalKeyLocked(keyId, reply.EarlyReplyExpiresAt);
            _signalKeys.Remove(keyId);

            return;
        }

        reply.PendingPayload = null;
    }
}
