// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Cooperative cancellation of time jobs and join groups.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return _runner.TransactionAsync(
            "jobs.request-cancellation",
            (session, ct) => _RequestTimeJobCancellationAsync(session, jobId, ct),
            cancellationToken
        );
    }

    public Task<JoinGroupCancellation> RequestJoinGroupCancellationAsync(
        Guid fanOutId,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.TransactionAsync(
            "jobs.request-join-group-cancellation",
            (session, ct) => _RequestJoinGroupCancellationAsync(session, fanOutId, ct),
            cancellationToken
        );
    }

    public Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (!ownerIdentity.TryGetStampOwner(out var owner))
        {
            return Task.FromResult<bool?>(null);
        }

        return _runner.ReadAsync(
            "jobs.read-cancellation-request",
            async (session, ct) =>
            {
                var table = Tables.TimeJobs;

                await using var command = session.Command(
                    $"""
                    SELECT {table.CancelRequested}
                    FROM {table.Sql}
                    WHERE {table.Id} = @id AND {table.Status} = {_Literal(JobStatus.InProgress)}
                        AND {table.LeaseState} = {_ActiveLease} AND {table.LeaseHolder} = @owner
                    """
                );

                return await command
                    .Guid("id", jobId)
                    .Text("owner", owner)
                    .ReadFirstAsync(static reader => (bool?)reader.GetBoolean(0), ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private async Task<bool> _RequestTimeJobCancellationAsync(
        JobsSession session,
        Guid jobId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        Guid? probedWorkflowId;

        await using (var probe = session.Command($"SELECT {table.WorkflowId} FROM {table.Sql} WHERE {table.Id} = @id"))
        {
            probedWorkflowId = await probe
                .Guid("id", jobId)
                .ReadFirstAsync(static reader => new JobsRowReader(reader).NullableGuid(), cancellationToken)
                .ConfigureAwait(false);
        }

        // A workflow member's subtree is locked in id order before any of it changes, so a concurrent signal, timeout,
        // or workflow cancel never inverts the lock order.
        if (probedWorkflowId is not null)
        {
            await _PreLockCancellationSubtreeAsync(session, [jobId], cancellationToken).ConfigureAwait(false);
        }

        var storeNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var affected = await _RequestCancellationAsync(session, table.Id, jobId, storeNow, cancellationToken)
            .ConfigureAwait(false);

        if (affected != 1)
        {
            return false;
        }

        (JobStatus Status, Guid? WorkflowId, string Function) row;

        await using (
            var query = session.Command(
                $"SELECT {table.Status}, {table.WorkflowId}, {table.Function} FROM {table.Sql} WHERE {table.Id} = @id"
            )
        )
        {
            var rows = await query
                .Guid("id", jobId)
                .ReadAsync(
                    static reader =>
                    {
                        var values = new JobsRowReader(reader);

                        return (values.Enum<JobStatus>(), values.NullableGuid(), values.String());
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            row = rows[0];
        }

        if (row.WorkflowId is not null && row.Status is JobStatus.Queued or JobStatus.InProgress)
        {
            await _CapWorkflowMemberLeasesAsync(session, [jobId], cancellationToken).ConfigureAwait(false);
        }

        var keysToClose = new List<Guid>();

        if (row.Status == JobStatus.Cancelled)
        {
            if (JobContract.IsWorkflowWaitFunction(row.Function))
            {
                keysToClose.Add(jobId);
            }

            // The cancelled parent's timed children are left to the parent-terminal reconcile, which the manager drives
            // after this commits so the scheduler wake is threaded the same way as after an executor completion.
            keysToClose.AddRange(
                await _ApplyCancelledParentRunConditionsAsync(
                        session,
                        [jobId],
                        closeSignalKeys: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        // Lock order: time jobs, then the completion row, then signal keys.
        if (row.WorkflowId is { } workflowId)
        {
            await _BringFutureWorkflowCompletionsForwardAsync(session, [workflowId], cancellationToken)
                .ConfigureAwait(false);
        }

        if (keysToClose.Count > 0)
        {
            await _CloseSignalKeysForJobsAsync(session, keysToClose, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<JoinGroupCancellation> _RequestJoinGroupCancellationAsync(
        JobsSession session,
        Guid fanOutId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        List<Guid?> fanOutWorkflows;

        // A succeeded fan-out row is final, so reading it without a lock cannot admit a group the row would later
        // refuse.
        await using (
            var query = session.Command(
                $"""
                SELECT {table.WorkflowId}
                FROM {table.Sql}
                WHERE {table.Id} = @id
                    AND {table.Status} IN ({_Literal(JobStatus.Succeeded)}, {_Literal(JobStatus.DueDone)})
                """
            )
        )
        {
            fanOutWorkflows = await query
                .Guid("id", fanOutId)
                .ReadAsync(static reader => new JobsRowReader(reader).NullableGuid(), cancellationToken)
                .ConfigureAwait(false);
        }

        if (fanOutWorkflows.Count == 0)
        {
            return JoinGroupCancellation.Refused;
        }

        var fanOutWorkflowId = fanOutWorkflows[0];
        var joins = await _ReadIdsAsync(
                session,
                $"{table.ParentId} = @id AND {table.JoinPolicy} IS NOT NULL",
                command => command.Guid("id", fanOutId),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (joins.Length == 0)
        {
            return JoinGroupCancellation.Refused;
        }

        var join = joins[0];
        var live = $"{_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)}";
        var joinLive = await _ExistsAsync(
                session,
                $"{table.Id} = @id AND {table.Status} IN ({live})",
                command => command.Guid("id", join),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!joinLive)
        {
            return JoinGroupCancellation.Refused;
        }

        var group = $"({table.Id} = @join OR {table.JoinId} = @join)";

        void bindJoin(JobsCommand command) => command.Guid("join", join);

        if (fanOutWorkflowId is not null)
        {
            var members = await _ReadIdsAsync(session, group, bindJoin, cancellationToken).ConfigureAwait(false);
            await _PreLockCancellationSubtreeAsync(session, members, cancellationToken).ConfigureAwait(false);
        }

        // Every live member without a request may end Cancelled here: an idle one ends at once, and a claimed one that
        // is released to idle before its update ends under it too. The update judges each under its row lock, and the
        // read after it reports only the members that ended.
        var candidateIds = await _ReadIdsAsync(
                session,
                $"{group} AND {table.Status} IN ({live}) AND {table.CancelRequested} = {Tables.False}",
                bindJoin,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The join's row lock is taken before any branch's, so this never waits on a branch write that waits on the
        // join.
        var storeNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var affected = await _RequestCancellationAsync(session, table.Id, join, storeNow, cancellationToken)
            .ConfigureAwait(false);
        affected += await _RequestCancellationAsync(session, table.JoinId, join, storeNow, cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            return JoinGroupCancellation.Refused;
        }

        if (fanOutWorkflowId is not null)
        {
            var running = await _ReadIdsAsync(
                    session,
                    $"{group} AND {table.Status} IN ({_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)})",
                    bindJoin,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await _CapWorkflowMemberLeasesAsync(session, running, cancellationToken).ConfigureAwait(false);
        }

        List<Guid> cancelled = [];

        foreach (var chunk in candidateIds.Chunk(_IdChunkSize))
        {
            cancelled.AddRange(
                await _ReadIdsAsync(
                        session,
                        $"{Dialect.InList(table.Id, "ids", SqlColumnType.Guid)} AND {table.Status} = {_Literal(JobStatus.Cancelled)}",
                        command => command.Ids("ids", chunk),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        Guid[] cancelledIds = [.. cancelled];
        var skipped = await _ApplyCancelledParentRunConditionsAsync(
                session,
                cancelledIds,
                closeSignalKeys: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        // Lock order: time jobs, then the completion row, then signal keys.
        if (fanOutWorkflowId is { } workflowId)
        {
            await _BringFutureWorkflowCompletionsForwardAsync(session, [workflowId], cancellationToken)
                .ConfigureAwait(false);
        }

        if (cancelledIds.Length > 0 || skipped.Count > 0)
        {
            await _CloseSignalKeysForJobsAsync(session, [.. cancelledIds, .. skipped], cancellationToken)
                .ConfigureAwait(false);
        }

        return new JoinGroupCancellation { Accepted = true, CancelledIds = cancelledIds };
    }

    // An Idle row ends Cancelled and gives up any lease on it, and a claimed row keeps its status with the request
    // recorded. Matches only visible forward rows still waiting or running with no request recorded.
    private async Task<int> _RequestCancellationAsync(
        JobsSession session,
        string column,
        Guid value,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var idle = $"{table.Status} = {_Literal(JobStatus.Idle)}";

        // A keyed job under a claim keeps its status, so its owner settles it; any other idle row ends here, and ending
        // it revokes the lease so an attempt still holding it is refused at its next write. Every assignment reads the
        // row as it was, so they all judge the same lease.
        var idleUnowned = $"{idle} AND ({table.BusinessKey} IS NULL OR {table.LeaseState} <> {_ActiveLease})";
        var idleClaimed = $"{idle} AND {table.BusinessKey} IS NULL AND {table.LeaseState} = {_ActiveLease}";
        var set = JobsRowSet.For(Tables, table);
        var requestedAt = set.Parameter((command, name) => command.Instant(name, storeNow));

        set.Expression(table.CancelRequested, Tables.True)
            .Expression(table.CancelRequestedAt, requestedAt)
            .Expression(
                table.Status,
                $"CASE WHEN {idleUnowned} THEN {_Literal(JobStatus.Cancelled)} ELSE {table.Status} END"
            )
            .Expression(table.ExecutedAt, $"CASE WHEN {idleUnowned} THEN {requestedAt} ELSE {table.ExecutedAt} END")
            .Expression(table.AttemptStartedAt, $"CASE WHEN {idleUnowned} THEN NULL ELSE {table.AttemptStartedAt} END")
            .Expression(
                table.LeaseState,
                $"CASE WHEN {idleClaimed} THEN {_LeaseStateLiteral(RowLeaseState.Revoked)} ELSE {table.LeaseState} END"
            )
            .Expression(table.LeaseTakeoverCount, $"CASE WHEN {idleClaimed} THEN 0 ELSE {table.LeaseTakeoverCount} END")
            .Now(table.UpdatedAt);

        await using var update = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set.Assignments()}
            WHERE {column} = @id AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                AND {table.CompensationForStepId} IS NULL AND {table.CancelRequested} = {Tables.False}
                AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(
                JobStatus.InProgress
            )})
            """
        );
        set.Bind(update);

        return await update.Guid("id", value).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    // Caps the live lease of each cancelled workflow member at its request time plus the grace, on the database clock,
    // so even a worker that never renews loses its lease at that instant.
    private async Task _CapWorkflowMemberLeasesAsync(
        JobsSession session,
        Guid[] jobIds,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var cutoff = JobsClaimedWrite.CancelCutoff(
            Tables.Engine,
            table.CancelRequestedAt,
            WorkflowCancellationGrace.Ticks
        );
        var capped = Tables.Engine switch
        {
            JobsSqlEngine.PostgreSql => $"LEAST({table.LeaseExpiresAt}, {cutoff})",
            JobsSqlEngine.SqlServer =>
                $"CASE WHEN {cutoff} < {table.LeaseExpiresAt} THEN {cutoff} ELSE {table.LeaseExpiresAt} END",
            _ => $"MIN({table.LeaseExpiresAt}, {cutoff})",
        };

        foreach (var chunk in jobIds.Chunk(_IdChunkSize))
        {
            var set = JobsRowSet.For(Tables, table);
            set.Expression(table.LeaseExpiresAt, capped);

            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {set.Assignments()}
                WHERE {set.InIds(table.Id, chunk)} AND {table.CancelRequestedAt} IS NOT NULL
                    AND {table.LeaseState} = {_ActiveLease} AND {table.LeaseExpiresAt} IS NOT NULL
                """
            );
            set.Bind(update);
            await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
