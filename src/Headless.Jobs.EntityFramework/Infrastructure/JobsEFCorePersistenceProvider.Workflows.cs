// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset assignment.
namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    // Test seam: invoked on each CancelWorkflowAsync attempt after locking the workflow instance and before locking
    // unfinished members, so tests can deterministically interleave concurrent writers and deadlocks. Null in prod.
    internal Func<int, Task>? OnCancelWorkflowBeforeMemberLock { get; set; }

    public async Task<TimeJobDueTimeSeedResult> AddWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        TTimeJob completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        JobContract.ValidateWorkflowDeadlinePair(deadlineDuration, instance.DeadlineAt);

        JobIntentFingerprint.RejectOrdinaryMutation(root);
        _ValidateWorkflowGraphMetadata(root, completionJob);
        var waits = _CollectAndValidateWorkflowWaits(root);

        return await _InsertAsync(
                [instance, root, completionJob, .. staticCompensations ?? []],
                async (dbContext, ct) =>
                {
                    var storeUtcNow = seeder is null
                        ? (DateTime?)null
                        : await _ResolveDueTimesAsync(dbContext, [root, completionJob], seeder, ct)
                            .ConfigureAwait(false);

                    var now = storeUtcNow is { } seeded
                        ? new DateTimeOffset(DateTime.SpecifyKind(seeded, DateTimeKind.Utc))
                        : await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);

                    var persistedDeadlineAt = JobContract.ResolveWorkflowDeadlineAt(
                        deadlineDuration,
                        instance.DeadlineAt,
                        now
                    );
                    instance.DeadlineAt = persistedDeadlineAt;

                    _StampWorkflowEnqueueDefaults(instance, root, now);

                    var replacedExpired = await _ReserveWorkflowSignalKeysAsync(dbContext, instance.Id, waits, ct)
                        .ConfigureAwait(false);

                    await dbContext.Set<JobWorkflowInstanceEntity>().AddAsync(instance, ct).ConfigureAwait(false);
                    await dbContext.Set<TTimeJob>().AddRangeAsync([root, completionJob], ct).ConfigureAwait(false);

                    if (staticCompensations is { Count: > 0 } && _IsCompensationDescriptorsMapped(dbContext))
                    {
                        foreach (var descriptor in staticCompensations)
                        {
                            descriptor.CreatedAt = now;
                        }

                        await dbContext
                            .Set<JobCompensationDescriptorEntity>()
                            .AddRangeAsync(staticCompensations, ct)
                            .ConfigureAwait(false);
                    }

                    if (_IsWorkflowEventsMapped(dbContext))
                    {
                        await dbContext
                            .Set<JobWorkflowEventEntity>()
                            .AddAsync(
                                new JobWorkflowEventEntity
                                {
                                    WorkflowId = instance.Id,
                                    Revision = 1,
                                    Kind = JobWorkflowEventKind.Enqueued,
                                    Status = JobWorkflowStatus.Running,
                                    OccurredAt = now,
                                },
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    await _GuardTimeJobParentReferencesAsync(
                            dbContext,
                            dbContext.ChangeTracker.Entries<TTimeJob>().Select(entry => entry.Entity.Id),
                            ct
                        )
                        .ConfigureAwait(false);
                    var affected = await dbContext
                        .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                        .ConfigureAwait(false);

                    return new TimeJobDueTimeSeedResult
                    {
                        StoreUtcNow = storeUtcNow,
                        AffectedRows = affected,
                        ReplacedExpiredSignalReplies = replacedExpired.Count > 0 ? replacedExpired : null,
                        WorkflowDeadlineAt = persistedDeadlineAt,
                    };
                },
                needsTransaction: true,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    async Task<TimeJobDueTimeSeedResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        TTimeJob completionJob,
        IReadOnlyList<JobCompensationDescriptorEntity> staticCompensations,
        TimeSpan? deadlineDuration,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        JobContract.ValidateWorkflowDeadlinePair(deadlineDuration, instance.DeadlineAt);

        JobIntentFingerprint.RejectOrdinaryMutation(root);
        _ValidateWorkflowGraphMetadata(root, completionJob);
        var waits = _CollectAndValidateWorkflowWaits(root);

        await using var dbContext = _CreateCoordinatedContext(relationalResource);

        async Task<TimeJobDueTimeSeedResult> writeAsync()
        {
            var storeUtcNow = seeder is null
                ? (DateTime?)null
                : await _ResolveDueTimesAsync(dbContext, [root, completionJob], seeder, cancellationToken)
                    .ConfigureAwait(false);

            var now = storeUtcNow is { } seeded
                ? new DateTimeOffset(DateTime.SpecifyKind(seeded, DateTimeKind.Utc))
                : await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

            var persistedDeadlineAt = JobContract.ResolveWorkflowDeadlineAt(deadlineDuration, instance.DeadlineAt, now);
            instance.DeadlineAt = persistedDeadlineAt;

            _StampWorkflowEnqueueDefaults(instance, root, now);

            var replacedExpired = await _ReserveWorkflowSignalKeysAsync(
                    dbContext,
                    instance.Id,
                    waits,
                    cancellationToken
                )
                .ConfigureAwait(false);

            await dbContext
                .Set<JobWorkflowInstanceEntity>()
                .AddAsync(instance, cancellationToken)
                .ConfigureAwait(false);
            await dbContext
                .Set<TTimeJob>()
                .AddRangeAsync([root, completionJob], cancellationToken)
                .ConfigureAwait(false);

            if (staticCompensations is { Count: > 0 } && _IsCompensationDescriptorsMapped(dbContext))
            {
                foreach (var descriptor in staticCompensations)
                {
                    descriptor.CreatedAt = now;
                }

                await dbContext
                    .Set<JobCompensationDescriptorEntity>()
                    .AddRangeAsync(staticCompensations, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (_IsWorkflowEventsMapped(dbContext))
            {
                await dbContext
                    .Set<JobWorkflowEventEntity>()
                    .AddAsync(
                        new JobWorkflowEventEntity
                        {
                            WorkflowId = instance.Id,
                            Revision = 1,
                            Kind = JobWorkflowEventKind.Enqueued,
                            Status = JobWorkflowStatus.Running,
                            OccurredAt = now,
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            await _GuardTimeJobParentReferencesAsync(
                    dbContext,
                    dbContext.ChangeTracker.Entries<TTimeJob>().Select(entry => entry.Entity.Id),
                    cancellationToken
                )
                .ConfigureAwait(false);
            var affected = await dbContext
                .SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken)
                .ConfigureAwait(false);

            return new TimeJobDueTimeSeedResult
            {
                StoreUtcNow = storeUtcNow,
                AffectedRows = affected,
                ReplacedExpiredSignalReplies = replacedExpired.Count > 0 ? replacedExpired : null,
                WorkflowDeadlineAt = persistedDeadlineAt,
            };
        }

        return waits.Count > 0
            ? await _WithSavepointAsync(dbContext, "workflow enqueue", writeAsync, cancellationToken)
                .ConfigureAwait(false)
            : await writeAsync().ConfigureAwait(false);
    }

    private static void _StampWorkflowEnqueueDefaults(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        DateTimeOffset now
    )
    {
        instance.Revision = 1;
        instance.EndReason = null;
        instance.CurrentCompensationRound = 0;

        if (!JobContract.IsReservedWorkflowFunction(root.Function))
        {
            root.EligibleAt = _ComputeEligibleAt(root.ExecutionTime, now);
        }
    }

    private static DateTimeOffset _ComputeEligibleAt(DateTime? executionTime, DateTimeOffset now)
    {
        if (executionTime is { } due)
        {
            var dueOffset = new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc));
            return dueOffset > now ? dueOffset : now;
        }

        return now;
    }

    private static void _ValidateWorkflowGraphMetadata(TTimeJob root, TTimeJob completionJob)
    {
        var pending = new Stack<TTimeJob>();
        pending.Push(root);
        pending.Push(completionJob);

        while (pending.Count > 0)
        {
            var node = pending.Pop();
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

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    async Task ICoordinatedJobWriter<TTimeJob, TCronJob>.RestampWorkflowInstanceChangeAsync(
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        await dbContext
            .RunStatementAsync(
                ct =>
                    dbContext
                        .Set<JobWorkflowInstanceEntity>()
                        .Where(x => x.Id == workflowId)
                        .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return null;
                }

                // A status write rewrites the (Status, ExecutionTime) index entry after it locks the job row. A count that
                // reads that index takes the two locks in the opposite order and deadlocks with the write, so the counts
                // find the members through the WorkflowId index, which no status write touches.
                var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
                var members = JobsSqlDialects.Seeking<TTimeJob>(dbContext, mapping.Table, mapping.WorkflowIdIndex);

                // Re-verify the workflow revision after the multi-query projection so a concurrent repair or state
                // transition never yields a mixed-revision summary (e.g., old CompensationFailed with zero failed undos).
                const int maxSnapshotAttempts = 5;
                JobWorkflowRun? lastRun = null;

                for (var snapshotAttempt = 0; snapshotAttempt < maxSnapshotAttempts; snapshotAttempt++)
                {
                    var instance = await dbContext
                        .Set<JobWorkflowInstanceEntity>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == workflowId, ct)
                        .ConfigureAwait(false);

                    if (instance is null)
                    {
                        return null;
                    }

                    var forwardCounts = await members
                        .Where(x =>
                            x.WorkflowId != null
                            && x.WorkflowId == workflowId
                            && x.Function != JobContract.WorkflowCompletionFunction
                            && x.CompensationForStepId == null
                        )
                        .GroupBy(x => x.Status)
                        .Select(group => new { Status = group.Key, Count = group.Count() })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    var stepCounts = new Dictionary<JobStatus, int>(forwardCounts.Length);
                    foreach (var entry in forwardCounts)
                    {
                        stepCounts[entry.Status] = entry.Count;
                    }

                    var undoCounts = await members
                        .Where(x =>
                            x.WorkflowId != null && x.WorkflowId == workflowId && x.CompensationForStepId != null
                        )
                        .GroupBy(x => x.Status)
                        .Select(group => new { Status = group.Key, Count = group.Count() })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    var compensationStepCounts = new Dictionary<JobStatus, int>(undoCounts.Length);
                    foreach (var entry in undoCounts)
                    {
                        compensationStepCounts[entry.Status] = entry.Count;
                    }

                    Guid[] failedCompensationJobIds = [];
                    var totalFailedCompensations = 0;
                    JobWorkflowWaivedCompensation[] waivedCompensations = [];
                    var hasArmedOrNonPendingDescriptor = false;

                    if (_IsCompensationDescriptorsMapped(dbContext))
                    {
                        var descriptors = await dbContext
                            .Set<JobCompensationDescriptorEntity>()
                            .AsNoTracking()
                            .Where(d => d.WorkflowId == workflowId)
                            .Select(d => new
                            {
                                d.StepId,
                                d.Ordinal,
                                d.Function,
                                d.IsArmed,
                                d.State,
                                d.UndoJobId,
                                d.WaivedBy,
                                d.WaivedReason,
                                d.WaivedAt,
                            })
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                        hasArmedOrNonPendingDescriptor = Array.Exists(descriptors, static d =>
                            d.IsArmed || d.State != JobCompensationDescriptorState.Pending
                        );

                        var scheduledUndoIds = descriptors
                            .Where(static d =>
                                d.State == JobCompensationDescriptorState.Scheduled && d.UndoJobId is not null
                            )
                            .Select(static d => d.UndoJobId!.Value)
                            .ToArray();

                        if (scheduledUndoIds.Length > 0)
                        {
                            var failedUndos = await dbContext
                                .Set<TTimeJob>()
                                .AsNoTracking()
                                .Where(x =>
                                    ((IEnumerable<Guid>)scheduledUndoIds).Contains(x.Id)
                                    && (
                                        x.Status == JobStatus.Failed
                                        || x.Status == JobStatus.Cancelled
                                        || x.Status == JobStatus.Skipped
                                    )
                                )
                                .Select(x => new
                                {
                                    x.Id,
                                    x.CompensationRound,
                                    x.CompensationOrdinal,
                                })
                                .ToArrayAsync(ct)
                                .ConfigureAwait(false);

                            Array.Sort(failedUndos, static (a, b) =>
                            {
                                var roundCmp = (a.CompensationRound ?? 0).CompareTo(b.CompensationRound ?? 0);
                                if (roundCmp != 0)
                                {
                                    return roundCmp;
                                }

                                var ordCmp = (a.CompensationOrdinal ?? 0).CompareTo(b.CompensationOrdinal ?? 0);
                                return ordCmp != 0 ? ordCmp : a.Id.CompareTo(b.Id);
                            });

                            totalFailedCompensations = failedUndos.Length;
                            var take = Math.Min(
                                failedUndos.Length,
                                JobValueLimits.DefaultMaxFailedCompensationsInSummary
                            );
                            failedCompensationJobIds = new Guid[take];
                            for (var i = 0; i < take; i++)
                            {
                                failedCompensationJobIds[i] = failedUndos[i].Id;
                            }
                        }

                        waivedCompensations =
                        [
                            .. descriptors
                                .Where(static d =>
                                    d.State == JobCompensationDescriptorState.Skipped
                                    && d.UndoJobId is not null
                                    && d.WaivedAt is not null
                                )
                                .OrderBy(static d => d.WaivedAt!.Value)
                                .ThenBy(static d => d.UndoJobId!.Value)
                                .Select(static d => new JobWorkflowWaivedCompensation
                                {
                                    CompensationJobId = d.UndoJobId!.Value,
                                    StepId = d.StepId,
                                    Ordinal = d.Ordinal,
                                    Function = d.Function,
                                    Actor = d.WaivedBy ?? string.Empty,
                                    Reason = d.WaivedReason ?? string.Empty,
                                    WaivedAt = d.WaivedAt!.Value,
                                }),
                        ];
                    }

                    var hasUnfinishedForwardMember =
                        stepCounts.GetValueOrDefault(JobStatus.Idle)
                            + stepCounts.GetValueOrDefault(JobStatus.Queued)
                            + stepCounts.GetValueOrDefault(JobStatus.InProgress)
                        > 0;

                    var needsDeadlineNow =
                        instance.DeadlineAt is not null
                        && (
                            instance.Status == JobWorkflowStatus.Running
                            || (
                                instance.Status == JobWorkflowStatus.Failed
                                && instance.EndReason == JobWorkflowEndReason.Failure
                                && compensationStepCounts.Count == 0
                                && !hasArmedOrNonPendingDescriptor
                            )
                        );
                    var nowForActions = needsDeadlineNow
                        ? await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false)
                        : (DateTimeOffset?)null;
                    var pastDeadline =
                        instance.DeadlineAt is { } instanceDeadline
                        && nowForActions is { } actionNow
                        && actionNow >= instanceDeadline;

                    var canRetry =
                        instance.Status == JobWorkflowStatus.Failed
                        && instance.EndReason == JobWorkflowEndReason.Failure
                        && !pastDeadline
                        && !hasUnfinishedForwardMember
                        && compensationStepCounts.Count == 0
                        && !hasArmedOrNonPendingDescriptor
                        && await _CanOfferWorkflowRetryReadOnlyAsync(dbContext, workflowId, ct).ConfigureAwait(false);

                    var availableActions = _ComputeAvailableActions(
                        instance.Status,
                        instance.EndReason,
                        pastDeadline,
                        hasUnfinishedForwardMember,
                        totalFailedCompensations,
                        canRetry
                    );

                    lastRun = new JobWorkflowRun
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
                        FailedCompensationJobIds = failedCompensationJobIds,
                        TotalFailedCompensationCount = totalFailedCompensations,
                        HasMoreFailedCompensations = totalFailedCompensations > failedCompensationJobIds.Length,
                        WaivedCompensations = waivedCompensations,
                        AvailableActions = availableActions,
                    };

                    var verifiedRevision = await dbContext
                        .Set<JobWorkflowInstanceEntity>()
                        .AsNoTracking()
                        .Where(x => x.Id == workflowId)
                        .Select(x => (long?)x.Revision)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (verifiedRevision is null)
                    {
                        return null;
                    }

                    if (verifiedRevision.Value == instance.Revision)
                    {
                        return lastRun;
                    }
                }

                return lastRun;
            },
            cancellationToken
        );
    }

    private static JobWorkflowActions _ComputeAvailableActions(
        JobWorkflowStatus status,
        JobWorkflowEndReason? endReason,
        bool pastDeadline,
        bool hasUnfinishedForwardMember,
        int totalFailedCompensations,
        bool canRetry
    ) =>
        status switch
        {
            JobWorkflowStatus.Running when endReason is null && !pastDeadline && hasUnfinishedForwardMember =>
                JobWorkflowActions.Cancel,
            JobWorkflowStatus.CompensationFailed => totalFailedCompensations > 0
                ? JobWorkflowActions.ResumeCompensation
                    | JobWorkflowActions.SkipCompensation
                    | JobWorkflowActions.Resolve
                : JobWorkflowActions.Resolve,
            JobWorkflowStatus.Failed when canRetry => JobWorkflowActions.Retry,
            _ => JobWorkflowActions.None,
        };

    public Task<JobWorkflowStatus?> GetWorkflowStatusAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return Task.FromResult<JobWorkflowStatus?>(null);
                }

                return dbContext
                    .Set<JobWorkflowInstanceEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == workflowId)
                    .Select(x => (JobWorkflowStatus?)x.Status)
                    .FirstOrDefaultAsync(ct);
            },
            cancellationToken
        );
    }

    public async Task<WorkflowCancellationResult> CancelWorkflowAsync(
        Guid workflowId,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, retry, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext))
                    {
                        return WorkflowCancellationResult.Refused;
                    }

                    var result = await _DrainWorkflowForTerminationInTxAsync(
                            dbContext,
                            workflowId,
                            JobWorkflowEndReason.Cancellation,
                            callerTenantId,
                            rejectCrossTenant,
                            retry,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (!result.Accepted)
                    {
                        return result;
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return result;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(completionRow);

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext))
                    {
                        return WorkflowCompletionResult.Lost;
                    }

                    var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, ct).ConfigureAwait(false);
                    if (instance is null)
                    {
                        return WorkflowCompletionResult.Lost;
                    }

                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);

                    var members = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x =>
                            x.WorkflowId != null
                            && x.WorkflowId == workflowId
                            && x.Function != JobContract.WorkflowCompletionFunction
                        )
                        .Select(x => new
                        {
                            x.Id,
                            x.ParentId,
                            x.RunCondition,
                            x.DecisionPath,
                            x.SelectedDecisionPath,
                            x.JoinId,
                            x.JoinPolicy,
                            x.Status,
                            x.SkippedReason,
                            x.ExecutedAt,
                            x.Function,
                            x.StepName,
                            x.FailureFingerprint,
                            x.CompensationForStepId,
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
                    var addressed = JobsLeaseRows.On(table, completionRow);
                    var connection = JobsLeaseRows.Connection(dbContext);
                    var transaction = JobsLeaseRows.Transaction(dbContext);

                    if (Array.Exists(members, static m => !ChainRunConditionRules.IsTerminal(m.Status)))
                    {
                        var hasUnfinishedForward = Array.Exists(members, static m =>
                            m.CompensationForStepId is null && !ChainRunConditionRules.IsTerminal(m.Status)
                        );

                        if (
                            hasUnfinishedForward
                            && instance.Status == JobWorkflowStatus.Running
                            && instance.EndReason is null
                            && instance.DeadlineAt is { } deadlineAt
                            && now >= deadlineAt
                        )
                        {
                            var lockedMembers = await _LockUnfinishedWorkflowMembersAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);

                            if (lockedMembers.Count > 0)
                            {
                                // When every locked unfinished member is Idle, re-read forward state under the Level 2
                                // locks to see if they are all unreachable dead branches (untaken Catch/Decision/Wait
                                // branches whose parents already finished). Prune them as Skipped so an already-succeeded
                                // workflow is not failed as Deadline because of unpruned dead branches.
                                var prunedDeadBranches = false;
                                if (lockedMembers.TrueForAll(static m => m.Status == JobStatus.Idle))
                                {
                                    var lockedForward = await dbContext
                                        .Set<TTimeJob>()
                                        .AsNoTracking()
                                        .Where(x =>
                                            x.WorkflowId != null
                                            && x.WorkflowId == workflowId
                                            && x.Function != JobContract.WorkflowCompletionFunction
                                            && x.CompensationForStepId == null
                                        )
                                        .Select(x => new
                                        {
                                            x.Id,
                                            x.ParentId,
                                            x.RunCondition,
                                            x.DecisionPath,
                                            x.SelectedDecisionPath,
                                            x.Status,
                                            x.Function,
                                        })
                                        .ToArrayAsync(ct)
                                        .ConfigureAwait(false);

                                    var unreachable = JobWorkflowOutcomeEvaluator.FindAllUnreachableIdleForwardMembers(
                                        lockedForward,
                                        static m => m.Id,
                                        static m => m.ParentId,
                                        static m => m.RunCondition,
                                        static m => m.DecisionPath,
                                        static m => m.SelectedDecisionPath,
                                        static m => m.Status
                                    );

                                    if (unreachable is not null)
                                    {
                                        var deadIds = new List<Guid>(unreachable.Count);
                                        foreach (var group in unreachable.GroupBy(static u => u.SkipReason))
                                        {
                                            var groupIds = group.Select(static u => u.Id).ToArray();
                                            deadIds.AddRange(groupIds);
                                            foreach (
                                                var chunk in groupIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement)
                                            )
                                            {
                                                await dbContext
                                                    .Set<TTimeJob>()
                                                    .Where(x =>
                                                        ((IEnumerable<Guid>)chunk).Contains(x.Id)
                                                        && x.Status == JobStatus.Idle
                                                    )
                                                    .ExecuteUpdateAsync(
                                                        setters =>
                                                            setters
                                                                .SetChangedAt()
                                                                .SetProperty(x => x.Status, JobStatus.Skipped)
                                                                .SetProperty(x => x.SkippedReason, group.Key)
                                                                .SetProperty(
                                                                    x => x.AttemptStartedAt,
                                                                    (DateTimeOffset?)null
                                                                )
                                                                .SetProperty(x => x.ExecutedAt, now)
                                                                .EndLease(RowLeaseState.Revoked)
                                                                .SetProperty(x => x.UpdatedAt, now),
                                                        ct
                                                    )
                                                    .ConfigureAwait(false);
                                            }
                                        }

                                        if (deadIds.Count > 0 && _IsSignalKeysMapped(dbContext))
                                        {
                                            var lockedKeys = await _LockSignalKeysByOwnersAsync(
                                                    dbContext,
                                                    deadIds,
                                                    includePendingPayload: false,
                                                    ct
                                                )
                                                .ConfigureAwait(false);
                                            var openKeys = lockedKeys
                                                .Where(static k =>
                                                    k.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed
                                                )
                                                .ToList();
                                            if (openKeys.Count > 0)
                                            {
                                                await _CloseSignalKeysInTxAsync(dbContext, openKeys, now, ct)
                                                    .ConfigureAwait(false);
                                            }
                                        }

                                        prunedDeadBranches = true;
                                    }
                                }

                                if (!prunedDeadBranches)
                                {
                                    var drained = await _DrainWorkflowForTerminationInTxAsync(
                                            dbContext,
                                            workflowId,
                                            JobWorkflowEndReason.Deadline,
                                            callerTenantId: null,
                                            rejectCrossTenant: false,
                                            retryAttempt: 0,
                                            ct,
                                            preLockedInstance: instance,
                                            fencedCompletionRow: completionRow,
                                            preLockedMembers: lockedMembers
                                        )
                                        .ConfigureAwait(false);

                                    if (!drained.Accepted)
                                    {
                                        return WorkflowCompletionResult.Lost;
                                    }

                                    markCommitStarted();
                                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                                    return new WorkflowCompletionResult
                                    {
                                        InstanceTransitioned =
                                            drained.InstanceTransitioned && drained.FinalStatus is not null,
                                        Settled =
                                            drained.InstanceTransitioned && drained.PublishedCompensationRound is null,
                                        ReleasedWaiting = !drained.InstanceTransitioned,
                                        FinalStatus = drained.FinalStatus,
                                        RootFunction = drained.RootFunction,
                                        PublishedCompensationRound = drained.PublishedCompensationRound,
                                        WakeScheduler = drained.WakeScheduler,
                                        WorkflowChanged = true,
                                        CancelledMemberIds = drained.CancelledIds,
                                    };
                                }
                            }

                            // All forward members finished (or unreachable dead branches were pruned) under the Level 2
                            // locks; re-read their committed terminal stamps before deciding the cause below.
                            members = await dbContext
                                .Set<TTimeJob>()
                                .AsNoTracking()
                                .Where(x =>
                                    x.WorkflowId != null
                                    && x.WorkflowId == workflowId
                                    && x.Function != JobContract.WorkflowCompletionFunction
                                )
                                .Select(x => new
                                {
                                    x.Id,
                                    x.ParentId,
                                    x.RunCondition,
                                    x.DecisionPath,
                                    x.SelectedDecisionPath,
                                    x.JoinId,
                                    x.JoinPolicy,
                                    x.Status,
                                    x.SkippedReason,
                                    x.ExecutedAt,
                                    x.Function,
                                    x.StepName,
                                    x.FailureFingerprint,
                                    x.CompensationForStepId,
                                })
                                .ToArrayAsync(ct)
                                .ConfigureAwait(false);
                        }

                        if (Array.Exists(members, static m => !ChainRunConditionRules.IsTerminal(m.Status)))
                        {
                            var releaseSet = JobsRowSet
                                .For<TTimeJob>(dbContext)
                                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                            var released = await FencedRows
                                .ReleaseAsync(table, connection, transaction, addressed, releaseSet.ToWrite(), ct)
                                .ConfigureAwait(false);

                            if (released != LeaseSettlementStatus.Released)
                            {
                                return WorkflowCompletionResult.Lost;
                            }

                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                            return WorkflowCompletionResult.Waiting;
                        }
                    }

                    var forwardMembers = new List<WorkflowMemberProjection>(members.Length);
                    var membersById = new Dictionary<
                        Guid,
                        (JobStatus Status, string Function, string? StepName, string? Fingerprint)
                    >(members.Length);

                    foreach (var m in members)
                    {
                        membersById[m.Id] = (m.Status, m.Function, m.StepName, m.FailureFingerprint);
                        if (m.CompensationForStepId is null)
                        {
                            forwardMembers.Add(
                                new WorkflowMemberProjection
                                {
                                    Id = m.Id,
                                    ParentId = m.ParentId,
                                    RunCondition = m.RunCondition,
                                    JoinId = m.JoinId,
                                    JoinPolicy = m.JoinPolicy,
                                    Status = m.Status,
                                    SkippedReason = m.SkippedReason,
                                    ExecutedAt = m.ExecutedAt,
                                }
                            );
                        }
                    }

                    if (instance.Status == JobWorkflowStatus.Running)
                    {
                        var (outcome, resolvedEndReason) = JobWorkflowOutcomeEvaluator.EvaluateOutcome(
                            instance.EndReason,
                            instance.DeadlineAt,
                            forwardMembers
                        );
                        // Skip descriptor queries completely when the forward workflow succeeded cleanly; otherwise
                        // plan from lightweight projections without Request blobs and fetch full rows only for ready IDs.
                        var descriptors =
                            outcome == JobWorkflowStatus.Succeeded
                                ? []
                                : await _LoadDescriptorPlanningShellsAsync(dbContext, workflowId, ct)
                                    .ConfigureAwait(false);
                        var hasArmedPending =
                            outcome != JobWorkflowStatus.Succeeded
                            && descriptors.Exists(static d =>
                                d.IsArmed && d.State == JobCompensationDescriptorState.Pending
                            );

                        if (hasArmedPending)
                        {
                            var endReason = resolvedEndReason
                                ?? (
                                    outcome == JobWorkflowStatus.Cancelled
                                        ? JobWorkflowEndReason.Cancellation
                                        : JobWorkflowEndReason.Failure
                                );
                            var plan = JobWorkflowCompensationPlanner.PlanNextRound(forwardMembers, descriptors);

                            if (plan.HasInvariantViolation)
                            {
                                var settled = await _SettleCompletionRowInTxAsync(
                                        dbContext,
                                        table,
                                        connection,
                                        transaction,
                                        addressed,
                                        completionRow.Key,
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                if (!settled)
                                {
                                    return WorkflowCompletionResult.Lost;
                                }

                                await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, ct)
                                    .ConfigureAwait(false);

                                var nextRev = instance.Revision + 1;
                                await _UpdateWorkflowInstanceStateInTxAsync(
                                        dbContext,
                                        workflowId,
                                        expectedStatus: JobWorkflowStatus.Running,
                                        newStatus: JobWorkflowStatus.CompensationFailed,
                                        endReason: endReason,
                                        currentRound: instance.CurrentCompensationRound,
                                        nextRevision: nextRev,
                                        finalize: false,
                                        ct
                                    )
                                    .ConfigureAwait(false);

                                await _AppendWorkflowEventInTxAsync(
                                        dbContext,
                                        workflowId,
                                        nextRev,
                                        JobWorkflowEventKind.CompensationFailed,
                                        JobWorkflowStatus.CompensationFailed,
                                        endReason,
                                        now,
                                        diagnostics: plan.InvariantDiagnostic,
                                        cancellationToken: ct
                                    )
                                    .ConfigureAwait(false);

                                await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                                markCommitStarted();
                                await attempt.CommitAsync(ct).ConfigureAwait(false);
                                return new WorkflowCompletionResult { Settled = true };
                            }

                            var releaseSet = JobsRowSet
                                .For<TTimeJob>(dbContext)
                                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                                .Value(nameof(TimeJobEntity.RetryCount), 0)
                                .Value(nameof(TimeJobEntity.ExecutionTime), now.UtcDateTime)
                                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                            var released = await FencedRows
                                .ReleaseAsync(table, connection, transaction, addressed, releaseSet.ToWrite(), ct)
                                .ConfigureAwait(false);
                            if (released != LeaseSettlementStatus.Released)
                            {
                                return WorkflowCompletionResult.Lost;
                            }

                            await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);

                            var round1Rev = instance.Revision + 1;
                            await _UpdateWorkflowInstanceStateInTxAsync(
                                    dbContext,
                                    workflowId,
                                    expectedStatus: JobWorkflowStatus.Running,
                                    newStatus: JobWorkflowStatus.Compensating,
                                    endReason: endReason,
                                    currentRound: 1,
                                    nextRevision: round1Rev,
                                    finalize: false,
                                    ct
                                )
                                .ConfigureAwait(false);

                            var readyRound1 = await _LoadFullDescriptorsByIdsAsync(dbContext, plan.ReadyDescriptors, ct)
                                .ConfigureAwait(false);

                            await _PublishCompensationRoundJobsInTxAsync(
                                    dbContext,
                                    instance,
                                    readyRound1,
                                    membersById,
                                    round: 1,
                                    now,
                                    ct
                                )
                                .ConfigureAwait(false);

                            await _AppendWorkflowEventInTxAsync(
                                    dbContext,
                                    workflowId,
                                    round1Rev,
                                    JobWorkflowEventKind.CompensationStarted,
                                    JobWorkflowStatus.Compensating,
                                    endReason,
                                    now,
                                    compensationRound: 1,
                                    cancellationToken: ct
                                )
                                .ConfigureAwait(false);

                            await dbContext.SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct).ConfigureAwait(false);
                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);

                            return new WorkflowCompletionResult
                            {
                                Settled = false,
                                PublishedCompensationRound = 1,
                                WakeScheduler = true,
                            };
                        }

                        var settledFinal = await _SettleCompletionRowInTxAsync(
                                dbContext,
                                table,
                                connection,
                                transaction,
                                addressed,
                                completionRow.Key,
                                ct
                            )
                            .ConfigureAwait(false);
                        if (!settledFinal)
                        {
                            return WorkflowCompletionResult.Lost;
                        }

                        var finalEndReason = resolvedEndReason;

                        var finalRev = instance.Revision + 1;
                        var transitioned = await _UpdateWorkflowInstanceStateInTxAsync(
                                dbContext,
                                workflowId,
                                expectedStatus: JobWorkflowStatus.Running,
                                newStatus: outcome,
                                endReason: finalEndReason,
                                currentRound: instance.CurrentCompensationRound,
                                nextRevision: finalRev,
                                finalize: true,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (transitioned)
                        {
                            if (outcome != JobWorkflowStatus.Failed || finalEndReason == JobWorkflowEndReason.Deadline)
                            {
                                await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, ct)
                                    .ConfigureAwait(false);
                            }

                            await _AppendWorkflowEventInTxAsync(
                                    dbContext,
                                    workflowId,
                                    finalRev,
                                    JobWorkflowEventKind.Completed,
                                    outcome,
                                    finalEndReason,
                                    now,
                                    cancellationToken: ct
                                )
                                .ConfigureAwait(false);

                            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                        }

                        markCommitStarted();
                        await attempt.CommitAsync(ct).ConfigureAwait(false);

                        return new WorkflowCompletionResult
                        {
                            InstanceTransitioned = transitioned,
                            Settled = true,
                            FinalStatus = transitioned ? outcome : null,
                            RootFunction = transitioned ? instance.RootFunction : null,
                        };
                    }

                    if (instance.Status == JobWorkflowStatus.Compensating)
                    {
                        var descriptors = await _LoadDescriptorPlanningShellsAsync(dbContext, workflowId, ct)
                            .ConfigureAwait(false);
                        Guid? firstFailedUndoId = null;
                        string? firstFailedDiagnostic = null;
                        List<Guid>? completedDescriptorIds = null;

                        for (var i = 0; i < descriptors.Count; i++)
                        {
                            var d = descriptors[i];
                            if (d.State != JobCompensationDescriptorState.Scheduled || d.UndoJobId is not { } undoId)
                            {
                                continue;
                            }

                            if (!membersById.TryGetValue(undoId, out var undoInfo))
                            {
                                firstFailedUndoId ??= undoId;
                                firstFailedDiagnostic ??= $"Undo job '{undoId:D}' is missing.";
                                continue;
                            }

                            if (undoInfo.Status is JobStatus.Succeeded or JobStatus.DueDone)
                            {
                                d.State = JobCompensationDescriptorState.Completed;
                                (completedDescriptorIds ??= []).Add(d.Id);
                            }
                            else
                            {
                                firstFailedUndoId ??= undoId;
                                firstFailedDiagnostic ??=
                                    $"{undoInfo.Function} ({undoId:D}): {undoInfo.Fingerprint ?? undoInfo.Status.ToString()}";
                            }
                        }

                        if (firstFailedUndoId is not null)
                        {
                            var settledFail = await _SettleCompletionRowInTxAsync(
                                    dbContext,
                                    table,
                                    connection,
                                    transaction,
                                    addressed,
                                    completionRow.Key,
                                    ct
                                )
                                .ConfigureAwait(false);
                            if (!settledFail)
                            {
                                return WorkflowCompletionResult.Lost;
                            }

                            if (completedDescriptorIds is { Count: > 0 })
                            {
                                await dbContext
                                    .Set<JobCompensationDescriptorEntity>()
                                    .Where(d => ((IEnumerable<Guid>)completedDescriptorIds).Contains(d.Id))
                                    .ExecuteUpdateAsync(
                                        s => s.SetProperty(d => d.State, JobCompensationDescriptorState.Completed),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            var failRev = instance.Revision + 1;
                            await _UpdateWorkflowInstanceStateInTxAsync(
                                    dbContext,
                                    workflowId,
                                    expectedStatus: JobWorkflowStatus.Compensating,
                                    newStatus: JobWorkflowStatus.CompensationFailed,
                                    endReason: instance.EndReason,
                                    currentRound: instance.CurrentCompensationRound,
                                    nextRevision: failRev,
                                    finalize: false,
                                    ct
                                )
                                .ConfigureAwait(false);

                            await _AppendWorkflowEventInTxAsync(
                                    dbContext,
                                    workflowId,
                                    failRev,
                                    JobWorkflowEventKind.CompensationFailed,
                                    JobWorkflowStatus.CompensationFailed,
                                    instance.EndReason,
                                    now,
                                    compensationRound: instance.CurrentCompensationRound,
                                    targetJobId: firstFailedUndoId,
                                    diagnostics: firstFailedDiagnostic,
                                    cancellationToken: ct
                                )
                                .ConfigureAwait(false);

                            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                            return new WorkflowCompletionResult { Settled = true };
                        }

                        var nextPlan = JobWorkflowCompensationPlanner.PlanNextRound(forwardMembers, descriptors);

                        if (nextPlan.IsComplete)
                        {
                            var settledDone = await _SettleCompletionRowInTxAsync(
                                    dbContext,
                                    table,
                                    connection,
                                    transaction,
                                    addressed,
                                    completionRow.Key,
                                    ct
                                )
                                .ConfigureAwait(false);
                            if (!settledDone)
                            {
                                return WorkflowCompletionResult.Lost;
                            }

                            if (completedDescriptorIds is { Count: > 0 })
                            {
                                await dbContext
                                    .Set<JobCompensationDescriptorEntity>()
                                    .Where(d => ((IEnumerable<Guid>)completedDescriptorIds).Contains(d.Id))
                                    .ExecuteUpdateAsync(
                                        s => s.SetProperty(d => d.State, JobCompensationDescriptorState.Completed),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            var doneRev = instance.Revision + 1;
                            var transitioned = await _UpdateWorkflowInstanceStateInTxAsync(
                                    dbContext,
                                    workflowId,
                                    expectedStatus: JobWorkflowStatus.Compensating,
                                    newStatus: JobWorkflowStatus.Compensated,
                                    endReason: instance.EndReason,
                                    currentRound: instance.CurrentCompensationRound,
                                    nextRevision: doneRev,
                                    finalize: true,
                                    ct
                                )
                                .ConfigureAwait(false);

                            if (transitioned)
                            {
                                await _AppendWorkflowEventInTxAsync(
                                        dbContext,
                                        workflowId,
                                        doneRev,
                                        JobWorkflowEventKind.Completed,
                                        JobWorkflowStatus.Compensated,
                                        instance.EndReason,
                                        now,
                                        compensationRound: instance.CurrentCompensationRound,
                                        cancellationToken: ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);

                            return new WorkflowCompletionResult
                            {
                                InstanceTransitioned = transitioned,
                                Settled = true,
                                FinalStatus = transitioned ? JobWorkflowStatus.Compensated : null,
                                RootFunction = transitioned ? instance.RootFunction : null,
                            };
                        }

                        if (nextPlan.HasInvariantViolation)
                        {
                            var settledIncident = await _SettleCompletionRowInTxAsync(
                                    dbContext,
                                    table,
                                    connection,
                                    transaction,
                                    addressed,
                                    completionRow.Key,
                                    ct
                                )
                                .ConfigureAwait(false);
                            if (!settledIncident)
                            {
                                return WorkflowCompletionResult.Lost;
                            }

                            if (completedDescriptorIds is { Count: > 0 })
                            {
                                await dbContext
                                    .Set<JobCompensationDescriptorEntity>()
                                    .Where(d => ((IEnumerable<Guid>)completedDescriptorIds).Contains(d.Id))
                                    .ExecuteUpdateAsync(
                                        s => s.SetProperty(d => d.State, JobCompensationDescriptorState.Completed),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            var incRev = instance.Revision + 1;
                            await _UpdateWorkflowInstanceStateInTxAsync(
                                    dbContext,
                                    workflowId,
                                    expectedStatus: JobWorkflowStatus.Compensating,
                                    newStatus: JobWorkflowStatus.CompensationFailed,
                                    endReason: instance.EndReason,
                                    currentRound: instance.CurrentCompensationRound,
                                    nextRevision: incRev,
                                    finalize: false,
                                    ct
                                )
                                .ConfigureAwait(false);

                            await _AppendWorkflowEventInTxAsync(
                                    dbContext,
                                    workflowId,
                                    incRev,
                                    JobWorkflowEventKind.CompensationFailed,
                                    JobWorkflowStatus.CompensationFailed,
                                    instance.EndReason,
                                    now,
                                    compensationRound: instance.CurrentCompensationRound,
                                    diagnostics: nextPlan.InvariantDiagnostic,
                                    cancellationToken: ct
                                )
                                .ConfigureAwait(false);

                            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                            return new WorkflowCompletionResult { Settled = true };
                        }

                        var nextRound = instance.CurrentCompensationRound + 1;
                        var nextRev = instance.Revision + 1;

                        var releaseNextSet = JobsRowSet
                            .For<TTimeJob>(dbContext)
                            .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                            .Value(nameof(TimeJobEntity.RetryCount), 0)
                            .Value(nameof(TimeJobEntity.ExecutionTime), now.UtcDateTime)
                            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                        var releasedNext = await FencedRows
                            .ReleaseAsync(table, connection, transaction, addressed, releaseNextSet.ToWrite(), ct)
                            .ConfigureAwait(false);
                        if (releasedNext != LeaseSettlementStatus.Released)
                        {
                            return WorkflowCompletionResult.Lost;
                        }

                        if (completedDescriptorIds is { Count: > 0 })
                        {
                            await dbContext
                                .Set<JobCompensationDescriptorEntity>()
                                .Where(d => ((IEnumerable<Guid>)completedDescriptorIds).Contains(d.Id))
                                .ExecuteUpdateAsync(
                                    s => s.SetProperty(d => d.State, JobCompensationDescriptorState.Completed),
                                    ct
                                )
                                .ConfigureAwait(false);
                        }

                        await _UpdateWorkflowInstanceStateInTxAsync(
                                dbContext,
                                workflowId,
                                expectedStatus: JobWorkflowStatus.Compensating,
                                newStatus: JobWorkflowStatus.Compensating,
                                endReason: instance.EndReason,
                                currentRound: nextRound,
                                nextRevision: nextRev,
                                finalize: false,
                                ct
                            )
                            .ConfigureAwait(false);

                        var readyNextDescriptors = await _LoadFullDescriptorsByIdsAsync(
                                dbContext,
                                nextPlan.ReadyDescriptors,
                                ct
                            )
                            .ConfigureAwait(false);

                        await _PublishCompensationRoundJobsInTxAsync(
                                dbContext,
                                instance,
                                readyNextDescriptors,
                                membersById,
                                round: nextRound,
                                now,
                                ct
                            )
                            .ConfigureAwait(false);

                        await _AppendWorkflowEventInTxAsync(
                                dbContext,
                                workflowId,
                                nextRev,
                                JobWorkflowEventKind.CompensationRoundPublished,
                                JobWorkflowStatus.Compensating,
                                instance.EndReason,
                                now,
                                compensationRound: nextRound,
                                cancellationToken: ct
                            )
                            .ConfigureAwait(false);

                        await dbContext.SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct).ConfigureAwait(false);
                        markCommitStarted();
                        await attempt.CommitAsync(ct).ConfigureAwait(false);

                        return new WorkflowCompletionResult
                        {
                            Settled = false,
                            PublishedCompensationRound = nextRound,
                            WakeScheduler = true,
                        };
                    }

                    // Instance is already in CompensationFailed or a final status: settle the completion row idempotently.
                    var settledAlready = await _SettleCompletionRowInTxAsync(
                            dbContext,
                            table,
                            connection,
                            transaction,
                            addressed,
                            completionRow.Key,
                            ct
                        )
                        .ConfigureAwait(false);
                    if (!settledAlready)
                    {
                        return WorkflowCompletionResult.Lost;
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return new WorkflowCompletionResult { Settled = true };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<DateTime?> ReleaseWorkflowCompletionAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var jobs = dbContext.Set<TTimeJob>();

        var isSqlite = dbContext.Database.ProviderName is JobsSqlDialects.Sqlite;
        var sqliteNow = isSqlite
            ? await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false)
            : default;
        var sqliteNowUtc = sqliteNow.UtcDateTime;

        // Re-stamps a ready Idle completion row to the store's now regardless of whether its current due time is in
        // the past or the future, so a cancelled future workflow completes immediately instead of waiting until its
        // original start time.
        var readyQuery = jobs.Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status == JobStatus.Idle
            )
            .WhereWorkflowCompletionReady(jobs);

        var updated = isSqlite
            ? await dbContext
                .RunStatementAsync(
                    ct =>
                        readyQuery.ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetChangedAt()
                                    .SetProperty(x => x.ExecutionTime, _ => sqliteNowUtc)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.UpdatedAt, _ => sqliteNow),
                            ct
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false)
            : await dbContext
                .RunStatementAsync(
                    ct =>
                        readyQuery.ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetChangedAt()
                                    .SetProperty(x => x.ExecutionTime, _ => DateTime.UtcNow)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            ct
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);

        if (updated == 0)
        {
            return null;
        }

        return await dbContext
            .RunStatementAsync(
                ct =>
                    jobs.AsNoTracking()
                        .Where(x =>
                            x.WorkflowId != null
                            && x.WorkflowId == workflowId
                            && x.Function == JobContract.WorkflowCompletionFunction
                        )
                        .Select(x => x.ExecutionTime)
                        .FirstOrDefaultAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<bool> _SettleCompletionRowInTxAsync(
        TDbContext dbContext,
        FencedRowTable<Guid> table,
        DbConnection connection,
        DbTransaction? transaction,
        FencedRow<Guid> addressed,
        Guid completionJobId,
        CancellationToken cancellationToken
    )
    {
        string? holder = null;
        if (AttemptsMapped<TimeJobAttemptEntity>())
        {
            holder = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x => x.Id == completionJobId)
                .Select(x => x.Lease.Holder)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var settleSet = JobsRowSet
            .For<TTimeJob>(dbContext)
            .Value(nameof(TimeJobEntity.Status), JobStatus.Succeeded)
            .Value(nameof(TimeJobEntity.AttemptStartedAt), value: null)
            .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
        var settled = await FencedRows
            .SettleAsync(table, connection, transaction, addressed, settleSet.ToWrite(), cancellationToken)
            .ConfigureAwait(false);

        if (settled != LeaseSettlementStatus.Settled)
        {
            return false;
        }

        if (AttemptsMapped<TimeJobAttemptEntity>())
        {
            await JobsAttemptLedger
                .CloseAsync<TimeJobAttemptEntity>(
                    dbContext,
                    [(completionJobId, holder)],
                    StoreAttemptEnd(JobAttemptOutcome.Succeeded, reason: null),
                    insertWhenMissing: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return true;
    }

    private static bool _IsWorkflowInstanceMapped(DbContext dbContext)
    {
        return dbContext.Model.FindEntityType(typeof(JobWorkflowInstanceEntity)) is not null;
    }

    private static bool _IsCompensationDescriptorsMapped(DbContext dbContext)
    {
        return dbContext.Model.FindEntityType(typeof(JobCompensationDescriptorEntity)) is not null;
    }

    private static bool _IsWorkflowEventsMapped(DbContext dbContext)
    {
        return dbContext.Model.FindEntityType(typeof(JobWorkflowEventEntity)) is not null;
    }

    private static bool _IsDeadlock(ISqlDialect dialect, Exception exception) =>
        IsDeadlock(dialect, exception, includeSerializationConflict: true);

    private async Task<TResult> _ExecuteWorkflowTxWithRetryAsync<TResult>(
        Func<JobsStoreTransactionAttempt<TDbContext>, Action, int, CancellationToken, Task<TResult>> body,
        CancellationToken cancellationToken
    )
    {
        for (var retry = 0; ; retry++)
        {
            var commitStarted = false;
            ISqlDialect? dialect = null;

            try
            {
                return await JobsStoreTransaction
                    .ExecuteAsync<TDbContext, TResult>(
                        DbContextFactory,
                        (attempt, ct) =>
                        {
                            dialect = JobsSqlDialects.Resolve(attempt.DbContext);
                            return body(attempt, () => commitStarted = true, retry, ct);
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (!commitStarted
                    && retry + 1 < MaxDeadlockRetryAttempts
                    && !cancellationToken.IsCancellationRequested
                    && dialect is not null
                    && _IsDeadlock(dialect, ex)
                )
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider.System, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task<LockedWorkflowInstance?> _LockWorkflowInstanceAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var mapping = WorkflowInstanceRelationalMapping.Create(dbContext);
        var provider = dbContext.Database.ProviderName;
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        string sql = provider switch
        {
            JobsSqlDialects.PostgreSql => $"""
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.Revision}, {mapping.EndReason}, {mapping.CurrentCompensationRound}, {mapping.CorrelationId}, {mapping.RetentionSeconds}, {mapping.PurgeAfter}, {mapping.DeadlineAt}
                FROM {mapping.Table}
                WHERE {mapping.Id} = @id
                FOR UPDATE
                """,
            "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.Revision}, {mapping.EndReason}, {mapping.CurrentCompensationRound}, {mapping.CorrelationId}, {mapping.RetentionSeconds}, {mapping.PurgeAfter}, {mapping.DeadlineAt}
                FROM {mapping.Table} WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                WHERE {mapping.Id} = @id
                """,
            _ => $"""
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.Revision}, {mapping.EndReason}, {mapping.CurrentCompensationRound}, {mapping.CorrelationId}, {mapping.RetentionSeconds}, {mapping.PurgeAfter}, {mapping.DeadlineAt}
                FROM {mapping.Table}
                WHERE {mapping.Id} = @id
                """,
        };

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(command, "id", workflowId, DbType.Guid);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var status = Enum.Parse<JobWorkflowStatus>(reader.GetString(0), ignoreCase: false);
        var tenantId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(1);
        var rootFunction = reader.GetString(2);
        var revision = reader.GetInt64(3);
        JobWorkflowEndReason? endReason = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
            ? null
            : Enum.Parse<JobWorkflowEndReason>(reader.GetString(4), ignoreCase: false);
        var currentRound = reader.GetInt32(5);
        var correlationId = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(6);
        int? retentionSeconds = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetInt32(7);
        DateTimeOffset? purgeAfter =
            await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false) ? null
            : string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
                ? new DateTimeOffset(reader.GetInt64(8), TimeSpan.Zero)
            : await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? deadlineAt =
            await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null
            : string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
                ? new DateTimeOffset(reader.GetInt64(9), TimeSpan.Zero)
            : await reader.GetFieldValueAsync<DateTimeOffset>(9, cancellationToken).ConfigureAwait(false);

        return new LockedWorkflowInstance(
            workflowId,
            status,
            tenantId,
            rootFunction,
            revision,
            endReason,
            currentRound,
            correlationId,
            retentionSeconds,
            purgeAfter,
            deadlineAt
        );
    }

    private static async Task<List<LockedWorkflowMember>> _LockUnfinishedWorkflowMembersAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var provider = dbContext.Database.ProviderName;
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        string sql;
        if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
        {
            sql = $"""
                SELECT {mapping.Id}, {mapping.Status}, {mapping.CancelRequested}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} <> @completionFunction
                  AND {mapping.CompensationForStepId} IS NULL
                  AND {mapping.Status} IN ('Idle', 'Queued', 'InProgress')
                ORDER BY {mapping.Id}
                FOR UPDATE
                """;
        }
        else if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            var hint = mapping.WorkflowIdIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.Id}, {mapping.Status}, {mapping.CancelRequested}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} <> @completionFunction
                  AND {mapping.CompensationForStepId} IS NULL
                  AND {mapping.Status} IN ('Idle', 'Queued', 'InProgress')
                ORDER BY {mapping.Id}
                """;
        }
        else
        {
            sql = $"""
                SELECT {mapping.Id}, {mapping.Status}, {mapping.CancelRequested}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} <> @completionFunction
                  AND {mapping.CompensationForStepId} IS NULL
                  AND {mapping.Status} IN ('Idle', 'Queued', 'InProgress')
                ORDER BY {mapping.Id}
                """;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(command, "workflowId", workflowId, DbType.Guid);
        _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);

        var members = new List<LockedWorkflowMember>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var status = Enum.Parse<JobStatus>(reader.GetString(1), ignoreCase: false);
            var cancelRequested = reader.GetBoolean(2);
            members.Add(new LockedWorkflowMember(id, status, cancelRequested));
        }

        return members;
    }

    private async Task<bool> _UpdateWorkflowInstanceStateInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        JobWorkflowStatus expectedStatus,
        JobWorkflowStatus newStatus,
        JobWorkflowEndReason? endReason,
        int currentRound,
        long nextRevision,
        bool finalize,
        CancellationToken cancellationToken,
        bool clearFinalStamps = false,
        long? expectedRevision = null
    )
    {
        var provider = dbContext.Database.ProviderName;
        var mapping = WorkflowInstanceRelationalMapping.Create(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        var endReasonText = endReason?.ToString();
        var revisionFilter = expectedRevision.HasValue ? $" AND {mapping.Revision} = @expectedRevision" : string.Empty;

        if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var completedClause =
                finalize
                    ? $"""
                            {mapping.CompletedAt} = clock.now,
                            {mapping.PurgeAfter} = CASE WHEN {mapping.RetentionSeconds} IS NULL THEN NULL
                                                        ELSE clock.now + ({mapping.RetentionSeconds} * INTERVAL '1 second') END,
                        """
                : clearFinalStamps
                    ? $"""
                            {mapping.CompletedAt} = NULL,
                            {mapping.PurgeAfter} = NULL,
                        """
                : string.Empty;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                WITH clock AS (SELECT clock_timestamp() AS now)
                UPDATE {mapping.Table}
                SET {mapping.Status} = @status,
                    {mapping.EndReason} = @endReason,
                    {mapping.CurrentCompensationRound} = @round,
                    {mapping.Revision} = @revision,
                    {completedClause}
                    {mapping.ChangedAt} = GREATEST(clock.now, {mapping.ChangedAt} + INTERVAL '1 microsecond')
                FROM clock
                WHERE {mapping.Id} = @id AND {mapping.Status} = @expectedStatus{revisionFilter}
                """;
#pragma warning restore CA2100
            _AddParameter(command, "id", workflowId, DbType.Guid);
            _AddParameter(command, "status", newStatus.ToString(), DbType.String);
            _AddParameter(command, "endReason", (object?)endReasonText ?? DBNull.Value, DbType.String);
            _AddParameter(command, "round", currentRound, DbType.Int32);
            _AddParameter(command, "revision", nextRevision, DbType.Int64);
            _AddParameter(command, "expectedStatus", expectedStatus.ToString(), DbType.String);
            if (expectedRevision.HasValue)
            {
                _AddParameter(command, "expectedRevision", expectedRevision.Value, DbType.Int64);
            }

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var completedClause =
                finalize
                    ? $"""
                            {mapping.CompletedAt} = @now,
                            {mapping.PurgeAfter} = CASE WHEN {mapping.RetentionSeconds} IS NULL THEN NULL
                                                        ELSE DATEADD(second, {mapping.RetentionSeconds}, @now) END,
                        """
                : clearFinalStamps
                    ? $"""
                            {mapping.CompletedAt} = NULL,
                            {mapping.PurgeAfter} = NULL,
                        """
                : string.Empty;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                DECLARE @nowUtc datetime2(7) = CAST(@now AS datetime2(7));
                UPDATE {mapping.Table}
                SET {mapping.Status} = @status,
                    {mapping.EndReason} = @endReason,
                    {mapping.CurrentCompensationRound} = @round,
                    {mapping.Revision} = @revision,
                    {completedClause}
                    {mapping.ChangedAt} = CASE WHEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) > @nowUtc
                                               THEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) ELSE @nowUtc END
                WHERE {mapping.Id} = @id AND {mapping.Status} = @expectedStatus{revisionFilter};
                """;
#pragma warning restore CA2100
            _AddParameter(command, "id", workflowId, DbType.Guid);
            _AddParameter(command, "status", newStatus.ToString(), DbType.String);
            _AddParameter(command, "endReason", (object?)endReasonText ?? DBNull.Value, DbType.String);
            _AddParameter(command, "round", currentRound, DbType.Int32);
            _AddParameter(command, "revision", nextRevision, DbType.Int64);
            _AddParameter(command, "expectedStatus", expectedStatus.ToString(), DbType.String);
            if (expectedRevision.HasValue)
            {
                _AddParameter(command, "expectedRevision", expectedRevision.Value, DbType.Int64);
            }

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        // Portable fallback (e.g., SQLite): compute on TimeProvider's UTC clock.
        var completedAt = TimeProvider.GetUtcNow();
        var portableTarget = dbContext
            .Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId && x.Status == expectedStatus);
        if (expectedRevision is { } expectedRev)
        {
            portableTarget = portableTarget.Where(x => x.Revision == expectedRev);
        }

        int affected;
        if (finalize)
        {
            var retentionSeconds = await dbContext
                .Set<JobWorkflowInstanceEntity>()
                .AsNoTracking()
                .Where(x => x.Id == workflowId)
                .Select(x => x.RetentionSeconds)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            DateTimeOffset? purgeAfter = retentionSeconds is { } seconds ? completedAt.AddSeconds(seconds) : null;

            affected = await portableTarget
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.Status, newStatus)
                            .SetProperty(x => x.EndReason, endReason)
                            .SetProperty(x => x.CurrentCompensationRound, currentRound)
                            .SetProperty(x => x.Revision, nextRevision)
                            .SetProperty(x => x.CompletedAt, completedAt)
                            .SetProperty(x => x.PurgeAfter, purgeAfter),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            affected = clearFinalStamps
                ? await portableTarget
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.Status, newStatus)
                                .SetProperty(x => x.EndReason, endReason)
                                .SetProperty(x => x.CurrentCompensationRound, currentRound)
                                .SetProperty(x => x.Revision, nextRevision)
                                .SetProperty(x => x.CompletedAt, (DateTimeOffset?)null)
                                .SetProperty(x => x.PurgeAfter, (DateTimeOffset?)null),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : await portableTarget
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.Status, newStatus)
                                .SetProperty(x => x.EndReason, endReason)
                                .SetProperty(x => x.CurrentCompensationRound, currentRound)
                                .SetProperty(x => x.Revision, nextRevision),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
        }

        return affected == 1;
    }

    private static void _AddParameter(DbCommand command, string name, object value, DbType dbType)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = dbType;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private sealed record LockedWorkflowInstance(
        Guid Id,
        JobWorkflowStatus Status,
        string? TenantId,
        string RootFunction,
        long Revision,
        JobWorkflowEndReason? EndReason,
        int CurrentCompensationRound,
        string? CorrelationId,
        int? RetentionSeconds,
        DateTimeOffset? PurgeAfter,
        DateTimeOffset? DeadlineAt
    );

    private readonly record struct LockedWorkflowMember(Guid Id, JobStatus Status, bool CancelRequested);
}
