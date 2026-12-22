// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset assignment.
namespace Headless.Jobs.Infrastructure;

internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private const int _MaxCancelWorkflowDeadlockAttempts = 5;

    // Test seam: invoked on each CancelWorkflowAsync attempt after locking the workflow instance and before locking
    // unfinished members, so tests can deterministically interleave concurrent writers and deadlocks. Null in prod.
    internal Func<int, Task>? OnCancelWorkflowBeforeMemberLock { get; set; }

    public async Task<TimeJobDueTimeSeedResult> AddWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        TTimeJob completionJob,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
        JobIntentFingerprint.RejectOrdinaryMutation(root);
        _ValidateWorkflowGraphMetadata(root, completionJob);
        var waits = _CollectAndValidateWorkflowWaits(root);

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, TimeJobDueTimeSeedResult>(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var storeUtcNow = seeder is null
                        ? (DateTime?)null
                        : await _ResolveDueTimesAsync(dbContext, [root, completionJob], seeder, ct)
                            .ConfigureAwait(false);

                    var replacedExpired = await _ReserveWorkflowSignalKeysAsync(dbContext, instance.Id, waits, ct)
                        .ConfigureAwait(false);

                    await dbContext.Set<JobWorkflowInstanceEntity>().AddAsync(instance, ct).ConfigureAwait(false);
                    await dbContext.Set<TTimeJob>().AddRangeAsync([root, completionJob], ct).ConfigureAwait(false);
                    await _GuardTimeJobParentReferencesAsync(
                            dbContext,
                            dbContext.ChangeTracker.Entries<TTimeJob>().Select(entry => entry.Entity.Id),
                            ct
                        )
                        .ConfigureAwait(false);
                    var affected = await dbContext
                        .SaveChangesAndStampAsync<TTimeJob, TCronJob>(ct)
                        .ConfigureAwait(false);
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new TimeJobDueTimeSeedResult
                    {
                        StoreUtcNow = storeUtcNow,
                        AffectedRows = affected,
                        ReplacedExpiredSignalReplies = replacedExpired.Count > 0 ? replacedExpired : null,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    async Task<TimeJobDueTimeSeedResult> ICoordinatedJobWriter<TTimeJob, TCronJob>.WriteWorkflowAsync(
        JobWorkflowInstanceEntity instance,
        TTimeJob root,
        TTimeJob completionJob,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(instance);
        Argument.IsNotNull(root);
        Argument.IsNotNull(completionJob);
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
            };
        }

        return waits.Count > 0
            ? await _WithSavepointAsync(dbContext, "workflow enqueue", writeAsync, cancellationToken)
                .ConfigureAwait(false)
            : await writeAsync().ConfigureAwait(false);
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
            .Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(setters => setters.SetChangedAt(), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        return _ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return null;
                }

                var instance = await dbContext
                    .Set<JobWorkflowInstanceEntity>()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == workflowId, ct)
                    .ConfigureAwait(false);

                if (instance is null)
                {
                    return null;
                }

                var counts = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x =>
                        x.WorkflowId != null
                        && x.WorkflowId == workflowId
                        && x.Function != JobContract.WorkflowCompletionFunction
                    )
                    .GroupBy(x => x.Status)
                    .Select(group => new { Status = group.Key, Count = group.Count() })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                var stepCounts = new Dictionary<JobStatus, int>(counts.Length);
                foreach (var entry in counts)
                {
                    stepCounts[entry.Status] = entry.Count;
                }

                return new JobWorkflowRun
                {
                    Id = instance.Id,
                    Name = instance.Name,
                    RootFunction = instance.RootFunction,
                    Status = instance.Status,
                    TenantId = instance.TenantId,
                    CorrelationId = instance.CorrelationId,
                    CancelRequested = instance.CancelRequested,
                    CreatedAt = instance.CreatedAt,
                    CompletedAt = instance.CompletedAt,
                    StepCounts = stepCounts,
                };
            },
            cancellationToken
        );
    }

    public Task<JobWorkflowStatus?> GetWorkflowStatusAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        return _ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (!_IsWorkflowInstanceMapped(dbContext))
                {
                    return null;
                }

                return await dbContext
                    .Set<JobWorkflowInstanceEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == workflowId)
                    .Select(x => (JobWorkflowStatus?)x.Status)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    // Under SQL Server default Read Committed (without RCSI), a concurrent reader scanning TimeJobs by Status or Id
    // while steps transition status can be chosen as a transient deadlock victim (1205). Pure AsNoTracking reads have
    // no side effects, so retry them cleanly on a database deadlock.
    private async Task<TResult> _ExecuteReadWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken
    )
    {
        for (var retry = 0; ; retry++)
        {
            ISqlDialect? dialect = null;
            try
            {
                await using var dbContext = await DbContextFactory
                    .CreateDbContextAsync(cancellationToken)
                    .ConfigureAwait(false);
                dialect = JobsSqlDialects.Resolve(dbContext);
                return await read(dbContext, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (retry + 1 < _MaxCancelWorkflowDeadlockAttempts
                    && !cancellationToken.IsCancellationRequested
                    && dialect is not null
                    && _IsDeadlock(dialect, ex)
                )
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<WorkflowCancellationResult> CancelWorkflowAsync(
        Guid workflowId,
        string? callerTenantId,
        bool rejectCrossTenant,
        CancellationToken cancellationToken = default
    )
    {
        // A member's terminal write or timed-child reconcile takes row locks without locking the instance first, so
        // cancelling a live workflow can deadlock against it (40P01 on PostgreSQL, 1205 on SQL Server). Retry the whole
        // transaction on a deadlock raised before commit starts.
        for (var retry = 0; ; retry++)
        {
            var commitStarted = false;
            ISqlDialect? dialect = null;

            try
            {
                return await JobsStoreTransaction
                    .ExecuteAsync<TDbContext, WorkflowCancellationResult>(
                        DbContextFactory,
                        async (attempt, ct) =>
                        {
                            var dbContext = attempt.DbContext;
                            if (!_IsWorkflowInstanceMapped(dbContext))
                            {
                                return WorkflowCancellationResult.Refused;
                            }

                            dialect = JobsSqlDialects.Resolve(dbContext);
                            var instance = await _LockWorkflowInstanceAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);
                            if (instance is null)
                            {
                                return WorkflowCancellationResult.Refused;
                            }

                            if (
                                !JobContract.IsWorkflowTenantAllowed(
                                    instance.TenantId,
                                    callerTenantId,
                                    rejectCrossTenant
                                )
                            )
                            {
                                return WorkflowCancellationResult.Refused;
                            }

                            if (instance.Status != JobWorkflowStatus.Running || instance.CancelRequested)
                            {
                                return WorkflowCancellationResult.Refused;
                            }

                            if (OnCancelWorkflowBeforeMemberLock is { } hook)
                            {
                                await hook(retry).ConfigureAwait(false);
                            }

                            var lockedMembers = await _LockUnfinishedWorkflowMembersAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);

                            if (lockedMembers.Count == 0)
                            {
                                return WorkflowCancellationResult.Refused;
                            }

                            var idleIds = lockedMembers
                                .Where(static x => x.Status == JobStatus.Idle)
                                .Select(static x => x.Id)
                                .ToArray();
                            var activeIds = lockedMembers
                                .Where(static x =>
                                    x.Status is JobStatus.Queued or JobStatus.InProgress && !x.CancelRequested
                                )
                                .Select(static x => x.Id)
                                .ToArray();

                            var jobs = dbContext.Set<TTimeJob>();

                            if (idleIds.Length > 0)
                            {
                                await jobs.Where(x => ((IEnumerable<Guid>)idleIds).Contains(x.Id))
                                    .ExecuteUpdateAsync(
                                        setters =>
                                            setters
                                                .SetChangedAt()
                                                .SetProperty(x => x.CancelRequested, valueExpression: true)
                                                .SetProperty(x => x.Status, JobStatus.Cancelled)
                                                .SetProperty(x => x.ExecutedAt, _ => DateTime.UtcNow)
                                                .EndLease(RowLeaseState.Revoked)
                                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            if (activeIds.Length > 0)
                            {
                                await jobs.Where(x => ((IEnumerable<Guid>)activeIds).Contains(x.Id))
                                    .ExecuteUpdateAsync(
                                        setters =>
                                            setters
                                                .SetChangedAt()
                                                .SetProperty(x => x.CancelRequested, valueExpression: true)
                                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            await dbContext
                                .Set<JobWorkflowInstanceEntity>()
                                .Where(x => x.Id == workflowId && x.Status == JobWorkflowStatus.Running)
                                .ExecuteUpdateAsync(
                                    setters =>
                                        setters
                                            .SetChangedAt()
                                            .SetProperty(x => x.CancelRequested, valueExpression: true),
                                    ct
                                )
                                .ConfigureAwait(false);

                            await BringFutureWorkflowCompletionForwardAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);

                            // Level 4: close all open (Reserved/Armed) signal keys owned by this workflow.
                            await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, ct)
                                .ConfigureAwait(false);

                            commitStarted = true;
                            await attempt.CommitAsync(ct).ConfigureAwait(false);

                            return new WorkflowCancellationResult { Accepted = true, CancelledIds = idleIds };
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
                when (!commitStarted
                    && retry + 1 < _MaxCancelWorkflowDeadlockAttempts
                    && !cancellationToken.IsCancellationRequested
                    && dialect is not null
                    && _IsDeadlock(dialect, ex)
                )
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        FencedRow<Guid> completionRow,
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(completionRow);

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, WorkflowCompletionResult>(
                DbContextFactory,
                async (attempt, ct) =>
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

                    var members = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x =>
                            x.WorkflowId != null
                            && x.WorkflowId == workflowId
                            && x.Function != JobContract.WorkflowCompletionFunction
                        )
                        .Select(x => new WorkflowMemberProjection
                        {
                            Id = x.Id,
                            ParentId = x.ParentId,
                            RunCondition = x.RunCondition,
                            JoinId = x.JoinId,
                            JoinPolicy = x.JoinPolicy,
                            Status = x.Status,
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
                    var addressed = JobsLeaseRows.On(table, completionRow);
                    var connection = JobsLeaseRows.Connection(dbContext);
                    var transaction = JobsLeaseRows.Transaction(dbContext);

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

                        await attempt.CommitAsync(ct).ConfigureAwait(false);
                        return WorkflowCompletionResult.Waiting;
                    }

                    var outcome = JobWorkflowOutcomeEvaluator.Evaluate(instance.CancelRequested, members);

                    string? holder = null;
                    if (AttemptsMapped<TimeJobAttemptEntity>())
                    {
                        holder = await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x => x.Id == completionRow.Key)
                            .Select(x => x.Lease.Holder)
                            .FirstOrDefaultAsync(ct)
                            .ConfigureAwait(false);
                    }

                    var settleSet = JobsRowSet
                        .For<TTimeJob>(dbContext)
                        .Value(nameof(TimeJobEntity.Status), JobStatus.Succeeded)
                        .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
                        .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                    var settled = await FencedRows
                        .SettleAsync(table, connection, transaction, addressed, settleSet.ToWrite(), ct)
                        .ConfigureAwait(false);

                    if (settled != LeaseSettlementStatus.Settled)
                    {
                        // Lost fence: return without committing so nothing leaks on fence loss.
                        return WorkflowCompletionResult.Lost;
                    }

                    if (AttemptsMapped<TimeJobAttemptEntity>())
                    {
                        await JobsAttemptLedger
                            .CloseAsync<TimeJobAttemptEntity>(
                                dbContext,
                                [(completionRow.Key, holder)],
                                StoreAttemptEnd(JobAttemptOutcome.Succeeded, reason: null),
                                insertWhenMissing: true,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    // Finalize the already-locked instance as the final statement before commit so its ChangedAt
                    // reflects the commit instant as closely as single-statement row writes.
                    var transitioned =
                        instance.Status == JobWorkflowStatus.Running
                        && await _FinalizeWorkflowInstanceAsync(dbContext, workflowId, outcome, ct)
                            .ConfigureAwait(false);

                    // Non-retryable workflow outcomes close any remaining Reserved/Armed signal keys; Failed keeps
                    // Reserved keys open with any held replies for future workflow retry.
                    if (transitioned && outcome is JobWorkflowStatus.Succeeded or JobWorkflowStatus.Cancelled)
                    {
                        await _CloseOpenSignalKeysForWorkflowInTxAsync(dbContext, workflowId, ct).ConfigureAwait(false);
                    }

                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new WorkflowCompletionResult
                    {
                        InstanceTransitioned = transitioned,
                        Settled = true,
                        FinalStatus = transitioned ? outcome : null,
                        RootFunction = transitioned ? instance.RootFunction : null,
                    };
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

        // Re-stamps a ready Idle completion row to the store's now regardless of whether its current due time is in
        // the past or the future, so a cancelled future workflow completes immediately instead of waiting until its
        // original start time.
        var updated = await jobs.Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status == JobStatus.Idle
            )
            .WhereWorkflowCompletionReady(jobs)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ExecutionTime, _ => DateTime.UtcNow)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (updated == 0)
        {
            return null;
        }

        return await jobs.AsNoTracking()
            .Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
            )
            .Select(x => x.ExecutionTime)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool _IsWorkflowInstanceMapped(DbContext dbContext)
    {
        return dbContext.Model.FindEntityType(typeof(JobWorkflowInstanceEntity)) is not null;
    }

    private static bool _IsDeadlock(ISqlDialect dialect, Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException dbEx && dialect.Classify(dbEx) == SqlErrorKind.Deadlock)
            {
                return true;
            }
        }

        return false;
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
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.CancelRequested}
                FROM {mapping.Table}
                WHERE {mapping.Id} = @id
                FOR UPDATE
                """,
            "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.CancelRequested}
                FROM {mapping.Table} WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                WHERE {mapping.Id} = @id
                """,
            _ => $"""
                SELECT {mapping.Status}, {mapping.TenantId}, {mapping.RootFunction}, {mapping.CancelRequested}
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

        var statusText = reader.GetString(0);
        var status = Enum.Parse<JobWorkflowStatus>(statusText, ignoreCase: false);
        var tenantId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(1);
        var rootFunction = reader.GetString(2);
        var cancelRequested = reader.GetBoolean(3);

        return new LockedWorkflowInstance(status, tenantId, rootFunction, cancelRequested);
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

    private async Task<bool> _FinalizeWorkflowInstanceAsync(
        TDbContext dbContext,
        Guid workflowId,
        JobWorkflowStatus outcome,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var mapping = WorkflowInstanceRelationalMapping.Create(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
        {
            // Capture the statement clock once so CompletedAt and PurgeAfter share the exact same instant.
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                WITH clock AS (SELECT clock_timestamp() AS now)
                UPDATE {mapping.Table}
                SET {mapping.Status} = @status,
                    {mapping.CompletedAt} = clock.now,
                    {mapping.PurgeAfter} = CASE WHEN {mapping.RetentionSeconds} IS NULL THEN NULL
                                                ELSE clock.now + ({mapping.RetentionSeconds} * INTERVAL '1 second') END,
                    {mapping.ChangedAt} = GREATEST(clock.now, {mapping.ChangedAt} + INTERVAL '1 microsecond')
                FROM clock
                WHERE {mapping.Id} = @id AND {mapping.Status} = @runningStatus
                """;
#pragma warning restore CA2100
            _AddParameter(command, "id", workflowId, DbType.Guid);
            _AddParameter(command, "status", outcome.ToString(), DbType.String);
            _AddParameter(command, "runningStatus", nameof(JobWorkflowStatus.Running), DbType.String);

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            // Capture the statement clock once as UTC datetimeoffset(7) so CompletedAt and PurgeAfter share the exact
            // same instant, and use DATEADD(second, int, datetimeoffset) which supports multi-day/multi-year retentions.
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = $"""
                DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
                DECLARE @nowUtc datetime2(7) = CAST(@now AS datetime2(7));
                UPDATE {mapping.Table}
                SET {mapping.Status} = @status,
                    {mapping.CompletedAt} = @now,
                    {mapping.PurgeAfter} = CASE WHEN {mapping.RetentionSeconds} IS NULL THEN NULL
                                                ELSE DATEADD(second, {mapping.RetentionSeconds}, @now) END,
                    {mapping.ChangedAt} = CASE WHEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) > @nowUtc
                                               THEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) ELSE @nowUtc END
                WHERE {mapping.Id} = @id AND {mapping.Status} = @runningStatus;
                """;
#pragma warning restore CA2100
            _AddParameter(command, "id", workflowId, DbType.Guid);
            _AddParameter(command, "status", outcome.ToString(), DbType.String);
            _AddParameter(command, "runningStatus", nameof(JobWorkflowStatus.Running), DbType.String);

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        // Portable fallback (e.g., SQLite): compute on TimeProvider's UTC clock.
        var completedAt = TimeProvider.GetUtcNow();
        var affected = await dbContext
            .Set<JobWorkflowInstanceEntity>()
            .Where(x => x.Id == workflowId && x.Status == JobWorkflowStatus.Running)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.Status, outcome)
                        .SetProperty(x => x.CompletedAt, completedAt)
                        .SetProperty(
                            x => x.PurgeAfter,
                            x => x.RetentionSeconds == null ? null : completedAt.AddSeconds(x.RetentionSeconds.Value)
                        ),
                cancellationToken
            )
            .ConfigureAwait(false);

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
        JobWorkflowStatus Status,
        string? TenantId,
        string RootFunction,
        bool CancelRequested
    );

    private readonly record struct LockedWorkflowMember(Guid Id, JobStatus Status, bool CancelRequested);
}
