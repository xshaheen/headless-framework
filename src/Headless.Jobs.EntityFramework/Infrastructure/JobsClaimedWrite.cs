// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// The lease transitions behind the writes a run makes on a row its claim granted: each write is fenced on the claim's
/// generation, and the transition it rides is chosen from the status the row ends in.
/// </summary>
/// <remarks>
/// Every out-of-band write that ends a run (a cancel, a delete, an edit, a sweep) also ends the lease in the same
/// statement, so a current generation implies a non-terminal row. That is why a settle or release, which take no
/// condition of their own, need no status check.
/// </remarks>
internal static class JobsClaimedWrite
{
    /// <summary>Applies <paramref name="set"/> on <paramref name="row"/> through the transition <paramref name="state"/> calls for.</summary>
    /// <returns>Whether the write was applied freshly, replayed on an already-settled generation, or rejected.</returns>
    public static async Task<ClaimedWriteOutcome> ApplyAsync(
        FencedRowTable<Guid> table,
        DbContext context,
        FencedRow<Guid> row,
        JobExecutionState state,
        JobsRowSet set,
        CancellationToken cancellationToken
    )
    {
        var connection = JobsLeaseRows.Connection(context);
        var transaction = JobsLeaseRows.Transaction(context);
        row = JobsLeaseRows.On(table, row);
        var writesStatus = state.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status));

        // A terminal status ends the run, so it ends the lease as settled; a retry of the same settlement reports
        // Replayed so the caller acknowledges it without re-running fresh-only side effects (step results, attempts).
        if (writesStatus && ChainRunConditionRules.IsTerminal(state.Status))
        {
            var condition =
                state.RequireNotCancelRequested && state.Type == JobType.TimeJob
                    ? NotCancelRequestedCondition(set)
                    : null;
            var settled = await FencedRows
                .SettleAsync<Guid, bool>(
                    table,
                    connection,
                    transaction,
                    row,
                    set.ToWrite(condition),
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

        // Back to Idle, or an explicit lock release, hands the row back so the next claim can take it at once.
        if (
            (writesStatus && state.Status == JobStatus.Idle)
            || state.PropertiesToUpdate.Contains(nameof(JobExecutionState.ReleaseLock))
        )
        {
            var condition =
                state.RequireNotCancelRequested && state.Type == JobType.TimeJob
                    ? NotCancelRequestedCondition(set)
                    : null;
            var released = await FencedRows
                .ReleaseAsync<Guid, bool>(
                    table,
                    connection,
                    transaction,
                    row,
                    set.ToWrite(condition),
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
        // restates ChainRunConditionRules.CanStart: a claimed row is Queued, and a chain child claimed under its root's
        // lease is still Idle. Cron occurrences have no parent column and are always claimed Queued.
        var startCondition =
            writesStatus && state.Status == JobStatus.InProgress ? _StartCondition(set, state.Type) : null;
        var written = await FencedRows
            .WriteAsync<Guid, bool>(
                table,
                connection,
                transaction,
                row,
                set.ToWrite(startCondition),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return written.IsAccepted ? ClaimedWriteOutcome.Applied : ClaimedWriteOutcome.Rejected;
    }

    private static string _StartCondition(JobsRowSet set, JobType type)
    {
        var status = set.Column(nameof(TimeJobEntity.Status));
        var queued = $"{status} = {set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Queued)}";

        if (type != JobType.TimeJob)
        {
            return queued;
        }

        var idle = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle);

        return $"({queued} OR ({status} = {idle} AND {set.Column(nameof(TimeJobEntity.ParentId))} IS NOT NULL))";
    }

    /// <summary>
    /// SQL condition rejecting any time job row whose cancellation has already been requested.
    /// </summary>
    internal static string NotCancelRequestedCondition(JobsRowSet set)
    {
        var cancelRequested = set.Column(nameof(TimeJobEntity.CancelRequested));
        var isTrue = set.Parameter(nameof(TimeJobEntity.CancelRequested), value: true);

        return $"NOT ({cancelRequested} = {isTrue})";
    }

    /// <summary>
    /// SQL condition rejecting a workflow or fan-out member whose cancellation has already been requested.
    /// </summary>
    internal static string NotCancelledWorkflowOrGroupCondition(JobsRowSet set)
    {
        var cancelRequested = set.Column(nameof(TimeJobEntity.CancelRequested));
        var workflowId = set.Column(nameof(TimeJobEntity.WorkflowId));
        var joinId = set.Column(nameof(TimeJobEntity.JoinId));
        var joinPolicy = set.Column(nameof(TimeJobEntity.JoinPolicy));
        var isTrue = set.Parameter(nameof(TimeJobEntity.CancelRequested), value: true);

        return $"NOT ({cancelRequested} = {isTrue} AND ({workflowId} IS NOT NULL OR {joinId} IS NOT NULL OR {joinPolicy} IS NOT NULL))";
    }

    /// <summary>
    /// Ends an interrupted run by its death policy: Retry hands the row back to Idle, due again after
    /// <paramref name="retryAfter"/>; MarkFailed and Skip settle it with <paramref name="reason"/>. When
    /// <paramref name="settleCancelledWorkflowOrGroup"/> is <see langword="true"/>, a workflow or fan-out member with
    /// <c>CancelRequested</c> set settles <see cref="JobStatus.Cancelled"/> under the same lease
    /// fence instead of taking the competing write.
    /// </summary>
    /// <returns>The status the row settled into, or <see langword="null"/> when the fence refused the write.</returns>
    public static async Task<JobStatus?> EndInterruptedAsync<TEntity>(
        FencedRowTable<Guid> table,
        DbContext context,
        FencedRow<Guid> row,
        NodeDeathPolicy policy,
        JobsRowSet set,
        string reason,
        TimeSpan? retryAfter,
        bool settleCancelledWorkflowOrGroup,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        var connection = JobsLeaseRows.Connection(context);
        var transaction = JobsLeaseRows.Transaction(context);
        row = JobsLeaseRows.On(table, row);

        if (policy == NodeDeathPolicy.Retry)
        {
            set.Value(nameof(TimeJobEntity.Status), JobStatus.Idle);

            if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
            {
                set.Value(nameof(TimeJobEntity.AttemptStartedAt), value: null);
            }

            if (retryAfter is { } remaining)
            {
                set.DatabaseNowPlus(nameof(TimeJobEntity.ExecutionTime), remaining);
                if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
                {
                    var workflowCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                    var fnCol = set.Column(nameof(TimeJobEntity.Function));
                    var eligibleCol = set.Column(nameof(TimeJobEntity.EligibleAt));
                    var eligibleNow = set.DatabaseNowSql(nameof(TimeJobEntity.EligibleAt), remaining);
                    set.Expression(
                        nameof(TimeJobEntity.EligibleAt),
                        $"CASE WHEN {workflowCol} IS NOT NULL AND {fnCol} <> '{JobContract.WorkflowCompletionFunction}' AND {fnCol} <> '{JobContract.WorkflowWaitFunction}' THEN {eligibleNow} ELSE {eligibleCol} END"
                    );
                }
            }
            else if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
            {
                var workflowCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                var fnCol = set.Column(nameof(TimeJobEntity.Function));
                var eligibleCol = set.Column(nameof(TimeJobEntity.EligibleAt));
                var eligibleNow = set.DatabaseNowSql(nameof(TimeJobEntity.EligibleAt));
                set.Expression(
                    nameof(TimeJobEntity.EligibleAt),
                    $"CASE WHEN {workflowCol} IS NOT NULL AND {fnCol} <> '{JobContract.WorkflowCompletionFunction}' AND {fnCol} <> '{JobContract.WorkflowWaitFunction}' THEN {eligibleNow} ELSE {eligibleCol} END"
                );
            }

            set.DatabaseNow(nameof(TimeJobEntity.UpdatedAt));

            if (!settleCancelledWorkflowOrGroup)
            {
                var released = await FencedRows
                    .ReleaseAsync(table, connection, transaction, row, set.ToWrite(), cancellationToken)
                    .ConfigureAwait(false);

                return released == LeaseSettlementStatus.Released ? JobStatus.Idle : null;
            }

            var condition = NotCancelledWorkflowOrGroupCondition(set);
            var written = await FencedRows
                .ReleaseAsync<Guid, bool>(
                    table,
                    connection,
                    transaction,
                    row,
                    set.ToWrite(condition),
                    static (_, _) => ValueTask.FromResult(true),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (written.IsAccepted || written.Before?.Status == LeaseFenceStatus.Released)
            {
                return JobStatus.Idle;
            }

            if (written.Before?.Status == LeaseFenceStatus.Current)
            {
                return await _SettleCancelledFallbackAsync<TEntity>(table, context, row, cancellationToken)
                    .ConfigureAwait(false);
            }

            return null;
        }

        JobStatus targetStatus;
        if (policy == NodeDeathPolicy.MarkFailed)
        {
            targetStatus = JobStatus.Failed;
            set.Value(nameof(TimeJobEntity.Status), JobStatus.Failed)
                .Value(nameof(TimeJobEntity.ExceptionMessage), reason);
        }
        else
        {
            targetStatus = JobStatus.Skipped;
            set.Value(nameof(TimeJobEntity.Status), JobStatus.Skipped)
                .Value(nameof(TimeJobEntity.SkippedReason), reason);
        }

        if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
        {
            set.Value(nameof(TimeJobEntity.AttemptStartedAt), value: null);
        }

        set.DatabaseNow(nameof(TimeJobEntity.ExecutedAt)).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));

        if (!settleCancelledWorkflowOrGroup)
        {
            var settled = await FencedRows
                .SettleAsync(table, connection, transaction, row, set.ToWrite(), cancellationToken)
                .ConfigureAwait(false);

            return settled == LeaseSettlementStatus.Settled ? targetStatus : null;
        }

        var settleCondition = NotCancelledWorkflowOrGroupCondition(set);
        var settledWritten = await FencedRows
            .SettleAsync<Guid, bool>(
                table,
                connection,
                transaction,
                row,
                set.ToWrite(settleCondition),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (settledWritten.IsAccepted || settledWritten.Before?.Status == LeaseFenceStatus.Settled)
        {
            return targetStatus;
        }

        if (settledWritten.Before?.Status == LeaseFenceStatus.Current)
        {
            return await _SettleCancelledFallbackAsync<TEntity>(table, context, row, cancellationToken)
                .ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<JobStatus?> _SettleCancelledFallbackAsync<TEntity>(
        FencedRowTable<Guid> table,
        DbContext context,
        FencedRow<Guid> row,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        var cancelSet = JobsRowSet
            .For<TEntity>(context)
            .Value(nameof(TimeJobEntity.Status), JobStatus.Cancelled)
            .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
        if (typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity)))
        {
            cancelSet.Value(nameof(TimeJobEntity.AttemptStartedAt), value: null);
        }

        var settled = await FencedRows
            .SettleAsync(
                table,
                JobsLeaseRows.Connection(context),
                JobsLeaseRows.Transaction(context),
                row,
                cancelSet.ToWrite(),
                cancellationToken
            )
            .ConfigureAwait(false);

        return settled == LeaseSettlementStatus.Settled ? JobStatus.Cancelled : null;
    }

    // Not "Lease…": FencedRows reserves that prefix for its own parameters.
    private const string _RenewDurationParameter = "JobsRenewDuration";

    private static readonly string _ActiveLiteral = ((short)RowLeaseState.Active).ToString(
        CultureInfo.InvariantCulture
    );

    /// <summary>
    /// Slides the lease of a running row forward by <paramref name="duration"/> from the database clock, in one
    /// statement that commits on its own, and optionally reads <see cref="TimeJobEntity{TTicker}.CancelRequested"/>
    /// from the updated row.
    /// </summary>
    /// <remarks>
    /// Every running job renews on each cadence, so the renewal is a single fenced <c>UPDATE</c> rather than a probe
    /// plus <see cref="FencedRows.RenewAsync{TKey}"/>'s transaction around a locking read: its <c>WHERE</c> carries the
    /// whole fence (the claim's generation, an active lease not yet expired by the database clock, and the row still
    /// <see cref="JobStatus.InProgress"/>), so the check and the write are one decision under the row's lock. A refused
    /// renewal reports no reason, which a renewal caller never needs: any refusal is a lost lease. Success and durable
    /// cancellation are read from the row the statement returns, not an affected count that a dialect's clock prelude
    /// could inflate.
    /// </remarks>
    public static async Task<JobLeaseRenewalResult> RenewRunningAsync<TEntity>(
        ISqlDialect dialect,
        DbContext context,
        FencedRow<Guid> row,
        TimeSpan duration,
        bool readCancellation,
        CancellationToken cancellationToken,
        TimeSpan? workflowCancellationGrace = null,
        DateTimeOffset? sqliteStoreNow = null
    )
        where TEntity : class
    {
        Argument.IsPositive(duration);

        var columns = JobsLeaseGrant.Columns<TEntity>(context);
        var set = JobsRowSet.For<TEntity>(context);
        var id = set.Parameter(nameof(TimeJobEntity.Id), row.Key);
        var generation = set.LeaseParameter(nameof(RowLeaseSnapshot.Generation), row.Generation);
        var running = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.InProgress);
        var baseDeadline = dialect.ShiftByDuration(SqlDialectTokens.Now, _RenewDurationParameter);
        var provider = context.Database.ProviderName;
        var isTimeJob = typeof(TimeJobEntity).IsAssignableFrom(typeof(TEntity));
        var wfMapping = isTimeJob && readCancellation ? WorkflowInstanceRelationalMapping.TryCreate(context) : null;
        var readDeadline = wfMapping is not null;
        var isSqlServerWithDeadline =
            readDeadline
            && string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal);
        var rowPrefix = isSqlServerWithDeadline ? "t." : string.Empty;

        var where =
            $"{rowPrefix}{columns.Id} = {id} AND {rowPrefix}{columns.Generation} = {generation}"
            + $" AND {rowPrefix}{columns.State} = {_ActiveLiteral} AND {rowPrefix}{columns.ExpiresAt} > {SqlDialectTokens.Now}"
            + $" AND {rowPrefix}{set.Column(nameof(TimeJobEntity.Status))} = {running}";
        var deadline = baseDeadline;
        var projected = readCancellation ? set.Column(nameof(TimeJobEntity.CancelRequested)) : columns.Id;

        if (isTimeJob)
        {
            var workflowCol = set.Column(nameof(TimeJobEntity.WorkflowId));
            var fnCol = set.Column(nameof(TimeJobEntity.Function));
            var cancelReqCol = set.Column(nameof(TimeJobEntity.CancelRequested));
            var cancelAtCol = set.Column(nameof(TimeJobEntity.CancelRequestedAt));
            var compStepCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
            var compTimeoutCol = set.Column(nameof(TimeJobEntity.CompensationAttemptTimeoutTicks));
            var attemptStartCol = set.Column(nameof(TimeJobEntity.AttemptStartedAt));
            var isTrue = set.Parameter(nameof(TimeJobEntity.CancelRequested), value: true);
            var grace = workflowCancellationGrace ?? JobValueLimits.DefaultWorkflowCancellationGrace;
            var graceTicks = grace.Ticks;

            var qWorkflowCol = rowPrefix + workflowCol;
            var qCancelReqCol = rowPrefix + cancelReqCol;
            var qCancelAtCol = rowPrefix + cancelAtCol;
            var qCompStepCol = rowPrefix + compStepCol;
            var qCompTimeoutCol = rowPrefix + compTimeoutCol;
            var qAttemptStartCol = rowPrefix + attemptStartCol;

            var cancelCond =
                $"{qWorkflowCol} IS NOT NULL AND {qCancelReqCol} = {isTrue} AND {qCancelAtCol} IS NOT NULL";
            var attemptCond =
                $"{qCompStepCol} IS NOT NULL AND {qCompTimeoutCol} IS NOT NULL AND {qCompTimeoutCol} > 0 AND {qAttemptStartCol} IS NOT NULL";

            if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
            {
                var cancelCutoff =
                    $"({cancelAtCol} + ({graceTicks.ToString(CultureInfo.InvariantCulture)} / 10.0) * INTERVAL '1 microsecond')";
                var attemptCutoff = $"({attemptStartCol} + ({compTimeoutCol} / 10.0) * INTERVAL '1 microsecond')";
                where +=
                    $" AND NOT ({cancelCond} AND {SqlDialectTokens.Now} >= {cancelCutoff})"
                    + $" AND NOT ({attemptCond} AND {SqlDialectTokens.Now} >= {attemptCutoff})";
                deadline =
                    $"LEAST({baseDeadline}, "
                    + $"CASE WHEN {cancelCond} THEN {cancelCutoff} ELSE {baseDeadline} END, "
                    + $"CASE WHEN {attemptCond} THEN {attemptCutoff} ELSE {baseDeadline} END)";

                if (wfMapping is not null)
                {
                    // 0 = no workflow deadline (or non-forward member), 1 = unexpired deadline, 2 = expired deadline.
                    projected =
                        $"{cancelReqCol}, CASE WHEN {workflowCol} IS NOT NULL AND {compStepCol} IS NULL AND {fnCol} <> '{JobContract.WorkflowCompletionFunction}' THEN COALESCE((SELECT CASE WHEN wf_dl.{wfMapping.DeadlineAt} IS NULL THEN 0 WHEN wf_dl.{wfMapping.DeadlineAt} <= {SqlDialectTokens.Now} THEN 2 ELSE 1 END FROM {wfMapping.Table} AS wf_dl WHERE wf_dl.{wfMapping.Id} = {workflowCol}), 0) ELSE 0 END";
                }
            }
            else if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
            {
                var graceDays = (graceTicks / TimeSpan.TicksPerDay).ToString(CultureInfo.InvariantCulture);
                var graceRemMs = (graceTicks % TimeSpan.TicksPerDay / TimeSpan.TicksPerMillisecond).ToString(
                    CultureInfo.InvariantCulture
                );
                var graceRemNs = (graceTicks % TimeSpan.TicksPerMillisecond * 100).ToString(
                    CultureInfo.InvariantCulture
                );
                var cancelCutoff =
                    $"DATEADD(nanosecond, {graceRemNs}, DATEADD(millisecond, {graceRemMs}, DATEADD(day, {graceDays}, {qCancelAtCol})))";
                var attemptCutoff =
                    $"DATEADD(nanosecond, CAST(({qCompTimeoutCol} % 10000) * 100 AS int), "
                    + $"DATEADD(millisecond, CAST(({qCompTimeoutCol} % 864000000000) / 10000 AS int), "
                    + $"DATEADD(day, CAST({qCompTimeoutCol} / 864000000000 AS int), {qAttemptStartCol})))";
                where +=
                    $" AND NOT ({cancelCond} AND {SqlDialectTokens.Now} >= {cancelCutoff})"
                    + $" AND NOT ({attemptCond} AND {SqlDialectTokens.Now} >= {attemptCutoff})";
                var afterCancel =
                    $"CASE WHEN {cancelCond} AND {cancelCutoff} < {baseDeadline} THEN {cancelCutoff} ELSE {baseDeadline} END";
                deadline =
                    $"CASE WHEN {attemptCond} AND {attemptCutoff} < ({afterCancel}) THEN {attemptCutoff} ELSE ({afterCancel}) END";
            }
            else if (string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
            {
                var nowTicks = set.DatabaseNowSql(nameof(TimeJobEntity.AttemptStartedAt));
                var cancelCutoffTicks = $"({cancelAtCol} + {graceTicks.ToString(CultureInfo.InvariantCulture)})";
                var attemptCutoffTicks = $"({attemptStartCol} + {compTimeoutCol})";
                var cancelCutoffText =
                    $"(strftime('%Y-%m-%d %H:%M:%f', ({cancelCutoffTicks} - 621355968000000000) / 10000000.0, 'unixepoch') || '000+00:00')";
                var attemptCutoffText =
                    $"(strftime('%Y-%m-%d %H:%M:%f', ({attemptCutoffTicks} - 621355968000000000) / 10000000.0, 'unixepoch') || '000+00:00')";
                where +=
                    $" AND NOT ({cancelCond} AND {nowTicks} >= {cancelCutoffTicks})"
                    + $" AND NOT ({attemptCond} AND {nowTicks} >= {attemptCutoffTicks})";
                deadline =
                    $"MIN({baseDeadline}, "
                    + $"CASE WHEN {cancelCond} THEN {cancelCutoffText} ELSE {baseDeadline} END, "
                    + $"CASE WHEN {attemptCond} THEN {attemptCutoffText} ELSE {baseDeadline} END)";

                if (wfMapping is not null)
                {
                    var deadlineNowSql = sqliteStoreNow is { } boundNow
                        ? set.Parameter<JobWorkflowInstanceEntity>(
                            context,
                            nameof(JobWorkflowInstanceEntity.DeadlineAt),
                            boundNow
                        )
                        : nowTicks;
                    projected =
                        $"{cancelReqCol}, CASE WHEN {workflowCol} IS NOT NULL AND {compStepCol} IS NULL AND {fnCol} <> '{JobContract.WorkflowCompletionFunction}' THEN COALESCE((SELECT CASE WHEN wf_dl.{wfMapping.DeadlineAt} IS NULL THEN 0 WHEN wf_dl.{wfMapping.DeadlineAt} <= {deadlineNowSql} THEN 2 ELSE 1 END FROM {wfMapping.Table} AS wf_dl WHERE wf_dl.{wfMapping.Id} = {workflowCol}), 0) ELSE 0 END";
                }
            }
        }

        string sql;
        if (JobsSqlDialects.UsesReturning(context))
        {
            sql = $"UPDATE {columns.Table} SET {columns.ExpiresAt} = {deadline} WHERE {where} RETURNING {projected};";
        }
        else if (isSqlServerWithDeadline && wfMapping is not null)
        {
            var workflowCol = set.Column(nameof(TimeJobEntity.WorkflowId));
            var compStepCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
            var fnCol = set.Column(nameof(TimeJobEntity.Function));
            var cancelReqCol = set.Column(nameof(TimeJobEntity.CancelRequested));

            // WITH (NOLOCK) applies strictly to WorkflowInstances (reading immutable DeadlineAt of an already-committed
            // instance) so this Level 2 TimeJobs UPDATE never acquires a Level 1 S-lock under non-RCSI Read Committed.
            sql =
                $"UPDATE t SET t.{columns.ExpiresAt} = {deadline}"
                + $" OUTPUT inserted.{cancelReqCol}, CASE WHEN inserted.{workflowCol} IS NOT NULL AND inserted.{compStepCol} IS NULL AND inserted.{fnCol} <> '{JobContract.WorkflowCompletionFunction}' AND wf_dl.{wfMapping.DeadlineAt} IS NOT NULL THEN CASE WHEN wf_dl.{wfMapping.DeadlineAt} <= {SqlDialectTokens.Now} THEN 2 ELSE 1 END ELSE 0 END"
                + $" FROM {columns.Table} AS t"
                + $" LEFT JOIN {wfMapping.Table} AS wf_dl WITH (NOLOCK) ON wf_dl.{wfMapping.Id} = t.{workflowCol}"
                + $" WHERE {where};";
        }
        else
        {
            sql =
                $"UPDATE {columns.Table} SET {columns.ExpiresAt} = {deadline} OUTPUT inserted.{projected} WHERE {where};";
        }

        var connection = JobsLeaseRows.Connection(context);
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(context);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = dialect.Render(new SqlClockedStatement(sql));
#pragma warning restore CA2100
            // Only the bindings: a renewal writes the expiry alone, so it does not stamp the change marker and a
            // running job does not read as changed on every tick.
            set.ToWrite().Bind?.Invoke(command);
            dialect.AddDuration(command, _RenewDurationParameter, duration);

            await using var reader = await SqlCancellation
                .ObserveAsync(command.ExecuteReaderAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return JobLeaseRenewalResult.Lost;
            }

            if (!readCancellation)
            {
                return JobLeaseRenewalResult.Active;
            }

            var cancellationRequested = reader.GetBoolean(0);
            var deadlineState = readDeadline ? reader.GetInt32(1) : 0;
            return new JobLeaseRenewalResult(
                Renewed: true,
                CancellationRequested: cancellationRequested,
                DeadlineExpired: deadlineState == 2,
                HasWorkflowDeadline: deadlineState > 0
            );
        }
        finally
        {
            if (openedHere)
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Writes <paramref name="set"/> on <paramref name="row"/> while its generation is current and it is running, keeping the lease.</summary>
    public static async Task<bool> WriteRunningAsync(
        FencedRowTable<Guid> table,
        DbContext context,
        FencedRow<Guid> row,
        JobsRowSet set,
        CancellationToken cancellationToken
    )
    {
        var condition =
            $"{set.Column(nameof(TimeJobEntity.Status))} = {set.Parameter(nameof(TimeJobEntity.Status), JobStatus.InProgress)}";
        var written = await FencedRows
            .WriteAsync<Guid, bool>(
                table,
                JobsLeaseRows.Connection(context),
                JobsLeaseRows.Transaction(context),
                JobsLeaseRows.On(table, row),
                set.ToWrite(condition),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return written.IsAccepted;
    }
}
