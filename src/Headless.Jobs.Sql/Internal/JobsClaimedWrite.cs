// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Sql;

#pragma warning disable MA0048 // A topic file: the writes on a claimed row and the outcome they report.
namespace Headless.Jobs.Internal;

internal enum ClaimedWriteOutcome
{
    Rejected = 0,

    Applied = 1,

    Replayed = 2,
}

/// <summary>Writes on a claimed row, each fenced on the generation its claim granted.</summary>
internal static class JobsClaimedWrite
{
    // Not "Lease…": FencedRows reserves that prefix for its own parameters.
    private const string _RenewDurationParameter = "JobsRenewDuration";

    private static readonly string _Active = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);

    /// <summary>Re-addresses <paramref name="row" /> to this store's table, whatever name its claim carried.</summary>
    public static FencedRow<Guid> On(FencedRowTable<Guid> table, FencedRow<Guid> row)
    {
        return string.Equals(row.Table, table.Name, StringComparison.Ordinal)
            ? row
            : new FencedRow<Guid>(table.Name, row.Key, row.Generation);
    }

    public static FencedRowTable<Guid> LeaseTable(JobsRelationalTables tables, IJobsLeasedTable table)
    {
        return table is TimeJobsTable ? tables.TimeJobLeases : tables.CronOccurrenceLeases;
    }

    /// <summary>Writes an execution state: a terminal status settles the lease and a return to idle releases it.</summary>
    public static async Task<ClaimedWriteOutcome> ApplyAsync(
        JobsSession session,
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        JobExecutionState state,
        JobsRowSet set,
        CancellationToken cancellationToken
    )
    {
        var leases = LeaseTable(session.Tables, table);
        row = On(leases, row);
        var writesStatus = state.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status));
        var notCancelled =
            state.RequireNotCancelRequested && state.Type == JobType.TimeJob && table is TimeJobsTable timeJobs
                ? $"NOT ({timeJobs.CancelRequested} = {session.Tables.True})"
                : null;

        // A terminal status ends the run, so it ends the lease as settled; a retry of the same settlement reports
        // Replayed so the caller acknowledges it without repeating what only a fresh settlement does.
        if (writesStatus && ChainRunConditionRules.IsTerminal(state.Status))
        {
            var settled = await FencedRows
                .SettleAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    row,
                    set.ToWrite(notCancelled),
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (settled.IsAccepted)
            {
                return ClaimedWriteOutcome.Applied;
            }

            return settled.Before?.Status == LeaseFenceStatus.Settled
                ? ClaimedWriteOutcome.Replayed
                : ClaimedWriteOutcome.Rejected;
        }

        // Back to idle, or an explicit lock release, hands the row back so the next claim can take it at once.
        if (
            (writesStatus && state.Status == JobStatus.Idle)
            || state.PropertiesToUpdate.Contains(nameof(JobExecutionState.ReleaseLock))
        )
        {
            var released = await FencedRows
                .ReleaseAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    row,
                    set.ToWrite(notCancelled),
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (released.IsAccepted)
            {
                return ClaimedWriteOutcome.Applied;
            }

            return released.Before?.Status == LeaseFenceStatus.Released
                ? ClaimedWriteOutcome.Replayed
                : ClaimedWriteOutcome.Rejected;
        }

        // A start must find the row not yet running, so a duplicate start of the same claim cannot restart it. The SQL
        // restates ChainRunConditionRules.CanStart: a claimed row is queued, and a chain child claimed under its root's
        // lease is still idle. Cron occurrences have no parent and are always claimed queued.
        string? startCondition = null;

        if (writesStatus && state.Status == JobStatus.InProgress)
        {
            startCondition = $"{table.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.Queued)}";

            if (state.Type == JobType.TimeJob && table is TimeJobsTable chained)
            {
                startCondition =
                    $"({startCondition} OR ({chained.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.Idle)} AND {chained.ParentId} IS NOT NULL))";
            }
        }

        var written = await FencedRows
            .WriteAsync<Guid, bool>(
                leases,
                session.Connection,
                session.Transaction,
                row,
                set.ToWrite(startCondition),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return written.IsAccepted ? ClaimedWriteOutcome.Applied : ClaimedWriteOutcome.Rejected;
    }

    /// <summary>A time job whose workflow or join group was cancelled settles as cancelled instead of running again.</summary>
    public static string NotCancelledWorkflowOrGroupCondition(JobsRelationalTables tables)
    {
        return AcquirePredicateSql.NotWorkflowOrGroupCancelRequested(tables);
    }

    /// <summary>Ends an interrupted run the way its node-death policy says.</summary>
    /// <returns>The status the row ended in, or <see langword="null" /> when the fence refused the write.</returns>
    public static async Task<JobStatus?> EndInterruptedAsync(
        JobsSession session,
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        NodeDeathPolicy policy,
        JobsRowSet set,
        string reason,
        TimeSpan? retryAfter,
        bool settleCancelledWorkflowOrGroup,
        CancellationToken cancellationToken
    )
    {
        var leases = LeaseTable(session.Tables, table);
        row = On(leases, row);
        var timeJobs = table as TimeJobsTable;
        var occurrences = table as CronJobOccurrencesTable;
        JobStatus targetStatus;

        switch (policy)
        {
            case NodeDeathPolicy.Retry:
                targetStatus = JobStatus.Idle;
                _Status(set, table, JobStatus.Idle);

                if (timeJobs is not null)
                {
                    set.Null(timeJobs.AttemptStartedAt);
                }

                if (retryAfter is { } remaining)
                {
                    set.NowPlus(timeJobs?.ScheduledAt ?? occurrences!.ScheduledAt, remaining);
                }

                if (timeJobs is not null)
                {
                    var eligibleNow = retryAfter is { } delay ? set.NowPlusSql(delay) : SqlDialectTokens.Now;
                    set.Expression(
                        timeJobs.EligibleAt,
                        $"CASE WHEN {timeJobs.WorkflowId} IS NOT NULL AND {timeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}' AND {timeJobs.Function} <> '{JobContract.WorkflowWaitFunction}' THEN {eligibleNow} ELSE {timeJobs.EligibleAt} END"
                    );
                }

                break;

            case NodeDeathPolicy.MarkFailed:
                targetStatus = JobStatus.Failed;
                _Status(set, table, JobStatus.Failed);
                set.Value(timeJobs?.ExceptionMessage ?? occurrences!.ExceptionMessage, (command, name) =>
                    command.Text(name, reason)
                );

                break;

            default:
                targetStatus = JobStatus.Skipped;
                _Status(set, table, JobStatus.Skipped);
                set.Value(timeJobs?.SkippedReason ?? occurrences!.SkippedReason, (command, name) =>
                    command.Text(name, reason)
                );

                break;
        }

        if (targetStatus != JobStatus.Idle)
        {
            if (timeJobs is not null)
            {
                set.Null(timeJobs.AttemptStartedAt);
            }

            set.Now(timeJobs?.ExecutedAt ?? occurrences!.ExecutedAt);
        }

        set.Now(timeJobs?.UpdatedAt ?? occurrences!.UpdatedAt);

        var condition =
            settleCancelledWorkflowOrGroup && timeJobs is not null
                ? NotCancelledWorkflowOrGroupCondition(session.Tables)
                : null;
        var write = set.ToWrite(condition);
        LeaseFenceStatus? before;
        bool accepted;

        if (targetStatus == JobStatus.Idle)
        {
            var released = await FencedRows
                .ReleaseAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    row,
                    write,
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);
            (accepted, before) = (released.IsAccepted, released.Before?.Status);
            accepted |= condition is not null && before == LeaseFenceStatus.Released;
        }
        else
        {
            var settled = await FencedRows
                .SettleAsync<Guid, bool>(
                    leases,
                    session.Connection,
                    session.Transaction,
                    row,
                    write,
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);
            (accepted, before) = (settled.IsAccepted, settled.Before?.Status);
            accepted |= condition is not null && before == LeaseFenceStatus.Settled;
        }

        if (accepted)
        {
            return targetStatus;
        }

        // The lease is still this run's, so only the cancellation condition refused the write.
        return condition is not null && before == LeaseFenceStatus.Current
            ? await _SettleCancelledAsync(session, table, row, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>Slides the running attempt's lease, and reports whether cancellation or a deadline ends it.</summary>
    /// <remarks>
    /// The statement writes the expiry alone, so it does not stamp the change marker and a running job does not read as
    /// changed on every tick.
    /// </remarks>
    public static async Task<JobLeaseRenewalResult> RenewRunningAsync(
        JobsSession session,
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        TimeSpan duration,
        bool readCancellation,
        CancellationToken cancellationToken,
        TimeSpan? workflowCancellationGrace = null,
        DateTimeOffset? sqliteStoreNow = null
    )
    {
        Argument.IsPositive(duration);

        var tables = session.Tables;
        var timeJobs = table as TimeJobsTable;
        var readDeadline = timeJobs is not null && readCancellation;
        var joinsWorkflow = readDeadline && tables.IsSqlServer;
        var prefix = joinsWorkflow ? "t." : string.Empty;
        var baseDeadline = session.Dialect.ShiftByDuration(SqlDialectTokens.Now, _RenewDurationParameter);
        var deadline = baseDeadline;
        var where =
            $"{prefix}{table.Id} = @JobsRenewId AND {prefix}{table.LeaseGeneration} = @JobsRenewGeneration"
            + $" AND {prefix}{table.LeaseState} = {_Active} AND {prefix}{table.LeaseExpiresAt} > {SqlDialectTokens.Now}"
            + $" AND {prefix}{table.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.InProgress)}";
        var projected = timeJobs is not null && readCancellation ? timeJobs.CancelRequested : table.Id;
        var bindStoreNow = false;

        if (timeJobs is not null)
        {
            var cancel =
                $"{prefix}{timeJobs.WorkflowId} IS NOT NULL AND {prefix}{timeJobs.CancelRequested} = {tables.True} AND {prefix}{timeJobs.CancelRequestedAt} IS NOT NULL";
            var attempt =
                $"{prefix}{timeJobs.CompensationForStepId} IS NOT NULL AND {prefix}{timeJobs.CompensationAttemptTimeoutTicks} IS NOT NULL AND {prefix}{timeJobs.CompensationAttemptTimeoutTicks} > 0 AND {prefix}{timeJobs.AttemptStartedAt} IS NOT NULL";
            var grace = (workflowCancellationGrace ?? JobValueLimits.DefaultWorkflowCancellationGrace).Ticks;
            var timeout = prefix + timeJobs.CompensationAttemptTimeoutTicks;
            var cancelCutoff = CancelCutoff(tables.Engine, prefix + timeJobs.CancelRequestedAt, grace);
            var attemptCutoff = _AttemptCutoff(tables.Engine, prefix + timeJobs.AttemptStartedAt, timeout);
            where +=
                $" AND NOT ({cancel} AND {SqlDialectTokens.Now} >= {cancelCutoff})"
                + $" AND NOT ({attempt} AND {SqlDialectTokens.Now} >= {attemptCutoff})";

            switch (tables.Engine)
            {
                case JobsSqlEngine.SqlServer:
                    var afterCancel =
                        $"CASE WHEN {cancel} AND {cancelCutoff} < {baseDeadline} THEN {cancelCutoff} ELSE {baseDeadline} END";
                    deadline =
                        $"CASE WHEN {attempt} AND {attemptCutoff} < ({afterCancel}) THEN {attemptCutoff} ELSE ({afterCancel}) END";

                    break;

                default:
                    var least = tables.IsPostgreSql ? "LEAST" : "MIN";
                    deadline =
                        $"{least}({baseDeadline}, CASE WHEN {cancel} THEN {cancelCutoff} ELSE {baseDeadline} END, CASE WHEN {attempt} THEN {attemptCutoff} ELSE {baseDeadline} END)";

                    break;
            }
        }

        string sql;

        if (timeJobs is not null && readDeadline)
        {
            var workflows = tables.WorkflowInstances;
            string forwardMember(string qualifier) =>
                $"{qualifier}{timeJobs.WorkflowId} IS NOT NULL AND {qualifier}{timeJobs.CompensationForStepId} IS NULL AND {qualifier}{timeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}'";

            var attempts = tables.TimeJobAttempts;

            // 0 = no workflow deadline (or not a forward member), 1 = unexpired deadline, 2 = expired deadline. The
            // third column is 1 for a run that has never been attempted and is past its maximum lateness.
            if (joinsWorkflow)
            {
                // NOLOCK applies only to the workflow's deadline, which never changes once committed, so this update of
                // a time job never takes a workflow lock and inverts the store's lock order.
                sql =
                    $"UPDATE t SET t.{table.LeaseExpiresAt} = {deadline}"
                    + $" OUTPUT inserted.{timeJobs.CancelRequested}, CASE WHEN {forwardMember("inserted.")} AND wf_dl.{workflows.DeadlineAt} IS NOT NULL THEN CASE WHEN wf_dl.{workflows.DeadlineAt} <= {SqlDialectTokens.Now} THEN 2 ELSE 1 END ELSE 0 END"
                    // OUTPUT takes no subquery, so the attempt history is joined instead.
                    + $", CASE WHEN {PastMaxLateness(tables, "inserted.", SqlDialectTokens.Now)} AND attempted.n IS NULL THEN 1 ELSE 0 END"
                    + $" FROM {table.Sql} AS t LEFT JOIN {workflows.Sql} AS wf_dl WITH (NOLOCK) ON wf_dl.{workflows.Id} = t.{timeJobs.WorkflowId}"
                    + $" OUTER APPLY (SELECT TOP (1) 1 AS n FROM {attempts.Sql} WHERE {attempts.RunId} = t.{timeJobs.Id}) AS attempted"
                    + $" WHERE {where};";
            }
            else
            {
                bindStoreNow = tables.IsSqlite && sqliteStoreNow is not null;
                var now = bindStoreNow ? "@JobsRenewStoreNow" : SqlDialectTokens.Now;
                // Lateness always reads the database clock: the bound instant is this node's, so a slow node would start a
                // run that the store holds to be expired.
                projected =
                    $"{timeJobs.CancelRequested}, CASE WHEN {forwardMember(string.Empty)} THEN COALESCE((SELECT CASE WHEN wf_dl.{workflows.DeadlineAt} IS NULL THEN 0 WHEN wf_dl.{workflows.DeadlineAt} <= {now} THEN 2 ELSE 1 END FROM {workflows.Sql} AS wf_dl WHERE wf_dl.{workflows.Id} = {timeJobs.WorkflowId}), 0) ELSE 0 END"
                    + $", CASE WHEN {PastMaxLateness(tables, string.Empty, SqlDialectTokens.Now)} AND {NeverAttempted(tables)} THEN 1 ELSE 0 END";
                sql =
                    $"UPDATE {table.Sql} SET {table.LeaseExpiresAt} = {deadline} WHERE {where} RETURNING {projected};";
            }
        }
        else
        {
            sql = tables.IsSqlServer
                ? $"UPDATE {table.Sql} SET {table.LeaseExpiresAt} = {deadline} OUTPUT inserted.{projected} WHERE {where};"
                : $"UPDATE {table.Sql} SET {table.LeaseExpiresAt} = {deadline} WHERE {where} RETURNING {projected};";
        }

        await using var command = session.Command(sql);
        command
            .Guid("JobsRenewId", row.Key)
            .Int64("JobsRenewGeneration", row.Generation)
            .Duration(_RenewDurationParameter, duration);

        if (bindStoreNow)
        {
            command.Instant("JobsRenewStoreNow", sqliteStoreNow);
        }

        var renewed = await command
            .ReadFirstAsync<JobLeaseRenewalResult?>(
                reader =>
                {
                    if (!readCancellation)
                    {
                        return JobLeaseRenewalResult.Active;
                    }

                    var deadlineState = readDeadline
                        ? Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)
                        : 0;

                    var isLate = readDeadline && Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1;

                    return new JobLeaseRenewalResult(
                        Renewed: true,
                        CancellationRequested: reader.GetBoolean(0),
                        DeadlineExpired: deadlineState == 2,
                        HasWorkflowDeadline: deadlineState > 0
                    )
                    {
                        LatenessExpired = isLate && deadlineState != 2,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return renewed ?? JobLeaseRenewalResult.Lost;
    }

    /// <summary>Writes onto a row whose attempt is running under <paramref name="row" />'s generation.</summary>
    public static async Task<bool> WriteRunningAsync(
        JobsSession session,
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        JobsRowSet set,
        CancellationToken cancellationToken
    )
    {
        var leases = LeaseTable(session.Tables, table);
        var written = await FencedRows
            .WriteAsync<Guid, bool>(
                leases,
                session.Connection,
                session.Transaction,
                On(leases, row),
                set.ToWrite($"{table.Status} = {JobsEnumText<JobStatus>.Literal(JobStatus.InProgress)}"),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return written.IsAccepted;
    }

    /// <summary>
    /// Whether a time job that has charged no retry and carries no cancellation request is past its maximum lateness
    /// at <paramref name="now" />. Attempts that charge no retry leave the columns untouched, so a caller adds
    /// <see cref="NeverAttempted" />.
    /// </summary>
    public static string PastMaxLateness(JobsRelationalTables tables, string prefix, string now)
    {
        var table = tables.TimeJobs;
        var cutoff = _AttemptCutoff(tables.Engine, prefix + table.ScheduledAt, prefix + table.MaxLatenessTicks);

        return $"{prefix}{table.MaxLatenessTicks} IS NOT NULL AND {prefix}{table.RetryCount} = 0 "
            + $"AND {prefix}{table.CancelRequested} = {tables.False} AND {prefix}{table.ScheduledAt} IS NOT NULL "
            + $"AND {now} > {cutoff}";
    }

    /// <summary>
    /// Whether the time job of the enclosing statement has no attempt history. The history has no <c>Id</c> column, so
    /// the unqualified one names the enclosing row.
    /// </summary>
    public static string NeverAttempted(JobsRelationalTables tables)
    {
        var attempts = tables.TimeJobAttempts;

        return $"NOT EXISTS (SELECT 1 FROM {attempts.Sql} WHERE {attempts.RunId} = {tables.TimeJobs.Id})";
    }

    /// <summary>The instant a requested cancellation outlives its grace.</summary>
    public static string CancelCutoff(JobsSqlEngine engine, string cancelRequestedAt, long graceTicks)
    {
        var grace = graceTicks.ToString(CultureInfo.InvariantCulture);

        switch (engine)
        {
            case JobsSqlEngine.PostgreSql:
                return $"({cancelRequestedAt} + ({grace} / 10.0) * INTERVAL '1 microsecond')";

            case JobsSqlEngine.SqlServer:
                // DATEADD takes a 32-bit count, so the ticks split into days, milliseconds, and nanoseconds.
                var days = (graceTicks / TimeSpan.TicksPerDay).ToString(CultureInfo.InvariantCulture);
                var milliseconds = (graceTicks % TimeSpan.TicksPerDay / TimeSpan.TicksPerMillisecond).ToString(
                    CultureInfo.InvariantCulture
                );
                var nanoseconds = (graceTicks % TimeSpan.TicksPerMillisecond * 100).ToString(
                    CultureInfo.InvariantCulture
                );

                return $"DATEADD(nanosecond, {nanoseconds}, DATEADD(millisecond, {milliseconds}, DATEADD(day, {days}, {cancelRequestedAt})))";

            default:
                return $"(strftime('%Y-%m-%d %H:%M:%f', {cancelRequestedAt}, printf('+%f seconds', {grace} / 10000000.0)) || '000+00:00')";
        }
    }

    // A stored instant shifted by a stored tick count: an undo attempt's timeout, or a job's maximum lateness.
    private static string _AttemptCutoff(JobsSqlEngine engine, string attemptStartedAt, string timeoutTicks)
    {
        return engine switch
        {
            JobsSqlEngine.PostgreSql => $"({attemptStartedAt} + ({timeoutTicks} / 10.0) * INTERVAL '1 microsecond')",
            JobsSqlEngine.SqlServer => $"DATEADD(nanosecond, CAST(({timeoutTicks} % 10000) * 100 AS int), "
                + $"DATEADD(millisecond, CAST(({timeoutTicks} % 864000000000) / 10000 AS int), "
                + $"DATEADD(day, CAST({timeoutTicks} / 864000000000 AS int), {attemptStartedAt})))",
            _ =>
                $"(strftime('%Y-%m-%d %H:%M:%f', {attemptStartedAt}, printf('+%f seconds', {timeoutTicks} / 10000000.0)) || '000+00:00')",
        };
    }

    private static void _Status(JobsRowSet set, IJobsLeasedTable table, JobStatus status)
    {
        set.Expression(table.Status, JobsEnumText<JobStatus>.Literal(status));
    }

    private static async Task<JobStatus?> _SettleCancelledAsync(
        JobsSession session,
        IJobsLeasedTable table,
        FencedRow<Guid> row,
        CancellationToken cancellationToken
    )
    {
        var timeJobs = (TimeJobsTable)table;
        var set = JobsRowSet.For(session.Tables, table);
        _Status(set, table, JobStatus.Cancelled);
        set.Now(timeJobs.ExecutedAt).Now(timeJobs.UpdatedAt).Null(timeJobs.AttemptStartedAt);

        var settled = await FencedRows
            .SettleAsync(
                LeaseTable(session.Tables, table),
                session.Connection,
                session.Transaction,
                row,
                set.ToWrite(),
                cancellationToken
            )
            .ConfigureAwait(false);

        return settled == LeaseSettlementStatus.Settled ? JobStatus.Cancelled : null;
    }
}
