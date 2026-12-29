// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs;

/// <summary>Operator retry of a failed workflow: its failure frontier and everything that depends on it run again.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    /// <summary>Test seam invoked with the attempt index once the instance is locked, before its members are.</summary>
    internal Func<int, Task>? OnRetryWorkflowBeforeMemberLock { get; set; }

    /// <summary>Test seam invoked with the attempt index after every write, before the commit.</summary>
    internal Func<int, Task>? OnRetryWorkflowBeforeCommit { get; set; }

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

        var attempts = 0;

        return _runner.TransactionAsync(
            "jobs.retry-workflow",
            (session, ct) =>
                _RetryWorkflowAsync(session, workflowId, repair, callerTenantId, rejectCrossTenant, attempts++, ct),
            cancellationToken
        );
    }

    /// <summary>Whether a retry of the workflow would be accepted as far as its members and signals decide it.</summary>
    internal static async Task<bool> CanOfferWorkflowRetryAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.TimeJobs;

        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ParentId}, {table.RunCondition}, {table.JoinId}, {table.JoinPolicy}, "
                + $"{table.Status}, {table.SkippedReason}, {table.FailureFingerprint}, {table.Function}, "
                + $"{table.WaitArmedAt} FROM {table.Sql} "
                + $"WHERE {table.WorkflowId} IS NOT NULL AND {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} <> @completion AND {table.CompensationForStepId} IS NULL"
        );
        command.Guid("workflowId", workflowId).Text("completion", JobContract.WorkflowCompletionFunction);

        var members = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new WorkflowRetryMember
                    {
                        Id = row.Guid(),
                        ParentId = row.NullableGuid(),
                        RunCondition = row.NullableEnum<RunCondition>(),
                        JoinId = row.NullableGuid(),
                        JoinPolicy = row.NullableEnum<JoinPolicy>(),
                        Status = row.Enum<JobStatus>(),
                        SkippedReason = row.NullableString(),
                        FailureFingerprint = row.NullableString(),
                        Function = row.String(),
                        WaitArmedAt = row.NullableInstant(),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (members.Count == 0)
        {
            return false;
        }

        Dictionary<Guid, JobSignalKeyState>? signalStates = null;

        if (members.Exists(static member => JobContract.IsWorkflowWaitFunction(member.Function)))
        {
            signalStates = await _ReadRetrySignalStatesAsync(session, workflowId, lockRows: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return JobWorkflowOutcomeEvaluator.PlanRetry([.. members], signalStates).CanRetry;
    }

    // Reopening a recurring workflow puts its definition back in flight, so Skip judges it like a firing. The
    // definition is locked before the instance, in the order a firing takes them.
    private async Task<bool> _RetryWouldOverlapAsync(
        JobsSession session,
        Guid workflowId,
        bool holdDefinition,
        CancellationToken cancellationToken
    )
    {
        var instances = Tables.WorkflowInstances;
        await using var command = session.Command(
            $"SELECT {instances.CronJobId} FROM {instances.Sql} WHERE {instances.Id} = @id"
        );
        var owners = await command
            .Guid("id", workflowId)
            .ReadAsync(static reader => new JobsRowReader(reader).NullableGuid(), cancellationToken)
            .ConfigureAwait(false);

        if (owners.Count == 0 || owners[0] is not { } cronJobId)
        {
            return false;
        }

        if (
            holdDefinition
            && await _CronHoldDefinitionAsync(session, cronJobId, cancellationToken).ConfigureAwait(false) is null
        )
        {
            return false;
        }

        var definition = await _CronReadByIdAsync(session, cronJobId, cancellationToken).ConfigureAwait(false);

        return definition is not null
            && CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
            && (
                await _CronHasUnfinishedAsync(session, cronJobId, except: null, cancellationToken).ConfigureAwait(false)
                || await _HasUnfinishedRecurringWorkflowAsync(session, cronJobId, cancellationToken)
                    .ConfigureAwait(false)
            );
    }

    // Every refusal returns before the first write, so committing a refused attempt changes nothing.
    private async Task<WorkflowRepairResult> _RetryWorkflowAsync(
        JobsSession session,
        Guid workflowId,
        JobWorkflowRepair repair,
        string? callerTenantId,
        bool rejectCrossTenant,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        if (
            await _RetryWouldOverlapAsync(session, workflowId, holdDefinition: true, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return WorkflowRepairResult.Refused;
        }

        var instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

        if (
            instance is null
            || !JobContract.IsWorkflowTenantAllowed(instance.TenantId, callerTenantId, rejectCrossTenant)
            || instance.Status != JobWorkflowStatus.Failed
            || instance.EndReason != JobWorkflowEndReason.Failure
            || instance.Revision != repair.ExpectedRevision
        )
        {
            return WorkflowRepairResult.Refused;
        }

        var lockedAt = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (instance.DeadlineAt <= lockedAt)
        {
            return WorkflowRepairResult.Refused;
        }

        if (OnRetryWorkflowBeforeMemberLock is { } beforeMemberLock)
        {
            await beforeMemberLock(attempt).ConfigureAwait(false);
        }

        // Members, completion rows, compensation descriptors, then signal keys: the order every workflow writer locks in.
        var members = await _LockRetryRowsAsync(session, workflowId, completionRows: false, cancellationToken)
            .ConfigureAwait(false);

        if (
            members.Count == 0
            || members.Exists(static member =>
                member.CompensationForStepId is not null || !ChainRunConditionRules.IsTerminal(member.Status)
            )
        )
        {
            return WorkflowRepairResult.Refused;
        }

        var completionRows = await _LockRetryRowsAsync(session, workflowId, completionRows: true, cancellationToken)
            .ConfigureAwait(false);

        if (
            completionRows.Count == 0
            || completionRows.Exists(static row => !ChainRunConditionRules.IsTerminal(row.Status))
            || !await _LockRetryDescriptorsAsync(session, workflowId, cancellationToken).ConfigureAwait(false)
        )
        {
            return WorkflowRepairResult.Refused;
        }

        var signalStates = members.Exists(static member => JobContract.IsWorkflowWaitFunction(member.Function))
            ? await _ReadRetrySignalStatesAsync(session, workflowId, lockRows: true, cancellationToken)
                .ConfigureAwait(false)
            : null;

        // Read again: the locks above can wait, and both the deadline and a lease are judged at the time of the writes.
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        bool hasLiveLease(RetryRow row) => row.LeaseState == RowLeaseState.Active && row.LeaseExpiresAt > now;

        if (instance.DeadlineAt <= now || members.Exists(hasLiveLease) || completionRows.Exists(hasLiveLease))
        {
            return WorkflowRepairResult.Refused;
        }

        var plan = JobWorkflowOutcomeEvaluator.PlanRetry(
            [
                .. members.Select(static member => new WorkflowRetryMember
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
                }),
            ],
            signalStates
        );

        if (!plan.CanRetry)
        {
            return WorkflowRepairResult.Refused;
        }

        var nextRevision = instance.Revision + 1;

        // The instance moves first: it is the one write that can still refuse.
        var updated = await session
            .UpdateInstanceStateAsync(
                workflowId,
                expectedStatus: JobWorkflowStatus.Failed,
                newStatus: JobWorkflowStatus.Running,
                endReason: null,
                currentRound: 0,
                nextRevision,
                finalize: false,
                now,
                cancellationToken,
                clearFinalStamps: true,
                expectedRevision: repair.ExpectedRevision
            )
            .ConfigureAwait(false);

        if (!updated)
        {
            return WorkflowRepairResult.Refused;
        }

        var selected = plan.SelectedIds.ToHashSet();
        var frontier = plan.FrontierRootIds.ToHashSet();
        var frontierIds = new List<Guid>();
        var keepAuthoredIds = new List<Guid>();
        var dueNowIds = new List<Guid>();
        var unscheduledIds = new List<Guid>();

        foreach (var member in members)
        {
            if (!selected.Contains(member.Id))
            {
                continue;
            }

            if (frontier.Contains(member.Id))
            {
                frontierIds.Add(member.Id);
            }
            else if (JobContract.IsWorkflowWaitFunction(member.Function))
            {
                unscheduledIds.Add(member.Id);
            }
            else if (member.AuthoredScheduledAt is { } authoredAt)
            {
                (authoredAt > now ? keepAuthoredIds : dueNowIds).Add(member.Id);
            }
            else if (member.JoinId is not null || member.JoinPolicy is not null)
            {
                dueNowIds.Add(member.Id);
            }
            else
            {
                unscheduledIds.Add(member.Id);
            }
        }

        await _ResetRetryRowsAsync(session, frontierIds, now, RetrySchedule.Now, now, cancellationToken)
            .ConfigureAwait(false);
        await _ResetRetryRowsAsync(
                session,
                keepAuthoredIds,
                now,
                RetrySchedule.Authored,
                eligibleAt: null,
                cancellationToken
            )
            .ConfigureAwait(false);
        await _ResetRetryRowsAsync(session, dueNowIds, now, RetrySchedule.Now, eligibleAt: null, cancellationToken)
            .ConfigureAwait(false);
        await _ResetRetryRowsAsync(
                session,
                unscheduledIds,
                now,
                RetrySchedule.None,
                eligibleAt: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The root's change marker carries the workflow to change readers even when the root step is not run again.
        if (!selected.Contains(workflowId))
        {
            var table = Tables.TimeJobs;
            var set = JobsRowSet.For(Tables, table);

            await using var command = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @id"
            );
            set.Bind(command);
            command.Guid("id", workflowId);
            await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        await _ResetRetryRowsAsync(
                session,
                [.. completionRows.Select(static row => row.Id)],
                now,
                RetrySchedule.Now,
                eligibleAt: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        await session
            .AppendEventAsync(
                new JobWorkflowEventEntity
                {
                    WorkflowId = workflowId,
                    Revision = nextRevision,
                    Kind = JobWorkflowEventKind.WorkflowRetried,
                    Status = JobWorkflowStatus.Running,
                    OccurredAt = now,
                    Actor = repair.Actor,
                    Reason = repair.Reason,
                    Diagnostics = string.Create(
                        CultureInfo.InvariantCulture,
                        $"Reset {plan.SelectedIds.Count} step(s) from {plan.FrontierRootIds.Count} frontier root(s)."
                    ),
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (OnRetryWorkflowBeforeCommit is { } beforeCommit)
        {
            await beforeCommit(attempt).ConfigureAwait(false);
        }

        return new WorkflowRepairResult
        {
            Accepted = true,
            WakeScheduler = true,
            RootFunction = instance.RootFunction,
        };
    }

    private static async Task<List<RetryRow>> _LockRetryRowsAsync(
        JobsSession session,
        Guid workflowId,
        bool completionRows,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.TimeJobs;
        var hint = session.Tables.IsSqlServer
            ? $" WITH (UPDLOCK, INDEX({table.WorkflowIdIndex}), FORCESEEK, ROWLOCK)"
            : string.Empty;
        var lockClause = session.Tables.IsPostgreSql ? " FOR UPDATE" : string.Empty;
        var comparison = completionRows ? "=" : "<>";

        await using var command = session.Command(
            $"SELECT {table.Id}, {table.ParentId}, {table.RunCondition}, {table.JoinId}, {table.JoinPolicy}, "
                + $"{table.Status}, {table.SkippedReason}, {table.FailureFingerprint}, {table.Function}, "
                + $"{table.WaitArmedAt}, {table.AuthoredScheduledAt}, {table.CompensationForStepId}, "
                + $"{table.LeaseState}, {table.LeaseExpiresAt} FROM {table.Sql}{hint} "
                + $"WHERE {table.WorkflowId} IS NOT NULL AND {table.WorkflowId} = @workflowId "
                + $"AND {table.Function} {comparison} @completion ORDER BY {table.Id}{lockClause}"
        );
        command.Guid("workflowId", workflowId).Text("completion", JobContract.WorkflowCompletionFunction);

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new RetryRow(
                        Id: row.Guid(),
                        ParentId: row.NullableGuid(),
                        RunCondition: row.NullableEnum<RunCondition>(),
                        JoinId: row.NullableGuid(),
                        JoinPolicy: row.NullableEnum<JoinPolicy>(),
                        Status: row.Enum<JobStatus>(),
                        SkippedReason: row.NullableString(),
                        FailureFingerprint: row.NullableString(),
                        Function: row.String(),
                        WaitArmedAt: row.NullableInstant(),
                        AuthoredScheduledAt: row.NullableInstant(),
                        CompensationForStepId: row.NullableGuid(),
                        LeaseState: (RowLeaseState)row.Int16(),
                        LeaseExpiresAt: row.NullableInstant()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Compensation that has started cannot be undone by running the forward steps again.
    private static async Task<bool> _LockRetryDescriptorsAsync(
        JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.CompensationDescriptors;
        var hint = session.Tables.IsSqlServer
            ? $" WITH (UPDLOCK, INDEX({table.WorkflowStepIndex}), FORCESEEK, ROWLOCK)"
            : string.Empty;
        var lockClause = session.Tables.IsPostgreSql ? " FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"SELECT {table.IsArmed}, {table.State} FROM {table.Sql}{hint} WHERE {table.WorkflowId} = @workflowId "
                + $"ORDER BY {table.StepId}, {table.Ordinal}{lockClause}"
        );
        command.Guid("workflowId", workflowId);

        // Reads every row, so every descriptor is locked whichever one refuses.
        var untouched = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return !row.Boolean()
                        && row.Enum<JobCompensationDescriptorState>() == JobCompensationDescriptorState.Pending;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return !untouched.Contains(item: false);
    }

    private static async Task<Dictionary<Guid, JobSignalKeyState>> _ReadRetrySignalStatesAsync(
        JobsSession session,
        Guid workflowId,
        bool lockRows,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.SignalKeys;
        var hint =
            lockRows && session.Tables.IsSqlServer
                ? $" WITH (UPDLOCK, INDEX({table.WorkflowIdIndex}), FORCESEEK, ROWLOCK)"
                : string.Empty;
        var lockClause = lockRows && session.Tables.IsPostgreSql ? " FOR UPDATE" : string.Empty;
        var order = lockRows ? $" ORDER BY {table.ScopeKey}, {table.SignalName}, {table.Occurrence}" : string.Empty;

        await using var command = session.Command(
            $"SELECT {table.OwnerJobId}, {table.State} FROM {table.Sql}{hint} "
                + $"WHERE {table.WorkflowId} IS NOT NULL AND {table.WorkflowId} = @workflowId{order}{lockClause}"
        );
        command.Guid("workflowId", workflowId);

        var keys = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (OwnerJobId: row.NullableGuid(), State: row.Enum<JobSignalKeyState>());
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var states = new Dictionary<Guid, JobSignalKeyState>(keys.Count);

        foreach (var (ownerJobId, state) in keys)
        {
            if (ownerJobId is { } owner)
            {
                states[owner] = state;
            }
        }

        return states;
    }

    private async Task _ResetRetryRowsAsync(
        JobsSession session,
        List<Guid> ids,
        DateTimeOffset now,
        RetrySchedule schedule,
        DateTimeOffset? eligibleAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var idle = _LeaseStateLiteral(RowLeaseState.Idle);
        var revoked = _LeaseStateLiteral(RowLeaseState.Revoked);

        foreach (var chunk in ids.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet
                .For(Tables, table)
                .Value(table.Status, static (command, name) => command.Enum(name, JobStatus.Idle))
                .Expression(table.CancelRequested, Tables.False)
                .Null(table.CancelRequestedAt)
                .Null(table.ExecutedAt)
                .Expression(table.ElapsedMilliseconds, "0")
                .Null(table.AttemptStartedAt)
                .Null(table.ProgressPercent)
                .Null(table.ProgressMessage)
                .Null(table.ProgressUpdatedAt)
                .Null(table.ExceptionMessage)
                .Null(table.FailureFingerprint)
                .Null(table.SkippedReason)
                .Null(table.SelectedDecisionPath)
                .Null(table.WaitArmedAt)
                .Expression(table.RetryCount, "0")
                .Null(table.IncompatibleBackoffUntil)
                // The generation is kept, so a late write from an earlier attempt is still fenced out.
                .Expression(table.LeaseState, $"CASE WHEN {table.LeaseGeneration} > 0 THEN {revoked} ELSE {idle} END")
                .Null(table.LeaseHolder)
                .Null(table.LeaseExpiresAt)
                .Expression(table.LeaseTakeoverCount, "0")
                .Value(table.EligibleAt, (command, name) => command.Instant(name, eligibleAt))
                .Value(table.UpdatedAt, (command, name) => command.Instant(name, now));

            _ = schedule switch
            {
                RetrySchedule.Now => set.Value(table.ScheduledAt, (command, name) => command.Instant(name, now)),
                RetrySchedule.Authored => set.Expression(table.ScheduledAt, table.AuthoredScheduledAt),
                _ => set.Null(table.ScheduledAt),
            };

            await using var update = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {set.InIds(table.Id, chunk)}"
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private enum RetrySchedule
    {
        None,
        Now,
        Authored,
    }

    private sealed record RetryRow(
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
        DateTimeOffset? AuthoredScheduledAt,
        Guid? CompensationForStepId,
        RowLeaseState LeaseState,
        DateTimeOffset? LeaseExpiresAt
    );
}
