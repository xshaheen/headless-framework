// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;

namespace Headless.Jobs.Provider;

// Dashboard reads and the compare-and-set writes Operations apply, over the in-memory rows. Each read takes a snapshot
// of the row dictionaries and filters it with the same rules the relational store writes into its queries.
internal sealed partial class JobsInMemoryPersistenceProvider
{
    public Task<IReadOnlyList<JobRunSummary>> ReadJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(maxCount);
        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<JobRunSummary> rows = _RunsOf(kind, query);
        var sortBy = query.SortBy;
        var descending = query.Descending;

        if (after is { } position)
        {
            rows = rows.Where(run =>
            {
                var current = JobRunPosition.Of(run);
                var order = current.CompareKey(sortBy, position);

                if (order == 0)
                {
                    order = run.Id.CompareTo(position.Id);
                }

                return descending ? order < 0 : order > 0;
            });
        }

        int compare(JobRunSummary left, JobRunSummary right)
        {
            var order = JobRunPosition.Of(left).CompareKey(sortBy, JobRunPosition.Of(right));

            return order != 0 ? order : left.Id.CompareTo(right.Id);
        }

        var ordered = descending
            ? rows.Order(Comparer<JobRunSummary>.Create((left, right) => compare(right, left)))
            : rows.Order(Comparer<JobRunSummary>.Create(compare));

        return Task.FromResult<IReadOnlyList<JobRunSummary>>([.. ordered.Take(maxCount)]);
    }

    public Task<int> CountJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_RunsOf(kind, query).Take(limit).Count());
    }

    public Task<JobRunSummary?> GetJobRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_timeJobs.TryGetValue(id, out var job))
        {
            return Task.FromResult<JobRunSummary?>(
                JobContract.IsWorkflowCompletionFunction(job.Function) ? null : _Summary(job)
            );
        }

        return Task.FromResult(_cronOccurrences.TryGetValue(id, out var occurrence) ? _Summary(occurrence) : null);
    }

    public Task<IReadOnlyDictionary<Guid, JobRunSummary>> GetJobRunsAsync(
        JobRunKind kind,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(ids);
        cancellationToken.ThrowIfCancellationRequested();

        if (ids.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, JobRunSummary>>(new Dictionary<Guid, JobRunSummary>());
        }

        var result = new Dictionary<Guid, JobRunSummary>(ids.Count);

        if (kind == JobRunKind.TimeJob)
        {
            foreach (var id in ids)
            {
                if (
                    !result.ContainsKey(id)
                    && _timeJobs.TryGetValue(id, out var job)
                    && !JobContract.IsWorkflowCompletionFunction(job.Function)
                )
                {
                    result[id] = _Summary(job);
                }
            }
        }
        else
        {
            foreach (var id in ids)
            {
                if (!result.ContainsKey(id) && _cronOccurrences.TryGetValue(id, out var occurrence))
                {
                    result[id] = _Summary(occurrence);
                }
            }
        }

        return Task.FromResult<IReadOnlyDictionary<Guid, JobRunSummary>>(result);
    }

    public Task<CronJobOccurrenceEntity?> GetCronJobOccurrenceByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            _cronOccurrences.TryGetValue(id, out var occurrence) ? _CloneCronOccurrence(occurrence) : null
        );
    }

    public Task<IReadOnlyList<JobFailureGroup>> ReadJobFailureGroupRowsAsync(
        JobRunKind kind,
        DateTimeOffset recentSince,
        string? function,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var failures = _RunsOf(kind, new JobRunQuery { ActionableFailuresOnly = true })
            .Where(run => function is null || string.Equals(run.Function, function, StringComparison.Ordinal))
            .Select(run => (run.Function, run.FailureFingerprint, FailedAt: _FailedAt(run.Kind, run.Id)));

        IReadOnlyList<JobFailureGroup> groups =
        [
            .. failures
                .GroupBy(static failure => (failure.Function, failure.FailureFingerprint))
                .Select(group => new JobFailureGroup
                {
                    Function = group.Key.Function,
                    FailureFingerprint = group.Key.FailureFingerprint,
                    Count = group.Count(),
                    FirstFailedAt = group.Min(static failure => failure.FailedAt),
                    LastFailedAt = group.Max(static failure => failure.FailedAt),
                    RecentCount = group.Count(failure => failure.FailedAt >= recentSince),
                }),
        ];

        return Task.FromResult(groups);
    }

    public Task<IReadOnlyList<JobOperationTarget>> ReadJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        Guid? afterId,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsPositive(maxCount);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<JobOperationTarget> targets =
        [
            .. _ScopeOf(kind, scope)
                .Where(run => afterId is not { } last || run.Id.CompareTo(last) > 0)
                .OrderBy(static run => run.Id)
                .Take(maxCount)
                .Select(static run => new JobOperationTarget(run.Kind, run.Id, run.ChangedAt)),
        ];

        return Task.FromResult(targets);
    }

    public Task<int> CountJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_ScopeOf(kind, scope).Take(limit).Count());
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

    public Task<JobRequeueOutcome> RequeueCronJobOccurrenceIfUnchangedAsync(
        Guid occurrenceId,
        DateTimeOffset expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueCronJobOccurrenceAsync(occurrenceId, expectedChangedAt, traceParent, cancellationToken);
    }

    public Task<bool> RemoveTimeJobIfUnchangedAsync(
        Guid jobId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The keyed-operations lock is the one every time-job delete and requeue holds, so the check below stays true
        // until the delete removes the row; attempts are cleaned up outside _keyedOperations.
        bool removed;
        List<Guid>? removedIds;

        lock (_keyedOperations)
        {
            if (!_timeJobs.TryGetValue(jobId, out var job) || JobContract.IsWorkflowCompletionFunction(job.Function))
            {
                return Task.FromResult(false);
            }

            if (job.WorkflowId is { } workflowId)
            {
                if (
                    job.ParentId is not null
                    || job.IsCompensationJob
                    || !_workflowInstances.TryGetValue(workflowId, out var instance)
                    || !instance.Status.IsFinal()
                )
                {
                    return Task.FromResult(false);
                }
            }

            if (job.JoinId is not null || job.JoinPolicy is not null)
            {
                return Task.FromResult(false);
            }

            if (job.ChangedAt != expectedChangedAt || job.Status == JobStatus.InProgress)
            {
                return Task.FromResult(false);
            }

            removed = _RemoveTimeJobsLocked([jobId], out removedIds) > 0;
        }

        if (removedIds is not null)
        {
            for (var i = 0; i < removedIds.Count; i++)
            {
                _RemoveAttempts(_timeJobAttempts, removedIds[i]);
            }
        }

        return Task.FromResult(removed);
    }

    public Task<bool> RemoveCronJobOccurrenceIfUnchangedAsync(
        Guid occurrenceId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (
            !_cronOccurrences.TryGetValue(occurrenceId, out var occurrence)
            || occurrence.ChangedAt != expectedChangedAt
            || occurrence.Status == JobStatus.InProgress
        )
        {
            return Task.FromResult(false);
        }

        // Removes only the row the check read: a write since then swapped in another instance.
        return Task.FromResult(
            _TryRemoveOccurrence(new KeyValuePair<Guid, CronJobOccurrenceEntity>(occurrenceId, occurrence))
        );
    }

    public Task<bool> RemoveCancelRequestedTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<Guid>? removedChildIds = null;

        lock (_keyedOperations)
        {
            if (
                !_timeJobs.TryGetValue(jobId, out var job)
                || JobContract.IsWorkflowCompletionFunction(job.Function)
                || job.Status != JobStatus.InProgress
                || !job.CancelRequested
                || job.BusinessKey is not null
                || job.WorkflowId is not null
                || job.ParentId is not null
                || _GetChildrenIds(jobId).Length != 0
            )
            {
                return Task.FromResult(false);
            }

            // Removes only the instance the check read: the executor's completion swaps in a new instance without
            // this lock, so a job that finished since is kept. A step attached after the check goes with it, as the
            // relational store's tree walk removes it.
            var children = _GetChildrenIds(jobId);

            if (!_TryRemoveTimeJobLocked(new KeyValuePair<Guid, TimeJobEntity>(jobId, job)))
            {
                return Task.FromResult(false);
            }

            if (children.Length != 0)
            {
                _RemoveTimeJobsLocked(children, out removedChildIds);
            }
        }

        // Release _keyedOperations before taking _attemptsLock so attempt cleanup stays off the keyed lock.
        _RemoveAttempts(_timeJobAttempts, jobId);
        if (removedChildIds is not null)
        {
            for (var i = 0; i < removedChildIds.Count; i++)
            {
                _RemoveAttempts(_timeJobAttempts, removedChildIds[i]);
            }
        }

        return Task.FromResult(true);
    }

    public Task<int?> RemoveIdleCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Every occurrence insert and every start takes this definition's lock, so none can land between the check
        // and the removal.
        lock (_GetCronDefinitionLock(cronJobId))
        {
            if (!_cronJobs.ContainsKey(cronJobId))
            {
                return Task.FromResult<int?>(null);
            }

            var occurrences = _cronOccurrences.Values.Where(x => x.CronJobId == cronJobId).ToArray();

            if (occurrences.Any(x => x.Status == JobStatus.InProgress) || _HasUnfinishedRecurringWorkflow(cronJobId))
            {
                return Task.FromResult<int?>(null);
            }

            if (!_TryRemoveCronJobLocked(cronJobId, out var removed))
            {
                return Task.FromResult<int?>(null);
            }

            return Task.FromResult<int?>(removed);
        }
    }

    public Task<JobRunWindowFigures> CountJobRunWindowAsync(
        JobRunKind kind,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan lateAfter,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var runs = _RunsOf(kind, new JobRunQuery()).ToArray();
        var finished = runs.Where(run => run.ExecutedAt >= from && run.ExecutedAt < to).ToArray();
        var late = 0;

        if (lateAfter >= TimeSpan.Zero)
        {
            foreach (var run in runs)
            {
                if (
                    run.ScheduledAt is { } due
                    && _FirstAttemptStart(kind, run.Id) is { } started
                    && started >= from
                    && started < to
                    && started > JobContract.SafeAddOffset(due, lateAfter)
                )
                {
                    late++;
                }
            }
        }

        return Task.FromResult(
            new JobRunWindowFigures(
                finished.Count(static run => JobRequeueRules.IsSuccess(run.Status)),
                finished.Count(static run => run.Status == JobStatus.Failed),
                late
            )
        );
    }

    public Task<IReadOnlyList<JobFunctionStats>> ReadJobFunctionStatsRowsAsync(
        JobRunKind kind,
        DateTimeOffset since,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<JobFunctionStats> stats =
        [
            .. _RunsOf(kind, new JobRunQuery())
                .GroupBy(static run => run.Function, StringComparer.Ordinal)
                .Select(group => new JobFunctionStats
                {
                    Function = group.Key,
                    Succeeded = group.Count(run => run.ExecutedAt >= since && JobRequeueRules.IsSuccess(run.Status)),
                    Failed = group.Count(run => run.ExecutedAt >= since && run.Status == JobStatus.Failed),
                    Running = group.Count(static run => run.Status == JobStatus.InProgress),
                    Waiting = group.Count(static run => run.Status is JobStatus.Idle or JobStatus.Queued),
                    LastExecutedAt = group.Max(static run => run.ExecutedAt),
                }),
        ];

        return Task.FromResult(stats);
    }

    public Task<IReadOnlyList<CronJobLastRun>> ReadCronJobLastRunRowsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // One pass: each cron job keeps the occurrence the run list's descending order puts first, scheduled time
        // and then identifier, among those that left Idle and Queued.
        var latest = new Dictionary<Guid, CronJobOccurrenceEntity>();

        foreach (var occurrence in _cronOccurrences.Values)
        {
            if (occurrence.Status is JobStatus.Idle or JobStatus.Queued || !_cronJobs.ContainsKey(occurrence.CronJobId))
            {
                continue;
            }

            if (latest.TryGetValue(occurrence.CronJobId, out var held))
            {
                var order = occurrence.ScheduledAt.CompareTo(held.ScheduledAt);

                if (order < 0 || (order == 0 && occurrence.Id.CompareTo(held.Id) < 0))
                {
                    continue;
                }
            }

            latest[occurrence.CronJobId] = occurrence;
        }

        IReadOnlyList<CronJobLastRun> rows =
        [
            .. latest.Values.Select(occurrence => new CronJobLastRun
            {
                CronJobId = occurrence.CronJobId,
                OccurrenceId = occurrence.Id,
                Status = occurrence.Status,
                ExecutedAt = occurrence.ExecutedAt,
                WorkflowInstanceId = occurrence.WorkflowInstanceId,
                WorkflowStatus = _WorkflowStatusOf(occurrence),
            }),
        ];

        return Task.FromResult(rows);
    }

    private JobRunSummary[] _RunsOf(JobRunKind kind, JobRunQuery query)
    {
        return kind switch
        {
            JobRunKind.TimeJob =>
            [
                .. _timeJobs.Values.Where(job => _MatchesTimeJob(job, query)).Select(static job => _Summary(job)),
            ],
            JobRunKind.CronJobOccurrence =>
            [
                .. _cronOccurrences
                    .Values.Where(occurrence => _MatchesOccurrence(occurrence, query))
                    .Select(occurrence => _Summary(occurrence)),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run kind."),
        };
    }

    private IEnumerable<JobRunSummary> _ScopeOf(JobRunKind kind, JobOperationScope scope)
    {
        IEnumerable<JobRunSummary> runs = _RunsOf(kind, scope.Query);

        return (kind, scope.Kind) switch
        {
            (JobRunKind.TimeJob, JobOperationKind.Requeue) => runs.Where(run =>
                run.ChangedAt <= scope.HighWaterMark
                && JobRequeueRules.RefuseTimeJob(
                    run.Status,
                    _IsChainOrWorkflowMember(run.Id, run.ParentId, run.WorkflowId),
                    run.BusinessKey,
                    _IsCurrent(run)
                )
                    is null
            ),
            (JobRunKind.TimeJob, JobOperationKind.Cancel) => runs.Where(run =>
                run.CreatedAt <= scope.ConfirmedAt
                && run.Status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress
                && !run.CancelRequested
                && !(_timeJobs.TryGetValue(run.Id, out var rawCancel) && rawCancel.IsCompensationJob)
            ),
            (JobRunKind.TimeJob, JobOperationKind.Delete) => runs.Where(run =>
                run.ChangedAt <= scope.HighWaterMark
                && run.Status != JobStatus.InProgress
                && run.BusinessKey is null
                && run.JoinId is null
                && run.JoinPolicy is null
                && !(_timeJobs.TryGetValue(run.Id, out var rawDelete) && rawDelete.IsCompensationJob)
                && (
                    run.WorkflowId is null
                    || (
                        run.ParentId is null
                        && _IsFinishedWorkflowWithinHighWater(run.WorkflowId.Value, scope.HighWaterMark)
                    )
                )
            ),
            (JobRunKind.CronJobOccurrence, JobOperationKind.Requeue) => runs.Where(run =>
                run.ChangedAt <= scope.HighWaterMark
                && !run.IsWorkflowOccurrence
                && JobRequeueRules.RefuseCronJobOccurrence(run.Status) is null
            ),
            (JobRunKind.CronJobOccurrence, JobOperationKind.Delete) => runs.Where(run =>
                run.ChangedAt <= scope.HighWaterMark && run.Status != JobStatus.InProgress
            ),
            _ => [],
        };
    }

    private bool _MatchesTimeJob(TimeJobEntity job, JobRunQuery query)
    {
        return !JobContract.IsWorkflowCompletionFunction(job.Function)
            && query.IncludesTimeJobs
            && query.Tenant?.Matches(job.TenantId) != false
            && _MatchesCommon(
                job.Function,
                job.Status,
                job.ScheduledAt,
                job.CorrelationId,
                job.FailureFingerprint,
                query
            )
            && _MatchesText(query.Text, job.Function, job.Id, job.BusinessKey, job.Description)
            && (
                !query.ActionableFailuresOnly
                || JobRequeueRules.IsActionableTimeJobFailure(
                    job.Status,
                    _IsChainOrWorkflowMember(job.Id, job.ParentId, job.WorkflowId),
                    job.BusinessKey,
                    job.IsCurrentGeneration
                )
            );
    }

    private bool _MatchesOccurrence(CronJobOccurrenceEntity occurrence, JobRunQuery query)
    {
        return query.IncludesCronJobOccurrences
            && query.Tenant?.Matches(occurrence.TenantId) != false
            && (query.CronJobId is not { } cronJobId || occurrence.CronJobId == cronJobId)
            && _MatchesCommon(
                occurrence.Function,
                occurrence.Status,
                occurrence.ScheduledAt,
                occurrence.CorrelationId,
                occurrence.FailureFingerprint,
                query
            )
            && _MatchesText(query.Text, occurrence.Function, occurrence.Id, businessKey: null, description: null)
            && (
                !query.ActionableFailuresOnly
                || JobRequeueRules.IsActionableCronJobOccurrenceFailure(
                    occurrence.Status,
                    _cronOccurrences.Values.Any(later =>
                        later.CronJobId == occurrence.CronJobId
                        && later.ScheduledAt > occurrence.ScheduledAt
                        && JobRequeueRules.IsSuccess(later.Status)
                    )
                )
            );
    }

    private static bool _MatchesCommon(
        string function,
        JobStatus status,
        DateTimeOffset? scheduledAt,
        string? correlationId,
        string? failureFingerprint,
        JobRunQuery query
    )
    {
        return (query.Functions is not { Count: > 0 } functions || functions.Contains(function, StringComparer.Ordinal))
            && (query.Statuses is not { Count: > 0 } statuses || statuses.Contains(status))
            && (query.ScheduledFrom is not { } from || scheduledAt >= from)
            && (query.ScheduledBefore is not { } before || scheduledAt < before)
            && (
                query.CorrelationId is not { } correlation
                || string.Equals(correlationId, correlation, StringComparison.Ordinal)
            )
            && (
                query.FailureFingerprint is not { } fingerprint
                || string.Equals(failureFingerprint, fingerprint, StringComparison.Ordinal)
            );
    }

    private static bool _MatchesText(string? text, string function, Guid id, string? businessKey, string? description)
    {
        return string.IsNullOrEmpty(text)
            || function.Contains(text, StringComparison.OrdinalIgnoreCase)
            || id.ToString("D").Contains(text, StringComparison.OrdinalIgnoreCase)
            || businessKey?.Contains(text, StringComparison.OrdinalIgnoreCase) == true
            || description?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
    }

    private bool _IsChainOrWorkflowMember(Guid id, Guid? parentId, Guid? workflowId)
    {
        return workflowId is not null || parentId is not null || _GetChildrenIds(id).Length != 0;
    }

    private bool? _IsCurrent(JobRunSummary run)
    {
        return _timeJobs.TryGetValue(run.Id, out var job) ? job.IsCurrentGeneration : null;
    }

    private DateTimeOffset _FailedAt(JobRunKind kind, Guid id)
    {
        if (kind == JobRunKind.TimeJob && _timeJobs.TryGetValue(id, out var job))
        {
            return job.ExecutedAt ?? job.UpdatedAt;
        }

        return _cronOccurrences.TryGetValue(id, out var occurrence)
            ? occurrence.ExecutedAt ?? occurrence.UpdatedAt
            : DateTimeOffset.MinValue;
    }

    private DateTimeOffset? _FirstAttemptStart(JobRunKind kind, Guid runId)
    {
        lock (_attemptsLock)
        {
            IEnumerable<JobAttemptEntity>? attempts =
                kind == JobRunKind.TimeJob
                    ? _timeJobAttempts.GetValueOrDefault(runId)
                    : _occurrenceAttempts.GetValueOrDefault(runId);

            return attempts?.Min(static attempt => attempt.StartedAt);
        }
    }

    private static JobRunSummary _Summary(TimeJobEntity job)
    {
        return new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = job.Id,
            Function = job.Function,
            ContractVersion = job.ContractVersion,
            Status = job.Status,
            ScheduledAt = job.ScheduledAt,
            CreatedAt = job.CreatedAt,
            ChangedAt = job.ChangedAt,
            ExecutedAt = job.ExecutedAt,
            ElapsedMilliseconds = job.ElapsedMilliseconds,
            RetryCount = job.RetryCount,
            OwnerId = job.Lease.Holder,
            IsLeased = job.Lease.State == RowLeaseState.Active,
            ExceptionMessage = job.ExceptionMessage,
            FailureFingerprint = job.FailureFingerprint,
            SkippedReason = job.SkippedReason,
            ProgressPercent = job.ProgressPercent,
            ProgressMessage = job.ProgressMessage,
            ProgressUpdatedAt = job.ProgressUpdatedAt,
            Retries = job.Retries,
            RetryDelays = job.RetryDelays?.ToArray(),
            CorrelationId = job.CorrelationId,
            CausationId = job.CausationId,
            TraceParent = job.TraceParent,
            TenantId = job.TenantId,
            Culture = job.Culture,
            UICulture = job.UICulture,
            Description = job.Description,
            ParentId = job.ParentId,
            WorkflowId = job.WorkflowId,
            JoinId = job.JoinId,
            JoinPolicy = job.JoinPolicy,
            DecisionPath = job.DecisionPath,
            SelectedDecisionPath = job.SelectedDecisionPath,
            SignalName = job.SignalName,
            SignalOccurrence = job.SignalOccurrence,
            WaitTimeoutTicks = job.WaitTimeoutTicks,
            WaitArmedAt = job.WaitArmedAt,
            BusinessKey = job.BusinessKey,
            CancelRequested = job.CancelRequested,
            SchedulePolicyName = job.SchedulePolicyName,
            RequestedScheduledAt = job.RequestedScheduledAt,
            CompensationForStepId = job.CompensationForStepId,
            CompensationOrdinal = job.CompensationOrdinal,
            CompensationRound = job.CompensationRound,
        };
    }

    private JobWorkflowStatus? _WorkflowStatusOf(CronJobOccurrenceEntity occurrence)
    {
        return occurrence.WorkflowInstanceId is { } id && _workflowInstances.TryGetValue(id, out var instance)
            ? instance.Status
            : null;
    }

    private JobRunSummary _Summary(CronJobOccurrenceEntity occurrence)
    {
        var cronJob = _cronJobs.GetValueOrDefault(occurrence.CronJobId);

        return new JobRunSummary
        {
            Kind = JobRunKind.CronJobOccurrence,
            Id = occurrence.Id,
            Function = occurrence.Function,
            ContractVersion = occurrence.ContractVersion,
            Status = occurrence.Status,
            ScheduledAt = occurrence.ScheduledAt,
            CreatedAt = occurrence.CreatedAt,
            ChangedAt = occurrence.ChangedAt,
            ExecutedAt = occurrence.ExecutedAt,
            ElapsedMilliseconds = occurrence.ElapsedMilliseconds,
            RetryCount = occurrence.RetryCount,
            OwnerId = occurrence.Lease.Holder,
            IsLeased = occurrence.Lease.State == RowLeaseState.Active,
            ExceptionMessage = occurrence.ExceptionMessage,
            FailureFingerprint = occurrence.FailureFingerprint,
            SkippedReason = occurrence.SkippedReason,
            ProgressPercent = occurrence.ProgressPercent,
            ProgressMessage = occurrence.ProgressMessage,
            ProgressUpdatedAt = occurrence.ProgressUpdatedAt,
            // An occurrence retries on its cron job's settings; it stores none of its own.
            Retries = cronJob?.Retries ?? 0,
            RetryDelays = cronJob?.RetryDelays?.ToArray(),
            CorrelationId = occurrence.CorrelationId,
            CausationId = occurrence.CausationId,
            TraceParent = occurrence.TraceParent,
            TenantId = occurrence.TenantId,
            Culture = occurrence.Culture,
            UICulture = occurrence.UICulture,
            CronJobId = occurrence.CronJobId,
            IsWorkflowOccurrence = occurrence.IsWorkflowOccurrence,
            WorkflowInstanceId = occurrence.WorkflowInstanceId,
            WorkflowStatus = _WorkflowStatusOf(occurrence),
        };
    }

    public Task<IReadOnlyList<JobRunBucket>> CountJobRunBucketRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        IReadOnlyList<DateTimeOffset> boundaries,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(boundaries);
        cancellationToken.ThrowIfCancellationRequested();

        if (boundaries.Count < 2)
        {
            throw new ArgumentException("A bucketed count needs at least two edges.", nameof(boundaries));
        }

        var edges = boundaries.ToArray();
        for (var index = 1; index < edges.Length; index++)
        {
            if (edges[index] <= edges[index - 1])
            {
                throw new ArgumentException("The bucket edges must be strictly ascending.", nameof(boundaries));
            }
        }

        var counts = new Dictionary<JobStatus, int>[edges.Length - 1];

        for (var index = 0; index < counts.Length; index++)
        {
            counts[index] = [];
        }

        foreach (var run in _RunsOf(kind, query))
        {
            if (run.ScheduledAt is not { } at || at < edges[0] || at >= edges[^1])
            {
                continue;
            }

            // BinarySearch returns the edge's index on a hit, else the complement of the next edge's index; either
            // way the bucket is the last edge at or before the scheduled time.
            var found = Array.BinarySearch(edges, at);
            var bucket = found >= 0 ? found : ~found - 1;
            counts[bucket][run.Status] = counts[bucket].GetValueOrDefault(run.Status) + 1;
        }

        IReadOnlyList<JobRunBucket> buckets =
        [
            .. counts.Select(
                (bucket, index) =>
                    new JobRunBucket
                    {
                        Start = edges[index],
                        End = edges[index + 1],
                        Counts = bucket,
                    }
            ),
        ];

        return Task.FromResult(buckets);
    }

    public Task<IReadOnlyDictionary<string, int>> CountInProgressJobRunRowsByOwnerAsync(
        JobRunKind kind,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyDictionary<string, int> counts = _RunsOf(kind, new JobRunQuery { Statuses = [JobStatus.InProgress] })
            .Where(static run => run.OwnerId is not null)
            .GroupBy(static run => run.OwnerId!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);

        return Task.FromResult(counts);
    }
}
