// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Internal;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock.
namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    public async Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        FencedRow<Guid> stepRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stepRow);

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext) || !_IsCompensationDescriptorsMapped(dbContext))
                    {
                        return JobCompensationArmOutcome.AlreadyArmed;
                    }

                    // Level 1: lock workflow instance first so arming serializes with workflow cancel/drain/completion.
                    var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, ct).ConfigureAwait(false);
                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    if (instance is null)
                    {
                        return JobCompensationArmOutcome.FenceLost;
                    }

                    var deadlineExpired =
                        instance.EndReason == JobWorkflowEndReason.Deadline
                        || (
                            instance.Status == JobWorkflowStatus.Running
                            && instance.EndReason is null
                            && instance.DeadlineAt is { } deadlineAt
                            && now >= deadlineAt
                        );

                    if (deadlineExpired)
                    {
                        var stepAlive = await _IsRunningForwardStepOwnedByFenceAsync(
                                dbContext,
                                stepRow.Key,
                                workflowId,
                                stepRow.Generation,
                                claimOwner: null,
                                allowCancelRequested: instance.EndReason == JobWorkflowEndReason.Deadline,
                                now,
                                ct
                            )
                            .ConfigureAwait(false);
                        return stepAlive
                            ? JobCompensationArmOutcome.DeadlineExpired
                            : JobCompensationArmOutcome.FenceLost;
                    }

                    if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
                    {
                        return JobCompensationArmOutcome.FenceLost;
                    }

                    // Level 2: fence on the running step's live lease generation, not cancel-requested, and not an undo row.
                    var set = JobsRowSet.For<TTimeJob>(dbContext).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                    var statusCol = set.Column(nameof(TimeJobEntity.Status));
                    var runningParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.InProgress);
                    var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                    var wfParam = set.Parameter(nameof(TimeJobEntity.WorkflowId), workflowId);
                    var compCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
                    var condition =
                        $"{statusCol} = {runningParam} AND {wfCol} = {wfParam} AND {compCol} IS NULL AND {JobsClaimedWrite.NotCancelRequestedCondition(set)}";

                    var written = await FencedRows
                        .WriteAsync<Guid, bool>(
                            JobsLeaseRows.TimeJobs<TTimeJob>(dbContext),
                            JobsLeaseRows.Connection(dbContext),
                            JobsLeaseRows.Transaction(dbContext),
                            JobsLeaseRows.On(JobsLeaseRows.TimeJobs<TTimeJob>(dbContext), stepRow),
                            set.ToWrite(condition),
                            static (_, _) => ValueTask.FromResult(true),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (!written.IsAccepted)
                    {
                        return JobCompensationArmOutcome.FenceLost;
                    }

                    var armedCount = await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .Where(d => d.WorkflowId == workflowId && d.StepId == stepRow.Key && d.IsStatic && !d.IsArmed)
                        .ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetProperty(d => d.IsArmed, valueExpression: true)
                                    .SetProperty(d => d.ArmedAt, now),
                            ct
                        )
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return armedCount > 0 ? JobCompensationArmOutcome.Armed : JobCompensationArmOutcome.AlreadyArmed;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<JobCompensationRegistrationResult> RegisterWorkflowCompensationAsync(
        JobCompensationRegistrationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext) || !_IsCompensationDescriptorsMapped(dbContext))
                    {
                        throw new InvalidOperationException(
                            "Workflow compensation requires JobCompensationDescriptors and WorkflowInstances to be mapped."
                        );
                    }

                    // Level 1: lock workflow instance and stamp ChangedAt so concurrent registrations across sibling
                    // steps serialize cleanly even under PostgreSQL REPEATABLE READ and SQL Server SNAPSHOT isolation.
                    var instance = await _LockWorkflowInstanceAsync(dbContext, request.WorkflowId, ct)
                        .ConfigureAwait(false);
                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    if (instance is null)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.FenceLost,
                        };
                    }

                    var deadlineExpired =
                        instance.EndReason == JobWorkflowEndReason.Deadline
                        || (
                            instance.Status == JobWorkflowStatus.Running
                            && instance.EndReason is null
                            && instance.DeadlineAt is { } deadlineAt
                            && now >= deadlineAt
                        );

                    if (deadlineExpired)
                    {
                        var stepAlive = await _IsRunningForwardStepOwnedByFenceAsync(
                                dbContext,
                                request.StepId,
                                request.WorkflowId,
                                request.ClaimGeneration,
                                request.ClaimOwner,
                                allowCancelRequested: instance.EndReason == JobWorkflowEndReason.Deadline,
                                now,
                                ct
                            )
                            .ConfigureAwait(false);
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = stepAlive
                                ? JobCompensationRegistrationOutcome.DeadlineExpired
                                : JobCompensationRegistrationOutcome.FenceLost,
                        };
                    }

                    if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.FenceLost,
                        };
                    }

                    // Level 2: fence on the running step's live lease generation, holder (when supplied), not cancelled,
                    // and not an undo row.
                    var stepRow = new FencedRow<Guid>(
                        JobsLeaseTables.For(JobType.TimeJob),
                        request.StepId,
                        request.ClaimGeneration
                    );
                    var set = JobsRowSet.For<TTimeJob>(dbContext).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                    var statusCol = set.Column(nameof(TimeJobEntity.Status));
                    var runningParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.InProgress);
                    var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                    var wfParam = set.Parameter(nameof(TimeJobEntity.WorkflowId), request.WorkflowId);
                    var compCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
                    var condition =
                        $"{statusCol} = {runningParam} AND {wfCol} = {wfParam} AND {compCol} IS NULL AND {JobsClaimedWrite.NotCancelRequestedCondition(set)}";

                    if (request.ClaimOwner is { Length: > 0 } owner)
                    {
                        var holderCol = JobsLeaseGrant.Columns<TTimeJob>(dbContext).Holder;
                        var holderParam = set.LeaseParameter(nameof(RowLeaseSnapshot.Holder), owner);
                        condition += $" AND {holderCol} = {holderParam}";
                    }

                    var written = await FencedRows
                        .WriteAsync<Guid, bool>(
                            JobsLeaseRows.TimeJobs<TTimeJob>(dbContext),
                            JobsLeaseRows.Connection(dbContext),
                            JobsLeaseRows.Transaction(dbContext),
                            JobsLeaseRows.On(JobsLeaseRows.TimeJobs<TTimeJob>(dbContext), stepRow),
                            set.ToWrite(condition),
                            static (_, _) => ValueTask.FromResult(true),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (!written.IsAccepted)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.FenceLost,
                        };
                    }

                    // Touch WorkflowInstances.ChangedAt to force write-conflict detection under REPEATABLE READ /
                    // SNAPSHOT isolation if another transaction concurrently registered descriptors on this workflow.
                    await dbContext
                        .Set<JobWorkflowInstanceEntity>()
                        .Where(x => x.Id == request.WorkflowId)
                        .ExecuteUpdateAsync(s => s.SetChangedAt(), ct)
                        .ConfigureAwait(false);

                    // Fetch only the matching identity rows (0-1 row, without Request payload bytes) to check replay
                    // or conflict ordinally in C# regardless of database collation.
                    var identityCandidates = await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .AsNoTracking()
                        .Where(d =>
                            d.WorkflowId == request.WorkflowId
                            && d.StepId == request.StepId
                            && d.Function == request.Function
                            && d.HasExplicitOperationKey == request.HasExplicitOperationKey
                            && d.OperationKey == request.OperationKey
                        )
                        .Select(d => new
                        {
                            d.Id,
                            d.IsArmed,
                            d.Function,
                            d.OperationKey,
                            d.ContractVersion,
                            d.RequestDigest,
                            d.Retries,
                            d.RetryDelays,
                            d.Description,
                            d.Culture,
                            d.UICulture,
                            d.AttemptTimeoutTicks,
                        })
                        .ToListAsync(ct)
                        .ConfigureAwait(false);

                    for (var i = 0; i < identityCandidates.Count; i++)
                    {
                        var existing = identityCandidates[i];
                        if (
                            !string.Equals(existing.Function, request.Function, StringComparison.Ordinal)
                            || !string.Equals(existing.OperationKey, request.OperationKey, StringComparison.Ordinal)
                        )
                        {
                            continue;
                        }

                        if (
                            _MatchesCompensationRegistration(
                                existing.ContractVersion,
                                existing.RequestDigest,
                                existing.Retries,
                                existing.RetryDelays,
                                existing.Description,
                                existing.Culture,
                                existing.UICulture,
                                existing.AttemptTimeoutTicks,
                                request
                            )
                        )
                        {
                            if (!existing.IsArmed)
                            {
                                await dbContext
                                    .Set<JobCompensationDescriptorEntity>()
                                    .Where(d => d.Id == existing.Id && !d.IsArmed)
                                    .ExecuteUpdateAsync(
                                        s =>
                                            s.SetProperty(d => d.IsArmed, valueExpression: true)
                                                .SetProperty(d => d.ArmedAt, now),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                markCommitStarted();
                                await attempt.CommitAsync(ct).ConfigureAwait(false);
                            }

                            return new JobCompensationRegistrationResult
                            {
                                Outcome = JobCompensationRegistrationOutcome.Replayed,
                            };
                        }

                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.Conflict,
                            Message =
                                $"Conflicting compensation registration for step '{request.StepId:D}', function '{request.Function}': payload or frozen policy differs from the existing registration.",
                        };
                    }

                    // Aggregate limits and next ordinal in SQL without loading prior Request payload blobs.
                    var workflowStats = await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .AsNoTracking()
                        .Where(d => d.WorkflowId == request.WorkflowId)
                        .GroupBy(d => d.WorkflowId)
                        .Select(g => new { Count = g.Count(), TotalBytes = g.Sum(d => (long)d.RequestPayloadBytes) })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    var stepStats = await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .AsNoTracking()
                        .Where(d => d.WorkflowId == request.WorkflowId && d.StepId == request.StepId)
                        .GroupBy(d => d.StepId)
                        .Select(g => new { Count = g.Count(), MaxOrdinal = g.Max(d => d.Ordinal) })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    var workflowCount = workflowStats?.Count ?? 0;
                    var totalWorkflowBytes = workflowStats?.TotalBytes ?? 0L;
                    var stepCount = stepStats?.Count ?? 0;
                    // Ordinal 0 is reserved for static compensations; dynamic registrations start at 1.
                    var maxOrdinal = Math.Max(0, stepStats?.MaxOrdinal ?? 0);

                    if (stepCount >= request.MaxCompensationsPerStep)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                            Message = string.Create(
                                CultureInfo.InvariantCulture,
                                $"Step '{request.StepId:D}' already has the maximum of {request.MaxCompensationsPerStep} compensation descriptors."
                            ),
                        };
                    }

                    if (workflowCount >= request.MaxCompensationsPerWorkflow)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                            Message = string.Create(
                                CultureInfo.InvariantCulture,
                                $"Workflow '{request.WorkflowId:D}' already has the maximum of {request.MaxCompensationsPerWorkflow} compensation descriptors."
                            ),
                        };
                    }

                    if (totalWorkflowBytes + request.RequestPayloadBytes > request.MaxWorkflowCompensationBytes)
                    {
                        return new JobCompensationRegistrationResult
                        {
                            Outcome = JobCompensationRegistrationOutcome.LimitExceeded,
                            Message = string.Create(
                                CultureInfo.InvariantCulture,
                                $"Workflow '{request.WorkflowId:D}' compensation descriptors would exceed the maximum of {request.MaxWorkflowCompensationBytes} bytes."
                            ),
                        };
                    }

                    await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .AddAsync(
                            new JobCompensationDescriptorEntity
                            {
                                Id = GuidGenerator.Create(),
                                WorkflowId = request.WorkflowId,
                                StepId = request.StepId,
                                Ordinal = maxOrdinal + 1,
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
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new JobCompensationRegistrationResult
                    {
                        Outcome = JobCompensationRegistrationOutcome.Registered,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static bool _MatchesCompensationRegistration(
        string contractVersion,
        string requestDigest,
        int retries,
        TimeSpan[]? retryDelays,
        string? description,
        string? culture,
        string? uiCulture,
        long attemptTimeoutTicks,
        JobCompensationRegistrationRequest request
    )
    {
        if (
            !string.Equals(contractVersion, request.ContractVersion, StringComparison.Ordinal)
            || !string.Equals(requestDigest, request.RequestDigest, StringComparison.Ordinal)
            || retries != request.Retries
            || attemptTimeoutTicks != request.AttemptTimeoutTicks
            || !string.Equals(description, request.Description, StringComparison.Ordinal)
            || !string.Equals(culture, request.Culture, StringComparison.Ordinal)
            || !string.Equals(uiCulture, request.UICulture, StringComparison.Ordinal)
        )
        {
            return false;
        }

        if (retryDelays is null && request.RetryDelays is null)
        {
            return true;
        }

        if (retryDelays is null || request.RetryDelays is null)
        {
            return false;
        }

        return retryDelays.AsSpan().SequenceEqual(request.RetryDelays);
    }

    private static async Task<List<JobCompensationDescriptorEntity>> _LoadDescriptorPlanningShellsAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        if (!_IsCompensationDescriptorsMapped(dbContext))
        {
            return [];
        }

        return await dbContext
            .Set<JobCompensationDescriptorEntity>()
            .AsNoTracking()
            .Where(d => d.WorkflowId == workflowId)
            .OrderBy(d => d.StepId)
            .ThenBy(d => d.Ordinal)
            .Select(d => new JobCompensationDescriptorEntity
            {
                Id = d.Id,
                WorkflowId = d.WorkflowId,
                StepId = d.StepId,
                Ordinal = d.Ordinal,
                IsStatic = d.IsStatic,
                IsArmed = d.IsArmed,
                State = d.State,
                UndoJobId = d.UndoJobId,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<List<JobCompensationDescriptorEntity>> _LoadFullDescriptorsByIdsAsync(
        TDbContext dbContext,
        IReadOnlyList<JobCompensationDescriptorEntity> shells,
        CancellationToken cancellationToken
    )
    {
        if (shells.Count == 0)
        {
            return [];
        }

        var ids = shells.Select(static s => s.Id).ToArray();
        return await dbContext
            .Set<JobCompensationDescriptorEntity>()
            .AsTracking()
            .Where(d => ((IEnumerable<Guid>)ids).Contains(d.Id))
            .OrderBy(d => d.StepId)
            .ThenBy(d => d.Ordinal)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Shared drain routine for workflow termination (cancellation and deadlines).
    /// Acquires locks in global order: Level 1 WorkflowInstances -> Level 2 TimeJobs ordered by Id -> Level 3
    /// completion row -> Level 4 signal keys and workflow events.
    /// </summary>
    private async Task<WorkflowCancellationResult> _DrainWorkflowForTerminationInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        JobWorkflowEndReason endReason,
        string? callerTenantId,
        bool rejectCrossTenant,
        int retryAttempt,
        CancellationToken cancellationToken,
        LockedWorkflowInstance? preLockedInstance = null,
        FencedRow<Guid>? fencedCompletionRow = null,
        List<LockedWorkflowMember>? preLockedMembers = null
    )
    {
        var instance = preLockedInstance
            ?? await _LockWorkflowInstanceAsync(dbContext, workflowId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return WorkflowCancellationResult.Refused;
        }

        if (
            preLockedInstance is null
            && !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
        )
        {
            return WorkflowCancellationResult.Refused;
        }

        if (instance.Status != JobWorkflowStatus.Running || instance.EndReason is not null)
        {
            return WorkflowCancellationResult.Refused;
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        if (
            endReason == JobWorkflowEndReason.Cancellation
            && instance.DeadlineAt is { } deadlineAt
            && now >= deadlineAt
        )
        {
            return WorkflowCancellationResult.Refused;
        }

        if (preLockedInstance is null && OnCancelWorkflowBeforeMemberLock is { } hook)
        {
            await hook(retryAttempt).ConfigureAwait(false);
        }

        var lockedMembers = preLockedMembers
            ?? await _LockUnfinishedWorkflowMembersAsync(dbContext, workflowId, cancellationToken)
                .ConfigureAwait(false);

        if (lockedMembers.Count == 0)
        {
            return WorkflowCancellationResult.Refused;
        }

        var idleIds = lockedMembers.Where(static x => x.Status == JobStatus.Idle).Select(static x => x.Id).ToArray();
        var activeIds = lockedMembers
            .Where(static x => x.Status is JobStatus.Queued or JobStatus.InProgress && !x.CancelRequested)
            .Select(static x => x.Id)
            .ToArray();
        var allActiveIds = lockedMembers
            .Where(static x => x.Status is JobStatus.Queued or JobStatus.InProgress)
            .Select(static x => x.Id)
            .ToArray();

        var jobs = dbContext.Set<TTimeJob>();

        if (idleIds.Length > 0)
        {
            foreach (var chunk in idleIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                await jobs.Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.CancelRequested, valueExpression: true)
                                .SetProperty(x => x.CancelRequestedAt, now)
                                .SetProperty(x => x.Status, JobStatus.Cancelled)
                                .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                .SetProperty(x => x.ExecutedAt, now)
                                .EndLease(RowLeaseState.Revoked)
                                .SetProperty(x => x.UpdatedAt, now),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        if (activeIds.Length > 0)
        {
            foreach (var chunk in activeIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                await jobs.Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.CancelRequested, valueExpression: true)
                                .SetProperty(x => x.CancelRequestedAt, now)
                                .SetProperty(x => x.UpdatedAt, now),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        if (allActiveIds.Length > 0)
        {
            await CapWorkflowMemberLeasesForCancellationAsync(
                    dbContext,
                    allActiveIds,
                    WorkflowCancellationGrace,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Level 3: when driven from CompleteWorkflowAsync, fence and release the completion row to Idle (resetting
            // retry count and due time) before committing; rollback everything if the lease fence was lost.
            if (
                !await _ReleaseOrRearmCompletionForDrainInTxAsync(
                        dbContext,
                        workflowId,
                        fencedCompletionRow,
                        rearmForCompensation: false,
                        now,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                return WorkflowCancellationResult.Refused;
            }

            var nextRev = instance.Revision + 1;
            await _UpdateWorkflowInstanceStateInTxAsync(
                    dbContext,
                    workflowId,
                    expectedStatus: JobWorkflowStatus.Running,
                    newStatus: JobWorkflowStatus.Running,
                    endReason: endReason,
                    currentRound: instance.CurrentCompensationRound,
                    nextRevision: nextRev,
                    finalize: false,
                    cancellationToken
                )
                .ConfigureAwait(false);

            await _AppendWorkflowEventInTxAsync(
                    dbContext,
                    workflowId,
                    nextRev,
                    endReason == JobWorkflowEndReason.Deadline
                        ? JobWorkflowEventKind.DeadlineExceeded
                        : JobWorkflowEventKind.CancelRequested,
                    JobWorkflowStatus.Running,
                    endReason,
                    now,
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // Level 4: close all open (Reserved/Armed) signal keys owned by this workflow.
            await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, cancellationToken)
                .ConfigureAwait(false);

            return new WorkflowCancellationResult { Accepted = true, CancelledIds = idleIds };
        }

        // No active forward members remain: adjudicate immediately inside the same transaction so cancelling or
        // expiring an idle workflow transitions deterministically without waiting for another completion pass.
        // Load only planning metadata first; fetch full Request blobs only for ready descriptors.
        var descriptors = await _LoadDescriptorPlanningShellsAsync(dbContext, workflowId, cancellationToken)
            .ConfigureAwait(false);

        var hasArmedPending = descriptors.Exists(static d =>
            d.IsArmed && d.State == JobCompensationDescriptorState.Pending
        );

        if (hasArmedPending)
        {
            var forwardRows = await jobs.AsNoTracking()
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
                    x.JoinId,
                    x.JoinPolicy,
                    x.Status,
                    x.ExecutedAt,
                    x.Function,
                    x.StepName,
                    x.FailureFingerprint,
                })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            var forwardProjections = forwardRows
                .Select(static m => new WorkflowMemberProjection
                {
                    Id = m.Id,
                    ParentId = m.ParentId,
                    RunCondition = m.RunCondition,
                    JoinId = m.JoinId,
                    JoinPolicy = m.JoinPolicy,
                    Status = m.Status,
                    ExecutedAt = m.ExecutedAt,
                })
                .ToArray();
            var membersById = forwardRows.ToDictionary(
                static m => m.Id,
                static m => (m.Status, m.Function, m.StepName, m.FailureFingerprint)
            );

            var plan = JobWorkflowCompensationPlanner.PlanNextRound(forwardProjections, descriptors);
            var nextRev = instance.Revision + 1;

            if (plan.HasInvariantViolation)
            {
                if (
                    !await _SettleCompletionForDrainInTxAsync(
                            dbContext,
                            workflowId,
                            fencedCompletionRow,
                            now,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    return WorkflowCancellationResult.Refused;
                }

                await _UpdateWorkflowInstanceStateInTxAsync(
                        dbContext,
                        workflowId,
                        expectedStatus: JobWorkflowStatus.Running,
                        newStatus: JobWorkflowStatus.CompensationFailed,
                        endReason: endReason,
                        currentRound: instance.CurrentCompensationRound,
                        nextRevision: nextRev,
                        finalize: false,
                        cancellationToken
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
                        cancellationToken: cancellationToken
                    )
                    .ConfigureAwait(false);

                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, cancellationToken)
                    .ConfigureAwait(false);

                return new WorkflowCancellationResult
                {
                    Accepted = true,
                    CancelledIds = idleIds,
                    InstanceTransitioned = true,
                };
            }

            if (
                !await _ReleaseOrRearmCompletionForDrainInTxAsync(
                        dbContext,
                        workflowId,
                        fencedCompletionRow,
                        rearmForCompensation: true,
                        now,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                return WorkflowCancellationResult.Refused;
            }

            await _UpdateWorkflowInstanceStateInTxAsync(
                    dbContext,
                    workflowId,
                    expectedStatus: JobWorkflowStatus.Running,
                    newStatus: JobWorkflowStatus.Compensating,
                    endReason: endReason,
                    currentRound: 1,
                    nextRevision: nextRev,
                    finalize: false,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var readyDescriptors = await _LoadFullDescriptorsByIdsAsync(
                    dbContext,
                    plan.ReadyDescriptors,
                    cancellationToken
                )
                .ConfigureAwait(false);

            await _PublishCompensationRoundJobsInTxAsync(
                    dbContext,
                    instance,
                    readyDescriptors,
                    membersById,
                    round: 1,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            await _AppendWorkflowEventInTxAsync(
                    dbContext,
                    workflowId,
                    nextRev,
                    JobWorkflowEventKind.CompensationStarted,
                    JobWorkflowStatus.Compensating,
                    endReason,
                    now,
                    compensationRound: 1,
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);

            await dbContext.SaveChangesAndStampAsync<TTimeJob, TCronJob>(cancellationToken).ConfigureAwait(false);
            await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, cancellationToken)
                .ConfigureAwait(false);

            return new WorkflowCancellationResult
            {
                Accepted = true,
                CancelledIds = idleIds,
                InstanceTransitioned = true,
                PublishedCompensationRound = 1,
                WakeScheduler = true,
            };
        }

        var finalStatus =
            endReason == JobWorkflowEndReason.Cancellation ? JobWorkflowStatus.Cancelled : JobWorkflowStatus.Failed;
        var finalRev = instance.Revision + 1;

        if (
            !await _SettleCompletionForDrainInTxAsync(
                    dbContext,
                    workflowId,
                    fencedCompletionRow,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return WorkflowCancellationResult.Refused;
        }

        await _UpdateWorkflowInstanceStateInTxAsync(
                dbContext,
                workflowId,
                expectedStatus: JobWorkflowStatus.Running,
                newStatus: finalStatus,
                endReason: endReason,
                currentRound: instance.CurrentCompensationRound,
                nextRevision: finalRev,
                finalize: true,
                cancellationToken
            )
            .ConfigureAwait(false);

        await _AppendWorkflowEventInTxAsync(
                dbContext,
                workflowId,
                finalRev,
                JobWorkflowEventKind.Completed,
                finalStatus,
                endReason,
                now,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, cancellationToken).ConfigureAwait(false);

        return new WorkflowCancellationResult
        {
            Accepted = true,
            CancelledIds = idleIds,
            InstanceTransitioned = true,
            FinalStatus = finalStatus,
            RootFunction = instance.RootFunction,
        };
    }

    private static async Task<bool> _IsRunningForwardStepOwnedByFenceAsync(
        TDbContext dbContext,
        Guid stepId,
        Guid workflowId,
        long claimGeneration,
        string? claimOwner,
        bool allowCancelRequested,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var step = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.Id == stepId && x.WorkflowId == workflowId && x.CompensationForStepId == null)
            .Select(x => new
            {
                x.Status,
                x.CancelRequested,
                LeaseState = x.Lease.State,
                LeaseGeneration = x.Lease.Generation,
                LeaseExpiresAt = x.Lease.ExpiresAt,
                LeaseHolder = x.Lease.Holder,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return step is not null
            && step.Status == JobStatus.InProgress
            && (allowCancelRequested || !step.CancelRequested)
            && step.LeaseState == RowLeaseState.Active
            && step.LeaseGeneration == claimGeneration
            && step.LeaseExpiresAt is { } expiresAt
            && expiresAt > now
            && (claimOwner is null || string.Equals(step.LeaseHolder, claimOwner, StringComparison.Ordinal));
    }

    private static async Task<bool> _ReleaseOrRearmCompletionForDrainInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        FencedRow<Guid>? fencedCompletionRow,
        bool rearmForCompensation,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (fencedCompletionRow is { } fencedRow)
        {
            var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
            var releaseSet = JobsRowSet
                .For<TTimeJob>(dbContext)
                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                .Value(nameof(TimeJobEntity.RetryCount), 0)
                .Value(nameof(TimeJobEntity.ScheduledAt), now)
                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
            var released = await FencedRows
                .ReleaseAsync(
                    table,
                    JobsLeaseRows.Connection(dbContext),
                    JobsLeaseRows.Transaction(dbContext),
                    JobsLeaseRows.On(table, fencedRow),
                    releaseSet.ToWrite(),
                    cancellationToken
                )
                .ConfigureAwait(false);
            return released == LeaseSettlementStatus.Released;
        }

        if (rearmForCompensation)
        {
            await _RearmCompletionRowInTxAsync(dbContext, workflowId, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await BringFutureWorkflowCompletionForwardAsync(dbContext, workflowId, cancellationToken)
                .ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> _SettleCompletionForDrainInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        FencedRow<Guid>? fencedCompletionRow,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (fencedCompletionRow is { } fencedRow)
        {
            var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
            return await _SettleCompletionRowInTxAsync(
                    dbContext,
                    table,
                    JobsLeaseRows.Connection(dbContext),
                    JobsLeaseRows.Transaction(dbContext),
                    JobsLeaseRows.On(table, fencedRow),
                    fencedRow.Key,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await dbContext
            .Set<TTimeJob>()
            .Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status != JobStatus.Succeeded
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.Status, JobStatus.Succeeded)
                        .SetProperty(x => x.ExecutedAt, now)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, now),
                cancellationToken
            )
            .ConfigureAwait(false);
        return true;
    }

    private async Task _PublishCompensationRoundJobsInTxAsync(
        TDbContext dbContext,
        LockedWorkflowInstance instance,
        List<JobCompensationDescriptorEntity> readyDescriptors,
        Dictionary<Guid, (JobStatus Status, string Function, string? StepName, string? Fingerprint)> membersById,
        int round,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var newUndoJobs = new List<TTimeJob>(readyDescriptors.Count);

        for (var i = 0; i < readyDescriptors.Count; i++)
        {
            var descriptor = readyDescriptors[i];
            var stepName = membersById.TryGetValue(descriptor.StepId, out var stepInfo) ? stepInfo.StepName : null;
            var undoJobId = GuidGenerator.Create();

            newUndoJobs.Add(
                new TTimeJob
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
                }
            );

            descriptor.State = JobCompensationDescriptorState.Scheduled;
            descriptor.UndoJobId = undoJobId;
        }

        await dbContext.Set<TTimeJob>().AddRangeAsync(newUndoJobs, cancellationToken).ConfigureAwait(false);
    }

    private static async Task _AppendWorkflowEventInTxAsync(
        TDbContext dbContext,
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
        string? diagnostics = null,
        CancellationToken cancellationToken = default
    )
    {
        if (!_IsWorkflowEventsMapped(dbContext))
        {
            return;
        }

        var boundedDiagnostics = diagnostics is { Length: > JobWorkflowEventEntity.DiagnosticsMaxLength }
            ? diagnostics[..JobWorkflowEventEntity.DiagnosticsMaxLength]
            : diagnostics;

        await dbContext
            .Set<JobWorkflowEventEntity>()
            .AddAsync(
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
                    Diagnostics = boundedDiagnostics,
                    OccurredAt = occurredAt,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowRepairResult> ResumeWorkflowCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext) || !_IsCompensationDescriptorsMapped(dbContext))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var validation = await _ValidateRepairPreconditionsInTxAsync(
                            dbContext,
                            workflowId,
                            repair,
                            callerTenantId,
                            rejectCrossTenant,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (validation is null)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var (instance, now, descriptors, failedUndos) = validation.Value;
                    if (failedUndos.Count == 0)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    failedUndos.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                    var failedIds = failedUndos.Select(static u => u.Id).ToArray();
                    var diagnosticParts = failedUndos
                        .Select(static u => $"{u.Id:D} ({u.Function}): {u.FailureFingerprint ?? u.Status.ToString()}")
                        .ToArray();

                    var jobs = dbContext.Set<TTimeJob>();
                    foreach (var chunk in failedIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
                    {
                        await jobs.Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                            .ExecuteUpdateAsync(
                                setters =>
                                    setters
                                        .SetChangedAt()
                                        .SetProperty(x => x.Status, JobStatus.Idle)
                                        .SetProperty(x => x.RetryCount, 0)
                                        .SetProperty(x => x.ExceptionMessage, (string?)null)
                                        .SetProperty(x => x.FailureFingerprint, (string?)null)
                                        .SetProperty(x => x.SkippedReason, (string?)null)
                                        .SetProperty(x => x.ExecutedAt, (DateTimeOffset?)null)
                                        .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                        .SetProperty(x => x.CancelRequested, valueExpression: false)
                                        .SetProperty(x => x.CancelRequestedAt, (DateTimeOffset?)null)
                                        .SetProperty(x => x.IncompatibleBackoffUntil, (DateTimeOffset?)null)
                                        .EndLease(RowLeaseState.Revoked)
                                        .SetProperty(x => x.ScheduledAt, now)
                                        .SetProperty(x => x.EligibleAt, now)
                                        .SetProperty(x => x.UpdatedAt, now),
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    var nextRev = instance.Revision + 1;
                    var updated = await _UpdateWorkflowInstanceStateInTxAsync(
                            dbContext,
                            workflowId,
                            expectedStatus: JobWorkflowStatus.CompensationFailed,
                            newStatus: JobWorkflowStatus.Compensating,
                            endReason: instance.EndReason,
                            currentRound: instance.CurrentCompensationRound,
                            nextRevision: nextRev,
                            finalize: false,
                            ct
                        )
                        .ConfigureAwait(false);
                    if (!updated)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    await _RearmCompletionRowInTxAsync(dbContext, workflowId, now, ct).ConfigureAwait(false);

                    await _AppendWorkflowEventInTxAsync(
                            dbContext,
                            workflowId,
                            nextRev,
                            JobWorkflowEventKind.CompensationResumed,
                            JobWorkflowStatus.Compensating,
                            instance.EndReason,
                            now,
                            compensationRound: instance.CurrentCompensationRound,
                            actor: repair.Actor,
                            reason: repair.Reason,
                            diagnostics: "Archived failures: " + string.Join("; ", diagnosticParts),
                            cancellationToken: ct
                        )
                        .ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowRepairResult { Accepted = true, WakeScheduler = true };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowRepairResult> SkipWorkflowCompensationAsync(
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

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext) || !_IsCompensationDescriptorsMapped(dbContext))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var validation = await _ValidateRepairPreconditionsInTxAsync(
                            dbContext,
                            workflowId,
                            repair,
                            callerTenantId,
                            rejectCrossTenant,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (validation is null)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var (instance, now, descriptors, failedUndos) = validation.Value;
                    var failedIds = failedUndos.Select(static u => u.Id).ToHashSet();
                    if (!failedIds.Contains(compensationJobId))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var targetDescriptor = descriptors.FirstOrDefault(d =>
                        d.State == JobCompensationDescriptorState.Scheduled && d.UndoJobId == compensationJobId
                    );
                    if (targetDescriptor is null)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    targetDescriptor.State = JobCompensationDescriptorState.Skipped;
                    targetDescriptor.WaivedBy = repair.Actor;
                    targetDescriptor.WaivedReason = repair.Reason;
                    targetDescriptor.WaivedAt = now;

                    var remainingOtherFailures = failedIds.Count - 1;
                    var nextRev = instance.Revision + 1;
                    var nextStatus =
                        remainingOtherFailures == 0
                            ? JobWorkflowStatus.Compensating
                            : JobWorkflowStatus.CompensationFailed;

                    var updated = await _UpdateWorkflowInstanceStateInTxAsync(
                            dbContext,
                            workflowId,
                            expectedStatus: JobWorkflowStatus.CompensationFailed,
                            newStatus: nextStatus,
                            endReason: instance.EndReason,
                            currentRound: instance.CurrentCompensationRound,
                            nextRevision: nextRev,
                            finalize: false,
                            ct
                        )
                        .ConfigureAwait(false);
                    if (!updated)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var wake = false;
                    if (remainingOtherFailures == 0)
                    {
                        await _RearmCompletionRowInTxAsync(dbContext, workflowId, now, ct).ConfigureAwait(false);
                        wake = true;
                    }

                    await _AppendWorkflowEventInTxAsync(
                            dbContext,
                            workflowId,
                            nextRev,
                            JobWorkflowEventKind.CompensationSkipped,
                            nextStatus,
                            instance.EndReason,
                            now,
                            compensationRound: instance.CurrentCompensationRound,
                            targetJobId: compensationJobId,
                            actor: repair.Actor,
                            reason: repair.Reason,
                            cancellationToken: ct
                        )
                        .ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowRepairResult { Accepted = true, WakeScheduler = wake };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowRepairResult> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(repair);
        repair.Validate();

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext) || !_IsCompensationDescriptorsMapped(dbContext))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var validation = await _ValidateRepairPreconditionsInTxAsync(
                            dbContext,
                            workflowId,
                            repair,
                            callerTenantId,
                            rejectCrossTenant,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (validation is null)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var (instance, now, descriptors, _) = validation.Value;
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

                    var nextRev = instance.Revision + 1;
                    var updated = await _UpdateWorkflowInstanceStateInTxAsync(
                            dbContext,
                            workflowId,
                            expectedStatus: JobWorkflowStatus.CompensationFailed,
                            newStatus: JobWorkflowStatus.Resolved,
                            endReason: instance.EndReason,
                            currentRound: instance.CurrentCompensationRound,
                            nextRevision: nextRev,
                            finalize: true,
                            ct
                        )
                        .ConfigureAwait(false);
                    if (!updated)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    // Ensure completion row is settled so it can never fire again.
                    await dbContext
                        .Set<TTimeJob>()
                        .Where(x =>
                            x.WorkflowId != null
                            && x.WorkflowId == workflowId
                            && x.Function == JobContract.WorkflowCompletionFunction
                            && x.Status != JobStatus.Succeeded
                        )
                        .ExecuteUpdateAsync(
                            setters =>
                                setters
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Succeeded)
                                    .SetProperty(x => x.ExecutedAt, now)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.UpdatedAt, now),
                            ct
                        )
                        .ConfigureAwait(false);

                    await _AppendWorkflowEventInTxAsync(
                            dbContext,
                            workflowId,
                            nextRev,
                            JobWorkflowEventKind.WorkflowResolved,
                            JobWorkflowStatus.Resolved,
                            instance.EndReason,
                            now,
                            compensationRound: instance.CurrentCompensationRound,
                            actor: repair.Actor,
                            reason: repair.Reason,
                            cancellationToken: ct
                        )
                        .ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowRepairResult
                    {
                        Accepted = true,
                        FinalStatus = JobWorkflowStatus.Resolved,
                        RootFunction = instance.RootFunction,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<(
        LockedWorkflowInstance Instance,
        DateTimeOffset Now,
        List<JobCompensationDescriptorEntity> Descriptors,
        List<(Guid Id, string Function, JobStatus Status, string? FailureFingerprint)> FailedUndos
    )?> _ValidateRepairPreconditionsInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken
    )
    {
        var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            return null;
        }

        if (!JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant))
        {
            return null;
        }

        if (instance.Status != JobWorkflowStatus.CompensationFailed || instance.Revision != repair.ExpectedRevision)
        {
            return null;
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        var undoRows = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.WorkflowId != null && x.WorkflowId == workflowId && x.CompensationForStepId != null)
            .Select(x => new
            {
                x.Id,
                x.Function,
                x.Status,
                x.FailureFingerprint,
                LeaseState = x.Lease.State,
                LeaseExpiresAt = x.Lease.ExpiresAt,
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in undoRows)
        {
            var leaseLive = row.LeaseState == RowLeaseState.Active && row.LeaseExpiresAt > now;
            if (!ChainRunConditionRules.IsTerminal(row.Status) || leaseLive)
            {
                return null;
            }
        }

        var descriptors = await dbContext
            .Set<JobCompensationDescriptorEntity>()
            .AsTracking()
            .Where(d => d.WorkflowId == workflowId)
            .OrderBy(d => d.StepId)
            .ThenBy(d => d.Ordinal)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var undoById = undoRows.ToDictionary(static r => r.Id);
        var failedUndos = new List<(Guid Id, string Function, JobStatus Status, string? FailureFingerprint)>();

        foreach (var d in descriptors)
        {
            if (
                d.State == JobCompensationDescriptorState.Scheduled
                && d.UndoJobId is { } undoId
                && undoById.TryGetValue(undoId, out var undo)
                && undo.Status is not (JobStatus.Succeeded or JobStatus.DueDone)
            )
            {
                failedUndos.Add((undo.Id, undo.Function, undo.Status, undo.FailureFingerprint));
            }
        }

        return (instance, now, descriptors, failedUndos);
    }

    private static Task<int> _RearmCompletionRowInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        return dbContext
            .Set<TTimeJob>()
            .Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.Status, JobStatus.Idle)
                        .SetProperty(x => x.ScheduledAt, now)
                        .SetProperty(x => x.RetryCount, 0)
                        .SetProperty(x => x.ExecutedAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.ExceptionMessage, (string?)null)
                        .SetProperty(x => x.FailureFingerprint, (string?)null)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, now),
                cancellationToken
            );
    }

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

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobWorkflowEvent>?>(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return null;
                }

                var instance = await dbContext
                    .Set<JobWorkflowInstanceEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == workflowId)
                    .Select(x => new { x.TenantId })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                if (
                    instance is null
                    || !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return null;
                }

                if (!_IsWorkflowEventsMapped(dbContext))
                {
                    return [];
                }

                var cursor = afterRevision ?? 0L;
                var rows = await dbContext
                    .Set<JobWorkflowEventEntity>()
                    .AsNoTracking()
                    .Where(e => e.WorkflowId == workflowId && e.Revision > cursor)
                    .OrderBy(e => e.Revision)
                    .Take(limit)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                var events = new JobWorkflowEvent[rows.Length];
                for (var i = 0; i < rows.Length; i++)
                {
                    events[i] = rows[i].ToEvent();
                }

                return events;
            },
            cancellationToken
        );
    }

    public async Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        FencedRow<Guid> row,
        TimeSpan backoff,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
                    var set = JobsRowSet.For<TTimeJob>(dbContext);

                    var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                    var execCol = set.Column(nameof(TimeJobEntity.ScheduledAt));
                    var eligibleCol = set.Column(nameof(TimeJobEntity.EligibleAt));
                    var execNow = set.DatabaseNowSql(nameof(TimeJobEntity.ScheduledAt));
                    var eligibleNow = set.DatabaseNowSql(nameof(TimeJobEntity.EligibleAt));

                    set.Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                        .Value(nameof(TimeJobEntity.AttemptStartedAt), value: null);
                    if (JobsStoreClock.IsTranslated(dbContext))
                    {
                        set.DatabaseNowPlus(nameof(TimeJobEntity.IncompatibleBackoffUntil), backoff);
                    }
                    else
                    {
                        // Match the EF LINQ and inline grant gates on SQLite, which evaluate IncompatibleBackoffUntil
                        // against TimeProvider because SQLite has no server-side translated statement clock.
                        set.Value(nameof(TimeJobEntity.IncompatibleBackoffUntil), TimeProvider.GetUtcNow() + backoff);
                    }

                    set.Expression(nameof(TimeJobEntity.ScheduledAt), $"COALESCE({execCol}, {execNow})")
                        .Expression(nameof(TimeJobEntity.EligibleAt), $"COALESCE({eligibleCol}, {eligibleNow})")
                        .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));

                    var condition = $"{wfCol} IS NOT NULL AND {JobsClaimedWrite.NotCancelRequestedCondition(set)}";

                    var released = await FencedRows
                        .ReleaseAsync<Guid, bool>(
                            table,
                            JobsLeaseRows.Connection(dbContext),
                            JobsLeaseRows.Transaction(dbContext),
                            JobsLeaseRows.On(table, row),
                            set.ToWrite(condition),
                            static (_, _) => ValueTask.FromResult(true),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (!released.IsAccepted)
                    {
                        return false;
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowDispatchGraceSweepResult> SweepExpiredWorkflowDispatchGraceAsync(
        TimeSpan dispatchGrace,
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        return await _ExecuteWorkflowTxWithRetryAsync(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    var cutoff = now - dispatchGrace;

                    var candidates = await _SelectExpiredDispatchGraceCandidatesAsync(
                            dbContext,
                            cutoff,
                            now,
                            maxBatchSize,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (candidates.Count == 0)
                    {
                        return default;
                    }

                    // Acquire locks in global Level 1 -> Level 2 order using bounded set queries: lock affected
                    // WorkflowInstances ascending in one query, then lock and fail still-eligible members in ascending
                    // Id order via one batched UPDATE ... RETURNING / OUTPUT statement.
                    if (_IsWorkflowInstanceMapped(dbContext))
                    {
                        var distinctWfIds = candidates.Select(static c => c.WorkflowId).Distinct().Order().ToArray();
                        await _LockWorkflowInstancesBatchAsync(dbContext, distinctWfIds, ct).ConfigureAwait(false);
                    }

                    candidates.Sort(static (a, b) => a.Id.CompareTo(b.Id));

                    var expired = await _ExpireDispatchGraceBatchInTxAsync(
                            dbContext,
                            candidates,
                            cutoff,
                            now,
                            dispatchGrace,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (expired.Count == 0)
                    {
                        return default;
                    }

                    var failedIds = new List<Guid>(expired.Count);
                    var joinFanOutIds = new HashSet<Guid>();
                    var workflowIds = new HashSet<Guid>();
                    Dictionary<string, List<(Guid Id, string? Holder)>>? attemptsByFunction = null;

                    for (var i = 0; i < expired.Count; i++)
                    {
                        var row = expired[i];
                        failedIds.Add(row.Id);
                        workflowIds.Add(row.WorkflowId);
                        if (row is { JoinId: not null, ParentId: { } fanOutId })
                        {
                            joinFanOutIds.Add(fanOutId);
                        }

                        if (AttemptsMapped<TimeJobAttemptEntity>())
                        {
                            attemptsByFunction ??= [with(StringComparer.Ordinal)];
                            if (!attemptsByFunction.TryGetValue(row.Function, out var list))
                            {
                                list = [];
                                attemptsByFunction[row.Function] = list;
                            }

                            list.Add((row.Id, row.LeaseHolder));
                        }
                    }

                    if (attemptsByFunction is not null)
                    {
                        foreach (var (functionName, pairs) in attemptsByFunction)
                        {
                            var message =
                                $"Workflow member '{functionName}' was not claimed within the configured dispatch grace ({dispatchGrace}).";
                            await JobsAttemptLedger
                                .CloseAsync<TimeJobAttemptEntity>(
                                    dbContext,
                                    pairs,
                                    new JobAttemptEnd
                                    {
                                        Outcome = JobAttemptOutcome.Failed,
                                        EndedAt = now,
                                        ExceptionMessage = message,
                                        FailureFingerprint = JobFailureFingerprints.DispatchGraceExpired,
                                    },
                                    insertWhenMissing: true,
                                    ct
                                )
                                .ConfigureAwait(false);
                        }
                    }

                    var deferredSkipped = new List<Guid>();
                    await SettleUntimedChildrenOfEndedRowsAsync(dbContext, failedIds, deferredSkipped)
                        .ConfigureAwait(false);

                    await BringFutureWorkflowCompletionsForwardAsync(dbContext, [.. workflowIds], ct)
                        .ConfigureAwait(false);

                    if (deferredSkipped.Count > 0)
                    {
                        await OnPrunedRowsSkippedAsync(dbContext, deferredSkipped, ct).ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowDispatchGraceSweepResult
                    {
                        FailedCount = failedIds.Count,
                        FailedMemberIds = failedIds,
                        AffectedJoinFanOutIds = [.. joinFanOutIds],
                        AffectedWorkflowIds = [.. workflowIds],
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task _LockWorkflowInstancesBatchAsync(
        TDbContext dbContext,
        Guid[] orderedWorkflowIds,
        CancellationToken cancellationToken
    )
    {
        if (orderedWorkflowIds.Length == 0)
        {
            return;
        }

        var provider = dbContext.Database.ProviderName;
        if (string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
        {
            return;
        }

        var mapping = WorkflowInstanceRelationalMapping.Create(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        foreach (var chunk in orderedWorkflowIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var set = JobsRowSet.For<JobWorkflowInstanceEntity>(dbContext);
            var inIds = set.InIds(nameof(JobWorkflowInstanceEntity.Id), chunk);
            var sql = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
                ? $"SELECT {mapping.Id} FROM {mapping.Table} WHERE {inIds} ORDER BY {mapping.Id} FOR UPDATE;"
                : $"SELECT {mapping.Id} FROM {mapping.Table} WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE {inIds} ORDER BY {mapping.Id};";

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = sql;
#pragma warning restore CA2100
            set.ToWrite().Bind?.Invoke(command);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Drain so every row lock in the ordered set is acquired before Level 2 TimeJobs updates run.
            }
        }
    }

    private static async Task<List<DispatchGraceCandidate>> _ExpireDispatchGraceBatchInTxAsync(
        TDbContext dbContext,
        IReadOnlyList<DispatchGraceCandidate> orderedCandidates,
        DateTimeOffset cutoff,
        DateTimeOffset now,
        TimeSpan dispatchGrace,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var dialect = JobsSqlDialects.Resolve(dbContext);
        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var lease = JobsLeaseGrant.Columns<TTimeJob>(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        var activeLiteral = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);
        var revokedLiteral = ((short)RowLeaseState.Revoked).ToString(CultureInfo.InvariantCulture);
        var graceText = dispatchGrace.ToString("c", CultureInfo.InvariantCulture);
        var expired = new List<DispatchGraceCandidate>(orderedCandidates.Count);

        foreach (var chunk in orderedCandidates.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var chunkIds = chunk.Select(static c => c.Id).ToArray();
            var set = JobsRowSet.For<TTimeJob>(dbContext);
            var idCol = set.Column(nameof(TimeJobEntity.Id));
            var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
            var fnCol = set.Column(nameof(TimeJobEntity.Function));
            var joinCol = set.Column(nameof(TimeJobEntity.JoinId));
            var parentCol = set.Column(nameof(TimeJobEntity.ParentId));
            var eligCol = set.Column(nameof(TimeJobEntity.EligibleAt));
            var statusCol = set.Column(nameof(TimeJobEntity.Status));
            var cancelReqCol = set.Column(nameof(TimeJobEntity.CancelRequested));
            var signalCol = set.Column(nameof(TimeJobEntity.SignalName));
            var retryCol = set.Column(nameof(TimeJobEntity.RetryCount));
            var scheduledAtCol = set.Column(nameof(TimeJobEntity.ScheduledAt));
            var graceParam = set.Parameter(nameof(TimeJobEntity.ExceptionMessage), graceText);

            var msgExpr = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
                ? $"N'Workflow member ''' + {fnCol} + N''' was not claimed within the configured dispatch grace (' + {graceParam} + N').'"
                : $"'Workflow member ''' || {fnCol} || ''' was not claimed within the configured dispatch grace (' || {graceParam} || ').'";

            set.Value(nameof(TimeJobEntity.Status), JobStatus.Failed)
                .Value(nameof(TimeJobEntity.ExecutedAt), now)
                .Expression(nameof(TimeJobEntity.ExceptionMessage), msgExpr)
                .Value(nameof(TimeJobEntity.FailureFingerprint), JobFailureFingerprints.DispatchGraceExpired)
                .Value(nameof(TimeJobEntity.AttemptStartedAt), value: null)
                .Value(nameof(TimeJobEntity.IncompatibleBackoffUntil), value: null)
                .Value(nameof(TimeJobEntity.UpdatedAt), now);

            var inIds = set.InIds(nameof(TimeJobEntity.Id), chunkIds);
            var cutoffParam = set.Parameter(nameof(TimeJobEntity.EligibleAt), cutoff);
            var nowParam = set.Parameter(nameof(TimeJobEntity.ScheduledAt), now);
            var idleParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle);
            var queuedParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Queued);
            var falseParam = set.Parameter(nameof(TimeJobEntity.CancelRequested), value: false);
            var completionFnParam = set.Parameter(
                nameof(TimeJobEntity.Function),
                JobContract.WorkflowCompletionFunction
            );

            var write = set.ToWrite();
            var assignments =
                write.Set
                + $", {lease.State} = CASE WHEN {lease.State} = {activeLiteral} THEN {revokedLiteral} ELSE {lease.State} END"
                + $", {lease.TakeoverCount} = CASE WHEN {lease.State} = {activeLiteral} THEN 0 ELSE {lease.TakeoverCount} END";

            var predicate =
                $"{wfCol} IS NOT NULL"
                + $" AND {eligCol} IS NOT NULL AND {eligCol} <= {cutoffParam}"
                + $" AND {statusCol} IN ({idleParam}, {queuedParam})"
                + $" AND {cancelReqCol} = {falseParam}"
                + $" AND {signalCol} IS NULL"
                + $" AND {fnCol} <> {completionFnParam}"
                + $" AND NOT ({lease.State} = {activeLiteral} AND {lease.ExpiresAt} > {SqlDialectTokens.Now})"
                + $" AND NOT ({retryCol} > 0 AND {scheduledAtCol} IS NOT NULL AND {scheduledAtCol} > {nowParam})";

            var sql = provider switch
            {
                JobsSqlDialects.PostgreSql => $"""
                    UPDATE {mapping.Table}
                    SET {assignments}
                    FROM (
                        SELECT {idCol} AS _lock_id
                        FROM {mapping.Table}
                        WHERE {inIds}
                        ORDER BY {idCol}
                        FOR UPDATE
                    ) AS locked
                    WHERE {idCol} = locked._lock_id
                      AND {predicate}
                    RETURNING {idCol}, {wfCol}, {fnCol}, {joinCol}, {parentCol}, {lease.Holder};
                    """,
                "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                    DECLARE @_lock_id uniqueidentifier;
                    SELECT @_lock_id = {idCol}
                    FROM {mapping.Table} WITH (UPDLOCK, ROWLOCK)
                    WHERE {inIds}
                    ORDER BY {idCol};

                    UPDATE {mapping.Table}
                    SET {assignments}
                    OUTPUT deleted.{idCol}, deleted.{wfCol}, deleted.{fnCol}, deleted.{joinCol}, deleted.{parentCol}, deleted.{lease.Holder}
                    WHERE {inIds}
                      AND {predicate};
                    """,
                _ => $"""
                    UPDATE {mapping.Table}
                    SET {assignments}
                    WHERE {inIds}
                      AND {predicate}
                    RETURNING {idCol}, {wfCol}, {fnCol}, {joinCol}, {parentCol}, {lease.Holder};
                    """,
            };

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = dialect.Render(new SqlClockedStatement(sql));
#pragma warning restore CA2100
            write.Bind?.Invoke(command);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                expired.Add(
                    new DispatchGraceCandidate(
                        reader.GetGuid(0),
                        reader.GetGuid(1),
                        reader.GetString(2),
                        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetGuid(3),
                        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetGuid(4),
                        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(5)
                    )
                );
            }
        }

        return expired;
    }

    internal static string BuildDispatchGraceCandidateSelectSql(TDbContext dbContext, int maxBatchSize)
    {
        var provider = dbContext.Database.ProviderName;
        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var set = JobsRowSet.For<TTimeJob>(dbContext);
        var signalCol = set.Column(nameof(TimeJobEntity.SignalName));
        var retryCountCol = set.Column(nameof(TimeJobEntity.RetryCount));
        var cancelReqCol = set.Column(nameof(TimeJobEntity.CancelRequested));
        var activeLiteral = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);

        var isPg = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var falseLiteral = isPg ? "FALSE" : "0";
        var nowExpr = isPg ? "clock_timestamp()" : "TODATETIMEOFFSET(SYSUTCDATETIME(), 0)";
        var topClause = isPg ? string.Empty : $"TOP ({maxBatchSize.ToString(CultureInfo.InvariantCulture)}) ";
        var limitClause = isPg ? $"LIMIT {maxBatchSize.ToString(CultureInfo.InvariantCulture)}" : string.Empty;

        // Predicate matches IX_TimeJobs_DispatchGrace (inlined literals) so the planner seeks the filtered index
        // in (EligibleAt, Id) order and stops after maxBatchSize rows without holding row locks in eligibility
        // order (Level 1 WorkflowInstances and Level 2 TimeJobs locks are acquired in ascending order below).
        return $"""
            SELECT {topClause}{mapping.Id}, {mapping.WorkflowId}, {mapping.Function}, {mapping.JoinId}, {mapping.ParentId}, {mapping.Lease.Holder}
            FROM {mapping.Table}
            WHERE {mapping.WorkflowId} IS NOT NULL
              AND {mapping.EligibleAt} IS NOT NULL
              AND {mapping.Status} IN ('{nameof(JobStatus.Idle)}', '{nameof(JobStatus.Queued)}')
              AND {cancelReqCol} = {falseLiteral}
              AND {signalCol} IS NULL
              AND {mapping.Function} <> '{JobContract.WorkflowCompletionFunction}'
              AND {mapping.EligibleAt} <= @cutoff
              AND NOT ({mapping.Lease.State} = {activeLiteral} AND {mapping.Lease.ExpiresAt} > {nowExpr})
              AND NOT ({retryCountCol} > 0 AND {mapping.ScheduledAt} IS NOT NULL AND {mapping.ScheduledAt} > {nowExpr})
            ORDER BY {mapping.EligibleAt}, {mapping.Id}
            {limitClause}
            """;
    }

    private static async Task<List<DispatchGraceCandidate>> _SelectExpiredDispatchGraceCandidatesAsync(
        TDbContext dbContext,
        DateTimeOffset cutoff,
        DateTimeOffset now,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;

        if (
            string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            || string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
        )
        {
            var sql = BuildDispatchGraceCandidateSelectSql(dbContext, maxBatchSize);

            await using var command = JobsLeaseRows.Connection(dbContext).CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = sql;
#pragma warning restore CA2100
            _AddParameter(command, "cutoff", cutoff, DbType.DateTimeOffset);

            var results = new List<DispatchGraceCandidate>(Math.Min(maxBatchSize, 64));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(
                    new DispatchGraceCandidate(
                        reader.GetGuid(0),
                        reader.GetGuid(1),
                        reader.GetString(2),
                        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetGuid(3),
                        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetGuid(4),
                        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(5)
                    )
                );
            }

            return results;
        }

        // Portable path (SQLite): uses the UTC-ticks converter on EligibleAt.
        var portable = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x =>
                x.WorkflowId != null
                && x.EligibleAt != null
                && x.EligibleAt <= cutoff
                && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                && !x.CancelRequested
                && x.SignalName == null
                && x.Function != JobContract.WorkflowCompletionFunction
                && !(x.RetryCount > 0 && x.ScheduledAt != null && x.ScheduledAt > now)
            )
            .Where(JobsLeaseExpressions.Expand<TTimeJob>(x => !JobsLeaseExpressions.IsLive(x.Lease)))
            .OrderBy(x => x.EligibleAt)
            .ThenBy(x => x.Id)
            .Take(maxBatchSize)
            .Select(x => new DispatchGraceCandidate(
                x.Id,
                x.WorkflowId!.Value,
                x.Function,
                x.JoinId,
                x.ParentId,
                x.Lease.Holder
            ))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return portable;
    }

    internal static string BuildWorkflowPurgeCandidateSelectSql(TDbContext dbContext, int pageSize, bool hasCursor)
    {
        var mapping = WorkflowInstanceRelationalMapping.Create(dbContext);
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var topClause = isPostgres ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"TOP ({pageSize}) ");
        var limitClause = isPostgres ? string.Create(CultureInfo.InvariantCulture, $"LIMIT {pageSize}") : string.Empty;
        // PostgreSQL needs STABLE statement_timestamp() (not VOLATILE clock_timestamp()) so the planner uses an
        // ordered Index Cond on ix_workflow_instances_purge_after with no sort or bitmap heap scan.
        var nowExpr = isPostgres ? "statement_timestamp()" : "TODATETIMEOFFSET(SYSUTCDATETIME(), 0)";
        var cursorClause = hasCursor
            ? $"\n  AND {mapping.PurgeAfter} >= @afterPurgeAfter\n  AND ({mapping.PurgeAfter} > @afterPurgeAfter OR {mapping.Id} > @afterId)"
            : string.Empty;
        // On SQL Server the read skips a workflow another transaction has locked. A retry of the workflow locks its row
        // and then this index's entry, so a read that waited would deadlock with it and end the whole pass. The next pass
        // finds the workflow if it is still expired.
        var skipLocked = isPostgres ? string.Empty : JobsSqlDialects.SqlServerSkipLockedHint();

        return $"""
            SELECT {topClause}{mapping.Id}, {mapping.Revision}, {mapping.PurgeAfter}
            FROM {mapping.Table} {skipLocked}
            WHERE {mapping.PurgeAfter} IS NOT NULL
              AND {mapping.PurgeAfter} <= {nowExpr}
              AND {mapping.Status} IN ('{nameof(JobWorkflowStatus.Succeeded)}', '{nameof(
                JobWorkflowStatus.Failed
            )}', '{nameof(JobWorkflowStatus.Cancelled)}', '{nameof(JobWorkflowStatus.Compensated)}', '{nameof(
                JobWorkflowStatus.Resolved
            )}'){cursorClause}
            ORDER BY {mapping.PurgeAfter}, {mapping.Id}
            {limitClause}
            """;
    }

    public async Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return await AmbientTransaction
            .RunSuppressedAsync((self: this, maxBatchSize, cancellationToken), static state =>
                state.self._PurgeExpiredWorkflowsCoreAsync(state.maxBatchSize, state.cancellationToken)
            )
            .ConfigureAwait(false);
    }

    private async Task<WorkflowPurgeResult> _PurgeExpiredWorkflowsCoreAsync(
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var purgedIds = new List<Guid>(Math.Min(maxBatchSize, 64));
        (DateTimeOffset PurgeAfter, Guid Id)? cursor = null;
        var maxScanned = (int)Math.Clamp((long)maxBatchSize * 4, 200, int.MaxValue);
        var scanned = 0;
        var attempted = 0;
        var passStarted = TimeProvider.GetTimestamp();
        var budgetExceeded = false;

        while (
            purgedIds.Count < maxBatchSize
            && scanned < maxScanned
            && !budgetExceeded
            && (
                attempted == 0
                || TimeProvider.GetElapsedTime(passStarted) < JobValueLimits.DefaultWorkflowPurgePassTimeBudget
            )
        )
        {
            var pageSize = Math.Min(maxBatchSize - purgedIds.Count, maxScanned - scanned);
            var candidates = await _SelectExpiredWorkflowCandidatesAsync(cursor, pageSize, cancellationToken)
                .ConfigureAwait(false);

            if (candidates.Count == 0)
            {
                break;
            }

            scanned += candidates.Count;

            for (var i = 0; i < candidates.Count && purgedIds.Count < maxBatchSize; i++)
            {
                if (
                    attempted > 0
                    && TimeProvider.GetElapsedTime(passStarted) >= JobValueLimits.DefaultWorkflowPurgePassTimeBudget
                )
                {
                    budgetExceeded = true;
                    break;
                }

                attempted++;
                var candidate = candidates[i];
                try
                {
                    var purged = await _PurgeSingleExpiredWorkflowAsync(candidate, cancellationToken)
                        .ConfigureAwait(false);
                    if (purged)
                    {
                        purgedIds.Add(candidate.Id);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Store outages, transient faults, and command/lock timeouts abort the pass immediately so a
                    // slow or stalled store cannot hold the fallback loop across hundreds of candidates. A per-workflow
                    // constraint or data fault is logged and skipped so later expired workflows still drain.
                    if (_IsWorkflowPurgePassAbortFault(ex, cancellationToken))
                    {
                        throw;
                    }

                    Logger.LogWorkflowPurgeRowFailed(ex, candidate.Id);
                }
            }

            if (budgetExceeded || candidates.Count < pageSize)
            {
                break;
            }

            var last = candidates[^1];
            cursor = (last.PurgeAfter, last.Id);
        }

        return purgedIds.Count == 0
            ? default
            : new WorkflowPurgeResult { PurgedCount = purgedIds.Count, PurgedWorkflowIds = purgedIds };
    }

    private static bool _IsWorkflowPurgePassAbortFault(Exception exception, CancellationToken cancellationToken)
    {
        if (RelationalTransientFaults.IsTransient(exception, cancellationToken))
        {
            return true;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }
        }

        if (RelationalFaults.FindDatabaseException(exception) is { } dbException)
        {
            if (dbException.SqlState is "57014" or "55P03")
            {
                return true;
            }

            // SQL Server client command timeout (-2) is deliberately excluded from RelationalTransientFaults because a
            // timed-out statement may still commit on the server, making replay unsafe; during workflow purge it must
            // still end the pass immediately instead of repeating timeouts across every remaining candidate.
            foreach (var number in RelationalFaults.GetSqlServerErrorNumbers(dbException))
            {
                if (number == -2)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task<List<WorkflowPurgeCandidate>> _SelectExpiredWorkflowCandidatesAsync(
        (DateTimeOffset PurgeAfter, Guid Id)? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!_IsWorkflowInstanceMapped(dbContext))
        {
            return [];
        }

        var provider = dbContext.Database.ProviderName;
        if (
            string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            || string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
        )
        {
            var openedHere = false;

            try
            {
                await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                openedHere = true;

                var sql = BuildWorkflowPurgeCandidateSelectSql(dbContext, pageSize, hasCursor: after is not null);
                await using var command = dbContext.Database.GetDbConnection().CreateCommand();
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
                command.CommandText = sql;
#pragma warning restore CA2100
                if (after is { } cursorValue)
                {
                    _AddParameter(command, "afterPurgeAfter", cursorValue.PurgeAfter, DbType.DateTimeOffset);
                    _AddParameter(command, "afterId", cursorValue.Id, DbType.Guid);
                }

                var results = new List<WorkflowPurgeCandidate>(Math.Min(pageSize, 64));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var id = reader.GetGuid(0);
                    var revision = reader.GetInt64(1);
                    var purgeAfter = await reader
                        .GetFieldValueAsync<DateTimeOffset>(2, cancellationToken)
                        .ConfigureAwait(false);
                    results.Add(new WorkflowPurgeCandidate(id, revision, purgeAfter));
                }

                return results;
            }
            catch (Exception ex) when (SqlCancellation.IsCancellation(ex, cancellationToken))
            {
                throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
            }
            finally
            {
                if (openedHere)
                {
                    // The pool keeps the context's open count, so a missed close would hold a connection for every later lease.
                    await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
                }
            }
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        var query = dbContext
            .Set<JobWorkflowInstanceEntity>()
            .AsNoTracking()
            .Where(x =>
                x.PurgeAfter != null
                && x.PurgeAfter <= now
                && (
                    x.Status == JobWorkflowStatus.Succeeded
                    || x.Status == JobWorkflowStatus.Failed
                    || x.Status == JobWorkflowStatus.Cancelled
                    || x.Status == JobWorkflowStatus.Compensated
                    || x.Status == JobWorkflowStatus.Resolved
                )
            );

        if (after is { } portableCursor)
        {
            var afterTime = portableCursor.PurgeAfter;
            var afterId = portableCursor.Id;
            query = query.Where(x =>
                x.PurgeAfter >= afterTime && (x.PurgeAfter > afterTime || x.Id.CompareTo(afterId) > 0)
            );
        }

        return await query
            .OrderBy(x => x.PurgeAfter)
            .ThenBy(x => x.Id)
            .Take(pageSize)
            .Select(x => new WorkflowPurgeCandidate(x.Id, x.Revision, x.PurgeAfter!.Value))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<bool> _PurgeSingleExpiredWorkflowAsync(
        WorkflowPurgeCandidate candidate,
        CancellationToken cancellationToken
    )
    {
        return _ExecuteWorkflowTxWithRetryAsync(
            async (attempt, markCommitStarted, _, ct) =>
            {
                var dbContext = attempt.DbContext;

                // Level 1: lock WorkflowInstances row first (matches every other workflow transaction).
                var locked = await _LockWorkflowInstanceAsync(dbContext, candidate.Id, ct).ConfigureAwait(false);
                if (locked is null || !locked.Status.IsFinal() || locked.Revision != candidate.Revision)
                {
                    return false;
                }

                var txNow = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                if (locked.PurgeAfter is not { } purgeAfter || purgeAfter > txNow)
                {
                    return false;
                }

                // Level 2: lock non-completion TimeJobs rows in ascending Id order before deleting or locking the
                // completion row, and refuse to delete a workflow that still has a non-terminal, live-leased, or keyed row.
                var members = await _LockWorkflowMembersForPurgeAsync(dbContext, candidate.Id, ct)
                    .ConfigureAwait(false);
                for (var i = 0; i < members.Count; i++)
                {
                    var member = members[i];
                    if (
                        !ChainRunConditionRules.IsTerminal(member.Status)
                        || (member.LeaseState == RowLeaseState.Active && member.LeaseExpiresAt > txNow)
                        || member.HasBusinessKey
                    )
                    {
                        Logger.LogWorkflowPurgeSkippedActiveMember(candidate.Id);
                        return false;
                    }
                }

                // Level 3: lock completion row(s) after non-completion members.
                var completionRows = await _LockWorkflowCompletionRowsForPurgeAsync(dbContext, candidate.Id, ct)
                    .ConfigureAwait(false);
                for (var i = 0; i < completionRows.Count; i++)
                {
                    var row = completionRows[i];
                    if (
                        !ChainRunConditionRules.IsTerminal(row.Status)
                        || (row.LeaseState == RowLeaseState.Active && row.LeaseExpiresAt > txNow)
                    )
                    {
                        Logger.LogWorkflowPurgeSkippedActiveMember(candidate.Id);
                        return false;
                    }
                }

                if (members.Count > 0)
                {
                    // Delete deepest children first (ParentId FK is NoAction); TimeJobAttempts cascade via FK.
                    var parentById = new Dictionary<Guid, Guid?>(members.Count);
                    for (var i = 0; i < members.Count; i++)
                    {
                        parentById[members[i].Id] = members[i].ParentId;
                    }

                    var depthById = new Dictionary<Guid, int>(members.Count);
                    for (var i = 0; i < members.Count; i++)
                    {
                        var depth = 0;
                        var cur = members[i].ParentId;
                        while (cur is { } pid && parentById.TryGetValue(pid, out cur) && depth < 1024)
                        {
                            depth++;
                        }

                        depthById[members[i].Id] = depth;
                    }

                    var byDepth = depthById.GroupBy(static kv => kv.Value).OrderByDescending(static g => g.Key);

                    foreach (var level in byDepth)
                    {
                        var ids = level.Select(static kv => kv.Key).ToArray();
                        foreach (var chunk in ids.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
                        {
                            await dbContext
                                .Set<TTimeJob>()
                                .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                                .ExecuteDeleteAsync(ct)
                                .ConfigureAwait(false);
                        }
                    }
                }

                if (completionRows.Count > 0)
                {
                    var completionIds = completionRows.Select(static r => r.Id).ToArray();
                    await dbContext
                        .Set<TTimeJob>()
                        .Where(x => ((IEnumerable<Guid>)completionIds).Contains(x.Id))
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);
                }

                if (members.Count > 0 || completionRows.Count > 0)
                {
                    var allRowIds = new Guid[members.Count + completionRows.Count];
                    for (var i = 0; i < members.Count; i++)
                    {
                        allRowIds[i] = members[i].Id;
                    }

                    for (var i = 0; i < completionRows.Count; i++)
                    {
                        allRowIds[members.Count + i] = completionRows[i].Id;
                    }

                    await DeleteOwnerValuesAsync(dbContext, JobValueOwnerKind.TimeJob, allRowIds, ct)
                        .ConfigureAwait(false);
                }

                // Level 4: lock JobSignalKeys in ordinal key order and detach them, keeping tombstones as documented.
                await _DetachSignalKeysForDeletedWorkflowsInTxAsync(dbContext, [candidate.Id], ct)
                    .ConfigureAwait(false);

                if (_IsCompensationDescriptorsMapped(dbContext))
                {
                    await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .Where(x => x.WorkflowId == candidate.Id)
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);
                }

                if (_IsWorkflowEventsMapped(dbContext))
                {
                    await dbContext
                        .Set<JobWorkflowEventEntity>()
                        .Where(x => x.WorkflowId == candidate.Id)
                        .ExecuteDeleteAsync(ct)
                        .ConfigureAwait(false);
                }

                await dbContext
                    .Set<JobWorkflowInstanceEntity>()
                    .Where(x => x.Id == candidate.Id)
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);

                markCommitStarted();
                await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );
    }

    private static Task<List<LockedPurgeRow>> _LockWorkflowMembersForPurgeAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    ) => _LockWorkflowRowsForPurgeAsync(dbContext, workflowId, completionOnly: false, cancellationToken);

    private static Task<List<LockedPurgeRow>> _LockWorkflowCompletionRowsForPurgeAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    ) => _LockWorkflowRowsForPurgeAsync(dbContext, workflowId, completionOnly: true, cancellationToken);

    private static async Task<List<LockedPurgeRow>> _LockWorkflowRowsForPurgeAsync(
        TDbContext dbContext,
        Guid workflowId,
        bool completionOnly,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlServer = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

        if (!isPostgres && !isSqlServer)
        {
            var query = dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x => x.WorkflowId != null && x.WorkflowId == workflowId);
            query = completionOnly
                ? query.Where(x => x.Function == JobContract.WorkflowCompletionFunction)
                : query.Where(x => x.Function != JobContract.WorkflowCompletionFunction);

            return await query
                .OrderBy(x => x.Id)
                .Select(x => new LockedPurgeRow(
                    x.Id,
                    x.ParentId,
                    x.Status,
                    x.Lease.State,
                    x.Lease.ExpiresAt,
                    x.BusinessKey != null
                ))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var businessKeyCol = JobsEntityTable.For<TTimeJob>(dbContext).Column(nameof(TimeJobEntity.BusinessKey));
        var fnOp = completionOnly ? "=" : "<>";
        string sql;
        if (isPostgres)
        {
            sql = $"""
                SELECT {mapping.Id}, {mapping.ParentId}, {mapping.Status}, {mapping.Lease.State}, {mapping.Lease.ExpiresAt}, {businessKeyCol}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} {fnOp} @completionFunction
                ORDER BY {mapping.Id}
                FOR UPDATE
                """;
        }
        else
        {
            var hint = mapping.WorkflowIdIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.Id}, {mapping.ParentId}, {mapping.Status}, {mapping.Lease.State}, {mapping.Lease.ExpiresAt}, {businessKeyCol}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} {fnOp} @completionFunction
                ORDER BY {mapping.Id}
                """;
        }

        await using var command = JobsLeaseRows.Connection(dbContext).CreateCommand();
        command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(command, "workflowId", workflowId, DbType.Guid);
        _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);

        var rows = new List<LockedPurgeRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            Guid? parentId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetGuid(1);
            var status = Enum.Parse<JobStatus>(reader.GetString(2), ignoreCase: false);
            var leaseState = (RowLeaseState)reader.GetInt16(3);
            DateTimeOffset? leaseExpiresAt = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken).ConfigureAwait(false);
            var hasBusinessKey = !await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false);

            rows.Add(new LockedPurgeRow(id, parentId, status, leaseState, leaseExpiresAt, hasBusinessKey));
        }

        return rows;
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

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobWorkflowListItem>>(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return [];
                }

                var query = dbContext.Set<JobWorkflowInstanceEntity>().AsNoTracking();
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

                var instances = await query
                    .OrderByDescending(x => x.CreatedAt)
                    .ThenByDescending(x => x.Id)
                    .Take(limit)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                if (instances.Length == 0)
                {
                    return [];
                }

                var ids = instances.Select(static x => x.Id).ToArray();
                var failedCounts = new Dictionary<Guid, int>();
                var waivedCounts = new Dictionary<Guid, int>();

                if (_IsCompensationDescriptorsMapped(dbContext))
                {
                    var descriptors = await dbContext
                        .Set<JobCompensationDescriptorEntity>()
                        .AsNoTracking()
                        .Where(d => ((IEnumerable<Guid>)ids).Contains(d.WorkflowId))
                        .Select(d => new
                        {
                            d.WorkflowId,
                            d.State,
                            d.UndoJobId,
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    foreach (var d in descriptors)
                    {
                        if (d.State == JobCompensationDescriptorState.Skipped)
                        {
                            waivedCounts[d.WorkflowId] = waivedCounts.GetValueOrDefault(d.WorkflowId) + 1;
                        }
                    }

                    var scheduledUndoIds = descriptors
                        .Where(static d =>
                            d.State == JobCompensationDescriptorState.Scheduled && d.UndoJobId is not null
                        )
                        .Select(static d => d.UndoJobId!.Value)
                        .ToArray();

                    if (scheduledUndoIds.Length > 0)
                    {
                        var failedByWorkflow = await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x =>
                                ((IEnumerable<Guid>)scheduledUndoIds).Contains(x.Id)
                                && x.WorkflowId != null
                                && (
                                    x.Status == JobStatus.Failed
                                    || x.Status == JobStatus.Cancelled
                                    || x.Status == JobStatus.Skipped
                                )
                            )
                            .GroupBy(x => x.WorkflowId!.Value)
                            .Select(g => new { WorkflowId = g.Key, Count = g.Count() })
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                        foreach (var entry in failedByWorkflow)
                        {
                            failedCounts[entry.WorkflowId] = entry.Count;
                        }
                    }
                }

                var items = new JobWorkflowListItem[instances.Length];
                for (var i = 0; i < instances.Length; i++)
                {
                    var inst = instances[i];
                    items[i] = new JobWorkflowListItem
                    {
                        Id = inst.Id,
                        Name = inst.Name,
                        RootFunction = inst.RootFunction,
                        Status = inst.Status,
                        EndReason = inst.EndReason,
                        DeadlineAt = inst.DeadlineAt,
                        Revision = inst.Revision,
                        TenantId = inst.TenantId,
                        CorrelationId = inst.CorrelationId,
                        CreatedAt = inst.CreatedAt,
                        CompletedAt = inst.CompletedAt,
                        ChangedAt = inst.ChangedAt,
                        CurrentCompensationRound = inst.CurrentCompensationRound,
                        FailedCompensationCount = failedCounts.GetValueOrDefault(inst.Id),
                        WaivedCompensationCount = waivedCounts.GetValueOrDefault(inst.Id),
                    };
                }

                return items;
            },
            cancellationToken
        );
    }

    public Task<JobRunCount> CountWorkflowsByStatusAsync(
        JobWorkflowStatus status,
        int cap = JobRunCount.DefaultCap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(cap);

        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return JobRunCount.Of(0, cap);
                }

                var query = dbContext.Set<JobWorkflowInstanceEntity>().AsNoTracking().Where(x => x.Status == status);

                var count =
                    cap == int.MaxValue
                        ? await query.LongCountAsync(ct).ConfigureAwait(false)
                        : await query.Take(cap + 1).LongCountAsync(ct).ConfigureAwait(false);

                return JobRunCount.Of(count, cap);
            },
            cancellationToken
        );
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

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobWorkflowCompensationItem>>(
            async (dbContext, ct) =>
            {
                if (!_IsCompensationDescriptorsMapped(dbContext))
                {
                    return [];
                }

                var query = dbContext
                    .Set<JobCompensationDescriptorEntity>()
                    .AsNoTracking()
                    .Where(d => d.WorkflowId == workflowId);

                if (failedOnly)
                {
                    var jobs = dbContext.Set<TTimeJob>().AsNoTracking();
                    query = query.Where(d =>
                        d.State == JobCompensationDescriptorState.Scheduled
                        && d.UndoJobId != null
                        && jobs.Any(j =>
                            j.Id == d.UndoJobId.Value
                            && (
                                j.Status == JobStatus.Failed
                                || j.Status == JobStatus.Cancelled
                                || j.Status == JobStatus.Skipped
                            )
                        )
                    );
                }

                if (afterStepId is { } cursorStep && afterOrdinal is { } cursorOrdinal)
                {
                    query = query.Where(d =>
                        d.StepId.CompareTo(cursorStep) > 0 || (d.StepId == cursorStep && d.Ordinal > cursorOrdinal)
                    );
                }

                var descriptors = await query
                    .OrderBy(d => d.StepId)
                    .ThenBy(d => d.Ordinal)
                    .Take(limit)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                if (descriptors.Length == 0)
                {
                    return [];
                }

                var stepIds = descriptors.Select(static d => d.StepId).Distinct().ToArray();
                var undoIds = descriptors
                    .Where(static d => d.UndoJobId is not null)
                    .Select(static d => d.UndoJobId!.Value)
                    .Distinct()
                    .ToArray();

                var allNeededIds = undoIds.Length == 0 ? stepIds : [.. stepIds, .. undoIds];
                var jobInfoById = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => ((IEnumerable<Guid>)allNeededIds).Contains(x.Id))
                    .Select(x => new
                    {
                        x.Id,
                        x.StepName,
                        x.Status,
                        x.RetryCount,
                        x.CompensationRound,
                        x.FailureFingerprint,
                        x.ExceptionMessage,
                        x.ExecutedAt,
                    })
                    .ToDictionaryAsync(static x => x.Id, ct)
                    .ConfigureAwait(false);

                var items = new JobWorkflowCompensationItem[descriptors.Length];
                for (var i = 0; i < descriptors.Length; i++)
                {
                    var d = descriptors[i];
                    jobInfoById.TryGetValue(d.StepId, out var stepInfo);
                    var undoInfo = d.UndoJobId is { } uid && jobInfoById.TryGetValue(uid, out var u) ? u : null;

                    items[i] = new JobWorkflowCompensationItem
                    {
                        DescriptorId = d.Id,
                        WorkflowId = d.WorkflowId,
                        StepId = d.StepId,
                        StepName = stepInfo?.StepName,
                        UndoJobId = d.UndoJobId,
                        Ordinal = d.Ordinal,
                        Round = undoInfo?.CompensationRound,
                        IsStatic = d.IsStatic,
                        IsArmed = d.IsArmed,
                        Function = d.Function,
                        ContractVersion = d.ContractVersion,
                        State = d.State,
                        UndoStatus = undoInfo?.Status,
                        Retries = d.Retries,
                        RetryCount = undoInfo?.RetryCount ?? 0,
                        FailureFingerprint = undoInfo?.FailureFingerprint,
                        ExceptionMessage = undoInfo?.ExceptionMessage,
                        WaivedBy = d.WaivedBy,
                        WaivedReason = d.WaivedReason,
                        WaivedAt = d.WaivedAt,
                        CreatedAt = d.CreatedAt,
                        ExecutedAt = undoInfo?.ExecutedAt,
                    };
                }

                return items;
            },
            cancellationToken
        );
    }

    private readonly record struct DispatchGraceCandidate(
        Guid Id,
        Guid WorkflowId,
        string Function,
        Guid? JoinId,
        Guid? ParentId,
        string? LeaseHolder
    );

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct WorkflowPurgeCandidate(Guid Id, long Revision, DateTimeOffset PurgeAfter);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LockedPurgeRow(
        Guid Id,
        Guid? ParentId,
        JobStatus Status,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt,
        bool HasBusinessKey
    );
}
