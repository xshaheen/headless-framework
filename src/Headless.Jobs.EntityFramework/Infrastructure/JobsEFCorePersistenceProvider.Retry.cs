// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Microsoft.EntityFrameworkCore;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock when needed.
namespace Headless.Jobs.Infrastructure;

// Forward workflow retry (RetryWorkflowAsync) for relational providers (PostgreSQL, SQL Server, portable EF/SQLite).
// Lock order invariant (matching Cancel, Repair, Signal, Delete, and Purge):
//   Level 1: WorkflowInstances row
//   Level 2: non-completion TimeJobs rows of the workflow in ascending Id order (indexed seek under UPDLOCK)
//   Level 3: completion TimeJobs row(s) in ascending Id order (indexed seek under UPDLOCK)
//   Level 4: owned details in stable key order (JobCompensationDescriptors by (StepId, Ordinal), JobSignalKeys by (ScopeKey, SignalName, Occurrence))
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    // Test seams: invoked inside RetryWorkflowAsync on each transaction attempt so integration tests can
    // deterministically inject concurrent races, deadlocks, and mid-reset failures. Null in production.
    internal Func<int, Task>? OnRetryWorkflowBeforeMemberLock { get; set; }

    internal Func<int, Task>? OnRetryWorkflowBeforeCommit { get; set; }

    public async Task<WorkflowRepairResult> RetryWorkflowAsync(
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
                async (attempt, markCommitStarted, retry, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    // Level 1: lock WorkflowInstances row first, serializing against PurgeExpiredWorkflowsAsync,
                    // CancelWorkflowAsync, CompleteWorkflowAsync, and concurrent retries.
                    var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, ct).ConfigureAwait(false);
                    if (instance is null)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    if (!JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant))
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    if (
                        instance.Status != JobWorkflowStatus.Failed
                        || instance.EndReason != JobWorkflowEndReason.Failure
                        || instance.Revision != repair.ExpectedRevision
                    )
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    // Fast refusal before taking member/detail locks if the deadline has already passed.
                    var preLockNow = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    if (instance.DeadlineAt is { } preLockDeadlineAt && preLockNow >= preLockDeadlineAt)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    if (OnRetryWorkflowBeforeMemberLock is { } beforeMemberLock)
                    {
                        await beforeMemberLock(retry).ConfigureAwait(false);
                    }

                    // Level 2: lock every non-completion TimeJobs row of this workflow in ascending Id order.
                    var lockedMembers = await _LockWorkflowMembersForRetryAsync(dbContext, workflowId, ct)
                        .ConfigureAwait(false);
                    if (lockedMembers.Count == 0)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var hasWaits = false;
                    for (var i = 0; i < lockedMembers.Count; i++)
                    {
                        var member = lockedMembers[i];
                        if (
                            member.CompensationForStepId is not null
                            || !ChainRunConditionRules.IsTerminal(member.Status)
                        )
                        {
                            return WorkflowRepairResult.Refused;
                        }

                        if (JobContract.IsWorkflowWaitFunction(member.Function))
                        {
                            hasWaits = true;
                        }
                    }

                    // Level 3: lock completion row(s) after non-completion members.
                    var completionRows = await _LockWorkflowCompletionRowsForRetryAsync(dbContext, workflowId, ct)
                        .ConfigureAwait(false);
                    if (completionRows.Count == 0)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    for (var i = 0; i < completionRows.Count; i++)
                    {
                        if (!ChainRunConditionRules.IsTerminal(completionRows[i].Status))
                        {
                            return WorkflowRepairResult.Refused;
                        }
                    }

                    // Level 4: lock owned details in stable key order (descriptors by (StepId, Ordinal), signal keys
                    // by (ScopeKey, SignalName, Occurrence)).
                    if (_IsCompensationDescriptorsMapped(dbContext))
                    {
                        var hasArmedOrNonPending = await _LockAndCheckArmedDescriptorsForRetryAsync(
                                dbContext,
                                workflowId,
                                ct
                            )
                            .ConfigureAwait(false);
                        if (hasArmedOrNonPending)
                        {
                            return WorkflowRepairResult.Refused;
                        }
                    }

                    Dictionary<Guid, JobSignalKeyState>? signalStates = null;
                    if (hasWaits && _IsSignalKeysMapped(dbContext))
                    {
                        signalStates = await _LockWorkflowSignalKeyStatesForRetryAsync(dbContext, workflowId, ct)
                            .ConfigureAwait(false);
                    }

                    // Authoritative post-lock store clock read: re-check the deadline after all lock waits so a
                    // deadline that elapsed while waiting on row locks refuses cleanly instead of reopening.
                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    if (instance.DeadlineAt is { } deadlineAt && now >= deadlineAt)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var byId = new Dictionary<Guid, LockedRetryMember>(lockedMembers.Count);
                    var retryMembers = new List<WorkflowRetryMember>(lockedMembers.Count);

                    for (var i = 0; i < lockedMembers.Count; i++)
                    {
                        var member = lockedMembers[i];
                        var leaseLive = member.LeaseState == RowLeaseState.Active && member.LeaseExpiresAt > now;
                        if (leaseLive)
                        {
                            return WorkflowRepairResult.Refused;
                        }

                        byId[member.Id] = member;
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
                    }

                    for (var i = 0; i < completionRows.Count; i++)
                    {
                        var completion = completionRows[i];
                        if (completion.LeaseState == RowLeaseState.Active && completion.LeaseExpiresAt > now)
                        {
                            return WorkflowRepairResult.Refused;
                        }
                    }

                    // Compute the causal frontier and validate every refusal rule strictly against the locked rows.
                    var plan = JobWorkflowOutcomeEvaluator.PlanRetry(retryMembers, signalStates);
                    if (!plan.CanRetry)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var frontierSet = new HashSet<Guid>(plan.FrontierRootIds);
                    var selectedSet = new HashSet<Guid>(plan.SelectedIds);
                    var nowUtc = now.UtcDateTime;

                    var frontierIds = new List<Guid>(plan.FrontierRootIds.Count);
                    var futureAuthoredIds = new List<Guid>();
                    var immediateTimedIds = new List<Guid>();
                    var untimedOrWaitIds = new List<Guid>();

                    for (var i = 0; i < plan.SelectedIds.Count; i++)
                    {
                        var id = plan.SelectedIds[i];
                        var member = byId[id];

                        if (frontierSet.Contains(id))
                        {
                            frontierIds.Add(id);
                        }
                        else if (JobContract.IsWorkflowWaitFunction(member.Function))
                        {
                            untimedOrWaitIds.Add(id);
                        }
                        else if (member.AuthoredExecutionTime is { } authored)
                        {
                            if (authored > nowUtc)
                            {
                                futureAuthoredIds.Add(id);
                            }
                            else
                            {
                                immediateTimedIds.Add(id);
                            }
                        }
                        else if (member.JoinId is not null || member.JoinPolicy is not null)
                        {
                            immediateTimedIds.Add(id);
                        }
                        else
                        {
                            untimedOrWaitIds.Add(id);
                        }
                    }

                    // Apply all member resets in bounded chunks while holding Levels 1-4 locks.
                    if (frontierIds.Count > 0)
                    {
                        await _ResetRetryRowsAsync(
                                dbContext,
                                frontierIds,
                                now,
                                executionTimeMode: RetryExecutionTimeMode.Now,
                                eligibleAt: now,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    if (futureAuthoredIds.Count > 0)
                    {
                        await _ResetRetryRowsAsync(
                                dbContext,
                                futureAuthoredIds,
                                now,
                                executionTimeMode: RetryExecutionTimeMode.KeepAuthored,
                                eligibleAt: null,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    if (immediateTimedIds.Count > 0)
                    {
                        await _ResetRetryRowsAsync(
                                dbContext,
                                immediateTimedIds,
                                now,
                                executionTimeMode: RetryExecutionTimeMode.Now,
                                eligibleAt: null,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    if (untimedOrWaitIds.Count > 0)
                    {
                        await _ResetRetryRowsAsync(
                                dbContext,
                                untimedOrWaitIds,
                                now,
                                executionTimeMode: RetryExecutionTimeMode.Null,
                                eligibleAt: null,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    // Advance the root change token even when the root step itself stayed outside the reset set.
                    if (!selectedSet.Contains(workflowId))
                    {
                        await dbContext
                            .Set<TTimeJob>()
                            .Where(x => x.Id == workflowId)
                            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), ct)
                            .ConfigureAwait(false);
                    }

                    // Reset completion row(s) due now.
                    var completionIds = new List<Guid>(completionRows.Count);
                    for (var i = 0; i < completionRows.Count; i++)
                    {
                        completionIds.Add(completionRows[i].Id);
                    }

                    await _ResetRetryRowsAsync(
                            dbContext,
                            completionIds,
                            now,
                            executionTimeMode: RetryExecutionTimeMode.Now,
                            eligibleAt: null,
                            ct
                        )
                        .ConfigureAwait(false);

                    var nextRev = instance.Revision + 1;
                    var updated = await _UpdateWorkflowInstanceStateInTxAsync(
                            dbContext,
                            workflowId,
                            expectedStatus: JobWorkflowStatus.Failed,
                            newStatus: JobWorkflowStatus.Running,
                            endReason: null,
                            currentRound: 0,
                            nextRevision: nextRev,
                            finalize: false,
                            cancellationToken: ct,
                            clearFinalStamps: true,
                            expectedRevision: repair.ExpectedRevision
                        )
                        .ConfigureAwait(false);
                    if (!updated)
                    {
                        return WorkflowRepairResult.Refused;
                    }

                    var diagnostics = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Reset {plan.SelectedIds.Count} step(s) from {plan.FrontierRootIds.Count} frontier root(s)."
                    );

                    await _AppendWorkflowEventInTxAsync(
                            dbContext,
                            workflowId,
                            nextRev,
                            JobWorkflowEventKind.WorkflowRetried,
                            JobWorkflowStatus.Running,
                            endReason: null,
                            now,
                            actor: repair.Actor,
                            reason: repair.Reason,
                            diagnostics: diagnostics,
                            cancellationToken: ct
                        )
                        .ConfigureAwait(false);

                    await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);

                    if (OnRetryWorkflowBeforeCommit is { } beforeCommit)
                    {
                        await beforeCommit(retry).ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowRepairResult
                    {
                        Accepted = true,
                        WakeScheduler = true,
                        RootFunction = instance.RootFunction,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<bool> _CanOfferWorkflowRetryReadOnlyAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var members = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function != JobContract.WorkflowCompletionFunction
                && x.CompensationForStepId == null
            )
            .Select(x => new WorkflowRetryMember
            {
                Id = x.Id,
                ParentId = x.ParentId,
                RunCondition = x.RunCondition,
                JoinId = x.JoinId,
                JoinPolicy = x.JoinPolicy,
                Status = x.Status,
                SkippedReason = x.SkippedReason,
                FailureFingerprint = x.FailureFingerprint,
                Function = x.Function,
                WaitArmedAt = x.WaitArmedAt,
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        if (members.Length == 0)
        {
            return false;
        }

        Dictionary<Guid, JobSignalKeyState>? signalStates = null;
        if (
            Array.Exists(members, static m => JobContract.IsWorkflowWaitFunction(m.Function))
            && _IsSignalKeysMapped(dbContext)
        )
        {
            var keys = await dbContext
                .Set<JobSignalKeyEntity>()
                .AsNoTracking()
                .Where(k => k.WorkflowId != null && k.WorkflowId == workflowId && k.OwnerJobId != null)
                .Select(k => new { OwnerJobId = k.OwnerJobId!.Value, k.State })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            signalStates = new Dictionary<Guid, JobSignalKeyState>(keys.Length);
            for (var i = 0; i < keys.Length; i++)
            {
                signalStates[keys[i].OwnerJobId] = keys[i].State;
            }
        }

        return JobWorkflowOutcomeEvaluator.PlanRetry(members, signalStates).CanRetry;
    }

    private static async Task _ResetRetryRowsAsync(
        TDbContext dbContext,
        List<Guid> ids,
        DateTimeOffset now,
        RetryExecutionTimeMode executionTimeMode,
        DateTimeOffset? eligibleAt,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TTimeJob>();
        var nowUtc = now.UtcDateTime;

        foreach (var chunk in ids.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var query = jobs.Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id));

            switch (executionTimeMode)
            {
                case RetryExecutionTimeMode.Now:
                    await query
                        .ExecuteUpdateAsync(
                            setters =>
                                _SetRetryBaseFields(setters, now, eligibleAt)
                                    .SetProperty(x => x.ExecutionTime, (DateTime?)nowUtc),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    break;

                case RetryExecutionTimeMode.KeepAuthored:
                    await query
                        .ExecuteUpdateAsync(
                            setters =>
                                _SetRetryBaseFields(setters, now, eligibleAt)
                                    .SetProperty(x => x.ExecutionTime, x => x.AuthoredExecutionTime),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    break;

                case RetryExecutionTimeMode.Null:
                    await query
                        .ExecuteUpdateAsync(
                            setters =>
                                _SetRetryBaseFields(setters, now, eligibleAt)
                                    .SetProperty(x => x.ExecutionTime, (DateTime?)null),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    break;
            }
        }
    }

    private static Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<TTimeJob> _SetRetryBaseFields(
        Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<TTimeJob> setters,
        DateTimeOffset now,
        DateTimeOffset? eligibleAt
    ) =>
        setters
            .SetChangedAt()
            .SetProperty(x => x.Status, JobStatus.Idle)
            .SetProperty(x => x.CancelRequested, valueExpression: false)
            .SetProperty(x => x.CancelRequestedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.ExecutedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.ElapsedTime, 0L)
            .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.ProgressPercent, (double?)null)
            .SetProperty(x => x.ProgressMessage, (string?)null)
            .SetProperty(x => x.ProgressUpdatedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.ExceptionMessage, (string?)null)
            .SetProperty(x => x.FailureFingerprint, (string?)null)
            .SetProperty(x => x.SkippedReason, (string?)null)
            .SetProperty(x => x.SelectedDecisionPath, (string?)null)
            .SetProperty(x => x.WaitArmedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.RetryCount, 0)
            .SetProperty(x => x.IncompatibleBackoffUntil, (DateTimeOffset?)null)
            .ResetLeaseForWorkflowRetry()
            .SetProperty(x => x.EligibleAt, eligibleAt)
            .SetProperty(x => x.UpdatedAt, now);

    private static async Task<List<LockedRetryMember>> _LockWorkflowMembersForRetryAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlServer = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

        if (!isPostgres && !isSqlServer)
        {
            return await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x =>
                    x.WorkflowId != null
                    && x.WorkflowId == workflowId
                    && x.Function != JobContract.WorkflowCompletionFunction
                )
                .OrderBy(x => x.Id)
                .Select(x => new LockedRetryMember(
                    x.Id,
                    x.ParentId,
                    x.RunCondition,
                    x.JoinId,
                    x.JoinPolicy,
                    x.Status,
                    x.SkippedReason,
                    x.FailureFingerprint,
                    x.Function,
                    x.WaitArmedAt,
                    x.AuthoredExecutionTime,
                    x.CompensationForStepId,
                    x.Lease.State,
                    x.Lease.ExpiresAt
                ))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        string sql;
        if (isPostgres)
        {
            sql = $"""
                SELECT {mapping.Id}, {mapping.ParentId}, {mapping.RunCondition}, {mapping.JoinId}, {mapping.JoinPolicy},
                       {mapping.Status}, {mapping.SkippedReason}, {mapping.FailureFingerprint}, {mapping.Function},
                       {mapping.WaitArmedAt}, {mapping.AuthoredExecutionTime}, {mapping.CompensationForStepId},
                       {mapping.Lease.State}, {mapping.Lease.ExpiresAt}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} <> @completionFunction
                ORDER BY {mapping.Id}
                FOR UPDATE
                """;
        }
        else
        {
            var hint = mapping.WorkflowIdIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK, ROWLOCK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.Id}, {mapping.ParentId}, {mapping.RunCondition}, {mapping.JoinId}, {mapping.JoinPolicy},
                       {mapping.Status}, {mapping.SkippedReason}, {mapping.FailureFingerprint}, {mapping.Function},
                       {mapping.WaitArmedAt}, {mapping.AuthoredExecutionTime}, {mapping.CompensationForStepId},
                       {mapping.Lease.State}, {mapping.Lease.ExpiresAt}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} <> @completionFunction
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

        var rows = new List<LockedRetryMember>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            Guid? parentId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetGuid(1);
            RunCondition? runCondition = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? null
                : Enum.Parse<RunCondition>(reader.GetString(2), ignoreCase: false);
            Guid? joinId = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetGuid(3);
            JoinPolicy? joinPolicy = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                ? null
                : Enum.Parse<JoinPolicy>(reader.GetString(4), ignoreCase: false);
            var status = Enum.Parse<JobStatus>(reader.GetString(5), ignoreCase: false);
            var skippedReason = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(6);
            var failureFingerprint = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(7);
            var function = reader.GetString(8);
            DateTimeOffset? waitArmedAt = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(9, cancellationToken).ConfigureAwait(false);
            DateTime? authoredExecutionTime = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false)
                ? null
                : DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc);
            Guid? compensationForStepId = await reader.IsDBNullAsync(11, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetGuid(11);
            var leaseState = (RowLeaseState)reader.GetInt16(12);
            DateTimeOffset? leaseExpiresAt = await reader.IsDBNullAsync(13, cancellationToken).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(13, cancellationToken).ConfigureAwait(false);

            rows.Add(
                new LockedRetryMember(
                    id,
                    parentId,
                    runCondition,
                    joinId,
                    joinPolicy,
                    status,
                    skippedReason,
                    failureFingerprint,
                    function,
                    waitArmedAt,
                    authoredExecutionTime,
                    compensationForStepId,
                    leaseState,
                    leaseExpiresAt
                )
            );
        }

        return rows;
    }

    private static async Task<List<LockedRetryCompletionRow>> _LockWorkflowCompletionRowsForRetryAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlServer = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

        if (!isPostgres && !isSqlServer)
        {
            return await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x =>
                    x.WorkflowId != null
                    && x.WorkflowId == workflowId
                    && x.Function == JobContract.WorkflowCompletionFunction
                )
                .OrderBy(x => x.Id)
                .Select(x => new LockedRetryCompletionRow(x.Id, x.Status, x.Lease.State, x.Lease.ExpiresAt))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        string sql;
        if (isPostgres)
        {
            sql = $"""
                SELECT {mapping.Id}, {mapping.Status}, {mapping.Lease.State}, {mapping.Lease.ExpiresAt}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} = @completionFunction
                ORDER BY {mapping.Id}
                FOR UPDATE
                """;
        }
        else
        {
            var hint = mapping.WorkflowIdIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK, ROWLOCK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.Id}, {mapping.Status}, {mapping.Lease.State}, {mapping.Lease.ExpiresAt}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} = @completionFunction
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

        var rows = new List<LockedRetryCompletionRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var status = Enum.Parse<JobStatus>(reader.GetString(1), ignoreCase: false);
            var leaseState = (RowLeaseState)reader.GetInt16(2);
            DateTimeOffset? leaseExpiresAt = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken).ConfigureAwait(false);

            rows.Add(new LockedRetryCompletionRow(id, status, leaseState, leaseExpiresAt));
        }

        return rows;
    }

    private static async Task<bool> _LockAndCheckArmedDescriptorsForRetryAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlServer = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

        if (!isPostgres && !isSqlServer)
        {
            return await dbContext
                .Set<JobCompensationDescriptorEntity>()
                .AsNoTracking()
                .Where(d =>
                    d.WorkflowId == workflowId && (d.IsArmed || d.State != JobCompensationDescriptorState.Pending)
                )
                .AnyAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var mapping = JobCompensationDescriptorRelationalMapping.Create(dbContext);
        string sql;
        if (isPostgres)
        {
            sql = $"""
                SELECT {mapping.IsArmed}, {mapping.State}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} = @workflowId
                ORDER BY {mapping.StepId}, {mapping.Ordinal}
                FOR UPDATE
                """;
        }
        else
        {
            var hint = mapping.WorkflowIdStepOrdinalIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK, ROWLOCK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.IsArmed}, {mapping.State}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} = @workflowId
                ORDER BY {mapping.StepId}, {mapping.Ordinal}
                """;
        }

        await using var command = JobsLeaseRows.Connection(dbContext).CreateCommand();
        command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(command, "workflowId", workflowId, DbType.Guid);

        var hasArmedOrNonPending = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var isArmed = reader.GetBoolean(0);
            var state = Enum.Parse<JobCompensationDescriptorState>(reader.GetString(1), ignoreCase: false);
            if (isArmed || state != JobCompensationDescriptorState.Pending)
            {
                hasArmedOrNonPending = true;
            }
        }

        return hasArmedOrNonPending;
    }

    private static async Task<Dictionary<Guid, JobSignalKeyState>> _LockWorkflowSignalKeyStatesForRetryAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlServer = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);

        if (!isPostgres && !isSqlServer)
        {
            var portable = await dbContext
                .Set<JobSignalKeyEntity>()
                .AsNoTracking()
                .Where(k => k.WorkflowId != null && k.WorkflowId == workflowId && k.OwnerJobId != null)
                .OrderBy(k => k.ScopeKey)
                .ThenBy(k => k.SignalName)
                .ThenBy(k => k.Occurrence)
                .Select(k => new { OwnerJobId = k.OwnerJobId!.Value, k.State })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            var map = new Dictionary<Guid, JobSignalKeyState>(portable.Length);
            for (var i = 0; i < portable.Length; i++)
            {
                map[portable[i].OwnerJobId] = portable[i].State;
            }

            return map;
        }

        var mapping = JobSignalKeyRelationalMapping.Create(dbContext);
        string sql;
        if (isPostgres)
        {
            sql = $"""
                SELECT {mapping.OwnerJobId}, {mapping.State}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                ORDER BY {mapping.ScopeKey}, {mapping.SignalName}, {mapping.Occurrence}
                FOR UPDATE
                """;
        }
        else
        {
            var hint = mapping.WorkflowIdIndex is { } index
                ? $"WITH (UPDLOCK, INDEX({index}), FORCESEEK, ROWLOCK)"
                : "WITH (UPDLOCK, ROWLOCK)";
            sql = $"""
                SELECT {mapping.OwnerJobId}, {mapping.State}
                FROM {mapping.Table} {hint}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                ORDER BY {mapping.ScopeKey}, {mapping.SignalName}, {mapping.Occurrence}
                """;
        }

        await using var command = JobsLeaseRows.Connection(dbContext).CreateCommand();
        command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(command, "workflowId", workflowId, DbType.Guid);

        var states = new Dictionary<Guid, JobSignalKeyState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var ownerJobId = reader.GetGuid(0);
            var state = Enum.Parse<JobSignalKeyState>(reader.GetString(1), ignoreCase: false);
            states[ownerJobId] = state;
        }

        return states;
    }

    private enum RetryExecutionTimeMode
    {
        Now,
        KeepAuthored,
        Null,
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LockedRetryMember(
        Guid Id,
        Guid? ParentId,
        RunCondition? RunCondition,
        Guid? JoinId,
        JoinPolicy? JoinPolicy,
        JobStatus Status,
        string? SkippedReason,
        string? FailureFingerprint,
        string Function,
        DateTimeOffset? WaitArmedAt,
        DateTime? AuthoredExecutionTime,
        Guid? CompensationForStepId,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt
    );

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LockedRetryCompletionRow(
        Guid Id,
        JobStatus Status,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt
    );
}
