// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private const int _MaxBackedOffDeadlinePeekScan = 64;
    private const int _MaxPortableDeadlinePages = 4;

    private static readonly string _ActiveLeaseStateLiteral = ((short)RowLeaseState.Active).ToString(
        CultureInfo.InvariantCulture
    );

    public Task<WorkflowDeadlinePeek> GetNextWorkflowDeadlineAsync(CancellationToken cancellationToken = default)
    {
        return _ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return WorkflowDeadlinePeek.None;
                }

                var provider = dbContext.Database.ProviderName;
                if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
                {
                    return await _PeekNextWorkflowDeadlinePostgreSqlAsync(dbContext, ct).ConfigureAwait(false);
                }

                if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
                {
                    return await _PeekNextWorkflowDeadlineSqlServerAsync(dbContext, ct).ConfigureAwait(false);
                }

                return await _PeekNextWorkflowDeadlinePortableAsync(dbContext, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public async IAsyncEnumerable<TimeJobEntity> ClaimExpiredWorkflowCompletionsAsync(
        int maxBatchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        if (!OwnerIdentity.TryGetStampOwner(out var owner))
        {
            yield break;
        }

        List<TimeJobEntity> claimed;
        await using (
            var probeContext = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            if (!_IsWorkflowInstanceMapped(probeContext))
            {
                yield break;
            }
        }

        claimed = await _ExecuteWorkflowTxWithRetryAsync<List<TimeJobEntity>>(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var provider = dbContext.Database.ProviderName;

                    List<Guid> candidateIds;
                    if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
                    {
                        candidateIds = await _SelectExpiredCompletionCandidatesPostgreSqlAsync(
                                dbContext,
                                maxBatchSize,
                                ct
                            )
                            .ConfigureAwait(false);
                    }
                    else if (
                        string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
                    )
                    {
                        candidateIds = await _SelectExpiredCompletionCandidatesSqlServerAsync(
                                dbContext,
                                maxBatchSize,
                                ct
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        candidateIds = await _SelectExpiredCompletionCandidatesPortableAsync(
                                dbContext,
                                maxBatchSize,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    if (candidateIds.Count == 0)
                    {
                        return [];
                    }

                    var wfMapping = WorkflowInstanceRelationalMapping.Create(dbContext);
                    var set = JobsRowSet
                        .For<TTimeJob>(dbContext)
                        .Value(nameof(TimeJobEntity.Status), JobStatus.Queued)
                        .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                    var statusCol = set.Column(nameof(TimeJobEntity.Status));
                    var idleParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle);
                    var queuedParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Queued);
                    var retryCol = set.Column(nameof(TimeJobEntity.RetryCount));
                    var execCol = set.Column(nameof(TimeJobEntity.ExecutionTime));
                    var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                    var fnCol = set.Column(nameof(TimeJobEntity.Function));
                    var completionParam = set.Parameter(
                        nameof(TimeJobEntity.Function),
                        JobContract.WorkflowCompletionFunction
                    );

                    var execNowSql = set.DatabaseNowSql(nameof(TimeJobEntity.ExecutionTime));
                    var wfNowSql = string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
                        ? JobsRowSet
                            .For<JobWorkflowInstanceEntity>(dbContext)
                            .DatabaseNowSql(nameof(JobWorkflowInstanceEntity.DeadlineAt))
                        : SqlDialectTokens.Now;
                    var wfHint = string.Equals(
                        provider,
                        "Microsoft.EntityFrameworkCore.SqlServer",
                        StringComparison.Ordinal
                    )
                        ? "WITH (NOLOCK)"
                        : string.Empty;

                    // Re-verify claimability, stored retry backoff, and unexpired-cause state atomically inside the
                    // fenced grant write so two racing nodes or a concurrent cancel/adjudication never double-claim.
                    var condition =
                        $"({statusCol} = {idleParam} OR {statusCol} = {queuedParam})"
                        + $" AND {fnCol} = {completionParam}"
                        + $" AND ({retryCol} = 0 OR {execCol} IS NULL OR {execCol} <= {execNowSql})"
                        + $" AND EXISTS (SELECT 1 FROM {wfMapping.Table} AS wf_exp {wfHint} WHERE wf_exp.{wfMapping.Id} = {wfCol}"
                        + $" AND wf_exp.{wfMapping.Status} = '{nameof(JobWorkflowStatus.Running)}'"
                        + $" AND wf_exp.{wfMapping.EndReason} IS NULL"
                        + $" AND wf_exp.{wfMapping.DeadlineAt} IS NOT NULL"
                        + $" AND wf_exp.{wfMapping.DeadlineAt} <= {wfNowSql})";

                    var granted = await JobsLeaseGrant
                        .GrantAsync<TTimeJob>(
                            JobsLeaseRows.TimeJobs<TTimeJob>(dbContext),
                            dbContext,
                            set,
                            candidateIds,
                            condition,
                            deadline: null,
                            LeaseDuration,
                            owner,
                            reclaimOwn: false,
                            supersededBefore: null,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (granted.Count == 0)
                    {
                        return [];
                    }

                    var grantedById = granted.ToDictionary(static g => g.Id);
                    var grantedIds = granted.Select(static g => g.Id).ToArray();
                    var rows = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)grantedIds).Contains(x.Id))
                        .Select(MappingExtensions.ForFlatTimeJob<TTimeJob>())
                        .ToDictionaryAsync(x => x.Id, ct)
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    // Preserve the ascending (DeadlineAt, Id) order from candidate selection.
                    var ordered = new List<TimeJobEntity>(granted.Count);
                    foreach (var candidateId in candidateIds)
                    {
                        if (
                            !grantedById.TryGetValue(candidateId, out var grant)
                            || !rows.TryGetValue(candidateId, out var entity)
                        )
                        {
                            continue;
                        }

                        entity.Status = JobStatus.Queued;
                        entity.Lease = new RowLeaseSnapshot(
                            grant.Generation,
                            RowLeaseState.Active,
                            grant.ExpiresAt,
                            owner,
                            grant.TakeoverCount
                        );
                        ordered.Add(entity);
                    }

                    return ordered;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var item in claimed)
        {
            yield return item;
        }
    }

    public async Task<Guid[]> SettleDeadlineExpiredMemberAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNull(leasedDescendants);

        return await _ExecuteWorkflowTxWithRetryAsync<Guid[]>(
                async (attempt, markCommitStarted, _, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    if (!_IsWorkflowInstanceMapped(dbContext))
                    {
                        return [];
                    }

                    // Level 1: lock the workflow instance and verify its deadline elapsed on the store clock.
                    var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, ct).ConfigureAwait(false);
                    var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    if (instance is null || instance.DeadlineAt is not { } deadlineAt || now < deadlineAt)
                    {
                        return [];
                    }

                    // Level 2: settle the step and its pre-leased untimed descendants in strict Id order under each
                    // row's own active lease fence.
                    var uniqueRows = new Dictionary<Guid, FencedRow<Guid>>(leasedDescendants.Length + 1)
                    {
                        [row.Key] = row,
                    };
                    foreach (var desc in leasedDescendants)
                    {
                        uniqueRows.TryAdd(desc.Key, desc);
                    }

                    var orderedRows = uniqueRows.Values.OrderBy(static r => r.Key).ToArray();
                    var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
                    var connection = JobsLeaseRows.Connection(dbContext);
                    var transaction = JobsLeaseRows.Transaction(dbContext);
                    var settledIds = new List<Guid>(orderedRows.Length);

                    foreach (var target in orderedRows)
                    {
                        var set = JobsRowSet
                            .For<TTimeJob>(dbContext)
                            .Value(nameof(TimeJobEntity.Status), JobStatus.Cancelled)
                            .Value(nameof(TimeJobEntity.CancelRequested), value: true)
                            .Value(nameof(TimeJobEntity.AttemptStartedAt), value: null)
                            .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
                            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                        var cancelAtCol = set.Column(nameof(TimeJobEntity.CancelRequestedAt));
                        var cancelAtNow = set.DatabaseNowSql(nameof(TimeJobEntity.CancelRequestedAt));
                        set.Expression(
                            nameof(TimeJobEntity.CancelRequestedAt),
                            $"COALESCE({cancelAtCol}, {cancelAtNow})"
                        );

                        var wfCol = set.Column(nameof(TimeJobEntity.WorkflowId));
                        var wfParam = set.Parameter(nameof(TimeJobEntity.WorkflowId), workflowId);
                        var compCol = set.Column(nameof(TimeJobEntity.CompensationForStepId));
                        var fnCol = set.Column(nameof(TimeJobEntity.Function));
                        var completionParam = set.Parameter(
                            nameof(TimeJobEntity.Function),
                            JobContract.WorkflowCompletionFunction
                        );
                        var statusCol = set.Column(nameof(TimeJobEntity.Status));
                        var idleParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Idle);
                        var queuedParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.Queued);
                        var runningParam = set.Parameter(nameof(TimeJobEntity.Status), JobStatus.InProgress);

                        var condition =
                            $"{wfCol} = {wfParam}"
                            + $" AND {compCol} IS NULL"
                            + $" AND {fnCol} <> {completionParam}"
                            + $" AND {statusCol} IN ({idleParam}, {queuedParam}, {runningParam})";

                        var settled = await FencedRows
                            .SettleAsync<Guid, bool>(
                                table,
                                connection,
                                transaction,
                                JobsLeaseRows.On(table, target),
                                set.ToWrite(condition),
                                static (_, _) => ValueTask.FromResult(true),
                                ct
                            )
                            .ConfigureAwait(false);

                        if (settled.IsAccepted)
                        {
                            settledIds.Add(target.Key);
                        }
                    }

                    if (settledIds.Count > 0)
                    {
                        // Level 3: pull future completion forward and release if ready.
                        await BringFutureWorkflowCompletionForwardAsync(dbContext, workflowId, ct)
                            .ConfigureAwait(false);
                        await _ReleaseReadyWorkflowCompletionInTxAsync(dbContext, workflowId, now, ct)
                            .ConfigureAwait(false);

                        // Level 4: close any open signal keys owned by settled wait descendants in ordinal key order.
                        if (_IsSignalKeysMapped(dbContext))
                        {
                            var lockedKeys = await _LockSignalKeysByOwnersAsync(
                                    dbContext,
                                    settledIds,
                                    includePendingPayload: false,
                                    ct
                                )
                                .ConfigureAwait(false);
                            var openKeys = lockedKeys
                                .Where(static k => k.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
                                .ToList();
                            if (openKeys.Count > 0)
                            {
                                await _CloseSignalKeysInTxAsync(dbContext, openKeys, now, ct).ConfigureAwait(false);
                            }
                        }

                        markCommitStarted();
                        await attempt.CommitAsync(ct).ConfigureAwait(false);
                    }

                    return [.. settledIds];
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Reads the immutable DeadlineAt column of a committed workflow instance without acquiring a Level 1 S-lock on
    // SQL Server, so paths that already hold Level 2 locks (such as wait arming during parent settlement) preserve
    // global Level 1 -> Level 2 lock order under non-RCSI Read Committed.
    private static async Task<DateTimeOffset?> _TryGetWorkflowDeadlineAtNoLockAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var wfMapping = WorkflowInstanceRelationalMapping.TryCreate(dbContext);
        if (wfMapping is null)
        {
            return null;
        }

        var provider = dbContext.Database.ProviderName;
        var connection = JobsLeaseRows.Connection(dbContext);
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var hint = string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
                ? "WITH (NOLOCK)"
                : string.Empty;

            await using var command = connection.CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                SELECT {wfMapping.DeadlineAt}
                FROM {wfMapping.Table} {hint}
                WHERE {wfMapping.Id} = @id
                """;
#pragma warning restore CA2100
            _AddParameter(command, "id", workflowId, DbType.Guid);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            if (await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
                ? new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero)
                : await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<WorkflowDeadlinePeek> _PeekNextWorkflowDeadlinePostgreSqlAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var wf = WorkflowInstanceRelationalMapping.Create(dbContext);
        var tj = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(dbContext);
            var scanLimit = _MaxBackedOffDeadlinePeekScan.ToString(CultureInfo.InvariantCulture);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                WITH clock AS (SELECT clock_timestamp() AS now),
                ready AS (
                    SELECT wf.{wf.DeadlineAt} AS due
                    FROM {wf.Table} AS wf
                    INNER JOIN {tj.Table} AS t
                        ON t.{tj.WorkflowId} = wf.{wf.Id}
                       AND t.{tj.Function} = @completionFunction
                    CROSS JOIN clock
                    WHERE wf.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
                      AND wf.{wf.EndReason} IS NULL
                      AND wf.{wf.DeadlineAt} IS NOT NULL
                      AND (t.{tj.Status} = '{nameof(JobStatus.Idle)}'
                           OR (t.{tj.Status} = '{nameof(JobStatus.Queued)}'
                               AND NOT (t.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t.{tj.Lease.ExpiresAt} > clock.now)))
                      AND (t.{tj.RetryCount} = 0 OR t.{tj.ExecutionTime} IS NULL OR t.{tj.ExecutionTime} <= clock.now)
                    ORDER BY wf.{wf.DeadlineAt}, wf.{wf.Id}
                    LIMIT 1
                ),
                backed_off AS (
                    SELECT MIN(GREATEST(sub.deadline_at, sub.execution_time)) AS due
                    FROM (
                        SELECT wf2.{wf.DeadlineAt} AS deadline_at, t2.{tj.ExecutionTime} AS execution_time
                        FROM {wf.Table} AS wf2
                        INNER JOIN {tj.Table} AS t2
                            ON t2.{tj.WorkflowId} = wf2.{wf.Id}
                           AND t2.{tj.Function} = @completionFunction
                        CROSS JOIN clock
                        WHERE ((SELECT due FROM ready) IS NULL OR (SELECT due FROM ready) > clock.now)
                          AND wf2.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
                          AND wf2.{wf.EndReason} IS NULL
                          AND wf2.{wf.DeadlineAt} IS NOT NULL
                          AND ((SELECT due FROM ready) IS NULL OR wf2.{wf.DeadlineAt} < (SELECT due FROM ready))
                          AND (t2.{tj.Status} = '{nameof(JobStatus.Idle)}'
                               OR (t2.{tj.Status} = '{nameof(JobStatus.Queued)}'
                                   AND NOT (t2.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t2.{tj.Lease.ExpiresAt} > clock.now)))
                          AND t2.{tj.RetryCount} > 0
                          AND t2.{tj.ExecutionTime} IS NOT NULL
                          AND t2.{tj.ExecutionTime} > clock.now
                        ORDER BY wf2.{wf.DeadlineAt}, wf2.{wf.Id}
                        LIMIT {scanLimit}
                    ) AS sub
                )
                SELECT clock.now, (SELECT due FROM ready), (SELECT due FROM backed_off)
                FROM clock;
                """;
#pragma warning restore CA2100
            _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return WorkflowDeadlinePeek.None;
            }

            var now = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
            var readyDue = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken).ConfigureAwait(false);
            var backedOffDue = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false);

            return _BuildDeadlinePeek(now, readyDue, backedOffDue);
        }
        finally
        {
            if (openedHere)
            {
                await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<WorkflowDeadlinePeek> _PeekNextWorkflowDeadlineSqlServerAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var wf = WorkflowInstanceRelationalMapping.Create(dbContext);
        var tj = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(dbContext);
            var scanLimit = _MaxBackedOffDeadlinePeekScan.ToString(CultureInfo.InvariantCulture);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                DECLARE @nowUtc datetime2(7) = CAST(@now AS datetime2(7));
                DECLARE @readyDue datetimeoffset(7) = NULL;
                DECLARE @backedOffDue datetimeoffset(7) = NULL;

                SELECT TOP (1) @readyDue = wf.{wf.DeadlineAt}
                FROM {wf.Table} AS wf
                INNER JOIN {tj.Table} AS t
                    ON t.{tj.WorkflowId} = wf.{wf.Id}
                   AND t.{tj.Function} = @completionFunction
                WHERE wf.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
                  AND wf.{wf.EndReason} IS NULL
                  AND wf.{wf.DeadlineAt} IS NOT NULL
                  AND (t.{tj.Status} = '{nameof(JobStatus.Idle)}'
                       OR (t.{tj.Status} = '{nameof(JobStatus.Queued)}'
                           AND NOT (t.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t.{tj.Lease.ExpiresAt} > @now)))
                  AND (t.{tj.RetryCount} = 0 OR t.{tj.ExecutionTime} IS NULL OR t.{tj.ExecutionTime} <= @nowUtc)
                ORDER BY wf.{wf.DeadlineAt}, wf.{wf.Id};

                IF @readyDue IS NULL OR @readyDue > @now
                BEGIN
                    SELECT @backedOffDue = MIN(
                        CASE
                            WHEN TODATETIMEOFFSET(sub.execution_time, 0) > sub.deadline_at
                                THEN TODATETIMEOFFSET(sub.execution_time, 0)
                            ELSE sub.deadline_at
                        END
                    )
                    FROM (
                        SELECT TOP ({scanLimit}) wf2.{wf.DeadlineAt} AS deadline_at, t2.{tj.ExecutionTime} AS execution_time
                        FROM {wf.Table} AS wf2
                        INNER JOIN {tj.Table} AS t2
                            ON t2.{tj.WorkflowId} = wf2.{wf.Id}
                           AND t2.{tj.Function} = @completionFunction
                        WHERE wf2.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
                          AND wf2.{wf.EndReason} IS NULL
                          AND wf2.{wf.DeadlineAt} IS NOT NULL
                          AND (@readyDue IS NULL OR wf2.{wf.DeadlineAt} < @readyDue)
                          AND (t2.{tj.Status} = '{nameof(JobStatus.Idle)}'
                               OR (t2.{tj.Status} = '{nameof(JobStatus.Queued)}'
                                   AND NOT (t2.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t2.{tj.Lease.ExpiresAt} > @now)))
                          AND t2.{tj.RetryCount} > 0
                          AND t2.{tj.ExecutionTime} IS NOT NULL
                          AND t2.{tj.ExecutionTime} > @nowUtc
                        ORDER BY wf2.{wf.DeadlineAt}, wf2.{wf.Id}
                    ) AS sub;
                END

                SELECT @now, @readyDue, @backedOffDue;
                """;
#pragma warning restore CA2100
            _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return WorkflowDeadlinePeek.None;
            }

            var now = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
            var readyDue = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken).ConfigureAwait(false);
            var backedOffDue = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false);

            return _BuildDeadlinePeek(now, readyDue, backedOffDue);
        }
        finally
        {
            if (openedHere)
            {
                await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<WorkflowDeadlinePeek> _PeekNextWorkflowDeadlinePortableAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        DateTime? earliestWakeUtc = null;
        DateTimeOffset? cursorDeadline = null;
        Guid? cursorId = null;

        for (var page = 0; page < _MaxPortableDeadlinePages; page++)
        {
            var query = dbContext
                .Set<JobWorkflowInstanceEntity>()
                .AsNoTracking()
                .Where(x => x.Status == JobWorkflowStatus.Running && x.EndReason == null && x.DeadlineAt != null);

            if (cursorDeadline is { } afterDeadline && cursorId is { } afterId)
            {
                query = query.Where(x =>
                    x.DeadlineAt > afterDeadline || (x.DeadlineAt == afterDeadline && x.Id.CompareTo(afterId) > 0)
                );
            }

            var candidates = await query
                .OrderBy(x => x.DeadlineAt)
                .ThenBy(x => x.Id)
                .Take(_MaxBackedOffDeadlinePeekScan)
                .Select(x => new { x.Id, DeadlineAt = x.DeadlineAt!.Value })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            if (candidates.Length == 0)
            {
                break;
            }

            var candidateIds = candidates.Select(static c => c.Id).ToArray();
            var completions = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x =>
                    x.WorkflowId != null
                    && ((IEnumerable<Guid>)candidateIds).Contains(x.WorkflowId.Value)
                    && x.Function == JobContract.WorkflowCompletionFunction
                )
                .Select(x => new
                {
                    WorkflowId = x.WorkflowId!.Value,
                    x.Status,
                    x.RetryCount,
                    x.ExecutionTime,
                    LeaseState = x.Lease.State,
                    LeaseExpiresAt = x.Lease.ExpiresAt,
                })
                .ToDictionaryAsync(x => x.WorkflowId, cancellationToken)
                .ConfigureAwait(false);

            foreach (var candidate in candidates)
            {
                if (earliestWakeUtc is { } currentBest && candidate.DeadlineAt.UtcDateTime >= currentBest)
                {
                    return new WorkflowDeadlinePeek
                    {
                        StoreUtcNow = now.UtcDateTime,
                        NextWakeUtc = earliestWakeUtc,
                        HasDueExpired = false,
                    };
                }

                if (!completions.TryGetValue(candidate.Id, out var comp))
                {
                    continue;
                }

                var claimable =
                    comp.Status == JobStatus.Idle
                    || (
                        comp.Status == JobStatus.Queued
                        && !(comp.LeaseState == RowLeaseState.Active && comp.LeaseExpiresAt > now)
                    );
                if (!claimable)
                {
                    continue;
                }

                var backedOff = comp.RetryCount > 0 && comp.ExecutionTime is { } retryDue && retryDue > now.UtcDateTime;

                if (!backedOff)
                {
                    if (candidate.DeadlineAt <= now)
                    {
                        return new WorkflowDeadlinePeek
                        {
                            StoreUtcNow = now.UtcDateTime,
                            NextWakeUtc = now.UtcDateTime,
                            HasDueExpired = true,
                        };
                    }

                    var candidateUtc = candidate.DeadlineAt.UtcDateTime;
                    if (earliestWakeUtc is null || candidateUtc < earliestWakeUtc.Value)
                    {
                        earliestWakeUtc = candidateUtc;
                    }

                    return new WorkflowDeadlinePeek
                    {
                        StoreUtcNow = now.UtcDateTime,
                        NextWakeUtc = earliestWakeUtc,
                        HasDueExpired = false,
                    };
                }

                var effectiveUtc =
                    comp.ExecutionTime!.Value > candidate.DeadlineAt.UtcDateTime
                        ? comp.ExecutionTime.Value
                        : candidate.DeadlineAt.UtcDateTime;
                if (earliestWakeUtc is null || effectiveUtc < earliestWakeUtc.Value)
                {
                    earliestWakeUtc = effectiveUtc;
                }
            }

            if (candidates.Length < _MaxBackedOffDeadlinePeekScan)
            {
                break;
            }

            var last = candidates[^1];
            cursorDeadline = last.DeadlineAt;
            cursorId = last.Id;
        }

        return new WorkflowDeadlinePeek
        {
            StoreUtcNow = now.UtcDateTime,
            NextWakeUtc = earliestWakeUtc,
            HasDueExpired = false,
        };
    }

    private static WorkflowDeadlinePeek _BuildDeadlinePeek(
        DateTimeOffset now,
        DateTimeOffset? readyDue,
        DateTimeOffset? backedOffDue
    )
    {
        if (readyDue is { } ready && ready <= now)
        {
            return new WorkflowDeadlinePeek
            {
                StoreUtcNow = now.UtcDateTime,
                NextWakeUtc = now.UtcDateTime,
                HasDueExpired = true,
            };
        }

        DateTimeOffset? earliest = readyDue;
        if (backedOffDue is { } backed && (earliest is null || backed < earliest.Value))
        {
            earliest = backed;
        }

        return new WorkflowDeadlinePeek
        {
            StoreUtcNow = now.UtcDateTime,
            NextWakeUtc = earliest?.UtcDateTime,
            HasDueExpired = false,
        };
    }

    private static async Task<List<Guid>> _SelectExpiredCompletionCandidatesPostgreSqlAsync(
        TDbContext dbContext,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var wf = WorkflowInstanceRelationalMapping.Create(dbContext);
        var tj = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);

        await using var command = connection.CreateCommand();
        command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = $"""
            WITH clock AS (SELECT clock_timestamp() AS now)
            SELECT t.{tj.Id}
            FROM {wf.Table} AS wf
            INNER JOIN {tj.Table} AS t
                ON t.{tj.WorkflowId} = wf.{wf.Id}
               AND t.{tj.Function} = @completionFunction
            CROSS JOIN clock
            WHERE wf.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
              AND wf.{wf.EndReason} IS NULL
              AND wf.{wf.DeadlineAt} IS NOT NULL
              AND wf.{wf.DeadlineAt} <= clock.now
              AND (t.{tj.Status} = '{nameof(JobStatus.Idle)}'
                   OR (t.{tj.Status} = '{nameof(JobStatus.Queued)}'
                       AND NOT (t.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t.{tj.Lease.ExpiresAt} > clock.now)))
              AND (t.{tj.RetryCount} = 0 OR t.{tj.ExecutionTime} IS NULL OR t.{tj.ExecutionTime} <= clock.now)
            ORDER BY wf.{wf.DeadlineAt}, wf.{wf.Id}
            LIMIT @limit
            FOR UPDATE OF t SKIP LOCKED;
            """;
#pragma warning restore CA2100
        _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);
        _AddParameter(command, "limit", maxBatchSize, DbType.Int32);

        var ids = new List<Guid>(Math.Min(maxBatchSize, 64));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private static async Task<List<Guid>> _SelectExpiredCompletionCandidatesSqlServerAsync(
        TDbContext dbContext,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var wf = WorkflowInstanceRelationalMapping.Create(dbContext);
        var tj = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);

        await using var command = connection.CreateCommand();
        command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        command.CommandText = $"""
            DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
            DECLARE @nowUtc datetime2(7) = CAST(@now AS datetime2(7));
            SELECT TOP (@limit) t.{tj.Id}
            FROM {wf.Table} AS wf
            INNER JOIN {tj.Table} AS t WITH (UPDLOCK, READPAST, ROWLOCK)
                ON t.{tj.WorkflowId} = wf.{wf.Id}
               AND t.{tj.Function} = @completionFunction
            WHERE wf.{wf.Status} = '{nameof(JobWorkflowStatus.Running)}'
              AND wf.{wf.EndReason} IS NULL
              AND wf.{wf.DeadlineAt} IS NOT NULL
              AND wf.{wf.DeadlineAt} <= @now
              AND (t.{tj.Status} = '{nameof(JobStatus.Idle)}'
                   OR (t.{tj.Status} = '{nameof(JobStatus.Queued)}'
                       AND NOT (t.{tj.Lease.State} = {_ActiveLeaseStateLiteral} AND t.{tj.Lease.ExpiresAt} > @now)))
              AND (t.{tj.RetryCount} = 0 OR t.{tj.ExecutionTime} IS NULL OR t.{tj.ExecutionTime} <= @nowUtc)
            ORDER BY wf.{wf.DeadlineAt}, wf.{wf.Id};
            """;
#pragma warning restore CA2100
        _AddParameter(command, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);
        _AddParameter(command, "limit", maxBatchSize, DbType.Int32);

        var ids = new List<Guid>(Math.Min(maxBatchSize, 64));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<List<Guid>> _SelectExpiredCompletionCandidatesPortableAsync(
        TDbContext dbContext,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Max(maxBatchSize, _MaxBackedOffDeadlinePeekScan);
        var selected = new List<Guid>(Math.Min(maxBatchSize, 64));
        DateTimeOffset? cursorDeadline = null;
        Guid? cursorId = null;

        for (var page = 0; page < _MaxPortableDeadlinePages && selected.Count < maxBatchSize; page++)
        {
            var query = dbContext
                .Set<JobWorkflowInstanceEntity>()
                .AsNoTracking()
                .Where(x =>
                    x.Status == JobWorkflowStatus.Running
                    && x.EndReason == null
                    && x.DeadlineAt != null
                    && x.DeadlineAt <= now
                );

            if (cursorDeadline is { } afterDeadline && cursorId is { } afterId)
            {
                query = query.Where(x =>
                    x.DeadlineAt > afterDeadline || (x.DeadlineAt == afterDeadline && x.Id.CompareTo(afterId) > 0)
                );
            }

            var candidates = await query
                .OrderBy(x => x.DeadlineAt)
                .ThenBy(x => x.Id)
                .Take(pageSize)
                .Select(x => new { x.Id, DeadlineAt = x.DeadlineAt!.Value })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            if (candidates.Length == 0)
            {
                break;
            }

            var candidateIds = candidates.Select(static c => c.Id).ToArray();
            var completions = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x =>
                    x.WorkflowId != null
                    && ((IEnumerable<Guid>)candidateIds).Contains(x.WorkflowId.Value)
                    && x.Function == JobContract.WorkflowCompletionFunction
                )
                .Select(x => new
                {
                    x.Id,
                    WorkflowId = x.WorkflowId!.Value,
                    x.Status,
                    x.RetryCount,
                    x.ExecutionTime,
                    LeaseState = x.Lease.State,
                    LeaseExpiresAt = x.Lease.ExpiresAt,
                })
                .ToDictionaryAsync(x => x.WorkflowId, cancellationToken)
                .ConfigureAwait(false);

            foreach (var candidate in candidates)
            {
                if (selected.Count >= maxBatchSize)
                {
                    break;
                }

                if (!completions.TryGetValue(candidate.Id, out var comp))
                {
                    continue;
                }

                var claimable =
                    comp.Status == JobStatus.Idle
                    || (
                        comp.Status == JobStatus.Queued
                        && !(comp.LeaseState == RowLeaseState.Active && comp.LeaseExpiresAt > now)
                    );
                if (!claimable)
                {
                    continue;
                }

                if (comp.RetryCount > 0 && comp.ExecutionTime is { } retryDue && retryDue > now.UtcDateTime)
                {
                    continue;
                }

                selected.Add(comp.Id);
            }

            if (candidates.Length < pageSize)
            {
                break;
            }

            var last = candidates[^1];
            cursorDeadline = last.DeadlineAt;
            cursorId = last.Id;
        }

        return selected;
    }
}
