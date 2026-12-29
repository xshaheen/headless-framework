// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.Fencing;
using Headless.Internal;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset assignment.
namespace Headless.Jobs.Infrastructure;

internal abstract partial class BasePersistenceProvider<TDbContext>(
    IDbContextFactory<TDbContext> dbContextFactory,
    TimeProvider timeProvider,
    IGuidGenerator guidGenerator,
    IJobsOwnerIdentity ownerIdentity,
    SchedulerOptionsBuilder optionsBuilder,
    ICache? cache,
    IJobsClaimStrategy claimStrategy,
    ILogger logger,
    JobsRunFilter? runFilter = null,
    JobsClusterConcurrency? clusterConcurrency = null,
    TimeProvider? autonomousRetryClock = null
)
    where TDbContext : DbContext
{
    protected IDbContextFactory<TDbContext> DbContextFactory { get; } = dbContextFactory;

    protected ILogger Logger { get; } = logger;

    // Which functions this host claims. Applied to every root claim, acquire, and next-occurrence read, never to an
    // in-tree descendant, which runs with the root that claimed it.
    protected JobsRunFilter RunFilter { get; } = runFilter ?? JobsRunFilter.All;

    // Cluster-limited functions are never acquired immediately; the scheduler's claim leases them against the limit.
    protected JobsClusterConcurrency ClusterConcurrency { get; } = clusterConcurrency ?? JobsClusterConcurrency.None;

    // Lease window: every claim and renewal grants the attempt LeaseDuration from the database clock.
    protected TimeSpan LeaseDuration { get; } = optionsBuilder.LeaseDuration;

    // Renewal cadence: deadlock retries on a lease renewal must finish inside this interval.
    protected TimeSpan LeaseRenewalInterval { get; } = optionsBuilder.ResolveLeaseRenewalInterval();

    // How long detached signal tombstones survive after closing and workflow deletion.
    protected TimeSpan SignalTombstoneRetention { get; } = optionsBuilder.SignalTombstoneRetention;

    // Grace period after workflow cancellation is requested before an active step's renewal is refused.
    protected TimeSpan WorkflowCancellationGrace { get; } = optionsBuilder.WorkflowCancellationGrace;

    // Dispatch grace before an unclaimable workflow member fails with DispatchGraceExpired.
    protected TimeSpan WorkflowDispatchGrace { get; } = optionsBuilder.WorkflowDispatchGrace;

    private const string _CompensationAttemptTimedOutReason =
        "Compensation attempt exceeded its configured attempt timeout.";

    // The maximum number of nodes on a root-to-leaf path that hydration traverses (root = depth 1). A timed
    // descendant is a boundary — excluded from the in-tree walk, claimed independently.
    protected int MaxChainDepth { get; } = optionsBuilder.MaxChainDepth;

    // Runtime owner accessor. Stamp/acquire sites read the current cluster/node@incarnation via TryGetStampOwner
    // and refuse to touch rows when membership is not established (registration pending or membership lost).
    protected IJobsOwnerIdentity OwnerIdentity { get; } = ownerIdentity;

    protected TimeProvider TimeProvider { get; } = timeProvider;

    // Measures the retry budget and back-off of _ExecuteAutonomousWithDeadlockRetryAsync. A retry rides out a fault, so
    // it waits real time: the registered clock may never advance, which would stop the budget and hang the back-off.
    // Registration never supplies this one. Only a test passes another clock.
    private readonly TimeProvider _autonomousRetryClock = autonomousRetryClock ?? TimeProvider.System;

    protected IGuidGenerator GuidGenerator { get; } = guidGenerator;

    // Feature-namespaced (jobs:) so the cron entry never collides with another feature's key when the host shares
    // one default ICache across features — matches the permissions:/features:/settings: convention.
    private const string _CronExpressionsKey = "expressions";
    private static readonly CacheEntry<string, CronJobEntity[]> _CronCache = new("jobs:cron");

    private static readonly CacheEntryOptions _CronExpressionsCacheOptions = TimeSpan.FromMinutes(10);

    protected ICache? Cache { get; } = cache;

    // Ownership time (the lease deadline) is decided by the DATABASE clock, never the caller's TimeProvider: a lease
    // is written by one node and judged by another, so a shared authority is the only thing that makes the effective
    // lease duration independent of host skew. Every claim, renewal, and settlement goes through the FencedRows
    // transitions, which read the database's per-statement clock, so a transition that joins an open transaction still
    // judges and stamps its own instant. The out-of-band EF writes in this file (sweeps, cancels, edits) only READ a
    // deadline (`DateTime.UtcNow`, which EF translates to the server clock) and END the lease in the same statement;
    // none of them writes a deadline. Scheduling/observational time (ExecutedAt, candidate selection) stays on the
    // injected TimeProvider where it was before, so it remains deterministic under FakeTimeProvider.

    // Writes on a row this node already claimed fence on the caller's claim owner. Only writes that extend or start
    // ownership (renewal, admission) also need the live identity to still be that owner.
    private bool _IsLiveOwner(string claimOwner)
    {
        return OwnerIdentity.TryGetStampOwner(out var liveOwner)
            && string.Equals(liveOwner, claimOwner, StringComparison.Ordinal);
    }

    private static bool _StartsExecution(JobExecutionState functionContext)
    {
        return functionContext.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && functionContext.Status == JobStatus.InProgress;
    }

    #region Core_Time_Ticker_Methods

    public IAsyncEnumerable<TimeJobEntity> QueueTimeJobsAsync(
        TimeJobEntity[] timeJobs,
        CancellationToken cancellationToken
    )
    {
        return _ClaimOutsideCallerScopeAsync(
            claimStrategy.ClaimTimeJobsAsync(timeJobs, cancellationToken),
            cancellationToken
        );
    }

    public IAsyncEnumerable<TimeJobEntity> QueueTimedOutTimeJobsAsync(CancellationToken cancellationToken)
    {
        return _ClaimOutsideCallerScopeAsync(
            claimStrategy.ClaimTimedOutTimeJobsAsync(cancellationToken),
            cancellationToken
        );
    }

    // A claim commits on its own, so no step of it may join the caller's TransactionScope. The scope that keeps a step
    // out ends before the row is handed over, because the caller's code runs between two steps.
    private static async IAsyncEnumerable<TRow> _ClaimOutsideCallerScopeAsync<TRow>(
        IAsyncEnumerable<TRow> claims,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await using var claim = claims.GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            if (
                !await AmbientTransaction
                    .RunSuppressedValueTaskAsync(claim, static enumerator => enumerator.MoveNextAsync())
                    .ConfigureAwait(false)
            )
            {
                yield break;
            }

            yield return claim.Current;
        }
    }

    public async Task<CancelledReleasedTimeJob[]> ReleaseAcquiredTimeJobsAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return [];
        }

        var ordered = rows.DistinctBy(x => x.Key).OrderBy(x => x.Key).ToArray();

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, CancelledReleasedTimeJob[]>(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    var context = attempt.DbContext;
                    var descriptor = JobsLeaseRows.TimeJobs(context);
                    var connection = JobsLeaseRows.Connection(context);
                    var transaction = JobsLeaseRows.Transaction(context)!;
                    var current = new List<FencedRow<Guid>>(ordered.Length);

                    foreach (var row in ordered)
                    {
                        var addressed = JobsLeaseRows.On(descriptor, row);
                        var fence = await FencedRows
                            .FenceAsync(descriptor, connection, transaction, addressed, ct)
                            .ConfigureAwait(false);

                        if (fence == LeaseFenceStatus.Current)
                        {
                            current.Add(addressed);
                        }
                    }

                    List<CancelledReleasedTimeJob> cancelled = [];
                    List<Guid> endedIds = [];

                    if (current.Count != 0)
                    {
                        var ids = current.Select(x => x.Key).ToArray();
                        var queuedById = await context
                            .Set<TimeJobEntity>()
                            .AsNoTracking()
                            .Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id) && x.Status == JobStatus.Queued)
                            .Select(x => new
                            {
                                x.Id,
                                x.Function,
                                x.ParentId,
                                x.WorkflowId,
                                x.JoinId,
                                x.RetryCount,
                            })
                            .ToDictionaryAsync(x => x.Id, ct)
                            .ConfigureAwait(false);

                        foreach (var row in current)
                        {
                            if (!queuedById.TryGetValue(row.Key, out var info))
                            {
                                continue;
                            }

                            var releaseSet = JobsRowSet
                                .For<TimeJobEntity>(context)
                                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                            var condition = JobsClaimedWrite.NotCancelledWorkflowOrGroupCondition(releaseSet);
                            var released = await FencedRows
                                .ReleaseAsync<Guid, bool>(
                                    descriptor,
                                    connection,
                                    transaction,
                                    row,
                                    releaseSet.ToWrite(condition),
                                    static (_, _) => ValueTask.FromResult(true),
                                    ct
                                )
                                .ConfigureAwait(false);

                            if (!released.IsAccepted && released.Before?.Status == LeaseFenceStatus.Current)
                            {
                                var cancelSet = JobsRowSet
                                    .For<TimeJobEntity>(context)
                                    .Value(nameof(TimeJobEntity.Status), JobStatus.Cancelled)
                                    .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
                                    .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                                var settled = await FencedRows
                                    .SettleAsync(descriptor, connection, transaction, row, cancelSet.ToWrite(), ct)
                                    .ConfigureAwait(false);

                                if (settled == LeaseSettlementStatus.Settled)
                                {
                                    endedIds.Add(row.Key);
                                    cancelled.Add(
                                        new CancelledReleasedTimeJob
                                        {
                                            Id = info.Id,
                                            Function = info.Function,
                                            ParentId = info.ParentId,
                                            WorkflowId = info.WorkflowId,
                                            JoinId = info.JoinId,
                                            RetryCount = info.RetryCount,
                                        }
                                    );
                                }
                            }
                        }

                        if (endedIds.Count != 0)
                        {
                            await _SettleUntimedChildrenOfEndedRowsAsync(context, endedIds).ConfigureAwait(false);

                            var cancelledWaitIds = cancelled
                                .Where(static x => JobContract.IsWorkflowWaitFunction(x.Function))
                                .Select(static x => x.Id)
                                .ToArray();
                            if (cancelledWaitIds.Length > 0)
                            {
                                await CloseSignalKeysForJobsInTransactionAsync(context, cancelledWaitIds, ct)
                                    .ConfigureAwait(false);
                            }
                        }
                    }

                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return [.. cancelled];
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The graceful-stop writes below are the dead-node arms without the RetryCount + 1: the node that ran the job is
    // the one handing it back, so the run is known to have stopped and nothing waits for the lease to lapse. Each runs
    // under CancellationToken.None so a host whose stop token already fired still lands it, in a transaction with its
    // attempt close when the model maps attempt history, and each is fenced on the claim's generation, so a replay of a
    // write whose commit already landed is refused rather than applied twice.
    public async Task<JobStatus?> ReleaseInProgressTimeJobAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A graceful stop hands back a run whose handler never started, so it closes an open attempt but never inserts
        // one.
        return await _EndInterruptedTimeJobAsync(
                row,
                NodeDeathPolicy.Retry,
                reason: null,
                retryAfter: null,
                closeAttempt: settled =>
                    settled == JobStatus.Cancelled
                        ? StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason: null)
                        : StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
                insertAttemptWhenMissing: false
            )
            .ConfigureAwait(false);
    }

    public async Task<JobStatus?> SettleInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        string reason,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(reason);
        Argument.IsPositiveOrZero(retryAfter);
        cancellationToken.ThrowIfCancellationRequested();

        // The row settles by its own OnNodeDeath. A running row's policy cannot change under the run (an ordinary
        // edit refuses InProgress rows), so the policy read here is the one the run started with.
        return await _EndInterruptedTimeJobAsync(
                row,
                policy: null,
                reason,
                retryAfter,
                closeAttempt: settled => _SettledAttemptEnd(settled, reason),
                insertAttemptWhenMissing: true
            )
            .ConfigureAwait(false);
    }

    // Reads the running row's policy, then ends the run through the transition that policy calls for. The read and
    // the write need no shared lock: the write is fenced on the generation, and while that generation is current only
    // this run can move the row, so the status and policy read stay true until the write lands or is refused. When
    // closeAttempt is given, the run's attempt closes with the end it builds from the status the write left, in the
    // write's transaction.
    private async Task<JobStatus?> _EndInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        NodeDeathPolicy? policy,
        string? reason,
        TimeSpan? retryAfter,
        int? retryCount = null,
        Func<JobStatus, JobAttemptEnd>? closeAttempt = null,
        bool insertAttemptWhenMissing = false,
        string? failureFingerprint = null
    )
    {
        string? holder = null;

        async Task<JobStatus?> write(TDbContext dbContext, CancellationToken ct)
        {
            var running = await dbContext
                .Set<TimeJobEntity>()
                .AsNoTracking()
                .Where(x => x.Id == row.Key && x.Lease.Generation == row.Generation && x.Status == JobStatus.InProgress)
                .Select(x => new { x.OnNodeDeath, x.Lease.Holder })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (running is null)
            {
                return null;
            }

            holder = running.Holder;
            var effective = policy ?? running.OnNodeDeath;
            var set = JobsRowSet.For<TimeJobEntity>(dbContext);

            if (retryCount is { } count)
            {
                set.Value(nameof(TimeJobEntity.RetryCount), count);
            }

            if (effective == NodeDeathPolicy.MarkFailed)
            {
                set.Value(nameof(TimeJobEntity.FailureFingerprint), JobFailureFingerprints.InterruptedByShutdown);
            }
            else if (failureFingerprint is not null)
            {
                set.Value(nameof(TimeJobEntity.FailureFingerprint), failureFingerprint);
            }

            var actualStatus = await JobsClaimedWrite
                .EndInterruptedAsync<TimeJobEntity>(
                    JobsLeaseRows.TimeJobs(dbContext),
                    dbContext,
                    row,
                    effective,
                    set,
                    reason ?? string.Empty,
                    retryAfter,
                    settleCancelledWorkflowOrGroup: true,
                    ct
                )
                .ConfigureAwait(false);

            // The executor keeps a settled row's children for the next owner, but a row settled Failed, Skipped, or
            // Cancelled has none: it is never claimed again.
            if (actualStatus is JobStatus.Failed or JobStatus.Skipped or JobStatus.Cancelled)
            {
                await _SettleUntimedChildrenOfEndedRowsAsync(dbContext, [row.Key]).ConfigureAwait(false);
                if (actualStatus == JobStatus.Cancelled)
                {
                    await CloseSignalKeysForJobsInTransactionAsync(dbContext, [row.Key], ct).ConfigureAwait(false);
                }
            }

            return actualStatus;
        }

        if (closeAttempt is null)
        {
            return await ExecuteTransactionWithDeadlockRetryAsync(
                    async (attempt, markCommitStarted, ct) =>
                    {
                        var result = await write(attempt.DbContext, ct).ConfigureAwait(false);
                        markCommitStarted();
                        await attempt.CommitAsync(ct).ConfigureAwait(false);
                        return result;
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        return await _WriteEndingAttemptAsync<TimeJobAttemptEntity, JobStatus?>(
                write,
                static status => status is not null,
                (dbContext, actualStatus, ct) =>
                    JobsAttemptLedger.CloseAsync<TimeJobAttemptEntity>(
                        dbContext,
                        [(row.Key, holder)],
                        closeAttempt(actualStatus!.Value),
                        insertAttemptWhenMissing,
                        ct
                    ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    // The status an interrupted run ends in under its node-death policy.
    private static JobStatus _InterruptedStatus(NodeDeathPolicy policy)
    {
        return policy switch
        {
            NodeDeathPolicy.MarkFailed => JobStatus.Failed,
            NodeDeathPolicy.Skip => JobStatus.Skipped,
            _ => JobStatus.Idle,
        };
    }

    public Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        return RescheduleTimeJobRetryAsync(row, retryCount, retryAfter, failedAttempt: null, cancellationToken);
    }

    public async Task<JobStatus?> RescheduleTimeJobRetryAsync(
        FencedRow<Guid> row,
        int retryCount,
        TimeSpan retryAfter,
        JobAttemptEnd? failedAttempt,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsPositiveOrZero(retryCount);
        Argument.IsPositiveOrZero(retryAfter);
        cancellationToken.ThrowIfCancellationRequested();

        // The Retry release of the interrupted-settle write, charging the failed attempt: the delay is added to the
        // database clock inside the fenced statement, so a skewed node clock cannot move the retry's due time. The
        // failed attempt closes in the same transaction, since a deferred retry runs no other write that records it.
        return await _EndInterruptedTimeJobAsync(
                row,
                NodeDeathPolicy.Retry,
                reason: null,
                retryAfter,
                retryCount,
                closeAttempt: settled =>
                    settled == JobStatus.Cancelled
                        ? StoreAttemptEnd(JobAttemptOutcome.Cancelled, reason: null)
                        : failedAttempt ?? StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
                insertAttemptWhenMissing: true,
                failureFingerprint: failedAttempt?.FailureFingerprint
            )
            .ConfigureAwait(false);
    }

    public async Task<int> UpdateTimeJobAsync(JobExecutionState functionContexts, CancellationToken cancellationToken)
    {
        // Completion fence: only the attempt the claim granted may write onto the row. A sweep, cancel, or edit that
        // already transitioned the row ended that lease in the same statement, so a node that is actually alive is
        // refused here instead of clobbering their result.
        if (functionContexts.ClaimedRow is not { } row)
        {
            return 0;
        }

        Task<ClaimedWriteOutcome> write(TDbContext dbContext, CancellationToken ct) =>
            JobsClaimedWrite.ApplyAsync(
                JobsLeaseRows.TimeJobs(dbContext),
                dbContext,
                row,
                functionContexts,
                MappingExtensions.TimeJobWrite(dbContext, functionContexts, TimeProvider.GetUtcNow()),
                ct
            );

        var endedAttempt = _EndedAttempt(functionContexts);
        var isSuccessSettlement =
            functionContexts.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && functionContexts.Status is JobStatus.Succeeded or JobStatus.DueDone;
        var needsAttempt = endedAttempt is not null && AttemptsMapped<TimeJobAttemptEntity>();
        var needsValues = isSuccessSettlement && JobValuesMapped();

        if (
            isSuccessSettlement
            && functionContexts.WorkflowId is not null
            && functionContexts.HasDirectWaitChild != false
        )
        {
            var armedResult = await TryUpdateWorkflowStepWithWaitArmingAsync(
                    functionContexts,
                    row,
                    needsAttempt ? endedAttempt : null,
                    needsValues,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (armedResult is { } settled)
            {
                return settled;
            }
        }

        if (needsAttempt || needsValues)
        {
            return await ExecuteTransactionWithDeadlockRetryAsync(
                    async (attempt, markCommitStarted, ct) =>
                    {
                        var outcome = await write(attempt.DbContext, ct).ConfigureAwait(false);
                        if (outcome == ClaimedWriteOutcome.Rejected)
                        {
                            return 0;
                        }

                        // Only a fresh transition persists step results, clears checkpoints, or closes attempts; a
                        // replayed settlement acknowledges without re-running side effects.
                        if (outcome == ClaimedWriteOutcome.Applied)
                        {
                            if (needsAttempt)
                            {
                                await JobsAttemptLedger
                                    .CloseAsync<TimeJobAttemptEntity>(
                                        attempt.DbContext,
                                        [(functionContexts.JobId, functionContexts.ClaimOwner)],
                                        endedAttempt!,
                                        insertWhenMissing: true,
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            if (needsValues)
                            {
                                var pendingResult = functionContexts.PropertiesToUpdate.Contains(
                                    nameof(JobExecutionState.PendingStepResult)
                                )
                                    ? functionContexts.PendingStepResult
                                    : null;
                                await ApplySuccessValuesAsync(
                                        attempt.DbContext,
                                        JobValueOwnerKind.TimeJob,
                                        functionContexts.JobId,
                                        pendingResult,
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                        }

                        return 1;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await _ExecuteAutonomousWithDeadlockRetryAsync(
                async (dbContext, ct) =>
                    await write(dbContext, ct).ConfigureAwait(false) != ClaimedWriteOutcome.Rejected ? 1 : 0,
                maxDuration: null,
                includeSerializationConflict: false,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<Guid[]> UpdateTimeJobsWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        var updated = await _ApplyClaimedWritesAsync(
                rows,
                functionContext,
                static context => JobsLeaseRows.TimeJobs(context),
                (context, state) => MappingExtensions.TimeJobWrite(context, state, TimeProvider.GetUtcNow()),
                cancellationToken,
                onApplied: functionContext.Status == JobStatus.Skipped ? OnPrunedRowsSkippedAsync : null
            )
            .ConfigureAwait(false);

        return updated;
    }

    // #316 claim→start ownership recheck: every unified write is fenced on each row's claim generation. A start
    // (Queued→InProgress) also needs the live identity to still be the claim owner, and the row to still be Queued,
    // so duplicate same-owner scheduler wrappers cannot restart an already-running row.
    private async Task<Guid[]> _ApplyClaimedWritesAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        Func<DbContext, FencedRowTable<Guid>> table,
        Func<DbContext, JobExecutionState, JobsRowSet> render,
        CancellationToken cancellationToken,
        Func<DbContext, Guid[], CancellationToken, Task<bool>>? startGuard = null,
        Func<TDbContext, IReadOnlyCollection<Guid>, CancellationToken, Task>? onApplied = null
    )
    {
        Argument.IsNotNull(rows);

        if (rows.Length == 0 || functionContext.ClaimOwner is not { Length: > 0 } owner)
        {
            return [];
        }

        var startsExecution = _StartsExecution(functionContext);

        if (startsExecution && !_IsLiveOwner(owner))
        {
            return [];
        }

        // A start the guard must hold its locks for shares one transaction with the writes.
        var guard = startsExecution ? startGuard : null;

        // Key order, so two writers over the same rows lock them in the same order and cannot deadlock.
        var ordered = rows.DistinctBy(x => x.Key).OrderBy(x => x.Key).ToArray();

        if (ordered.Length == 1 && guard is null && onApplied is null)
        {
            // One row needs no shared transaction: the transition commits on its own.
            return await _ExecuteAutonomousWithDeadlockRetryAsync(
                    async (dbContext, ct) =>
                    {
                        var outcome = await JobsClaimedWrite
                            .ApplyAsync(
                                table(dbContext),
                                dbContext,
                                ordered[0],
                                functionContext,
                                render(dbContext, functionContext),
                                ct
                            )
                            .ConfigureAwait(false);

                        return outcome != ClaimedWriteOutcome.Rejected ? new[] { ordered[0].Key } : [];
                    },
                    maxDuration: null,
                    includeSerializationConflict: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var context = attempt.DbContext;
                    var descriptor = table(context);
                    var updated = new List<Guid>(ordered.Length);
                    var freshlyApplied = onApplied is null ? null : new List<Guid>(ordered.Length);

                    if (
                        guard is not null
                        && !await guard(context, [.. ordered.Select(x => x.Key)], ct).ConfigureAwait(false)
                    )
                    {
                        return [];
                    }

                    foreach (var row in ordered)
                    {
                        var outcome = await JobsClaimedWrite
                            .ApplyAsync(descriptor, context, row, functionContext, render(context, functionContext), ct)
                            .ConfigureAwait(false);

                        if (outcome != ClaimedWriteOutcome.Rejected)
                        {
                            updated.Add(row.Key);
                            if (outcome == ClaimedWriteOutcome.Applied)
                            {
                                freshlyApplied?.Add(row.Key);
                            }
                        }
                    }

                    if (onApplied is not null && freshlyApplied is { Count: > 0 })
                    {
                        await onApplied(context, freshlyApplied, ct).ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return updated.ToArray();
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Releases each claimed row that has not started yet back to Idle. The fence locks the row first, so a start of
    // the same claim cannot slip between the status read and the release.
    private async Task _ReleaseAcquiredAsync(
        FencedRow<Guid>[] rows,
        Func<DbContext, FencedRowTable<Guid>> table,
        Func<DbContext, Guid[], IQueryable<Guid>> queued,
        Func<DbContext, JobsRowSet> render,
        CancellationToken cancellationToken
    )
    {
        if (rows.Length == 0)
        {
            return;
        }

        var ordered = rows.DistinctBy(x => x.Key).OrderBy(x => x.Key).ToArray();

        await JobsStoreTransaction
            .ExecuteAsync(
                DbContextFactory,
                async (attempt, ct) =>
                {
                    var context = attempt.DbContext;
                    var descriptor = table(context);
                    var connection = JobsLeaseRows.Connection(context);
                    var transaction = JobsLeaseRows.Transaction(context)!;
                    var current = new List<FencedRow<Guid>>(ordered.Length);

                    foreach (var row in ordered)
                    {
                        var addressed = JobsLeaseRows.On(descriptor, row);
                        var fence = await FencedRows
                            .FenceAsync(descriptor, connection, transaction, addressed, ct)
                            .ConfigureAwait(false);

                        if (fence == LeaseFenceStatus.Current)
                        {
                            current.Add(addressed);
                        }
                    }

                    if (current.Count != 0)
                    {
                        var ids = current.Select(x => x.Key).ToArray();
                        var notStarted = await queued(context, ids).ToHashSetAsync(ct).ConfigureAwait(false);

                        foreach (var row in current.Where(x => notStarted.Contains(x.Key)))
                        {
                            // UpdatedAt from the DB clock, so the column stays monotonic per row whichever node writes it.
                            var set = render(context)
                                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));

                            await FencedRows
                                .ReleaseAsync(descriptor, connection, transaction, row, set.ToWrite(), ct)
                                .ConfigureAwait(false);
                        }
                    }

                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<EarliestTimeJobs> GetEarliestTimeJobsAsync(CancellationToken cancellationToken)
    {
        // A node without an owner identity cannot claim, so it has nothing to wake for.
        if (!OwnerIdentity.TryGetStampOwner(out _))
        {
            return Task.FromResult(EarliestTimeJobs.None);
        }

        // A lost deadlock must not cost the poll. The scheduler repeats a failed poll only after a second, and by then a
        // row that was due has aged out of the peek's window, so only the fallback sweep still runs it. The two reads
        // share one attempt, so the rows and the store instant that times them always come from the same one.
        return ExecuteReadWithDeadlockRetryAsync(_ReadEarliestTimeJobsAsync, cancellationToken);
    }

    // How often one peek looks for the earliest rows when each time they are taken between its two reads.
    private const int _MaxEarliestTimeJobReads = 3;

    private async Task<EarliestTimeJobs> _ReadEarliestTimeJobsAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        // A due row of a limited function with no free slot cannot be claimed, so peeking it would keep the
        // scheduler's wake at now and spin it until the row ages into the fallback sweep's window. The count only steers
        // the peek, and the claim still enforces the limit.
        string[] saturated = ClusterConcurrency.HasLimits
            ? await JobsClusterClaim
                .SaturatedAsync(dbContext, ClusterConcurrency, cancellationToken)
                .ConfigureAwait(false)
            : [];

        var peekable = JobsSqlDialects.SkippingLocked<TimeJobEntity>(dbContext);
        if (saturated.Length != 0)
        {
            peekable = peekable.Where(x => !saturated.Contains(x.Function));
        }

        // The start of a job rewrites its (Status, ScheduledAt) index entry after it locks the row. A check of the other jobs
        // in a group that reads that index takes the two locks in the opposite order and deadlocks with the start, so both
        // checks find the group through an index no start touches. They do not skip a locked row: a skipped member would
        // make an unfinished group look complete.
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var branches = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.JoinIdIndex);
        var members = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.WorkflowIdIndex);

        // Rows older than one second belong to the fallback sweep, whose bound is ScheduledAt <= db now - 1s. The
        // window starts at the earlier of that bound on the database clock (DateTime.UtcNow is provider-translated) and
        // the same bound on this node's clock. The database bound keeps a node that leads the store from sleeping
        // through due rows until the sweep. The node bound covers the stamps that still come from a node clock: an
        // absolute time a lagging node set near its own now, and any relative stamp on a provider without a statement
        // clock, which falls back to the host clock. Without it, such a row whose immediate acquire failed would wait
        // for the sweep instead of the scheduler that immediate dispatch woke for it. Where the two windows overlap
        // the sweep, the claim's compare-and-swap still lets only one of them take the row. The earlier bound is
        // written as one lower bound rather than an OR of two, so the store can start its ordered scheduled-time index
        // scan at the window instead of filtering every older row on the way there.
        DateTimeOffset? hostNow = JobsStoreClock.IsTranslated(dbContext) ? null : TimeProvider.GetUtcNow();
        // A DateTime like the database clock beside it: SQLite compares the two as text, and they must share one format.
        var nodeWindowStart = TimeProvider.GetUtcNow().UtcDateTime.AddSeconds(-1);
        var baseQuery = peekable
            .Where(x => x.ScheduledAt != null)
            .Where(x =>
                x.ScheduledAt
                >= (DateTimeOffset)(
                    DateTime.UtcNow.AddSeconds(-1) < nodeWindowStart ? DateTime.UtcNow.AddSeconds(-1) : nodeWindowStart
                )
            )
            .WhereRunnable(RunFilter)
            .WhereNotIncompatibleBackedOff(hostNow)
            .WhereWorkflowDeadlineNotExpired(dbContext, hostNow)
            .WhereCanPeekUsingDatabaseClock()
            // A timed descendant surfaces here as its own candidate (excluded from the in-tree walk); the
            // parent gate keeps it out of the peek until its parent reached its matching terminal state.
            .WhereClaimableUnderParentTerminalGate(dbContext.Set<TimeJobEntity>())
            .WhereJoinGroupComplete(branches)
            .WhereWorkflowCompletionReady(members);

        // Find the earliest job within our window. The store instant rides along on the same statement — no extra round
        // trip, matching GetEarliestCronDispatchCandidatesAsync — because the caller derives its sleep from the
        // difference between the two: measuring a scheduled time the STORE will arbitrate against THIS node's clock
        // makes a lagging node oversleep by exactly its skew (#818).
        var candidateQuery = baseQuery
            .OrderBy(x => x.ScheduledAt)
            .Select(x => new { x.ScheduledAt, StoreNow = DateTime.UtcNow });

        for (var read = 1; ; read++)
        {
            var earliest = await candidateQuery.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            var minScheduledAt = earliest?.ScheduledAt;

            if (minScheduledAt == null)
            {
                return EarliestTimeJobs.None;
            }

            // Round the minimum scheduled time down to its second
            var minSecond = minScheduledAt.Value.TruncateToSeconds();
            var atMaxSecond = DateTimeOffset.MaxValue - minSecond < TimeSpan.FromSeconds(1);

            // Read within that complete second, capped at one candidate page: the native claims discard everything past
            // that page anyway, and the (ScheduledAt, Id) order makes the page the same rows they would keep. Rows past
            // the cap stay due, so the next peek returns them. Omit the upper bound in the final second so
            // DateTimeOffset.MaxValue is never transmitted as a SQL parameter (PostgreSQL timestamptz infinity risk).
            var windowedQuery = (
                atMaxSecond
                    ? baseQuery.Where(x => x.ScheduledAt >= minSecond)
                    : baseQuery.Where(x => x.ScheduledAt >= minSecond && x.ScheduledAt < minSecond.AddSeconds(1))
            )
                .OrderBy(x => x.ScheduledAt)
                .ThenBy(x => x.Id)
                .Take(JobsClaimStrategyDefaults.MaxCandidatePageSize);

            var jobs = await _LoadWithDescendantsAsync(windowedQuery, dbContext, cancellationToken)
                .ConfigureAwait(false);

            // The row the first read found can be gone from the second: another node claimed it, or a transaction locked
            // it. No jobs would tell the scheduler that nothing is waiting, and it would sleep past a job due a moment
            // later, so look again for the next one.
            if (jobs.Length != 0 || read == _MaxEarliestTimeJobReads)
            {
                return new EarliestTimeJobs { StoreNow = JobsStoreClock.AsInstant(earliest!.StoreNow), Jobs = jobs };
            }
        }
    }

    // Projects a prepared time-job query to flat roots and rebuilds their non-timed in-tree subtree to
    // MaxChainDepth in memory (a recursive .Select projection is not EF-translatable). Shared by the peek and
    // immediate-acquire paths; the descendant reload always runs no-tracking against the same dbContext.
    private async Task<TimeJobEntity[]> _LoadWithDescendantsAsync(
        IQueryable<TimeJobEntity> source,
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var roots = await source
            .Select(MappingExtensions.ForFlatTimeJob())
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        // Pinned to the parent index, so the reload waits for no job outside these trees. It does not skip a locked row: a
        // descendant left out would be missing from the tree its root runs.
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        await MappingExtensions
            .AttachNonTimedDescendantsAsync(
                JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.ParentIdIndex),
                roots,
                MaxChainDepth,
                cancellationToken
            )
            .ConfigureAwait(false);

        return roots;
    }

    public Task<byte[]> GetTimeJobRequestAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var request = await dbContext
                    .Set<TimeJobEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == jobId)
                    .Select(x => x.Request)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                return request ?? [];
            },
            cancellationToken
        );
    }

    public async Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var dbContext = attempt.DbContext;

                    // Pre-lock the member and its reachable subtree in Level 2 (ORDER BY Id) -> Level 3 (completion)
                    // order before mutating TimeJobs so concurrent signal/timeout/workflow-cancel writers never
                    // invert lock order.
                    var workflowIdProbe = await dbContext
                        .Set<TimeJobEntity>()
                        .AsNoTracking()
                        .Where(x => x.Id == jobId)
                        .Select(x => x.WorkflowId)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);
                    if (workflowIdProbe is not null)
                    {
                        await PreLockCancellationSubtreeAsync(dbContext, [jobId], ct).ConfigureAwait(false);
                    }

                    var storeNow = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                    var affected = await _RequestCancellationAsync(
                            dbContext.Set<TimeJobEntity>().Where(x => x.Id == jobId),
                            storeNow,
                            ct
                        )
                        .ConfigureAwait(false);

                    if (affected != 1)
                    {
                        return false;
                    }

                    var row = await dbContext
                        .Set<TimeJobEntity>()
                        .AsNoTracking()
                        .Where(x => x.Id == jobId)
                        .Select(x => new
                        {
                            x.Status,
                            x.WorkflowId,
                            x.Function,
                        })
                        .SingleAsync(ct)
                        .ConfigureAwait(false);
                    if (row.WorkflowId is not null && row.Status is JobStatus.Queued or JobStatus.InProgress)
                    {
                        await CapWorkflowMemberLeasesForCancellationAsync(
                                dbContext,
                                [jobId],
                                WorkflowCancellationGrace,
                                ct
                            )
                            .ConfigureAwait(false);
                    }
                    var keysToClose = new List<Guid>();
                    if (row.Status == JobStatus.Cancelled)
                    {
                        if (JobContract.IsWorkflowWaitFunction(row.Function))
                        {
                            keysToClose.Add(jobId);
                        }

                        var skippedUnderCancel = await ApplyCancelledParentRunConditionsAsync(
                                dbContext,
                                jobId,
                                closeSignalKeys: false,
                                ct
                            )
                            .ConfigureAwait(false);
                        keysToClose.AddRange(skippedUnderCancel);
                    }

                    // Preserve lock order: Level 2 (TimeJobs) -> Level 3 (completion) -> Level 4 (JobSignalKeys).
                    if (row.WorkflowId is { } workflowId)
                    {
                        await BringFutureWorkflowCompletionForwardAsync(dbContext, workflowId, ct)
                            .ConfigureAwait(false);
                    }

                    if (keysToClose.Count > 0)
                    {
                        await CloseSignalKeysForJobsInTransactionAsync(dbContext, keysToClose, ct)
                            .ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    // _ApplyCancelledParentRunConditionsAsync (in the committed transaction) handled the NON-timed
                    // children. The cancelled parent's TIMED children are reconciled by
                    // ApplyParentTerminalRunConditionsAsync, driven post-cancellation by the manager so the
                    // released-child scheduler wake (RestartIfNeeded) is threaded through the same path as the
                    // executor/sweep reconcile — and by the poll-time / sweep reconcile as a backstop.
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The single-row cancel transition: an Idle row ends Cancelled and gives up any lease on it, and a claimed row keeps
    // its status with the request recorded. Matches only visible non-compensation rows still waiting or running with no
    // request recorded.
    private static Task<int> _RequestCancellationAsync(
        IQueryable<TimeJobEntity> rows,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken
    ) =>
        rows.WhereVisibleTimeJob()
            .Where(x => x.CompensationForStepId == null)
            .Where(x => !x.CancelRequested)
            .Where(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued || x.Status == JobStatus.InProgress)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.CancelRequested, valueExpression: true)
                        .SetProperty(x => x.CancelRequestedAt, storeNow)
                        .SetProperty(
                            x => x.Status,
                            x =>
                                x.Status == JobStatus.Idle
                                && (x.BusinessKey == null || x.Lease.State != RowLeaseState.Active)
                                    ? JobStatus.Cancelled
                                    : x.Status
                        )
                        .SetProperty(
                            x => x.ExecutedAt,
                            x =>
                                x.Status == JobStatus.Idle
                                && (x.BusinessKey == null || x.Lease.State != RowLeaseState.Active)
                                    ? storeNow
                                    : x.ExecutedAt
                        )
                        .SetProperty(
                            x => x.AttemptStartedAt,
                            x =>
                                x.Status == JobStatus.Idle
                                && (x.BusinessKey == null || x.Lease.State != RowLeaseState.Active)
                                    ? (DateTimeOffset?)null
                                    : x.AttemptStartedAt
                        )
                        // A cancel that terminalizes the row revokes any lease on it in the same
                        // statement, so an attempt still holding it is refused at its next write. Both
                        // assignments read the pre-update row, so they judge the same lease.
                        .SetProperty(
                            x => x.Lease.State,
                            x =>
                                x.Status == JobStatus.Idle
                                && x.BusinessKey == null
                                && x.Lease.State == RowLeaseState.Active
                                    ? RowLeaseState.Revoked
                                    : x.Lease.State
                        )
                        .SetProperty(
                            x => x.Lease.TakeoverCount,
                            x =>
                                x.Status == JobStatus.Idle
                                && x.BusinessKey == null
                                && x.Lease.State == RowLeaseState.Active
                                    ? 0
                                    : x.Lease.TakeoverCount
                        )
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            );

    /// <summary>
    /// Caps active lease expiry on cancelled workflow members at the recorded <c>CancelRequestedAt + cancellationGrace</c>
    /// on the database clock so even a worker that never calls renew loses its lease at the exact grace deadline.
    /// </summary>
    protected static async Task CapWorkflowMemberLeasesForCancellationAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> jobIds,
        TimeSpan cancellationGrace,
        CancellationToken cancellationToken
    )
    {
        if (jobIds.Count == 0)
        {
            return;
        }

        var columns = JobsLeaseGrant.Columns<TimeJobEntity>(dbContext);
        var dialect = JobsSqlDialects.Resolve(dbContext);
        var provider = dbContext.Database.ProviderName;
        var activeLiteral = ((short)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);
        var graceTicks = cancellationGrace.Ticks;

        foreach (var chunk in jobIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var set = JobsRowSet.For<TimeJobEntity>(dbContext);
            var inIds = set.InIds(nameof(TimeJobEntity.Id), chunk);
            var cancelAtCol = set.Column(nameof(TimeJobEntity.CancelRequestedAt));

            string cutoffSql;
            string capExpr;
            if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
            {
                cutoffSql =
                    $"({cancelAtCol} + ({graceTicks.ToString(CultureInfo.InvariantCulture)} / 10.0) * INTERVAL '1 microsecond')";
                capExpr = $"LEAST({columns.ExpiresAt}, {cutoffSql})";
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
                cutoffSql =
                    $"DATEADD(nanosecond, {graceRemNs}, DATEADD(millisecond, {graceRemMs}, DATEADD(day, {graceDays}, {cancelAtCol})))";
                capExpr = $"CASE WHEN {cutoffSql} < {columns.ExpiresAt} THEN {cutoffSql} ELSE {columns.ExpiresAt} END";
            }
            else
            {
                var cancelCutoffTicks = $"({cancelAtCol} + {graceTicks.ToString(CultureInfo.InvariantCulture)})";
                cutoffSql =
                    $"(strftime('%Y-%m-%d %H:%M:%f', ({cancelCutoffTicks} - 621355968000000000) / 10000000.0, 'unixepoch') || '000+00:00')";
                capExpr = $"MIN({columns.ExpiresAt}, {cutoffSql})";
            }

            var sql =
                $"UPDATE {columns.Table} SET {columns.ExpiresAt} = {capExpr} WHERE {inIds} AND {cancelAtCol} IS NOT NULL AND {columns.State} = {activeLiteral} AND {columns.ExpiresAt} IS NOT NULL;";

            await using var command = JobsLeaseRows.Connection(dbContext).CreateCommand();
            command.Transaction = JobsLeaseRows.Transaction(dbContext);
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            command.CommandText = dialect.Render(new SqlClockedStatement(sql));
#pragma warning restore CA2100
            set.ToWrite().Bind?.Invoke(command);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<JoinGroupCancellation> RequestJoinGroupCancellationAsync(
        Guid fanOutId,
        CancellationToken cancellationToken = default
    )
    {
        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var jobs = attempt.DbContext.Set<TimeJobEntity>();

                    // A succeeded fan-out row is final, so reading it without a lock cannot admit a group the row
                    // would later refuse.
                    var fanOut = await jobs.AsNoTracking()
                        .Where(x =>
                            x.Id == fanOutId && (x.Status == JobStatus.Succeeded || x.Status == JobStatus.DueDone)
                        )
                        .Select(x => new { x.WorkflowId })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);
                    if (fanOut is null)
                    {
                        return JoinGroupCancellation.Refused;
                    }

                    var joinId = await jobs.AsNoTracking()
                        .Where(x => x.ParentId == fanOutId && x.JoinPolicy != null)
                        .Select(x => (Guid?)x.Id)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);
                    if (joinId is not { } join)
                    {
                        return JoinGroupCancellation.Refused;
                    }

                    var joinLive = await jobs.AsNoTracking()
                        .AnyAsync(
                            x =>
                                x.Id == join
                                && (
                                    x.Status == JobStatus.Idle
                                    || x.Status == JobStatus.Queued
                                    || x.Status == JobStatus.InProgress
                                ),
                            ct
                        )
                        .ConfigureAwait(false);
                    if (!joinLive)
                    {
                        return JoinGroupCancellation.Refused;
                    }

                    // Pre-lock join + branches + reachable subtree in Level 2 (ORDER BY Id) -> Level 3 (completion)
                    // order before mutating TimeJobs so concurrent signal/timeout writers cannot invert lock order.
                    if (fanOut.WorkflowId is not null)
                    {
                        var groupMemberIds = await jobs.AsNoTracking()
                            .Where(x => x.Id == join || x.JoinId == join)
                            .Select(x => x.Id)
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);
                        await PreLockCancellationSubtreeAsync(attempt.DbContext, groupMemberIds, ct)
                            .ConfigureAwait(false);
                    }

                    // Every live non-cancel-requested member may end Cancelled here: an Idle row ends immediately,
                    // and a Queued/InProgress row released to Idle before _RequestCancellationAsync runs ends
                    // Cancelled under that update too.
                    var candidateIds = await jobs.AsNoTracking()
                        .Where(x =>
                            (x.Id == join || x.JoinId == join)
                            && (
                                x.Status == JobStatus.Idle
                                || x.Status == JobStatus.Queued
                                || x.Status == JobStatus.InProgress
                            )
                        )
                        .Where(x => !x.CancelRequested)
                        .Select(x => x.Id)
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    // The join's row lock is taken before any branch's, so this never waits on a branch write that
                    // waits on the join.
                    var storeNow = await GetStoreUtcNowAsync(attempt.DbContext, ct).ConfigureAwait(false);
                    var affected = await _RequestCancellationAsync(jobs.Where(x => x.Id == join), storeNow, ct)
                        .ConfigureAwait(false);
                    affected += await _RequestCancellationAsync(jobs.Where(x => x.JoinId == join), storeNow, ct)
                        .ConfigureAwait(false);
                    if (affected == 0)
                    {
                        return JoinGroupCancellation.Refused;
                    }

                    if (fanOut.WorkflowId is not null)
                    {
                        var activeGroupIds = await jobs.AsNoTracking()
                            .Where(x =>
                                (x.Id == join || x.JoinId == join)
                                && (x.Status == JobStatus.Queued || x.Status == JobStatus.InProgress)
                            )
                            .Select(x => x.Id)
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);
                        await CapWorkflowMemberLeasesForCancellationAsync(
                                attempt.DbContext,
                                activeGroupIds,
                                WorkflowCancellationGrace,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    var cancelledIds =
                        candidateIds.Length == 0
                            ? []
                            : await jobs.AsNoTracking()
                                .Where(x =>
                                    ((IEnumerable<Guid>)candidateIds).Contains(x.Id) && x.Status == JobStatus.Cancelled
                                )
                                .Select(x => x.Id)
                                .ToArrayAsync(ct)
                                .ConfigureAwait(false);

                    var skippedUnderCancel = await _ApplyCancelledParentRunConditionsAsync(
                            attempt.DbContext,
                            cancelledIds,
                            closeSignalKeys: false,
                            ct
                        )
                        .ConfigureAwait(false);

                    // Preserve lock order: Level 2 (TimeJobs) -> Level 3 (completion) -> Level 4 (JobSignalKeys).
                    if (fanOut.WorkflowId is { } workflowId)
                    {
                        await BringFutureWorkflowCompletionForwardAsync(attempt.DbContext, workflowId, ct)
                            .ConfigureAwait(false);
                    }

                    if (cancelledIds.Length > 0 || skippedUnderCancel.Count > 0)
                    {
                        var keysToClose = new List<Guid>(cancelledIds.Length + skippedUnderCancel.Count);
                        keysToClose.AddRange(cancelledIds);
                        keysToClose.AddRange(skippedUnderCancel);
                        await CloseSignalKeysForJobsInTransactionAsync(attempt.DbContext, keysToClose, ct)
                            .ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return new JoinGroupCancellation { Accepted = true, CancelledIds = cancelledIds };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<JobRequeueOutcome> RequeueTimeJobAsync(
        Guid jobId,
        string? traceParent,
        CancellationToken cancellationToken = default
    )
    {
        return _RequeueTimeJobAsync(jobId, expectedChangedAt: null, traceParent, cancellationToken);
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

    private async Task<JobRequeueOutcome> _RequeueTimeJobAsync(
        Guid jobId,
        DateTimeOffset? expectedChangedAt,
        string? traceParent,
        CancellationToken cancellationToken
    )
    {
        // An Operation's compare-and-set: a row written since its scope read, a requeued run that failed again
        // included, matches no row.
        var compareMarker = expectedChangedAt is not null;
        var marker = expectedChangedAt.GetValueOrDefault();

        // One autocommit statement whose predicate carries every eligibility rule, so a concurrent requeue, a keyed
        // supersede, or a claim can only make it match no row. ScheduledAt is re-stamped to the database clock in
        // the same statement: the main peek ignores rows older than a second, and the store is the clock it compares.
        var affected = await ExecuteWriteWithDeadlockRetryAsync(
                (dbContext, ct) =>
                {
                    var jobs = dbContext.Set<TimeJobEntity>();
                    var target = jobs.Where(x => x.Id == jobId).Where(JobRequeueRules.RequeueableTimeJob(jobs));
                    if (compareMarker)
                    {
                        target = target.Where(x => x.ChangedAt == marker);
                    }

                    return target.ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.Status, JobStatus.Idle)
                                .SetProperty(x => x.RetryCount, 0)
                                .SetProperty(x => x.ExceptionMessage, _ => null)
                                .SetProperty(x => x.FailureFingerprint, _ => null)
                                .SetProperty(x => x.SkippedReason, _ => null)
                                .SetProperty(x => x.SelectedDecisionPath, _ => null)
                                .EndLease(RowLeaseState.Revoked)
                                .SetProperty(x => x.ExecutedAt, _ => null)
                                .SetProperty(x => x.ElapsedMilliseconds, 0L)
                                // A requeue is a new run, so the old run's progress would misreport it.
                                .SetProperty(x => x.ProgressPercent, _ => null)
                                .SetProperty(x => x.ProgressMessage, _ => null)
                                .SetProperty(x => x.ProgressUpdatedAt, _ => null)
                                .SetProperty(x => x.CancelRequested, valueExpression: false)
                                .SetProperty(x => x.CancelRequestedAt, _ => null)
                                .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                                // The requeue is the new cause, so the rerun links to the requeue request.
                                .SetProperty(x => x.TraceParent, traceParent)
                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                        ct
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (affected == 1)
        {
            return JobRequeueOutcome.Requeued;
        }

        // Nothing moved; read the row back only to name the refusal.
        var row = await ExecuteReadWithDeadlockRetryAsync(
                (dbContext, ct) =>
                {
                    var jobs = dbContext.Set<TimeJobEntity>();
                    return jobs.AsNoTracking()
                        .WhereVisibleTimeJob()
                        .Where(x => x.Id == jobId)
                        .Select(x => new
                        {
                            x.Status,
                            IsChainMember = x.WorkflowId != null
                                || x.ParentId != null
                                || jobs.Any(child => child.ParentId == x.Id),
                            x.BusinessKey,
                            x.IsCurrentGeneration,
                        })
                        .SingleOrDefaultAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (row is null)
        {
            return JobRequeueOutcome.NotFound;
        }

        return JobRequeueRules.RefuseTimeJob(row.Status, row.IsChainMember, row.BusinessKey, row.IsCurrentGeneration)
            ?? JobRequeueOutcome.Conflict;
    }

    public Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (!OwnerIdentity.TryGetStampOwner(out var owner))
        {
            return Task.FromResult<bool?>(null);
        }

        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
                dbContext
                    .Set<TimeJobEntity>()
                    .AsNoTracking()
                    .Where(x =>
                        x.Id == jobId
                        && x.Status == JobStatus.InProgress
                        && x.Lease.State == RowLeaseState.Active
                        && x.Lease.Holder == owner
                    )
                    .Select(x => (bool?)x.CancelRequested)
                    .SingleOrDefaultAsync(ct),
            cancellationToken
        );
    }

    protected Task<List<Guid>> ApplyCancelledParentRunConditionsAsync(
        TDbContext dbContext,
        Guid parentId,
        CancellationToken cancellationToken
    ) => _ApplyCancelledParentRunConditionsAsync(dbContext, [parentId], closeSignalKeys: true, cancellationToken);

    protected Task<List<Guid>> ApplyCancelledParentRunConditionsAsync(
        TDbContext dbContext,
        Guid parentId,
        bool closeSignalKeys,
        CancellationToken cancellationToken
    ) => _ApplyCancelledParentRunConditionsAsync(dbContext, [parentId], closeSignalKeys, cancellationToken);

    private Task<List<Guid>> _ApplyCancelledParentRunConditionsAsync(
        TDbContext dbContext,
        Guid[] parentIds,
        CancellationToken cancellationToken
    ) => _ApplyCancelledParentRunConditionsAsync(dbContext, parentIds, closeSignalKeys: true, cancellationToken);

    private async Task<List<Guid>> _ApplyCancelledParentRunConditionsAsync(
        TDbContext dbContext,
        Guid[] parentIds,
        bool closeSignalKeys,
        CancellationToken cancellationToken
    )
    {
        if (parentIds.Length == 0)
        {
            return [];
        }

        var jobs = dbContext.Set<TimeJobEntity>();
        await jobs.Where(x =>
                x.ParentId != null
                && ((IEnumerable<Guid>)parentIds).Contains(x.ParentId.Value)
                && x.Status == JobStatus.Idle
                && x.ScheduledAt == null
                && x.Function != JobContract.WorkflowWaitFunction
            )
            .Where(x =>
                x.RunCondition == RunCondition.OnCancelled
                || x.RunCondition == RunCondition.OnFailureOrCancelled
                || x.RunCondition == RunCondition.OnAnyCompletedStatus
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            )
            .ConfigureAwait(false);

        var rejectedIds = await jobs.AsNoTracking()
            .Where(x =>
                x.ParentId != null
                && ((IEnumerable<Guid>)parentIds).Contains(x.ParentId.Value)
                && x.Status == JobStatus.Idle
                && x.ScheduledAt == null
            )
            .Where(x =>
                x.RunCondition == null
                || (
                    x.RunCondition != RunCondition.OnCancelled
                    && x.RunCondition != RunCondition.OnFailureOrCancelled
                    && x.RunCondition != RunCondition.OnAnyCompletedStatus
                )
            )
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rejectedIds.Length == 0)
        {
            return [];
        }

        var skippedCollector = new List<Guid>(rejectedIds.Length);
        var actualSkipped = await _SkipIdleRowsAsync(
                dbContext,
                rejectedIds,
                ChainRunConditionRules.ParentCancelledSkipReason,
                RowLeaseState.Revoked,
                excludeLiveLeases: false,
                SkipIdleGuardKind.None,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (actualSkipped.Length > 0)
        {
            skippedCollector.AddRange(actualSkipped);
            await _CascadeSkipSubtreeAsync(
                    dbContext,
                    actualSkipped,
                    ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                    excludeUngatedTimed: false,
                    cancellationToken,
                    skippedCollector
                )
                .ConfigureAwait(false);
        }

        if (skippedCollector.Count > 0)
        {
            if (closeSignalKeys)
            {
                await CloseSignalKeysForJobsInTransactionAsync(dbContext, skippedCollector, cancellationToken)
                    .ConfigureAwait(false);
            }

            await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, closeSignalKeys: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return skippedCollector;
    }

    private const string _EndedOutsideExecutorReason =
        "Parent job ended outside the executor and did not satisfy the job run condition.";

    private const string _AncestorEndedOutsideExecutorReason =
        "Ancestor job was skipped after its parent ended outside the executor.";

    // Settles the untimed children of rows that a reclaim or a shutdown settle ended Failed or Skipped. The executor
    // runs or skips a parent's untimed children in-process once the parent's terminal write lands, so a parent that
    // ends any other way leaves them Idle with no due time, which no claim selects. A gated child gets a due time on
    // the database clock and its lease revoked, so it waits behind the parent-terminal gate as a timed child: the
    // timed-child reconcile releases it when the parent's state matches its run condition and skips its subtree when
    // it does not. A child the gate does not hold (no run condition, or one that runs alongside the parent) would run
    // without waiting, so it is skipped with its subtree, as the executor skips it after a terminal parent.
    protected Task SettleUntimedChildrenOfEndedRowsAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> endedIds,
        List<Guid>? deferredSkippedCollector = null
    ) => _SettleUntimedChildrenOfEndedRowsAsync(dbContext, [.. endedIds], deferredSkippedCollector);

    private async Task _SettleUntimedChildrenOfEndedRowsAsync(
        TDbContext dbContext,
        List<Guid> endedIds,
        List<Guid>? deferredSkippedCollector = null
    )
    {
        if (endedIds.Count == 0)
        {
            return;
        }

        var jobs = dbContext.Set<TimeJobEntity>();
        var untimedChildren = jobs.Where(x =>
            x.ParentId != null
            && endedIds.Contains(x.ParentId.Value)
            && x.Status == JobStatus.Idle
            && x.ScheduledAt == null
            && x.Function != JobContract.WorkflowWaitFunction
        );

        await untimedChildren
            .Where(x =>
                x.RunCondition == RunCondition.OnSuccess
                || x.RunCondition == RunCondition.OnFailure
                || x.RunCondition == RunCondition.OnCancelled
                || x.RunCondition == RunCondition.OnFailureOrCancelled
                || x.RunCondition == RunCondition.OnAnyCompletedStatus
                || x.RunCondition == RunCondition.OnDecision
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        var ungatedIds = await untimedChildren
            .AsNoTracking()
            .Where(x => x.RunCondition == null || x.RunCondition == RunCondition.InProgress)
            .Select(x => x.Id)
            .ToArrayAsync(CancellationToken.None)
            .ConfigureAwait(false);

        if (ungatedIds.Length == 0)
        {
            return;
        }

        var skippedCollector = new List<Guid>(ungatedIds.Length);
        var actualSkipped = await _SkipIdleRowsAsync(
                dbContext,
                ungatedIds,
                _EndedOutsideExecutorReason,
                RowLeaseState.Revoked,
                excludeLiveLeases: false,
                SkipIdleGuardKind.None,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        if (actualSkipped.Length > 0)
        {
            skippedCollector.AddRange(actualSkipped);
            await _CascadeSkipSubtreeAsync(
                    dbContext,
                    actualSkipped,
                    _AncestorEndedOutsideExecutorReason,
                    excludeUngatedTimed: false,
                    CancellationToken.None,
                    skippedCollector
                )
                .ConfigureAwait(false);
        }

        if (skippedCollector.Count > 0)
        {
            if (deferredSkippedCollector is not null)
            {
                deferredSkippedCollector.AddRange(skippedCollector);
                await OnPrunedRowsSkippedAsync(
                        dbContext,
                        skippedCollector,
                        closeSignalKeys: false,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    // Settles any Idle untimed child of an already-terminal parent whose claim lapsed or was released. Once a parent's
    // terminal write lands, the executor stops renewing waiting children's leases, so a transient skip-write failure,
    // a refused child start after lease lapse (StartRejected), or a released child lease can strand an untimed child
    // Idle while its owner stays alive. A gated child gets a due time on the database clock with its expired lease
    // abandoned so the post-reclaim reconcile runs matching children and skips mismatched subtrees; an ungated child
    // is skipped with its subtree. Any child holding a live lease is untouched so its owner's generation fence stays
    // intact, and a never-claimed row (RowLeaseState.Idle, such as a node below MaxChainDepth) is never promoted.
    internal async Task SettleStrandedUntimedChildrenAsync(
        TDbContext dbContext,
        List<Guid>? deferredSkippedCollector = null
    )
    {
        var jobs = dbContext.Set<TimeJobEntity>();
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var isSqlServer = string.Equals(
            dbContext.Database.ProviderName,
            JobsSqlDialects.SqlServer,
            StringComparison.Ordinal
        );
        var isStranded = JobsLeaseExpressions.Expand<TimeJobEntity>(x =>
            x.Status == JobStatus.Idle
            && x.ScheduledAt == null
            && x.ParentId != null
            && x.Function != JobContract.WorkflowWaitFunction
            && x.Lease.State != RowLeaseState.Idle
            && !JobsLeaseExpressions.IsLive(x.Lease)
        );

        // This sweep already holds the rows its earlier statements wrote, so on SQL Server a search that waits for
        // another transaction's row deadlocks. Both searches skip locked rows and leave them to the next sweep, and
        // only the rows they return are written, so a sweep with nothing to settle issues no UPDATE.
        var candidates = await JobsSqlDialects
            .SkippingLocked<TimeJobEntity>(dbContext)
            .Where(isStranded)
            .Select(x => new
            {
                x.Id,
                ParentId = x.ParentId!.Value,
                x.RunCondition,
            })
            .ToArrayAsync(CancellationToken.None)
            .ConfigureAwait(false);

        if (candidates.Length == 0)
        {
            return;
        }

        var parentLookup = jobs.AsNoTracking();
        var parentGuard = jobs.AsNoTracking();

        if (isSqlServer)
        {
            var columns = JobsEntityTable.For<TimeJobEntity>(dbContext).RawQueryColumns;
            var lookupSql =
                $"SELECT {columns} FROM {mapping.Table} {JobsSqlDialects.SqlServerSkipLockedHint(mapping.IdIndex)}";
            // READCOMMITTEDLOCK makes the guard read the parent as it is now under read committed snapshot too, so a
            // workflow retry that committed after the search keeps its child untimed. A parent another transaction
            // holds is skipped with its children, so the sweep never waits for it while holding them.
            var guardSql =
                $"SELECT {columns} FROM {mapping.Table} WITH (INDEX({mapping.IdIndex}), FORCESEEK, READPAST, ROWLOCK, READCOMMITTEDLOCK)";
            parentLookup = jobs.FromSqlRaw(lookupSql).AsNoTracking();
            parentGuard = jobs.FromSqlRaw(guardSql).AsNoTracking();
        }

        parentLookup = parentLookup.Where(parent =>
            parent.Status == JobStatus.Succeeded
            || parent.Status == JobStatus.DueDone
            || parent.Status == JobStatus.Failed
            || parent.Status == JobStatus.Cancelled
            || parent.Status == JobStatus.Skipped
        );
        parentGuard = parentGuard.Where(parent =>
            parent.Status == JobStatus.Succeeded
            || parent.Status == JobStatus.DueDone
            || parent.Status == JobStatus.Failed
            || parent.Status == JobStatus.Cancelled
            || parent.Status == JobStatus.Skipped
        );

        var terminalParentIds = new HashSet<Guid>();

        foreach (
            var parentChunk in candidates
                .Select(x => x.ParentId)
                .Distinct()
                .Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement)
        )
        {
            terminalParentIds.UnionWith(
                await parentLookup
                    .Where(parent => parentChunk.Contains(parent.Id))
                    .Select(parent => parent.Id)
                    .ToArrayAsync(CancellationToken.None)
                    .ConfigureAwait(false)
            );
        }

        // Writers take the rows in primary key order, which SQL Server sorts unlike .NET.
        var settleable = candidates.Where(x => terminalParentIds.Contains(x.ParentId)).ToArray();
        settleable = isSqlServer ? [.. settleable.OrderBy(x => new SqlGuid(x.Id))] : [.. settleable.OrderBy(x => x.Id)];

        if (settleable.Length > 0 && OnBeforeSettleStrandedUntimedChildrenAsync is { } beforeSettle)
        {
            await beforeSettle().ConfigureAwait(false);
        }

        if (isSqlServer && settleable.Length > 0)
        {
            // The searches above lock nothing, so another node's sweep can return the same rows. Lock them before the
            // writes, skipping the ones it holds, so that no write below waits for it. The lock is exclusive from the
            // start: a reader holding a shared lock on a row would otherwise block the upgrade while it waits for a
            // row this sweep already wrote.
            var columns = JobsEntityTable.For<TimeJobEntity>(dbContext).RawQueryColumns;
            var lockSql =
                $"SELECT {columns} FROM {mapping.Table} WITH (INDEX({mapping.IdIndex}), FORCESEEK, XLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)";
            var lockedIds = new HashSet<Guid>();

            foreach (var chunk in settleable.Select(x => x.Id).Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                lockedIds.UnionWith(
                    await jobs.FromSqlRaw(lockSql)
                        .AsNoTracking()
                        .Where(x => chunk.Contains(x.Id))
                        .Select(x => x.Id)
                        .ToArrayAsync(CancellationToken.None)
                        .ConfigureAwait(false)
                );
            }

            settleable = [.. settleable.Where(x => lockedIds.Contains(x.Id))];
        }

        Guid[] gatedIds =
        [
            .. settleable
                .Where(x =>
                    x.RunCondition
                        is RunCondition.OnSuccess
                            or RunCondition.OnFailure
                            or RunCondition.OnCancelled
                            or RunCondition.OnFailureOrCancelled
                            or RunCondition.OnAnyCompletedStatus
                            or RunCondition.OnDecision
                )
                .Select(x => x.Id),
        ];
        Guid[] ungatedIds =
        [
            .. settleable.Where(x => x.RunCondition is null or RunCondition.InProgress).Select(x => x.Id),
        ];

        // SQL Server reads a small table from end to end for a list of ids, and waits on every row another
        // transaction holds. One id per statement is always a seek.
        var idsPerUpdate = isSqlServer ? 1 : JobsLeaseGrant.MaxVersionTokensPerStatement;

        if (gatedIds.Length > 0)
        {
            var strandedNow = await GetStoreUtcNowAsync(dbContext, CancellationToken.None).ConfigureAwait(false);

            foreach (var chunk in gatedIds.Chunk(idsPerUpdate))
            {
                await jobs.Where(x => chunk.Contains(x.Id))
                    .Where(isStranded)
                    .Where(x => parentGuard.Any(parent => parent.Id == x.ParentId))
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                                .SetProperty(
                                    x => x.EligibleAt,
                                    x =>
                                        x.WorkflowId != null
                                        && x.Function != JobContract.WorkflowCompletionFunction
                                        && x.Function != JobContract.WorkflowWaitFunction
                                            ? x.EligibleAt ?? strandedNow
                                            : x.EligibleAt
                                )
                                .EndLease(RowLeaseState.Abandoned)
                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }

        if (ungatedIds.Length > 0)
        {
            var skippedCollector = new List<Guid>(ungatedIds.Length);

            // One id per statement on SQL Server, for the same reason as the gated writes.
            foreach (var chunk in ungatedIds.Chunk(idsPerUpdate))
            {
                skippedCollector.AddRange(
                    await _SkipIdleRowsAsync(
                            dbContext,
                            chunk,
                            ChainRunConditionRules.RunConditionMismatchReason,
                            RowLeaseState.Abandoned,
                            excludeLiveLeases: true,
                            SkipIdleGuardKind.StrandedUntimedUngated,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false)
                );
            }

            if (skippedCollector.Count > 0)
            {
                Guid[] skippedIds = [.. skippedCollector];
                await _CascadeSkipSubtreeAsync(
                        dbContext,
                        skippedIds,
                        _AncestorSkippedReason,
                        excludeUngatedTimed: false,
                        CancellationToken.None,
                        skippedCollector,
                        idsPerUpdate
                    )
                    .ConfigureAwait(false);
            }

            if (skippedCollector.Count > 0)
            {
                deferredSkippedCollector ??= [];
                deferredSkippedCollector.AddRange(skippedCollector);
                await OnPrunedRowsSkippedAsync(
                        dbContext,
                        skippedCollector,
                        closeSignalKeys: false,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }
    }

    protected virtual Task PreLockCancellationSubtreeAsync(
        TDbContext dbContext,
        Guid[] rootJobIds,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    protected virtual Task<int?> TryUpdateWorkflowStepWithWaitArmingAsync(
        JobExecutionState functionContexts,
        FencedRow<Guid> row,
        JobAttemptEnd? endedAttempt,
        bool needsValues,
        CancellationToken cancellationToken
    ) => Task.FromResult<int?>(null);

    protected virtual Task<DateTimeOffset?> ArmMatchingWaitsInTransactionAsync(
        TDbContext dbContext,
        Guid[] waitIds,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    ) => Task.FromResult<DateTimeOffset?>(null);

    protected abstract class PreparedStrandedWorkflowWaits;

    protected virtual Task<PreparedStrandedWorkflowWaits?> PrepareStrandedWorkflowWaitsAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    ) => Task.FromResult<PreparedStrandedWorkflowWaits?>(null);

    protected virtual Task CompleteStrandedWorkflowWaitsAsync(
        TDbContext dbContext,
        PreparedStrandedWorkflowWaits? prepared,
        IReadOnlyCollection<Guid>? deferredSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    protected virtual Task CloseSignalKeysForJobsInTransactionAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    protected virtual Task CloseSignalKeysForClosingSkippedRowsAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    protected async Task<List<Guid>> SkipIdleSubtreeWithReasonAsync(
        TDbContext dbContext,
        Guid[] rootIds,
        string reason,
        string cascadeReason,
        bool closeSignalKeys,
        CancellationToken cancellationToken,
        SkipIdleGuardKind guardKind = SkipIdleGuardKind.None
    )
    {
        var skippedCollector = new List<Guid>(rootIds.Length);
        var actualSkipped = await _SkipIdleRowsAsync(
                dbContext,
                rootIds,
                reason,
                RowLeaseState.Revoked,
                excludeLiveLeases: false,
                guardKind,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (actualSkipped.Length > 0)
        {
            skippedCollector.AddRange(actualSkipped);
            await _CascadeSkipSubtreeAsync(
                    dbContext,
                    actualSkipped,
                    cascadeReason,
                    excludeUngatedTimed: false,
                    cancellationToken,
                    skippedCollector
                )
                .ConfigureAwait(false);
        }

        if (closeSignalKeys && skippedCollector.Count > 0)
        {
            await CloseSignalKeysForJobsInTransactionAsync(dbContext, skippedCollector, cancellationToken)
                .ConfigureAwait(false);
        }

        if (skippedCollector.Count > 0)
        {
            await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, closeSignalKeys: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return skippedCollector;
    }

    /// <summary>
    /// Test seam invoked whenever pruned workflow rows transition to <see cref="JobStatus.Skipped"/> inside the
    /// pruning transaction. Null in production.
    /// </summary>
    internal Func<IReadOnlyCollection<Guid>, CancellationToken, Task>? OnPrunedRowsSkipped { get; set; }

    /// <summary>
    /// Extension hook invoked inside the pruning transaction right after rejected workflow rows transition to
    /// <see cref="JobStatus.Skipped"/>. Closes signal keys for closing prune causes (decision-path pruning,
    /// cancellation, settled wait's untaken branch) while preserving Reserved keys under failed non-wait parents.
    /// </summary>
    protected virtual Task OnPrunedRowsSkippedAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    ) => OnPrunedRowsSkippedAsync(dbContext, skippedJobIds, closeSignalKeys: true, cancellationToken);

    protected virtual async Task OnPrunedRowsSkippedAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> skippedJobIds,
        bool closeSignalKeys,
        CancellationToken cancellationToken
    )
    {
        if (skippedJobIds.Count == 0)
        {
            return;
        }

        if (closeSignalKeys)
        {
            await CloseSignalKeysForClosingSkippedRowsAsync(dbContext, skippedJobIds, cancellationToken)
                .ConfigureAwait(false);
        }

        if (OnPrunedRowsSkipped is { } hook)
        {
            await hook(skippedJobIds, cancellationToken).ConfigureAwait(false);
        }
    }

    // Cascades the Idle-only skip from a set of already-skipped root ids down through their whole subtree, frontier by
    // frontier, tagging each descendant with <paramref name="reason"/>. The root ids themselves are skipped by the
    // caller before invoking this. Returns the number of rows skipped in the cascade and records only the exact ids
    // transitioned when a collector is provided.
    private async Task<int> _CascadeSkipSubtreeAsync(
        TDbContext dbContext,
        Guid[] rootIds,
        string reason,
        bool excludeUngatedTimed,
        CancellationToken cancellationToken,
        List<Guid>? skippedCollector = null,
        int idsPerSkip = JobsLeaseGrant.MaxVersionTokensPerStatement
    )
    {
        // Pinned to the parent index: a scan for children waits on every row another transaction holds.
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var jobsByParent = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.ParentIdIndex);
        var skipped = 0;
        var frontier = rootIds;

        while (frontier.Length != 0)
        {
            var nextFrontier = new List<Guid>();
            foreach (var parentChunk in frontier.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                // No separate "ParentId is not null" test: SQL Server satisfies the forced seek with that test alone,
                // and then reads every child in the table.
                var query = jobsByParent
                    .Where(x => ((IEnumerable<Guid>)parentChunk).Contains(x.ParentId!.Value))
                    .Where(x => x.Status == JobStatus.Idle);

                if (excludeUngatedTimed)
                {
                    query = query.Where(x =>
                        x.ScheduledAt == null || (x.RunCondition != null && x.RunCondition != RunCondition.InProgress)
                    );
                }

                var childIds = await query.Select(x => x.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
                if (childIds.Length > 0)
                {
                    nextFrontier.AddRange(childIds);
                }
            }

            if (nextFrontier.Count == 0)
            {
                break;
            }

            var actualSkipped = new List<Guid>(nextFrontier.Count);

            foreach (var chunk in nextFrontier.Chunk(idsPerSkip))
            {
                actualSkipped.AddRange(
                    await _SkipIdleRowsAsync(
                            dbContext,
                            chunk,
                            reason,
                            RowLeaseState.Revoked,
                            excludeLiveLeases: false,
                            excludeUngatedTimed
                                ? SkipIdleGuardKind.SkippedParentGatedOrUntimedDescendant
                                : SkipIdleGuardKind.SkippedParentDescendant,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                );
            }

            skipped += actualSkipped.Count;
            skippedCollector?.AddRange(actualSkipped);
            frontier = [.. actualSkipped];
        }

        return skipped;
    }

    // Test seam: invoked right between the mismatched-child SELECT and _SkipIdleRowsAsync so tests can inject a
    // concurrent settle + RetryWorkflowAsync and prove the UPDATE's parent-mismatch guard prevents stale skips.
    internal Func<Task>? OnBeforeReconcileMismatchSkipAsync { get; set; }

    // Test seam: invoked after the stranded-child search and before that sweep locks or writes a row, so tests can
    // commit a RetryWorkflowAsync there and prove the writes' parent guard keeps the retried child untimed.
    internal Func<Task>? OnBeforeSettleStrandedUntimedChildrenAsync { get; set; }

    protected enum SkipIdleGuardKind
    {
        None = 0,
        StrandedUntimedUngated = 1,
        SkippedParentDescendant = 2,
        SkippedParentGatedOrUntimedDescendant = 3,
        ParentTerminalRunConditionMismatched = 4,
    }

    // Transitions Idle rows in <paramref name="jobIds"/> to Skipped in bounded chunks and returns only the exact IDs
    // transitioned by THIS statement (via PostgreSQL/SQLite RETURNING, SQL Server OUTPUT INSERTED, or exact single-row
    // conditional updates on other portable dialects), re-evaluating <paramref name="guardKind"/> atomically in the
    // UPDATE WHERE clause so concurrent reschedules or reparenting commits cannot be discarded by stale candidate IDs.
    private async Task<Guid[]> _SkipIdleRowsAsync(
        TDbContext dbContext,
        Guid[] jobIds,
        string reason,
        RowLeaseState endLeaseState,
        bool excludeLiveLeases,
        SkipIdleGuardKind guardKind,
        CancellationToken cancellationToken
    )
    {
        if (jobIds.Length == 0)
        {
            return [];
        }

        var provider = dbContext.Database.ProviderName;
        if (
            string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            || string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
            || string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
        )
        {
            return await _SkipIdleRowsReturningAsync(
                    dbContext,
                    provider!,
                    jobIds,
                    reason,
                    endLeaseState,
                    excludeLiveLeases,
                    guardKind,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Portable fallback for any other EF provider: single-row conditional updates guarantee exact moved IDs and
        // recheck the same eligibility predicate at write time.
        var jobs = dbContext.Set<TimeJobEntity>();
        var movedIds = new List<Guid>(jobIds.Length);
        foreach (var id in jobIds)
        {
            IQueryable<TimeJobEntity> query = jobs.Where(x => x.Id == id && x.Status == JobStatus.Idle);
            if (excludeLiveLeases)
            {
                query = query.Where(
                    JobsLeaseExpressions.Expand<TimeJobEntity>(x => !JobsLeaseExpressions.IsLive(x.Lease))
                );
            }

            query = guardKind switch
            {
                SkipIdleGuardKind.StrandedUntimedUngated => query.Where(x =>
                    x.ScheduledAt == null
                    && x.ParentId != null
                    && x.Lease.State != RowLeaseState.Idle
                    && (x.RunCondition == null || x.RunCondition == RunCondition.InProgress)
                    && jobs.Any(parent =>
                        parent.Id == x.ParentId
                        && (
                            parent.Status == JobStatus.Succeeded
                            || parent.Status == JobStatus.DueDone
                            || parent.Status == JobStatus.Failed
                            || parent.Status == JobStatus.Cancelled
                            || parent.Status == JobStatus.Skipped
                        )
                    )
                ),
                SkipIdleGuardKind.SkippedParentDescendant => query.Where(x =>
                    x.ParentId != null
                    && jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
                ),
                SkipIdleGuardKind.SkippedParentGatedOrUntimedDescendant => query.Where(x =>
                    x.ParentId != null
                    && (x.ScheduledAt == null || (x.RunCondition != null && x.RunCondition != RunCondition.InProgress))
                    && jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
                ),
                SkipIdleGuardKind.ParentTerminalRunConditionMismatched => query
                    .Where(x => x.ParentId != null)
                    .WhereParentTerminalRunConditionMismatched(jobs),
                _ => query,
            };

            var skipNow = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
            var moved = await query
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Skipped)
                            .SetProperty(x => x.ExecutedAt, skipNow)
                            .EndLease(endLeaseState)
                            .SetProperty(x => x.SkippedReason, reason)
                            .SetProperty(x => x.UpdatedAt, skipNow),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (moved == 1)
            {
                movedIds.Add(id);
            }
        }

        return [.. movedIds];
    }

    private static string _BuildSkipIdleGuardSql(
        TimeJobRelationalMapping mapping,
        SkipIdleGuardKind guardKind,
        bool isSqlServer
    )
    {
        if (guardKind == SkipIdleGuardKind.None)
        {
            return string.Empty;
        }

        // Under SQL Server READ_COMMITTED_SNAPSHOT, the UPDATE target uses locking reads (so after blocking on a
        // concurrent RetryWorkflowAsync it sees the newly reset Idle child), whereas an unhinted parent subquery
        // reads the pre-retry statement snapshot (Failed) and would wrongly skip the retried child.
        // The seek keeps the parent lookup from scanning into rows other transactions hold.
        // The stranded sweep also skips a locked parent, as its other guards do: it holds the child while it checks, and
        // a skipped parent only leaves the child to the next pass.
        var skipLockedParent = guardKind is SkipIdleGuardKind.StrandedUntimedUngated ? " READPAST, ROWLOCK," : "";
        var parentTableHint = isSqlServer
            ? $" WITH (INDEX({mapping.IdIndex}), FORCESEEK,{skipLockedParent} READCOMMITTEDLOCK)"
            : string.Empty;

        var outerIdentifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            TimedChildGateSql.UnquoteIdentifier(mapping.ParentId),
            TimedChildGateSql.UnquoteIdentifier(mapping.RunCondition),
            TimedChildGateSql.UnquoteIdentifier(mapping.DecisionPath),
        };
        var parentIdAlias = TimedChildGateSql.UniqueAlias("skip_parent_id", outerIdentifiers);
        var parentStatusAlias = TimedChildGateSql.UniqueAlias("skip_parent_status", outerIdentifiers);
        var parentDecisionAlias = TimedChildGateSql.UniqueAlias("skip_parent_selected_decision_path", outerIdentifiers);

        string parentStatusIn(string statuses) =>
            $"EXISTS (SELECT 1 FROM (SELECT {mapping.Id} AS {parentIdAlias}, {mapping.Status} AS {parentStatusAlias} FROM {mapping.Table}{parentTableHint}) AS skip_parent WHERE skip_parent.{parentIdAlias} = {mapping.ParentId} AND skip_parent.{parentStatusAlias} IN ({statuses}))";

        const string inProgress = nameof(RunCondition.InProgress);
        const string onSuccess = nameof(RunCondition.OnSuccess);
        const string onFailure = nameof(RunCondition.OnFailure);
        const string onCancelled = nameof(RunCondition.OnCancelled);
        const string onFailureOrCancelled = nameof(RunCondition.OnFailureOrCancelled);
        const string onAnyCompleted = nameof(RunCondition.OnAnyCompletedStatus);
        const string onDecision = nameof(RunCondition.OnDecision);
        const string succeeded = nameof(JobStatus.Succeeded);
        const string dueDone = nameof(JobStatus.DueDone);
        const string failed = nameof(JobStatus.Failed);
        const string cancelled = nameof(JobStatus.Cancelled);
        const string skipped = nameof(JobStatus.Skipped);
        var idleLeaseState = ((int)RowLeaseState.Idle).ToString(CultureInfo.InvariantCulture);

        return guardKind switch
        {
            SkipIdleGuardKind.StrandedUntimedUngated => $" AND {mapping.ScheduledAt} IS NULL"
                + $" AND {mapping.ParentId} IS NOT NULL"
                + $" AND {mapping.Lease.State} <> {idleLeaseState}"
                + $" AND ({mapping.RunCondition} IS NULL OR {mapping.RunCondition} = '{inProgress}')"
                + $" AND {parentStatusIn($"'{succeeded}', '{dueDone}', '{failed}', '{cancelled}', '{skipped}'")}",
            SkipIdleGuardKind.SkippedParentDescendant => $" AND {mapping.ParentId} IS NOT NULL"
                + $" AND {parentStatusIn($"'{skipped}'")}",
            SkipIdleGuardKind.SkippedParentGatedOrUntimedDescendant => $" AND {mapping.ParentId} IS NOT NULL"
                + $" AND ({mapping.ScheduledAt} IS NULL OR ({mapping.RunCondition} IS NOT NULL AND {mapping.RunCondition} <> '{inProgress}'))"
                + $" AND {parentStatusIn($"'{skipped}'")}",
            SkipIdleGuardKind.ParentTerminalRunConditionMismatched => $" AND {mapping.ParentId} IS NOT NULL"
                + $" AND EXISTS (SELECT 1 FROM (SELECT {mapping.Id} AS {parentIdAlias}, {mapping.Status} AS {parentStatusAlias}, {mapping.SelectedDecisionPath} AS {parentDecisionAlias} FROM {mapping.Table}{parentTableHint}) AS skip_parent"
                + $" WHERE skip_parent.{parentIdAlias} = {mapping.ParentId}"
                + $" AND skip_parent.{parentStatusAlias} IN ('{succeeded}', '{dueDone}', '{failed}', '{cancelled}', '{skipped}')"
                + $" AND NOT ("
                + $"({mapping.RunCondition} = '{onSuccess}' AND skip_parent.{parentStatusAlias} IN ('{succeeded}', '{dueDone}'))"
                + $" OR ({mapping.RunCondition} = '{onFailure}' AND skip_parent.{parentStatusAlias} = '{failed}')"
                + $" OR ({mapping.RunCondition} = '{onCancelled}' AND skip_parent.{parentStatusAlias} = '{cancelled}')"
                + $" OR ({mapping.RunCondition} = '{onFailureOrCancelled}' AND skip_parent.{parentStatusAlias} IN ('{failed}', '{cancelled}'))"
                + $" OR ({mapping.RunCondition} = '{onAnyCompleted}' AND skip_parent.{parentStatusAlias} IN ('{succeeded}', '{dueDone}', '{failed}', '{cancelled}'))"
                + $" OR ({mapping.RunCondition} = '{onDecision}' AND {mapping.DecisionPath} IS NOT NULL AND skip_parent.{parentDecisionAlias} IS NOT NULL AND skip_parent.{parentStatusAlias} IN ('{succeeded}', '{dueDone}') AND skip_parent.{parentDecisionAlias} = {mapping.DecisionPath})"
                + "))",
            _ => string.Empty,
        };
    }

    private static async Task<Guid[]> _SkipIdleRowsReturningAsync(
        TDbContext dbContext,
        string provider,
        Guid[] jobIds,
        string reason,
        RowLeaseState endLeaseState,
        bool excludeLiveLeases,
        SkipIdleGuardKind guardKind,
        CancellationToken cancellationToken
    )
    {
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var table = JobsEntityTable.For<TimeJobEntity>(dbContext);
        var idTypeMapping = table.Property(nameof(TimeJobEntity.Id)).Mapping;
        var executedAt = table.Column(nameof(TimeJobEntity.ExecutedAt));
        var skippedReason = table.Column(nameof(TimeJobEntity.SkippedReason));

        var isPostgres = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal);
        var isSqlite = string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal);
        var isSqlServer = !isPostgres && !isSqlite;
        var activeState = ((int)RowLeaseState.Active).ToString(CultureInfo.InvariantCulture);
        // Abandoning a lapsed lease counts a takeover; every other end resets the count, as EndLease does.
        var endedTakeoverCount = endLeaseState == RowLeaseState.Abandoned ? $"{mapping.Lease.TakeoverCount} + 1" : "0";
        var guardSql = _BuildSkipIdleGuardSql(mapping, guardKind, isSqlServer);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        var movedIds = new List<Guid>(jobIds.Length);

        foreach (var chunk in jobIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;

            var paramNames = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                var paramName = string.Create(CultureInfo.InvariantCulture, $"@p{i}");
                paramNames[i] = paramName;
                command.Parameters.Add(idTypeMapping.CreateParameter(command, paramName, chunk[i]));
            }

            var reasonParam = command.CreateParameter();
            reasonParam.ParameterName = "@reason";
            reasonParam.DbType = DbType.String;
            reasonParam.Value = reason;
            command.Parameters.Add(reasonParam);

            var leaseParam = command.CreateParameter();
            leaseParam.ParameterName = "@endLeaseState";
            leaseParam.DbType = DbType.Int32;
            leaseParam.Value = (int)endLeaseState;
            command.Parameters.Add(leaseParam);

            var idList = string.Join(", ", paramNames);
            if (isPostgres)
            {
                var liveGuard = excludeLiveLeases
                    ? $" AND NOT ({mapping.Lease.State} = {activeState} AND {mapping.Lease.ExpiresAt} > clock_timestamp())"
                    : string.Empty;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
                command.CommandText = $"""
                    UPDATE {mapping.Table}
                    SET {mapping.Status} = 'Skipped',
                        {executedAt} = clock_timestamp(),
                        {mapping.Lease.State} = CASE WHEN {mapping.Lease.State} = {activeState} THEN @endLeaseState ELSE {mapping.Lease.State} END,
                        {mapping.Lease.TakeoverCount} = CASE WHEN {mapping.Lease.State} = {activeState} THEN {endedTakeoverCount} ELSE {mapping.Lease.TakeoverCount} END,
                        {skippedReason} = @reason,
                        {mapping.UpdatedAt} = clock_timestamp(),
                        {mapping.ChangedAt} = GREATEST(clock_timestamp(), {mapping.ChangedAt} + INTERVAL '1 microsecond')
                    WHERE {mapping.Id} IN ({idList})
                      AND {mapping.Status} = 'Idle'{liveGuard}{guardSql}
                    RETURNING {mapping.Id}
                    """;
#pragma warning restore CA2100
            }
            else if (isSqlite)
            {
                // The lease keeps its offset in the text; the Jobs columns are stored without one.
                const string sqliteLeaseNow = "(strftime('%Y-%m-%d %H:%M:%f', 'now') || '000+00:00')";
                const string sqliteNow = JobsChangeMarker.SqliteNowSql;
                var sqliteNextChangedAt = JobsChangeMarker.SqliteNextSql(mapping.ChangedAt);
                var liveGuard = excludeLiveLeases
                    ? $" AND NOT ({mapping.Lease.State} = {activeState} AND {mapping.Lease.ExpiresAt} > {sqliteLeaseNow})"
                    : string.Empty;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
                command.CommandText = $"""
                    UPDATE {mapping.Table}
                    SET {mapping.Status} = 'Skipped',
                        {executedAt} = {sqliteNow},
                        {mapping.Lease.State} = CASE WHEN {mapping.Lease.State} = {activeState} THEN @endLeaseState ELSE {mapping.Lease.State} END,
                        {mapping.Lease.TakeoverCount} = CASE WHEN {mapping.Lease.State} = {activeState} THEN {endedTakeoverCount} ELSE {mapping.Lease.TakeoverCount} END,
                        {skippedReason} = @reason,
                        {mapping.UpdatedAt} = {sqliteNow},
                        {mapping.ChangedAt} = {sqliteNextChangedAt}
                    WHERE {mapping.Id} IN ({idList})
                      AND {mapping.Status} = 'Idle'{liveGuard}{guardSql}
                    RETURNING {mapping.Id}
                    """;
#pragma warning restore CA2100
            }
            else
            {
                var liveGuard = excludeLiveLeases
                    ? $" AND NOT ({mapping.Lease.State} = {activeState} AND {mapping.Lease.ExpiresAt} > TODATETIMEOFFSET(SYSUTCDATETIME(), 0))"
                    : string.Empty;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
                command.CommandText = $"""
                    UPDATE {mapping.Table}
                    SET {mapping.Status} = 'Skipped',
                        {executedAt} = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                        {mapping.Lease.State} = CASE WHEN {mapping.Lease.State} = {activeState} THEN @endLeaseState ELSE {mapping.Lease.State} END,
                        {mapping.Lease.TakeoverCount} = CASE WHEN {mapping.Lease.State} = {activeState} THEN {endedTakeoverCount} ELSE {mapping.Lease.TakeoverCount} END,
                        {skippedReason} = @reason,
                        {mapping.UpdatedAt} = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                        {mapping.ChangedAt} = CASE WHEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) > TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
                                                   THEN DATEADD(nanosecond, 100, {mapping.ChangedAt}) ELSE TODATETIMEOFFSET(SYSUTCDATETIME(), 0) END
                    OUTPUT INSERTED.{mapping.Id}
                    WHERE {mapping.Id} IN ({idList})
                      AND {mapping.Status} = 'Idle'{liveGuard}{guardSql}
                    """;
#pragma warning restore CA2100
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var raw = reader.GetValue(0);
                movedIds.Add(
                    raw is Guid guid ? guid : Guid.Parse(Convert.ToString(raw, CultureInfo.InvariantCulture)!)
                );
            }
        }

        return [.. movedIds];
    }

    // Cascade skip-reason for descendants of a timed child whose parent's run condition did not match; the
    // direct-child mismatch reason is the shared ChainRunConditionRules.RunConditionMismatchReason.
    private const string _AncestorSkippedReason =
        "Ancestor job was skipped after its parent's run condition did not match.";

    public async Task<DateTimeOffset?> ApplyParentTerminalRunConditionsAsync(
        Guid? parentId,
        CancellationToken cancellationToken = default
    )
    {
        // Probe for a candidate timed child BEFORE opening a transaction. Most completing jobs have no timed children
        // at all, so checking for an idle parent-terminal-gated timed child first (seeking IX_TimeJobs_ParentId when
        // parentId is known) avoids opening a transaction and running two correlated self-join SELECTs on every
        // standalone TimeJob completion. Matches SkipStrandedTimedChildrenAsync below.
        var (shouldReconcile, earlyWake) = await ExecuteReadWithDeadlockRetryAsync(
                async (probeContext, ct) =>
                {
                    var jobs = probeContext.Set<TimeJobEntity>();
                    if (parentId is { } target)
                    {
                        // Single indexed seek on IX_TimeJobs_ParentId: checks for any Idle reconcile candidate OR any
                        // Succeeded workflow wait child (whose held early reply auto-settled inside the parent's
                        // transaction), so a childless parent still executes strictly one non-transactional probe query.
                        var childStatuses = await jobs.AsNoTracking()
                            .Where(x =>
                                x.ParentId == target
                                && (
                                    (
                                        x.Status == JobStatus.Idle
                                        && (x.ScheduledAt != null || x.Function == JobContract.WorkflowWaitFunction)
                                        && (
                                            x.RunCondition == RunCondition.OnSuccess
                                            || x.RunCondition == RunCondition.OnFailure
                                            || x.RunCondition == RunCondition.OnCancelled
                                            || x.RunCondition == RunCondition.OnFailureOrCancelled
                                            || x.RunCondition == RunCondition.OnAnyCompletedStatus
                                            || x.RunCondition == RunCondition.OnDecision
                                        )
                                    )
                                    || (
                                        x.Status == JobStatus.Succeeded
                                        && x.Function == JobContract.WorkflowWaitFunction
                                    )
                                )
                            )
                            .Select(x => x.Status)
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                        if (childStatuses.Length == 0)
                        {
                            return (ShouldReconcile: false, EarlyWake: (DateTimeOffset?)null);
                        }

                        if (!Array.Exists(childStatuses, static s => s == JobStatus.Idle))
                        {
                            var wake = await _FindEarliestWakeUnderSucceededWaitChildrenAsync(probeContext, target, ct)
                                .ConfigureAwait(false);
                            return (ShouldReconcile: false, EarlyWake: wake);
                        }

                        return (ShouldReconcile: true, EarlyWake: (DateTimeOffset?)null);
                    }

                    var hasAny = await _TimedChildReconcileCandidates(jobs)
                        .AsNoTracking()
                        .Where(x =>
                            jobs.Any(parent =>
                                parent.Id == x.ParentId
                                && (
                                    parent.Status == JobStatus.Succeeded
                                    || parent.Status == JobStatus.DueDone
                                    || parent.Status == JobStatus.Failed
                                    || parent.Status == JobStatus.Cancelled
                                    || (x.WorkflowId == null && parent.Status == JobStatus.Skipped)
                                )
                            )
                        )
                        .AnyAsync(ct)
                        .ConfigureAwait(false);

                    return (ShouldReconcile: hasAny, EarlyWake: (DateTimeOffset?)null);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!shouldReconcile)
        {
            return earlyWake;
        }

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var dbContext = attempt.DbContext;

                    var (earliest, _) = await _ReconcileParentTerminalTimedChildrenAsync(dbContext, parentId, ct)
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);

                    return earliest;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<DateTimeOffset?> ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default)
    {
        // Nothing repeats a lost release before the next fallback pass. Starting over is safe: an idle join gets a later
        // due time and keeps the instant it became eligible, and a join claimed in between matches no statement.
        return ExecuteWriteWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var jobs = dbContext.Set<TimeJobEntity>();
                var join = _TimedChildReconcileCandidates(jobs)
                    .Where(x => x.ParentId == fanOutId && x.JoinPolicy != null)
                    .WhereClaimableUnderParentTerminalGate(jobs)
                    .WhereJoinGroupComplete(jobs);

                // One statement, so the group check and the re-stamp see the same rows. DateTime.UtcNow translates to
                // the database clock.
                var joinNow = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                await join.Where(x => x.ScheduledAt <= DateTime.UtcNow)
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetChangedAt()
                                .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                                .SetProperty(
                                    x => x.EligibleAt,
                                    x => x.WorkflowId != null ? x.EligibleAt ?? joinNow : x.EligibleAt
                                )
                                .EndLease(RowLeaseState.Revoked)
                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                        ct
                    )
                    .ConfigureAwait(false);

                var futureJoin = await join.AsNoTracking()
                    .Where(x => x.WorkflowId != null && x.EligibleAt == null && x.ScheduledAt != null)
                    .Select(x => new { x.Id, x.ScheduledAt })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);
                if (futureJoin is { ScheduledAt: { } futureJoinDue })
                {
                    var eligibleAt = futureJoinDue;
                    if (eligibleAt < joinNow)
                    {
                        eligibleAt = joinNow;
                    }

                    await jobs.Where(x => x.Id == futureJoin.Id && x.Status == JobStatus.Idle && x.EligibleAt == null)
                        .WhereClaimableUnderParentTerminalGate(jobs)
                        .WhereJoinGroupComplete(jobs)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EligibleAt, eligibleAt), ct)
                        .ConfigureAwait(false);
                }

                return await join.AsNoTracking()
                    .Select(x => x.ScheduledAt)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public async Task<int> SkipStrandedTimedChildrenAsync(CancellationToken cancellationToken = default)
    {
        // Probe for a MISMATCHED stranded candidate BEFORE opening a transaction. This is the poll-time safety net
        // (now gated to the fallback cadence), and it almost always finds nothing — so the common empty case must
        // not open (and hold) a transaction. Probing the MISMATCHED set (not merely "parent is terminal") is what
        // makes the sweep bounded and starvation-free: this path only ever skips, never releases, so a page full of
        // matching (release-side) children — which it never mutates — must not keep re-triggering the reconcile.
        var hasMismatchedCandidate = await ExecuteReadWithDeadlockRetryAsync(
                (probeContext, ct) =>
                {
                    var jobs = probeContext.Set<TimeJobEntity>();
                    return _TimedChildReconcileCandidates(jobs)
                        .AsNoTracking()
                        .Where(x =>
                            x.WorkflowId == null
                            || !jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
                        )
                        .WhereParentTerminalRunConditionMismatched(jobs)
                        .AnyAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!hasMismatchedCandidate)
        {
            return 0;
        }

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, _) =>
                {
                    var skipped = await _SkipStrandedTimedChildrenBoundedAsync(attempt.DbContext, cancellationToken)
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(cancellationToken).ConfigureAwait(false);

                    return skipped;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<int> CascadeSkipDescendantsAsync(
        Guid[] skippedParentIds,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(skippedParentIds);
        Argument.IsNotNullOrWhiteSpace(reason);

        if (skippedParentIds.Length == 0)
        {
            return 0;
        }

        var hasIdleChildren = await ExecuteReadWithDeadlockRetryAsync(
                async (probeContext, ct) =>
                {
                    foreach (var parentChunk in skippedParentIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
                    {
                        if (
                            await probeContext
                                .Set<TimeJobEntity>()
                                .AsNoTracking()
                                .Where(x =>
                                    x.ParentId != null
                                    && ((IEnumerable<Guid>)parentChunk).Contains(x.ParentId.Value)
                                    && x.Status == JobStatus.Idle
                                    && (
                                        x.ScheduledAt == null
                                        || (x.RunCondition != null && x.RunCondition != RunCondition.InProgress)
                                    )
                                )
                                .AnyAsync(ct)
                                .ConfigureAwait(false)
                        )
                        {
                            return true;
                        }
                    }

                    return false;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!hasIdleChildren)
        {
            return 0;
        }

        return await _ExecuteSkipCascadeWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var skippedCollector = new List<Guid>();

                    var skipped = await _CascadeSkipSubtreeAsync(
                            dbContext,
                            skippedParentIds,
                            reason,
                            excludeUngatedTimed: true,
                            ct,
                            skippedCollector
                        )
                        .ConfigureAwait(false);

                    if (skippedCollector.Count > 0)
                    {
                        await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, ct).ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return skipped;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static IQueryable<TimeJobEntity> _InterruptedSkipCascadeCandidates(DbSet<TimeJobEntity> jobs)
    {
        // Exclude ungated timed rows (RunCondition null or InProgress), which run independently of a Skipped parent
        // in manual chains, and exclude rows carrying a live lease so an active worker finishing a multi-reason
        // in-tree skip is never raced by the recovery sweep.
        return jobs.Where(
                JobsLeaseExpressions.Expand<TimeJobEntity>(x =>
                    x.Status == JobStatus.Idle
                    && x.ParentId != null
                    && (x.ScheduledAt == null || (x.RunCondition != null && x.RunCondition != RunCondition.InProgress))
                    && !JobsLeaseExpressions.IsLive(x.Lease)
                )
            )
            .Where(x => jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped));
    }

    public async Task<int> FinishInterruptedSkipCascadesAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        var hasOrphanedCascade = await ExecuteReadWithDeadlockRetryAsync(
                (probeContext, ct) =>
                    _InterruptedSkipCascadeCandidates(probeContext.Set<TimeJobEntity>()).AsNoTracking().AnyAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!hasOrphanedCascade)
        {
            return 0;
        }

        return await _ExecuteSkipCascadeWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, ct) =>
                {
                    var dbContext = attempt.DbContext;
                    var jobs = dbContext.Set<TimeJobEntity>();
                    var totalSkipped = 0;
                    var skippedCollector = new List<Guid>();
                    var affectedWorkflows = new HashSet<Guid>();

                    while (totalSkipped < maxBatchSize)
                    {
                        var remaining = maxBatchSize - totalSkipped;
                        var candidates = await _InterruptedSkipCascadeCandidates(jobs)
                            .AsNoTracking()
                            .OrderBy(x => x.Id)
                            .Take(remaining)
                            .Select(x => new { x.Id, x.WorkflowId })
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                        if (candidates.Length == 0)
                        {
                            break;
                        }

                        var candidateIds = candidates.Select(static c => c.Id).ToArray();
                        var actualSkipped = await _SkipIdleRowsAsync(
                                dbContext,
                                candidateIds,
                                ChainRunConditionRules.InterruptedCascadeSkippedReason,
                                RowLeaseState.Revoked,
                                excludeLiveLeases: true,
                                SkipIdleGuardKind.SkippedParentGatedOrUntimedDescendant,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (actualSkipped.Length == 0)
                        {
                            break;
                        }

                        totalSkipped += actualSkipped.Length;
                        skippedCollector.AddRange(actualSkipped);

                        var actualSet = actualSkipped.ToHashSet();
                        foreach (var candidate in candidates)
                        {
                            if (candidate.WorkflowId is { } workflowId && actualSet.Contains(candidate.Id))
                            {
                                affectedWorkflows.Add(workflowId);
                            }
                        }
                    }

                    if (skippedCollector.Count > 0)
                    {
                        // Preserve lock order: Level 2 (TimeJobs) -> Level 3 (completion) -> Level 4 (JobSignalKeys).
                        foreach (
                            var workflowChunk in affectedWorkflows.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement)
                        )
                        {
                            await jobs.Where(x =>
                                    x.WorkflowId != null
                                    && ((IEnumerable<Guid>)workflowChunk).Contains(x.WorkflowId.Value)
                                    && x.Function == JobContract.WorkflowCompletionFunction
                                    && x.Status == JobStatus.Idle
                                )
                                .WhereWorkflowCompletionReady(jobs)
                                .ExecuteUpdateAsync(
                                    setters =>
                                        setters
                                            .SetChangedAt()
                                            .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                                            .EndLease(RowLeaseState.Revoked)
                                            .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                                    ct
                                )
                                .ConfigureAwait(false);
                        }

                        await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, ct).ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(ct).ConfigureAwait(false);
                    return totalSkipped;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    protected const int MaxDeadlockRetryAttempts = 5;

    private Task<int> _ExecuteSkipCascadeWithDeadlockRetryAsync(
        Func<JobsStoreTransactionAttempt<TDbContext>, Action, CancellationToken, Task<int>> body,
        CancellationToken cancellationToken
    ) => ExecuteTransactionWithDeadlockRetryAsync(body, cancellationToken);

    protected async Task<TResult> ExecuteTransactionWithDeadlockRetryAsync<TResult>(
        Func<JobsStoreTransactionAttempt<TDbContext>, Action, CancellationToken, Task<TResult>> body,
        CancellationToken cancellationToken
    )
    {
        for (var retry = 0; ; retry++)
        {
            ISqlDialect? dialect = null;
            var commitStarted = false;
            try
            {
                return await JobsStoreTransaction
                    .ExecuteAsync<TDbContext, TResult>(
                        DbContextFactory,
                        (attempt, ct) =>
                        {
                            dialect = JobsSqlDialects.ResolveForRetry(attempt.DbContext);
                            return body(attempt, () => commitStarted = true, ct);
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
                    && IsRetryableDeadlock(dialect, ex)
                )
            {
                // Backoff waits real time (TimeProvider.System, never the fakeable app TimeProvider) so a frozen test
                // clock cannot hang deadlock recovery.
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider.System, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    // Under SQL Server default Read Committed (without RCSI), concurrent readers can be chosen as transient deadlock
    // victims (1205), and PostgreSQL can raise 40P01/40001 on conflicting lock or serialization paths. Pure reads have
    // no side effects, so retry them on fresh contexts unless a caller transaction is already active.
    protected Task<TResult> ExecuteReadWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> read,
        CancellationToken cancellationToken
    ) =>
        _ExecuteAutonomousWithDeadlockRetryAsync(
            // The whole read is one attempt of the context's strategy, so a retry the application configured repeats it
            // from the start, and never after a query that ran past its timeout.
            (dbContext, token) => dbContext.RunStatementAsync(ct => read(dbContext, ct), token),
            maxDuration: null,
            includeSerializationConflict: true,
            cancellationToken
        );

    // One autocommit statement leaves nothing behind when it loses a deadlock, so a fresh context can send it again. A
    // write of several statements starts over from its first, so each of them must be safe to repeat after it committed.
    // Inside a caller's transaction the deadlock ended that whole transaction, so the error reaches the caller.
    protected Task<TResult> ExecuteWriteWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> write,
        CancellationToken cancellationToken
    ) =>
        _ExecuteAutonomousWithDeadlockRetryAsync(
            (dbContext, token) => dbContext.RunStatementAsync(ct => write(dbContext, ct), token),
            maxDuration: null,
            includeSerializationConflict: false,
            cancellationToken
        );

    private Task<TResult> _ExecuteLeaseRenewalWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> renewal,
        CancellationToken cancellationToken
    ) =>
        _ExecuteAutonomousWithDeadlockRetryAsync(
            renewal,
            maxDuration: LeaseRenewalInterval,
            includeSerializationConflict: false,
            cancellationToken
        );

    private async Task<TResult> _ExecuteAutonomousWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> operation,
        TimeSpan? maxDuration,
        bool includeSerializationConflict,
        CancellationToken cancellationToken
    )
    {
        var startedAt = maxDuration is not null ? _autonomousRetryClock.GetTimestamp() : 0L;
        ExceptionDispatchInfo? lastDeadlock = null;

        for (var retry = 0; ; retry++)
        {
            ISqlDialect? dialect = null;
            var inCallerTransaction = false;
            TimeSpan? pendingDelay = null;
            CancellationTokenSource? budgetCts = null;
            CancellationTokenSource? attemptCts = null;

            if (retry > 0 && maxDuration is { } budget)
            {
                var remaining = budget - _autonomousRetryClock.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    lastDeadlock!.Throw();
                }

                budgetCts = _autonomousRetryClock.CreateCancellationTokenSource(remaining);
                attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budgetCts.Token);
            }

            using (budgetCts)
            using (attemptCts)
            {
                var attemptToken = attemptCts?.Token ?? cancellationToken;
                try
                {
                    // The call commits on its own, so the caller's TransactionScope must not be able to undo it.
                    return await AmbientTransaction
                        .RunSuppressedAsync(async () =>
                        {
                            await using var dbContext = await DbContextFactory
                                .CreateDbContextAsync(attemptToken)
                                .ConfigureAwait(false);

                            inCallerTransaction = _HasCallerTransaction(dbContext);
                            dialect = JobsSqlDialects.ResolveForRetry(dbContext);

                            return await operation(dbContext, attemptToken).ConfigureAwait(false);
                        })
                        .ConfigureAwait(false);
                }
                catch (Exception)
                    when (attemptCts is { IsCancellationRequested: true }
                        && !cancellationToken.IsCancellationRequested
                        && lastDeadlock is not null
                    )
                {
                    // The renewal interval budget expired while waiting on a retry attempt (drivers may report
                    // statement cancellation as either OperationCanceledException or a provider DbException).
                    lastDeadlock.Throw();
                    throw;
                }
                catch (Exception ex) when (SqlCancellation.IsCancellation(ex, cancellationToken))
                {
                    throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
                }
                catch (Exception ex)
                    when (!inCallerTransaction
                        && retry + 1 < MaxDeadlockRetryAttempts
                        && !cancellationToken.IsCancellationRequested
                        && dialect is not null
                        && IsRetryableDeadlock(dialect, ex, includeSerializationConflict)
                    )
                {
                    var delay = TimeSpan.FromMilliseconds(10 * (retry + 1));

                    if (maxDuration is { } retryBudget)
                    {
                        var remaining = retryBudget - _autonomousRetryClock.GetElapsedTime(startedAt);
                        if (remaining <= TimeSpan.Zero)
                        {
                            throw;
                        }

                        var maxDelay = remaining / 2;
                        if (delay > maxDelay)
                        {
                            delay = maxDelay;
                        }

                        lastDeadlock = ExceptionDispatchInfo.Capture(ex);
                    }

                    pendingDelay = delay;
                }
            }

            if (pendingDelay is { } wait && wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _autonomousRetryClock, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool _HasCallerTransaction(DbContext dbContext) =>
        dbContext.Database.CurrentTransaction is not null
        || (
            dbContext.Database.GetService<IDbContextTransactionManager>() is ITransactionEnlistmentManager enlistment
            && enlistment.EnlistedTransaction is not null
        );

    // Whether the store may run the attempt again. The application's own strategy already retried a deadlock that arrives
    // inside its RetryLimitExceededException, and another round here would multiply the attempts it was configured for.
    protected static bool IsRetryableDeadlock(
        ISqlDialect dialect,
        Exception exception,
        bool includeSerializationConflict = false
    )
    {
        if (exception is RetryLimitExceededException)
        {
            return false;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is JobsKeyLockDeadlockException)
            {
                return true;
            }

            if (current is DbException dbEx)
            {
                var kind = dialect.Classify(dbEx);
                if (
                    kind == SqlErrorKind.Deadlock
                    || (includeSerializationConflict && kind == SqlErrorKind.SerializationConflict)
                )
                {
                    return true;
                }
            }
        }

        return false;
    }

    // The poll-time safety net's BOUNDED skip pass. Selects only the rows it mutates — IDLE gated timed
    // children whose parent reached a NON-matching terminal state — ordered and capped at the same batch size as the
    // sibling poll queries. Because every selected row leaves the candidate set once skipped, a large stranded backlog
    // drains monotonically across sweeps, and matching future children (which this path never touches) can never fill
    // the page and starve it. Only the SELECTION is bounded: the subtree cascade below is deliberately UNCAPPED — it
    // skips ANY idle descendant, while the candidate predicate requires ScheduledAt != null, so a half-finished
    // cascade would strand non-timed descendants under a Skipped ancestor with no path that ever re-selects them.
    // The per-parent reconcile (ApplyParentTerminalRunConditionsAsync) stays exhaustive and unbounded; this
    // bound is the all-parents sweep's alone.
    private async Task<int> _SkipStrandedTimedChildrenBoundedAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TimeJobEntity>();

        // Workflow children whose parent is already Skipped drain through the bounded
        // FinishInterruptedSkipCascadesAsync pass instead of expanding an unbounded subtree cascade here.
        var mismatched = await _TimedChildReconcileCandidates(jobs)
            .AsNoTracking()
            .Where(x =>
                x.WorkflowId == null
                || !jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
            )
            .WhereParentTerminalRunConditionMismatched(jobs)
            .OrderBy(x => x.ScheduledAt)
            .ThenBy(x => x.Id)
            .Take(JobsClaimStrategyDefaults.MaxClaimBatchSize)
            .Select(x => new { x.Id, x.RunCondition })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        if (mismatched.Length == 0)
        {
            return 0;
        }

        if (OnBeforeReconcileMismatchSkipAsync is { } beforeSkip)
        {
            await beforeSkip().ConfigureAwait(false);
        }

        var skippedCollector = new List<Guid>(mismatched.Length);
        var skipped = 0;

        var decisionIds = mismatched
            .Where(static x => x.RunCondition == RunCondition.OnDecision)
            .Select(static x => x.Id)
            .ToArray();
        if (decisionIds.Length > 0)
        {
            var actualDecisionSkipped = await _SkipIdleRowsAsync(
                    dbContext,
                    decisionIds,
                    ChainRunConditionRules.DecisionPathNotSelectedReason,
                    RowLeaseState.Revoked,
                    excludeLiveLeases: false,
                    SkipIdleGuardKind.ParentTerminalRunConditionMismatched,
                    cancellationToken
                )
                .ConfigureAwait(false);
            skipped += actualDecisionSkipped.Length;
            if (actualDecisionSkipped.Length > 0)
            {
                skippedCollector.AddRange(actualDecisionSkipped);
                skipped += await _CascadeSkipSubtreeAsync(
                        dbContext,
                        actualDecisionSkipped,
                        ChainRunConditionRules.DecisionDescendantSkippedReason,
                        excludeUngatedTimed: false,
                        cancellationToken,
                        skippedCollector
                    )
                    .ConfigureAwait(false);
            }
        }

        var otherIds = mismatched
            .Where(static x => x.RunCondition != RunCondition.OnDecision)
            .Select(static x => x.Id)
            .ToArray();
        if (otherIds.Length > 0)
        {
            var actualOtherSkipped = await _SkipIdleRowsAsync(
                    dbContext,
                    otherIds,
                    ChainRunConditionRules.RunConditionMismatchReason,
                    RowLeaseState.Revoked,
                    excludeLiveLeases: false,
                    SkipIdleGuardKind.ParentTerminalRunConditionMismatched,
                    cancellationToken
                )
                .ConfigureAwait(false);
            skipped += actualOtherSkipped.Length;
            if (actualOtherSkipped.Length > 0)
            {
                skippedCollector.AddRange(actualOtherSkipped);
                skipped += await _CascadeSkipSubtreeAsync(
                        dbContext,
                        actualOtherSkipped,
                        _AncestorSkippedReason,
                        excludeUngatedTimed: false,
                        cancellationToken,
                        skippedCollector
                    )
                    .ConfigureAwait(false);
            }
        }

        if (skippedCollector.Count > 0)
        {
            await OnPrunedRowsSkippedAsync(dbContext, skippedCollector, cancellationToken).ConfigureAwait(false);
        }

        return skipped;
    }

    // Base predicate for the timed-child reconcile: an IDLE, scheduled (ScheduledAt != null) or unarmed workflow
    // wait, parented child whose run condition is parent-terminal-gated. Shared by the reconcile and its
    // pre-transaction probe so the two agree on candidate membership.
    private static IQueryable<TimeJobEntity> _TimedChildReconcileCandidates(IQueryable<TimeJobEntity> jobs)
    {
        return jobs.Where(x =>
            x.Status == JobStatus.Idle
            && (x.ScheduledAt != null || x.Function == JobContract.WorkflowWaitFunction)
            && x.ParentId != null
            && (
                x.RunCondition == RunCondition.OnSuccess
                || x.RunCondition == RunCondition.OnFailure
                || x.RunCondition == RunCondition.OnCancelled
                || x.RunCondition == RunCondition.OnFailureOrCancelled
                || x.RunCondition == RunCondition.OnAnyCompletedStatus
                || x.RunCondition == RunCondition.OnDecision
            )
        );
    }

    // The set-based release/skip reconcile. For every IDLE timed child (ScheduledAt != null) with a
    // parent-terminal-gated run condition whose parent has reached a terminal state: a MATCHING run condition releases
    // (a past-due child is re-stamped to the database clock now so the staleness-filtered main peek claims it
    // promptly); a NON-matching one is skipped with its whole subtree. parentId constrains to one parent (per-parent,
    // from the executor/cancellation); null reconciles all terminal parents. This is the RELEASE-and-skip path and is
    // intentionally UNBOUNDED — a terminalizing parent's children must all be reconciled, or the parent's subtree is
    // left half-settled. The all-parents SKIP-ONLY safety net is bounded separately (SkipStrandedTimedChildrenBounded).
    // Returns the earliest scheduled time among matching children (for RestartIfNeeded) and the number of
    // rows skipped. DB-clock discipline: DateTime.UtcNow is inside the ExecuteUpdate expression tree (translated to the
    // server clock), never a pre-evaluated local.
    private async Task<(DateTimeOffset? Earliest, int Skipped)> _ReconcileParentTerminalTimedChildrenAsync(
        TDbContext dbContext,
        Guid? parentId,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TimeJobEntity>();

        // Every completion holds exclusive locks on the rows and index entries it has just written. A SQL Server read
        // that walks the table or an index ordered by status or due time waits on another completion's entries while
        // that one waits on these, so each read here names the index that keeps it to its own rows.
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var parentsById = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.IdIndex);
        var branchesByJoin = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.JoinIdIndex);

        // The updates read the plain set; the reads that only look for children use the pinned one.
        var candidates = _TimedChildReconcileCandidates(jobs);
        IQueryable<TimeJobEntity> childReads;

        if (parentId is { } target)
        {
            candidates = candidates.Where(x => x.ParentId == target);
            childReads = _TimedChildReconcileCandidates(
                    JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.ParentIdIndex)
                )
                .Where(x => x.ParentId == target);
        }
        else
        {
            // All-parents reconciliation leaves workflow children of already-Skipped parents to the bounded
            // FinishInterruptedSkipCascadesAsync sweep so a large interrupted cascade stays bounded.
            candidates = candidates.Where(x =>
                x.WorkflowId == null
                || !jobs.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
            );
            childReads = _TimedChildReconcileCandidates(jobs.AsNoTracking())
                .Where(x =>
                    x.WorkflowId == null
                    || !parentsById.Any(parent => parent.Id == x.ParentId && parent.Status == JobStatus.Skipped)
                );
        }

        // The children whose parent ended in a state their run condition rejects, selected directly rather than as
        // "terminal minus matching". A matching child can be claimed, or claimed and handed back, between two reads,
        // and a forward workflow retry can move both parent and child back to Idle after this unlocked read; therefore
        // both the skip UPDATE (via SkipIdleGuardKind.ParentTerminalRunConditionMismatched) and the release UPDATEs
        // (via WhereClaimableUnderParentTerminalGate) re-evaluate the parent predicate against the statement snapshot.
        var mismatched = await childReads
            .WhereParentTerminalRunConditionMismatched(parentsById)
            .Select(x => new { x.Id, x.RunCondition })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        // The children whose parent MATCHES their run condition — for a gated timed child the claim gate reduces to
        // exactly "parent matched".
        var matchingChildren = await childReads
            .WhereClaimableUnderParentTerminalGate(parentsById)
            .Select(x => new
            {
                x.Id,
                x.Function,
                x.ScheduledAt,
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        var matchingChildIds = matchingChildren.Select(static x => x.Id).ToArray();

        // SKIP the non-matching children and cascade the skip to their subtrees (mirror of the cancellation reconcile).
        var skipped = 0;
        List<Guid>? deferredSkipped = null;
        if (mismatched.Length != 0)
        {
            if (OnBeforeReconcileMismatchSkipAsync is { } beforeSkip)
            {
                await beforeSkip().ConfigureAwait(false);
            }

            var skippedCollector = new List<Guid>(mismatched.Length);

            var decisionIds = mismatched
                .Where(static x => x.RunCondition == RunCondition.OnDecision)
                .Select(static x => x.Id)
                .ToArray();
            if (decisionIds.Length > 0)
            {
                var actualDecisionSkipped = await _SkipIdleRowsAsync(
                        dbContext,
                        decisionIds,
                        ChainRunConditionRules.DecisionPathNotSelectedReason,
                        RowLeaseState.Revoked,
                        excludeLiveLeases: false,
                        SkipIdleGuardKind.ParentTerminalRunConditionMismatched,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                skipped += actualDecisionSkipped.Length;
                if (actualDecisionSkipped.Length > 0)
                {
                    skippedCollector.AddRange(actualDecisionSkipped);
                    skipped += await _CascadeSkipSubtreeAsync(
                            dbContext,
                            actualDecisionSkipped,
                            ChainRunConditionRules.DecisionDescendantSkippedReason,
                            excludeUngatedTimed: false,
                            cancellationToken,
                            skippedCollector
                        )
                        .ConfigureAwait(false);
                }
            }

            var otherIds = mismatched
                .Where(static x => x.RunCondition != RunCondition.OnDecision)
                .Select(static x => x.Id)
                .ToArray();
            if (otherIds.Length > 0)
            {
                var actualOtherSkipped = await _SkipIdleRowsAsync(
                        dbContext,
                        otherIds,
                        ChainRunConditionRules.RunConditionMismatchReason,
                        RowLeaseState.Revoked,
                        excludeLiveLeases: false,
                        SkipIdleGuardKind.ParentTerminalRunConditionMismatched,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                skipped += actualOtherSkipped.Length;
                if (actualOtherSkipped.Length > 0)
                {
                    skippedCollector.AddRange(actualOtherSkipped);
                    skipped += await _CascadeSkipSubtreeAsync(
                            dbContext,
                            actualOtherSkipped,
                            _AncestorSkippedReason,
                            excludeUngatedTimed: false,
                            cancellationToken,
                            skippedCollector
                        )
                        .ConfigureAwait(false);
                }
            }

            if (skippedCollector.Count > 0)
            {
                // Defer Level 4 signal-key closure until after all Level 2/3 TimeJobs mutations and wait arming below
                // so the transaction strictly obeys Level 2 -> Level 3 -> Level 4 lock order.
                deferredSkipped = skippedCollector;
            }
        }

        if (matchingChildIds.Length == 0)
        {
            if (deferredSkipped is not null)
            {
                await OnPrunedRowsSkippedAsync(dbContext, deferredSkipped, cancellationToken).ConfigureAwait(false);
            }

            var succeededWaitWake = parentId is { } targetForWait
                ? await _FindEarliestWakeUnderSucceededWaitChildrenAsync(dbContext, targetForWait, cancellationToken)
                    .ConfigureAwait(false)
                : null;
            return (succeededWaitWake, skipped);
        }

        // RELEASE the matching children whose scheduled time already passed: re-stamp to the database clock now so the
        // staleness-filtered main peek claims them promptly instead of the slow fallback. Future-dated matching
        // children keep their scheduled time (the gate already makes them claimable then). Armed waits keep their
        // exact due time (parentTerminalAt + timeout) without re-stamping.
        // A fan-out branch row is released only by the reconcile of its own fan-out node, whereas a completed join is
        // also reconciled on the all-parents pass so a crash between the last branch commit and ReleaseCompletedJoinAsync
        // cannot strand the join with null EligibleAt. Existing EligibleAt values are always preserved so fallback
        // reconciles never reset a workflow member's dispatch-grace clock.
        var releasable = candidates
            .Where(x => ((IEnumerable<Guid>)matchingChildIds).Contains(x.Id) && x.ScheduledAt != null)
            .WhereClaimableUnderParentTerminalGate(jobs);
        releasable = parentId is null
            ? releasable.Where(x => x.JoinId == null).WhereJoinGroupComplete(jobs)
            : releasable.WhereJoinGroupComplete(jobs);

        var releaseNow = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        var pastDue = releasable.Where(x =>
            x.ScheduledAt <= DateTime.UtcNow && x.Function != JobContract.WorkflowWaitFunction
        );
        if (parentId is null)
        {
            // This pass repeats, and a child stays a candidate until a node claims it. The scheduler's peek reaches one
            // second back and its claim compares UpdatedAt, so a re-stamp inside that second makes the claim lose, and
            // it keeps the child too young for the fallback sweep. A pass that repeats faster than a claim completes
            // would then hold the child idle forever, so a child written within the last second is left alone. SQLite
            // drops the fraction of ChangedAt, so that bound reaches one second further back.
            var peekWindowStart = releaseNow.AddSeconds(-1);
            var changedBefore = peekWindowStart.AddSeconds(-1);
            pastDue = pastDue.Where(x => x.ScheduledAt <= peekWindowStart || x.ChangedAt <= changedBefore);
        }

        await pastDue
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                        .SetProperty(
                            x => x.EligibleAt,
                            x =>
                                x.WorkflowId != null
                                && x.EligibleAt == null
                                && x.Function != JobContract.WorkflowCompletionFunction
                                    ? (DateTimeOffset?)releaseNow
                                    : x.EligibleAt
                        )
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            )
            .ConfigureAwait(false);

        // The children this pass may release, read one primary key at a time. The same reads by the plain set would let
        // SQL Server walk the due-time index into the entries of other parents' children.
        var releasableById = _TimedChildReconcileCandidates(
            JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.IdIndex)
        );
        releasableById = parentId is { } ownParent
            ? releasableById.Where(x => x.ParentId == ownParent)
            : releasableById.Where(x => x.JoinId == null);
        releasableById = releasableById
            .Where(x => x.ScheduledAt != null)
            .WhereClaimableUnderParentTerminalGate(parentsById)
            .WhereJoinGroupComplete(branchesByJoin);

        // Future-dated workflow members keep their ScheduledAt, and take EligibleAt = ScheduledAt so
        // dispatch grace counts from when they actually became claimable.
        var futureReleasable = new List<(Guid Id, DateTimeOffset ScheduledAt)>();
        foreach (var chunk in matchingChildIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var rows = await releasableById
                .Where(x =>
                    ((IEnumerable<Guid>)chunk).Contains(x.Id)
                    && x.WorkflowId != null
                    && x.EligibleAt == null
                    && x.Function != JobContract.WorkflowWaitFunction
                    && x.Function != JobContract.WorkflowCompletionFunction
                )
                .Select(x => new { x.Id, x.ScheduledAt })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            futureReleasable.AddRange(rows.Select(static x => (x.Id, x.ScheduledAt!.Value)));
        }

        foreach (var (childId, scheduledAt) in futureReleasable)
        {
            var eligibleAt = scheduledAt;
            if (eligibleAt < releaseNow)
            {
                eligibleAt = releaseNow;
            }

            await jobs.Where(x => x.Id == childId && x.Status == JobStatus.Idle && x.EligibleAt == null)
                .WhereClaimableUnderParentTerminalGate(jobs)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EligibleAt, eligibleAt), cancellationToken)
                .ConfigureAwait(false);
        }

        // Recover missing EligibleAt on timed fan-out branches during all-parent reconciliation if a worker crashed
        // after committing the fan-out parent and before its release callback ran. Preserve existing stamps and leave
        // ScheduledAt untouched so fan-out scheduling semantics stay intact.
        if (parentId is null)
        {
            var branchReads = _TimedChildReconcileCandidates(
                    JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.IdIndex)
                )
                .Where(x =>
                    x.JoinId != null
                    && x.WorkflowId != null
                    && x.EligibleAt == null
                    && x.ScheduledAt != null
                    && x.Function != JobContract.WorkflowWaitFunction
                    && x.Function != JobContract.WorkflowCompletionFunction
                )
                .WhereJoinGroupComplete(branchesByJoin);
            var strandedBranches = new List<(Guid Id, DateTimeOffset ScheduledAt)>();
            foreach (var chunk in matchingChildIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                var rows = await branchReads
                    .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                    .Select(x => new { x.Id, x.ScheduledAt })
                    .ToArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
                strandedBranches.AddRange(rows.Select(static x => (x.Id, x.ScheduledAt!.Value)));
            }

            foreach (var (childId, scheduledAt) in strandedBranches)
            {
                var eligibleAt = scheduledAt;
                if (eligibleAt < releaseNow)
                {
                    eligibleAt = releaseNow;
                }

                await jobs.Where(x => x.Id == childId && x.Status == JobStatus.Idle && x.EligibleAt == null)
                    .WhereClaimableUnderParentTerminalGate(jobs)
                    .ExecuteUpdateAsync(
                        setters => setters.SetChangedAt().SetProperty(x => x.EligibleAt, eligibleAt),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        // Arm any matching unarmed workflow wait rows AND close any deferred closing-skipped rows in ONE
        // ordinal-ordered Level 4 pass (after all Level 2 and Level 3 locks).
        var unarmedWaitIds = matchingChildren
            .Where(static x => x.ScheduledAt is null && JobContract.IsWorkflowWaitFunction(x.Function))
            .Select(static x => x.Id)
            .ToArray();
        DateTimeOffset? armedWaitEarliest = null;
        if (unarmedWaitIds.Length > 0)
        {
            armedWaitEarliest = await ArmMatchingWaitsInTransactionAsync(
                    dbContext,
                    unarmedWaitIds,
                    additionalClosingSkippedIds: deferredSkipped,
                    directCloseJobIds: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (deferredSkipped is not null)
            {
                await OnPrunedRowsSkippedAsync(dbContext, deferredSkipped, closeSignalKeys: false, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (deferredSkipped is not null)
        {
            await OnPrunedRowsSkippedAsync(dbContext, deferredSkipped, cancellationToken).ConfigureAwait(false);
        }

        // Earliest scheduled time among matching children (past-due ones now re-stamped to ~now) → RestartIfNeeded hint.
        // The minimum is taken here: ORDER BY or MIN would let SQL Server answer from the due-time index.
        DateTimeOffset? earliest = null;
        foreach (var chunk in matchingChildIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var dueTimes = await releasableById
                .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id))
                .Select(x => x.ScheduledAt)
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var due in dueTimes)
            {
                if (earliest is null || due < earliest)
                {
                    earliest = due;
                }
            }
        }

        if (armedWaitEarliest is { } armedWake && (earliest is null || armedWake < earliest))
        {
            earliest = armedWake;
        }

        if (parentId is { } parentWithWait)
        {
            var waitSuccessorWake = await _FindEarliestWakeUnderSucceededWaitChildrenAsync(
                    dbContext,
                    parentWithWait,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (waitSuccessorWake is { } candidate && (earliest is null || candidate < earliest))
            {
                earliest = candidate;
            }
        }

        return (earliest, skipped);
    }

    private static async Task<DateTimeOffset?> _FindEarliestWakeUnderSucceededWaitChildrenAsync(
        TDbContext dbContext,
        Guid parentId,
        CancellationToken cancellationToken
    )
    {
        // A finishing parent runs these inside its transaction, so they seek its own children too.
        var mapping = TimeJobRelationalMapping.Create<TDbContext>(dbContext);
        var jobsByParent = JobsSqlDialects.Seeking(dbContext, mapping.Table, mapping.ParentIdIndex);
        var succeededWaitIds = await jobsByParent
            .Where(x =>
                x.ParentId == parentId
                && x.Function == JobContract.WorkflowWaitFunction
                && x.Status == JobStatus.Succeeded
            )
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        if (succeededWaitIds.Length == 0)
        {
            return null;
        }

        DateTimeOffset? earliest = null;
        var frontier = succeededWaitIds;

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && frontier.Length > 0; hop++)
        {
            var currentFrontier = frontier;
            var children = await jobsByParent
                // No null check beside it: SQL Server can answer "is not null" with a forced seek over every child row.
                .Where(x => ((IEnumerable<Guid>)currentFrontier).Contains(x.ParentId!.Value))
                .Select(x => new
                {
                    x.Id,
                    x.Function,
                    x.Status,
                    x.ScheduledAt,
                })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            var nextFrontier = new List<Guid>();
            foreach (var child in children)
            {
                if (JobContract.IsWorkflowWaitFunction(child.Function) && child.Status == JobStatus.Succeeded)
                {
                    nextFrontier.Add(child.Id);
                }
                else if (
                    child.Status == JobStatus.Idle
                    && child.ScheduledAt is { } due
                    && (earliest is null || due < earliest)
                )
                {
                    earliest = due;
                }
            }

            frontier = [.. nextFrontier];
        }

        return earliest;
    }

    // Brings a future-dated completion row forward to the database clock inside the caller's cancel transaction, so a
    // crash between commit and the post-commit release re-stamp cannot strand a cancelled future workflow.
    protected static Task BringFutureWorkflowCompletionsForwardAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        return dbContext
            .Set<TimeJobEntity>()
            .Where(x =>
                x.WorkflowId != null
                && ((IEnumerable<Guid>)workflowIds).Contains(x.WorkflowId.Value)
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status == JobStatus.Idle
                && (x.ScheduledAt == null || x.ScheduledAt > DateTime.UtcNow)
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            );
    }

    protected static Task BringFutureWorkflowCompletionForwardAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        return dbContext
            .Set<TimeJobEntity>()
            .Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status == JobStatus.Idle
                && (x.ScheduledAt == null || x.ScheduledAt > DateTime.UtcNow)
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, _ => DateTime.UtcNow)
                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                cancellationToken
            );
    }

    public async Task<JobReclaimCounts> ReleaseDeadNodeTimeJobResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        // Cancellation is honored only until the reclaim starts; its writes then run to completion.
        cancellationToken.ThrowIfCancellationRequested();

        // #316 clock-skew: the InProgress lease-deferral arms judge the lease deadline by the database clock, not the
        // reclaiming node's TimeProvider, so a still-leased running row survives regardless of cross-node skew.

        // A NodeLeft reclaim may race host shutdown; the writes must not be torn down mid-statement,
        // so they run under CancellationToken.None. The three statements are wrapped in one transaction
        // so a crash between them can't leave a half-reclaimed node — the idempotent reconcile
        // re-reclaims a partial node on the next tick, but the transaction removes the transient state.
        //
        // These statements only READ the lease deadline, END the lease (Revoked, so the dead node's attempt is refused
        // if it was only partitioned) and stamp audit columns; they never WRITE a lease deadline. A lease that expires
        // while the transaction is open is simply missed on this tick and reclaimed on the next (this sweep is
        // idempotent by design). Do not "fix" this by removing the transaction: that reintroduces the half-reclaimed
        // node the transaction exists to prevent.
        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    // Per-policy dead-node transition (#315, #316). Idle/Queued never started → reclaimed immediately
                    // on node death (fast recovery preserved). InProgress arms defer to the lease deadline:
                    // a busy node's still-leased running jobs survive a membership blip — once the (dead) node stops
                    // renewing, the lease lapses and the stalled-lease reclaim recovers them within ≈ one lease TTL.
                    // Retry rows are released to Idle (InProgress is invisible to the claim predicate, so they must be
                    // handed back, not left for the lease-expiry arm). Split by attempt state: Idle/Queued rows never
                    // invoked user code so their budget is untouched, while an InProgress row is a STARTED attempt lost
                    // to node death — it consumes one retry-budget unit, per the NodeDeathPolicy.Retry contract (see
                    // ReclaimStalledTimeJobsAsync for the crash-loop rationale).
                    // The rows the terminal arms end, whose untimed children no executor will run or skip.
                    List<Guid> ended = [];
                    List<Guid> cancelledIds = [];
                    List<Guid> deferredSkippedIds = [];

                    var deadNodeNow = await GetStoreUtcNowAsync(dbContext, CancellationToken.None)
                        .ConfigureAwait(false);

                    // A cancelled workflow or fan-out member must not run again or fail its catch, so its rows end
                    // Cancelled whatever their node-death policy. Every competing policy arm below excludes cancelled
                    // members, and a trailing cancel arm catches any cancel committed mid-sweep.
                    var cancelled = await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<TimeJobEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x => x.Status == JobStatus.InProgress)
                                .WhereLeaseExpiredUsingDatabaseClock()
                                .WhereCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Cancelled)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.ExecutedAt, deadNodeNow)
                                    .SetProperty(x => x.UpdatedAt, deadNodeNow),
                            StoreAttemptEnd(JobAttemptOutcome.Cancelled, _NodeNotAliveReason),
                            movedIds: cancelledIds
                        )
                        .ConfigureAwait(false);
                    ended.AddRange(cancelledIds);

                    // A row that never started has no attempt to close.
                    cancelled += await _CancelDeadNodeNotStartedRowsAsync(
                            dbContext,
                            instanceIdentifier,
                            deadNodeNow,
                            cancelledIds,
                            ended
                        )
                        .ConfigureAwait(false);

                    var (undoReleasedDead, undoFailedDead) = await _ReclaimExpiredUndoAttemptsAsync(
                            dbContext,
                            instanceIdentifier,
                            RowLeaseState.Revoked,
                            _NodeNotAliveReason,
                            deadNodeNow,
                            ended,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    var releasedNotStarted = await dbContext
                        .Set<TimeJobEntity>()
                        .WhereOwnedBy(instanceIdentifier)
                        .Where(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                        .WhereNotCancelledWorkflowOrGroupMember()
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.Status, JobStatus.Idle)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .StampUntimedChainDescendant()
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    var releasedInterrupted = await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<TimeJobEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x =>
                                    x.Status == JobStatus.InProgress
                                    && x.OnNodeDeath == NodeDeathPolicy.Retry
                                    && x.CompensationForStepId == null
                                )
                                .WhereLeaseExpiredUsingDatabaseClock()
                                .WhereNotCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.Status, JobStatus.Idle)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .StampUntimedChainDescendant()
                                    .SetProperty(
                                        x => x.EligibleAt,
                                        x =>
                                            x.WorkflowId != null
                                            && x.Function != JobContract.WorkflowCompletionFunction
                                            && x.Function != JobContract.WorkflowWaitFunction
                                                ? (DateTimeOffset?)deadNodeNow
                                                : x.EligibleAt
                                    )
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(JobAttemptOutcome.Lost, _NodeNotAliveReason),
                            chargeAttemptInFlight: true
                        )
                        .ConfigureAwait(false);

                    var released = undoReleasedDead + releasedNotStarted + releasedInterrupted;

                    // MarkFailed: non-idempotent job that must not retry on node death — terminal Failed, once the
                    // lease lapsed.
                    var failed =
                        undoFailedDead
                        + await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                                dbContext,
                                dbContext
                                    .Set<TimeJobEntity>()
                                    .WhereOwnedBy(instanceIdentifier)
                                    .Where(x =>
                                        x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.MarkFailed
                                    )
                                    .WhereLeaseExpiredUsingDatabaseClock()
                                    .WhereNotCancelledWorkflowOrGroupMember(),
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .SetProperty(x => x.Status, JobStatus.Failed)
                                        .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                        .EndLease(RowLeaseState.Revoked)
                                        .SetProperty(x => x.ExceptionMessage, _NodeNotAliveReason)
                                        .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.NodeNotAlive)
                                        .SetProperty(x => x.ExecutedAt, deadNodeNow)
                                        .SetProperty(x => x.UpdatedAt, deadNodeNow),
                                StoreAttemptEnd(
                                    JobAttemptOutcome.Failed,
                                    _NodeNotAliveReason,
                                    JobFailureFingerprints.NodeNotAlive
                                ),
                                movedIds: ended
                            )
                            .ConfigureAwait(false);

                    // Skip: idempotency-critical job that must never run twice — terminal Skipped, once the lease
                    // lapsed.
                    var skipped = await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<TimeJobEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Skip)
                                .WhereLeaseExpiredUsingDatabaseClock()
                                .WhereNotCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Skipped)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.SkippedReason, _NodeNotAliveReason)
                                    .SetProperty(x => x.ExecutedAt, deadNodeNow)
                                    .SetProperty(x => x.UpdatedAt, deadNodeNow),
                            StoreAttemptEnd(JobAttemptOutcome.Skipped, _NodeNotAliveReason),
                            movedIds: ended
                        )
                        .ConfigureAwait(false);

                    // Trailing cancel sweep for rows whose CancelRequested committed between the leading cancel arm and
                    // the policy arms above.
                    var trailingCancelledStart = cancelledIds.Count;
                    cancelled += await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<TimeJobEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x => x.Status == JobStatus.InProgress)
                                .WhereLeaseExpiredUsingDatabaseClock()
                                .WhereCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Cancelled)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.ExecutedAt, deadNodeNow)
                                    .SetProperty(x => x.UpdatedAt, deadNodeNow),
                            StoreAttemptEnd(JobAttemptOutcome.Cancelled, _NodeNotAliveReason),
                            movedIds: cancelledIds
                        )
                        .ConfigureAwait(false);
                    for (var i = trailingCancelledStart; i < cancelledIds.Count; i++)
                    {
                        ended.Add(cancelledIds[i]);
                    }

                    cancelled += await _CancelDeadNodeNotStartedRowsAsync(
                            dbContext,
                            instanceIdentifier,
                            deadNodeNow,
                            cancelledIds,
                            ended
                        )
                        .ConfigureAwait(false);

                    await _SettleUntimedChildrenOfEndedRowsAsync(dbContext, ended, deferredSkippedIds)
                        .ConfigureAwait(false);

                    await _BringEndedWorkflowCompletionsForwardAsync(dbContext, ended, CancellationToken.None)
                        .ConfigureAwait(false);

                    // Single ordinal-ordered Level 4 pass after all Level 2 TimeJobs mutations.
                    if (deferredSkippedIds.Count > 0 || cancelledIds.Count > 0)
                    {
                        await ArmMatchingWaitsInTransactionAsync(
                                dbContext,
                                [],
                                additionalClosingSkippedIds: deferredSkippedIds,
                                directCloseJobIds: cancelledIds,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                    }

                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return new JobReclaimCounts
                    {
                        Released = released,
                        MarkedFailed = failed,
                        Skipped = skipped,
                        Cancelled = cancelled,
                    };
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    #endregion

    public Task<TimeJobEntity[]> AcquireImmediateTimeJobsAsync(
        Guid[]? ids,
        CancellationToken cancellationToken = default
    ) => AcquireImmediateTimeJobsAsync(ids, JobStatus.InProgress, cancellationToken);

    protected async Task<TimeJobEntity[]> AcquireImmediateTimeJobsAsync(
        Guid[]? ids,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (ids == null || ids.Length == 0)
        {
            return [];
        }

        if (!OwnerIdentity.TryGetStampOwner(out var owner))
        {
            return [];
        }

        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        // The connection goes back to the pool before the load below, which opens its own context.
        var (granted, claimedByRoot) = await JobsHeldConnection
            .RunAsync(
                dbContext,
                ct => _GrantImmediateTimeJobsAsync(dbContext, ids, status, owner, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return [];
        }

        var acquiredRootIds = granted.Select(x => x.Id).ToArray();
        var claimedDescendants = claimedByRoot.Values.Any(static claimed => claimed.Count > 1);

        // Return the acquired jobs for immediate execution, with the non-timed in-tree subtree to MaxChainDepth
        // (flat root load + in-memory rebuild replaces a fixed-depth nested projection). The grant is durable, so a load
        // that fails strands these rows under this node's lease; it only reads, so a transient fault runs it again.
        var acquired = await JobsClaimRetry
            .RunAsync(
                JobsClaimRetry.LoadImmediateTimeJobs,
                DbContextFactory,
                async (attempt, ct) =>
                {
                    await using var loadContext = await DbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                    var roots = loadContext
                        .Set<TimeJobEntity>()
                        .AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)acquiredRootIds).Contains(x.Id));

                    // Only claimed nodes may run, so roots the walk leased nothing under need no descendant read.
                    return await JobsHeldConnection
                        .RunAsync(
                            loadContext,
                            attempt,
                            token =>
                                claimedDescendants
                                    ? _LoadWithDescendantsAsync(roots, loadContext, token)
                                    : roots.Select(MappingExtensions.ForFlatTimeJob()).ToArrayAsync(token),
                            ct
                        )
                        .ConfigureAwait(false);
                },
                TimeProvider,
                Logger,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        var grantsById = granted.ToDictionary(x => x.Id);

        // The hydrated tree may include nodes the lease walk stopped at; execute strictly the claimed set.
        foreach (var root in acquired)
        {
            if (claimedByRoot.TryGetValue(root.Id, out var claimed))
            {
                TimeJobSubtreeOperations.PruneToClaimedSet(root, [.. claimed.Keys]);
                JobsLeaseGrant.StampClaimedTree(root, claimed, grantsById[root.Id].ExpiresAt, owner);
            }
        }

        return acquired;
    }

    private async Task<(
        List<JobsGrantedRow> Granted,
        Dictionary<Guid, Dictionary<Guid, long>> ClaimedByRoot
    )> _GrantImmediateTimeJobsAsync(
        TDbContext dbContext,
        Guid[] ids,
        JobStatus status,
        string owner,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TimeJobEntity>();
        DateTimeOffset? hostNow = JobsStoreClock.IsTranslated(dbContext) ? null : TimeProvider.GetUtcNow();

        // The EF predicates pick the candidates; the grant re-checks each one on the row it updates through the
        // version token the candidate was read at, so a row edited, rescheduled, or claimed since is left alone.
        var candidates = await dbContext
            .RunCancellableStatementAsync(
                ct =>
                    jobs.AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id))
                        // The caller judged these rows due on its own clock; the store's clock decides, so a node that runs ahead
                        // cannot start a scheduled job early through enqueue. Wait timeouts require an armed due time and zero
                        // early slack so unarmed waits are never claimed and signals arriving right before due still win.
                        .Where(x =>
                            x.Function == JobContract.WorkflowWaitFunction
                                ? x.ScheduledAt != null && x.ScheduledAt <= DateTime.UtcNow
                                : x.ScheduledAt == null
                                    || x.ScheduledAt <= (DateTimeOffset)DateTime.UtcNow.AddSeconds(JobsDueSlack.Seconds)
                        )
                        .WhereRunnable(RunFilter)
                        .WhereNotClusterLimited(ClusterConcurrency)
                        .WhereNotIncompatibleBackedOff(hostNow)
                        .WhereWorkflowDeadlineNotExpired(dbContext, hostNow)
                        .WhereCanAcquireUsingDatabaseClock(owner)
                        // Gate the immediate-acquire path too — a timed descendant is claimable only once its parent
                        // reached its matching terminal state. Roots (ParentId == null) pass trivially.
                        .WhereClaimableUnderParentTerminalGate(jobs)
                        .WhereJoinGroupComplete(jobs)
                        .WhereWorkflowCompletionReady(jobs)
                        .Select(x => new { x.Id, x.UpdatedAt })
                        .ToArrayAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (candidates.Length == 0)
        {
            return ([], []);
        }

        // LEASE-DEADLINE WRITE — commits ON ITS OWN, so the database clock that stamps the expiry is the statement's,
        // not a surrounding transaction's start. Each candidate binds its id and version token, so the grant runs in
        // chunks that stay under SQL Server's 2100 parameters per request, and each chunk commits on its own.
        var granted = await GrantImmediateClaimAsync(
                candidates,
                chunk =>
                {
                    var set = JobsRowSet.For<TimeJobEntity>(dbContext);
                    var idColumn = set.Column(nameof(TimeJobEntity.Id));
                    var updatedColumn = set.Column(nameof(TimeJobEntity.UpdatedAt));
                    var backoffColumn = set.Column(nameof(TimeJobEntity.IncompatibleBackoffUntil));
                    // On SQLite (where statement clocks are not translated) bind TimeProvider so the EF LINQ gate,
                    // the backoff write, and this inline grant predicate all agree on the same clock.
                    var backoffNow = hostNow is { } sqliteNow
                        ? set.Parameter(nameof(TimeJobEntity.IncompatibleBackoffUntil), sqliteNow)
                        : set.DatabaseNowSql(nameof(TimeJobEntity.IncompatibleBackoffUntil));
                    var tokenPairs = string.Join(
                        " OR ",
                        chunk.Select(c =>
                            $"({idColumn} = {set.Parameter(nameof(TimeJobEntity.Id), c.Id)} AND {updatedColumn} = {set.Parameter(nameof(TimeJobEntity.UpdatedAt), c.UpdatedAt)})"
                        )
                    );
                    var tokens =
                        $"({tokenPairs})"
                        + $" AND {JobsLeaseGrant.StatusIn(set, JobStatus.Idle, JobStatus.Queued)}"
                        + $" AND {JobsLeaseGrant.InlineTimeJobDue(set)}"
                        + $" AND ({backoffColumn} IS NULL OR {backoffColumn} <= {backoffNow})";
                    if (
                        WorkflowDeadlineGateSql.BuildForRowSet(set, dbContext, TimeProvider.GetUtcNow()) is
                        { } deadlineGate
                    )
                    {
                        tokens += $" AND {deadlineGate}";
                    }
                    set.Value(nameof(TimeJobEntity.Status), status).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
                    if (status == JobStatus.InProgress)
                    {
                        set.DatabaseNow(nameof(TimeJobEntity.AttemptStartedAt));
                    }

                    return JobsLeaseGrant.GrantAsync<TimeJobEntity>(
                        JobsLeaseRows.TimeJobs(dbContext),
                        dbContext,
                        set,
                        chunk.Select(c => c.Id).ToArray(),
                        tokens,
                        deadline: null,
                        LeaseDuration,
                        owner,
                        // Mirrors the acquire predicate's owner arm: a node re-picking a row it claimed but has not
                        // started takes a new generation, which fences off the earlier dispatch.
                        reclaimOwn: true,
                        supersededBefore: null,
                        CancellationToken.None
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (granted.Count == 0)
        {
            return ([], []);
        }

        // Lease every acquired root's non-timed subtree BEFORE returning it for execution. The executor runs a chain by
        // in-process recursion and fences every node on its own generation, so a hydrated-but-unleased descendant
        // fails that fence and is stranded Idle forever — this is the immediate-dispatch counterpart of the scheduled
        // tree claim, and it must not be dropped.
        // The grant is durable, so from here on the caller's cancellation is ignored: it would strand every granted row
        // under this node's lease, while a caller that gets the rows can hand them back.
        var claimedByRoot = await JobsSubtreeLeaseWalk
            .LeaseNonTimedDescendantsAsync(
                dbContext,
                granted,
                owner,
                LeaseDuration,
                MaxChainDepth,
                sqliteStoreNow: TimeProvider.GetUtcNow(),
                cancellationToken: CancellationToken.None
            )
            .ConfigureAwait(false);

        return (granted, claimedByRoot);
    }

    /// <summary>
    /// Runs the grant statements of one immediate claim and returns every row they claimed.
    /// </summary>
    /// <remarks>
    /// Each statement commits on its own, so a claim that ends partway must still return what it was granted: a row
    /// left out stays leased to this node, undispatched, until its lease ends. A cancel is therefore honored only between
    /// statements, because cancelling one in flight can lose the reply to a grant that already committed.
    /// </remarks>
    private protected async Task<List<JobsGrantedRow>> GrantImmediateClaimAsync<TCandidate>(
        TCandidate[] candidates,
        Func<TCandidate[], Task<List<JobsGrantedRow>>> grantStatement,
        CancellationToken cancellationToken
    )
    {
        var granted = new List<JobsGrantedRow>(candidates.Length);

        foreach (var chunk in candidates.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            if (granted.Count == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                granted.AddRange(await grantStatement(chunk).ConfigureAwait(false));
            }
            catch (Exception exception) when (granted.Count > 0)
            {
                Logger.LogImmediateClaimStopped(exception, granted.Count, candidates.Length);

                break;
            }
        }

        return granted;
    }

    public Task<bool> UpdateTimeJobProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        // A handler may report progress inside its own TransactionScope, whose rollback must not undo the report.
        return AmbientTransaction.RunSuppressedAsync(
            (self: this, row, progress, cancellationToken),
            static async state =>
            {
                await using var dbContext = await state
                    .self.DbContextFactory.CreateDbContextAsync(state.cancellationToken)
                    .ConfigureAwait(false);

                // Fenced on the claim's generation, so a run that lost the lease cannot overwrite the next attempt's progress.
                return await JobsClaimedWrite
                    .WriteRunningAsync(
                        JobsLeaseRows.TimeJobs(dbContext),
                        dbContext,
                        state.row,
                        _ProgressWrite(JobsRowSet.For<TimeJobEntity>(dbContext), state.progress),
                        state.cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        );
    }

    public Task<JobLeaseRenewalResult> RenewTimeJobLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        bool slideDescendants = true,
        CancellationToken cancellationToken = default
    )
    {
        // Renewing for a node that left membership, passed its self-fence deadline, or restarted would keep a fenced
        // node's rows alive against the peers entitled to reclaim them. That is a lost lease, not a tick to skip.
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        return _ExecuteLeaseRenewalWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                // Re-check ownership on every attempt so a node that lost membership during retry backoff reports Lost.
                if (!_IsLiveOwner(claimOwner))
                {
                    return JobLeaseRenewalResult.Lost;
                }

                // Renewal slides a RUNNING lease only: a claimed row that has not started would read as "lease held"
                // and suppress cancel-on-loss, so the renewal's own fence requires InProgress. Each attempt re-evaluates
                // the generation fence, database clock, cancellation grace, compensation attempt timeout, and workflow
                // deadline in SQL.
                var renewed = await JobsClaimedWrite
                    .RenewRunningAsync<TimeJobEntity>(
                        JobsSqlDialects.Resolve(dbContext),
                        dbContext,
                        row,
                        LeaseDuration,
                        readCancellation: true,
                        ct,
                        workflowCancellationGrace: WorkflowCancellationGrace,
                        sqliteStoreNow: TimeProvider.GetUtcNow()
                    )
                    .ConfigureAwait(false);

                if (renewed.Renewed && slideDescendants)
                {
                    // The continuations still waiting under this run's claim expire with it, so they slide with it.
                    await JobsSubtreeLeaseWalk
                        .SlideClaimedDescendantsAsync(dbContext, row, claimOwner, MaxChainDepth, ct)
                        .ConfigureAwait(false);
                }

                return renewed;
            },
            cancellationToken
        );
    }

    // A progress report, stamped with the database clock so every node's writes share one time authority.
    private static JobsRowSet _ProgressWrite(JobsRowSet set, JobProgress progress)
    {
        return set.Value(nameof(TimeJobEntity.ProgressPercent), progress.Percent)
            .Value(nameof(TimeJobEntity.ProgressMessage), progress.Message)
            .DatabaseNow(nameof(TimeJobEntity.ProgressUpdatedAt))
            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
    }

    public Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                // An owner is active while it holds an unfinished row's lease. A lease the run already ended no longer
                // names a claim, whatever the holder column still says. A row another transaction has locked is left out:
                // a completion locks the row and then its lease index entry, which a read that waits for the row holds. The
                // orphan sweep acts only on owners listed here, so one left out waits for the next sweep.
                var timeJobOwners = await JobsSqlDialects
                    .SkippingLocked<TimeJobEntity>(dbContext)
                    .Where(x =>
                        x.Lease.State == RowLeaseState.Active
                        && x.Lease.Holder != null
                        && (
                            x.Status == JobStatus.Idle
                            || x.Status == JobStatus.Queued
                            || x.Status == JobStatus.InProgress
                        )
                    )
                    .Select(x => x.Lease.Holder!)
                    .Distinct()
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                var occurrenceOwners = await JobsSqlDialects
                    .SkippingLocked<CronJobOccurrenceEntity>(dbContext)
                    .Where(x =>
                        x.Lease.State == RowLeaseState.Active
                        && x.Lease.Holder != null
                        && (
                            x.Status == JobStatus.Idle
                            || x.Status == JobStatus.Queued
                            || x.Status == JobStatus.InProgress
                        )
                    )
                    .Select(x => x.Lease.Holder!)
                    .Distinct()
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                return timeJobOwners.Concat(occurrenceOwners).Distinct(StringComparer.Ordinal).ToArray();
            },
            cancellationToken
        );
    }

    public async Task<JobReclaimCounts> ReclaimStalledTimeJobsAsync(CancellationToken cancellationToken = default)
    {
        // #316 gap-closer: reclaim InProgress rows whose lease lapsed by the database clock on ANY node — not
        // owner-scoped, unlike the dead-node sweep, because the trigger is a stalled lease, not a declared node
        // death. A healthy renewing job keeps a future lease deadline and never matches. Each arm ends the lease as
        // Abandoned in the same statement, so the stalled attempt's late completion is refused. Same per-policy transitions
        // and PR#456 terminal-row hygiene as ReleaseDeadNodeTimeJobResourcesAsync, wrapped in one transaction so a crash
        // between phases can't leave a half-reclaimed view (re-run is idempotent regardless).

        // #316 clock-skew: lease-expiry is decided by the DB clock, never the reclaiming node's TimeProvider.

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    var set = dbContext.Set<TimeJobEntity>();

                    // The rows the terminal arms end, whose untimed children no executor will run or skip.
                    List<Guid> ended = [];
                    List<Guid> cancelledIds = [];
                    List<Guid> deferredSkippedIds = [];

                    var reclaimNow = await GetStoreUtcNowAsync(dbContext, CancellationToken.None).ConfigureAwait(false);

                    // A cancelled workflow or fan-out member must not run again or fail its catch, so its rows end
                    // Cancelled whatever their node-death policy. Every competing policy arm excludes cancelled
                    // members, and a trailing cancel arm catches any cancel committed mid-sweep. Split InProgress and
                    // Queued rows: a Queued row never started, so it has no attempt to close and must not pass into
                    // _MoveRunningRowsAsync (whose partial-update check assumes rows started in InProgress).
                    var cancelled = await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x => x.Status == JobStatus.InProgress)
                                .WhereCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Cancelled)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.ExecutedAt, reclaimNow)
                                    .SetProperty(x => x.UpdatedAt, reclaimNow),
                            StoreAttemptEnd(JobAttemptOutcome.Cancelled, _LeaseLapsedReason),
                            movedIds: cancelledIds
                        )
                        .ConfigureAwait(false);
                    ended.AddRange(cancelledIds);

                    cancelled += await _CancelExpiredQueuedRowsAsync(dbContext, reclaimNow, cancelledIds, ended)
                        .ConfigureAwait(false);

                    var (undoReleased, undoFailed) = await _ReclaimExpiredUndoAttemptsAsync(
                            dbContext,
                            ownerFilter: null,
                            RowLeaseState.Abandoned,
                            _LeaseLapsedReason,
                            reclaimNow,
                            ended,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    var released =
                        undoReleased
                        + await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                                dbContext,
                                set.WhereLeaseExpiredUsingDatabaseClock()
                                    .Where(x =>
                                        x.Status == JobStatus.InProgress
                                        && x.OnNodeDeath == NodeDeathPolicy.Retry
                                        && x.CompensationForStepId == null
                                    )
                                    .WhereNotCancelledWorkflowOrGroupMember(),
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .EndLease(RowLeaseState.Abandoned)
                                        .SetProperty(x => x.Status, JobStatus.Idle)
                                        .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                        .StampUntimedChainDescendant()
                                        .SetProperty(
                                            x => x.EligibleAt,
                                            x =>
                                                x.WorkflowId != null
                                                && x.Function != JobContract.WorkflowCompletionFunction
                                                && x.Function != JobContract.WorkflowWaitFunction
                                                    ? (DateTimeOffset?)reclaimNow
                                                    : x.EligibleAt
                                        )
                                        .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                                StoreAttemptEnd(JobAttemptOutcome.Lost, _LeaseLapsedReason),
                                chargeAttemptInFlight: true
                            )
                            .ConfigureAwait(false);

                    var failed =
                        undoFailed
                        + await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                                dbContext,
                                set.WhereLeaseExpiredUsingDatabaseClock()
                                    .Where(x =>
                                        x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.MarkFailed
                                    )
                                    .WhereNotCancelledWorkflowOrGroupMember(),
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .SetProperty(x => x.Status, JobStatus.Failed)
                                        .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                        .EndLease(RowLeaseState.Abandoned)
                                        .SetProperty(x => x.ExceptionMessage, _LeaseLapsedReason)
                                        .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.LeaseLapsed)
                                        .SetProperty(x => x.ExecutedAt, reclaimNow)
                                        .SetProperty(x => x.UpdatedAt, reclaimNow),
                                StoreAttemptEnd(
                                    JobAttemptOutcome.Failed,
                                    _LeaseLapsedReason,
                                    JobFailureFingerprints.LeaseLapsed
                                ),
                                movedIds: ended
                            )
                            .ConfigureAwait(false);

                    var skipped = await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Skip)
                                .WhereNotCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Skipped)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.SkippedReason, _LeaseLapsedReason)
                                    .SetProperty(x => x.ExecutedAt, reclaimNow)
                                    .SetProperty(x => x.UpdatedAt, reclaimNow),
                            StoreAttemptEnd(JobAttemptOutcome.Skipped, _LeaseLapsedReason),
                            movedIds: ended
                        )
                        .ConfigureAwait(false);

                    var trailingCancelledStart = cancelledIds.Count;
                    cancelled += await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x => x.Status == JobStatus.InProgress)
                                .WhereCancelledWorkflowOrGroupMember(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Cancelled)
                                    .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.ExecutedAt, reclaimNow)
                                    .SetProperty(x => x.UpdatedAt, reclaimNow),
                            StoreAttemptEnd(JobAttemptOutcome.Cancelled, _LeaseLapsedReason),
                            movedIds: cancelledIds
                        )
                        .ConfigureAwait(false);
                    for (var i = trailingCancelledStart; i < cancelledIds.Count; i++)
                    {
                        ended.Add(cancelledIds[i]);
                    }

                    cancelled += await _CancelExpiredQueuedRowsAsync(dbContext, reclaimNow, cancelledIds, ended)
                        .ConfigureAwait(false);

                    await _SettleUntimedChildrenOfEndedRowsAsync(dbContext, ended, deferredSkippedIds)
                        .ConfigureAwait(false);

                    await SettleStrandedUntimedChildrenAsync(dbContext, deferredSkippedIds).ConfigureAwait(false);

                    // Level 2: settle stranded-wait skips and lock to-arm wait subtrees before Level 3 completion updates
                    // so bringing completions forward never precedes stranded-wait Level 2 locks.
                    var preparedStrandedWaits = await PrepareStrandedWorkflowWaitsAsync(
                            dbContext,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    await _BringEndedWorkflowCompletionsForwardAsync(dbContext, ended, CancellationToken.None)
                        .ConfigureAwait(false);

                    // Level 3 (to-arm completion rows) and single ordinal-ordered Level 4 signal-key pass.
                    await CompleteStrandedWorkflowWaitsAsync(
                            dbContext,
                            preparedStrandedWaits,
                            deferredSkippedIds,
                            cancelledIds,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return new JobReclaimCounts
                    {
                        Released = released,
                        MarkedFailed = failed,
                        Skipped = skipped,
                        Cancelled = cancelled,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<int> _CancelDeadNodeNotStartedRowsAsync(
        TDbContext dbContext,
        string instanceIdentifier,
        DateTimeOffset deadNodeNow,
        List<Guid> cancelledIds,
        List<Guid> ended
    )
    {
        var set = dbContext.Set<TimeJobEntity>();
        var candidateIds = await set.AsNoTracking()
            .WhereOwnedBy(instanceIdentifier)
            .Where(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
            .WhereCancelledWorkflowOrGroupMember()
            .Select(x => x.Id)
            .ToArrayAsync(CancellationToken.None)
            .ConfigureAwait(false);

        if (candidateIds.Length == 0)
        {
            return 0;
        }

        var totalAffected = 0;

        foreach (var chunk in candidateIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var affected = await set.Where(x =>
                    ((IEnumerable<Guid>)chunk).Contains(x.Id)
                    && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                )
                .WhereOwnedBy(instanceIdentifier)
                .WhereCancelledWorkflowOrGroupMember()
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Cancelled)
                            .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.ExecutedAt, deadNodeNow)
                            .SetProperty(x => x.UpdatedAt, deadNodeNow),
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            if (affected == chunk.Length)
            {
                cancelledIds.AddRange(chunk);
                ended.AddRange(chunk);
            }
            else if (affected > 0)
            {
                var moved = await set.AsNoTracking()
                    .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Status == JobStatus.Cancelled)
                    .Select(x => x.Id)
                    .ToListAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                cancelledIds.AddRange(moved);
                ended.AddRange(moved);
            }

            totalAffected += affected;
        }

        return totalAffected;
    }

    private static async Task<int> _CancelExpiredQueuedRowsAsync(
        TDbContext dbContext,
        DateTimeOffset reclaimNow,
        List<Guid> cancelledIds,
        List<Guid> ended
    )
    {
        var set = dbContext.Set<TimeJobEntity>();
        var candidateIds = await set.AsNoTracking()
            .WhereLeaseExpiredUsingDatabaseClock()
            .Where(x => x.Status == JobStatus.Queued)
            .WhereCancelledWorkflowOrGroupMember()
            .Select(x => x.Id)
            .ToArrayAsync(CancellationToken.None)
            .ConfigureAwait(false);

        if (candidateIds.Length == 0)
        {
            return 0;
        }

        var totalAffected = 0;

        foreach (var chunk in candidateIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var affected = await set.Where(x =>
                    ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Status == JobStatus.Queued
                )
                .WhereLeaseExpiredUsingDatabaseClock()
                .WhereCancelledWorkflowOrGroupMember()
                .ExecuteUpdateAsync(
                    setter =>
                        setter
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Cancelled)
                            .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                            .EndLease(RowLeaseState.Abandoned)
                            .SetProperty(x => x.ExecutedAt, reclaimNow)
                            .SetProperty(x => x.UpdatedAt, reclaimNow),
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            if (affected == chunk.Length)
            {
                cancelledIds.AddRange(chunk);
                ended.AddRange(chunk);
            }
            else if (affected > 0)
            {
                var moved = await set.AsNoTracking()
                    .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Status == JobStatus.Cancelled)
                    .Select(x => x.Id)
                    .ToListAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                cancelledIds.AddRange(moved);
                ended.AddRange(moved);
            }

            totalAffected += affected;
        }

        return totalAffected;
    }

    private async Task<(int Released, int Failed)> _ReclaimExpiredUndoAttemptsAsync(
        TDbContext dbContext,
        string? ownerFilter,
        RowLeaseState leaseEndState,
        string lostReason,
        DateTimeOffset storeNow,
        List<Guid> ended,
        CancellationToken cancellationToken
    )
    {
        var query = dbContext
            .Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(x => x.Status == JobStatus.InProgress && x.CompensationForStepId != null)
            .WhereLeaseExpiredUsingDatabaseClock()
            .WhereNotCancelledWorkflowOrGroupMember();

        if (ownerFilter is not null)
        {
            query = query.WhereOwnedBy(ownerFilter);
        }

        const int maxExpiredUndoBatchSize = 200;

        var candidates = await query
            .OrderBy(x => x.AttemptStartedAt)
            .ThenBy(x => x.Id)
            .Take(maxExpiredUndoBatchSize)
            .Select(x => new
            {
                x.Id,
                x.Lease.Holder,
                LeaseGeneration = x.Lease.Generation,
                x.RetryCount,
                x.Retries,
                x.RetryDelays,
                x.AttemptStartedAt,
                x.CompensationAttemptTimeoutTicks,
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        if (candidates.Length == 0)
        {
            return (0, 0);
        }

        var released = 0;
        var failed = 0;
        List<Guid>? ordinaryLostUndoIds = null;
        var jobs = dbContext.Set<TimeJobEntity>();

        foreach (var candidate in candidates)
        {
            var timedOut =
                candidate.CompensationAttemptTimeoutTicks is > 0
                && candidate.AttemptStartedAt is { } startedAt
                && JobContract.SafeAddOffset(
                    startedAt,
                    TimeSpan.FromTicks(candidate.CompensationAttemptTimeoutTicks.Value)
                ) <= storeNow;

            if (!timedOut)
            {
                (ordinaryLostUndoIds ??= []).Add(candidate.Id);
                continue;
            }

            var nextRetryCount = candidate.RetryCount + 1;
            var targetQuery = jobs.Where(x =>
                    x.Id == candidate.Id
                    && x.Status == JobStatus.InProgress
                    && x.Lease.Generation == candidate.LeaseGeneration
                    && x.RetryCount == candidate.RetryCount
                )
                .WhereLeaseExpiredUsingDatabaseClock()
                .WhereNotCancelledWorkflowOrGroupMember();
            if (ownerFilter is not null)
            {
                targetQuery = targetQuery.WhereOwnedBy(ownerFilter);
            }

            if (nextRetryCount > candidate.Retries)
            {
                var updated = await targetQuery
                    .ExecuteUpdateAsync(
                        setter =>
                            setter
                                .SetChangedAt()
                                .SetProperty(x => x.Status, JobStatus.Failed)
                                .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                .EndLease(leaseEndState)
                                .SetProperty(x => x.ExceptionMessage, _CompensationAttemptTimedOutReason)
                                .SetProperty(
                                    x => x.FailureFingerprint,
                                    JobFailureFingerprints.CompensationAttemptTimedOut
                                )
                                .SetProperty(x => x.ExecutedAt, storeNow)
                                .SetProperty(x => x.UpdatedAt, storeNow),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (updated == 1)
                {
                    failed++;
                    ended.Add(candidate.Id);
                    if (AttemptsMapped<TimeJobAttemptEntity>())
                    {
                        await JobsAttemptLedger
                            .CloseAsync<TimeJobAttemptEntity>(
                                dbContext,
                                [(candidate.Id, candidate.Holder)],
                                StoreAttemptEnd(
                                    JobAttemptOutcome.Failed,
                                    _CompensationAttemptTimedOutReason,
                                    JobFailureFingerprints.CompensationAttemptTimedOut
                                ),
                                insertWhenMissing: true,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                }
            }
            else
            {
                var delay = candidate.RetryDelays is { Length: > 0 } delays
                    ? JobRetryDelayRules.GetDelay(delays, nextRetryCount - 1)
                    : TimeSpan.Zero;

                var nextDue = storeNow.Add(delay);
                var updated = await targetQuery
                    .ExecuteUpdateAsync(
                        setter =>
                            setter
                                .SetChangedAt()
                                .SetProperty(x => x.Status, JobStatus.Idle)
                                .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                                .SetProperty(x => x.IncompatibleBackoffUntil, (DateTimeOffset?)null)
                                .SetProperty(x => x.RetryCount, nextRetryCount)
                                .SetProperty(x => x.ScheduledAt, nextDue)
                                .SetProperty(x => x.EligibleAt, nextDue)
                                .SetProperty(x => x.ExceptionMessage, _CompensationAttemptTimedOutReason)
                                .SetProperty(
                                    x => x.FailureFingerprint,
                                    JobFailureFingerprints.CompensationAttemptTimedOut
                                )
                                .EndLease(leaseEndState)
                                .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (updated == 1)
                {
                    released++;
                    if (AttemptsMapped<TimeJobAttemptEntity>())
                    {
                        await JobsAttemptLedger
                            .CloseAsync<TimeJobAttemptEntity>(
                                dbContext,
                                [(candidate.Id, candidate.Holder)],
                                StoreAttemptEnd(
                                    JobAttemptOutcome.Failed,
                                    _CompensationAttemptTimedOutReason,
                                    JobFailureFingerprints.CompensationAttemptTimedOut
                                ),
                                insertWhenMissing: true,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                }
            }
        }

        if (ordinaryLostUndoIds is { Count: > 0 })
        {
            var ordinaryQuery = jobs.Where(x =>
                    ((IEnumerable<Guid>)ordinaryLostUndoIds).Contains(x.Id)
                    && x.Status == JobStatus.InProgress
                    && x.OnNodeDeath == NodeDeathPolicy.Retry
                    && x.CompensationForStepId != null
                )
                .WhereLeaseExpiredUsingDatabaseClock()
                .WhereNotCancelledWorkflowOrGroupMember();

            if (ownerFilter is not null)
            {
                ordinaryQuery = ordinaryQuery.WhereOwnedBy(ownerFilter);
            }

            released += await _MoveRunningRowsAsync<TimeJobEntity, TimeJobAttemptEntity>(
                    dbContext,
                    ordinaryQuery,
                    setter =>
                        setter
                            .SetChangedAt()
                            .EndLease(leaseEndState)
                            .SetProperty(x => x.Status, JobStatus.Idle)
                            .SetProperty(x => x.AttemptStartedAt, (DateTimeOffset?)null)
                            .StampUntimedChainDescendant()
                            .SetProperty(x => x.EligibleAt, (DateTimeOffset?)storeNow)
                            .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                    StoreAttemptEnd(JobAttemptOutcome.Lost, lostReason),
                    chargeAttemptInFlight: true
                )
                .ConfigureAwait(false);
        }

        return (released, failed);
    }

    private static async Task _BringEndedWorkflowCompletionsForwardAsync(
        TDbContext dbContext,
        List<Guid> endedJobIds,
        CancellationToken cancellationToken
    )
    {
        if (endedJobIds.Count == 0)
        {
            return;
        }

        var workflowIds = await dbContext
            .Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(x => ((IEnumerable<Guid>)endedJobIds).Contains(x.Id) && x.WorkflowId != null)
            .Select(x => x.WorkflowId!.Value)
            .Distinct()
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        await BringFutureWorkflowCompletionsForwardAsync(dbContext, workflowIds, cancellationToken)
            .ConfigureAwait(false);
    }

    #region Core_Cron_Ticker_Methods

    public async Task MigrateDefinedCronJobsAsync(
        string seedOwner,
        CronSeedDefinition[] cronJobs,
        CancellationToken cancellationToken = default
    )
    {
        JobsSeedId.ValidateEntries(seedOwner, cronJobs);
        var ownerPrefix = JobsSeedId.OwnerMarkerPrefix(seedOwner);
        var declaredIds = cronJobs.Select(x => x.Id).ToHashSet();

        // A concurrent replica inserting a new seed rolls back this transaction. When this pass also had removals,
        // drifts, or a winning insert whose schedule/payload differs from ours, re-run reconciliation on a fresh
        // transaction so those updates still land.
        const int maxSeedConflictRetries = 3;
        for (var conflictAttempt = 0; ; conflictAttempt++)
        {
            var retryConflict = false;

            await JobsStoreTransaction
                .ExecuteAsync<TDbContext>(
                    DbContextFactory,
                    async (attempt, _) =>
                    {
                        var dbContext = attempt.DbContext;
                        var now = TimeProvider.GetUtcNow();
                        var cronSet = dbContext.Set<CronJobEntity>();

                        // Only this owner's seeded rows take part. A runtime row carries no marker and another owner's
                        // rows carry another prefix, so neither is ever matched, rewritten, or deleted here. A row that
                        // occupies a declared id without this owner's marker is not ours either: the insert below then
                        // collides with it and the conflict verification refuses to treat it as a benign race.
                        // The server-side prefix match follows the column's collation, so on a case-insensitive SQL Server
                        // database it also returns an owner that differs only by case. The ordinal re-filter keeps that
                        // owner's rows out of the delete below.
                        var ownedRows = (
                            await cronSet
                                .Where(c => c.InitIdentifier != null && c.InitIdentifier.StartsWith(ownerPrefix))
                                .ToListAsync(cancellationToken)
                                .ConfigureAwait(false)
                        )
                            .Where(c => c.InitIdentifier!.StartsWith(ownerPrefix, StringComparison.Ordinal))
                            .ToList();

                        // Remove undeclared rows, retaining their parent while an occurrence is still running.
                        var removedIds = ownedRows.Where(c => !declaredIds.Contains(c.Id)).Select(c => c.Id).ToArray();
                        var existingById = ownedRows.Where(c => declaredIds.Contains(c.Id)).ToDictionary(c => c.Id);
                        // Canonical id order, so concurrent seeds and bulk cron deletes take definition row locks in the
                        // same order and never deadlock across removed and drifted definitions.
                        var orderedCronJobs = cronJobs.OrderBy(x => x.Id).ToArray();
                        var driftedIds = orderedCronJobs
                            .Where(entry =>
                                existingById.TryGetValue(entry.Id, out var cron) && JobsSeedDrift.Differs(cron, entry)
                            )
                            .Select(entry => entry.Id)
                            .ToArray();

                        var lockIds = removedIds.Concat(driftedIds).Distinct().Order().ToArray();
                        foreach (var definitionId in lockIds)
                        {
                            await cronSet
                                .Where(x => x.Id == definitionId)
                                .ExecuteUpdateAsync(
                                    setter => setter.SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }

                        if (removedIds.Length > 0)
                        {
                            // Parent locks serialize removal with materialization and claims. Lock every occurrence of
                            // these definitions before reading statuses or deleting values so no concurrent start or
                            // checkpoint save can race between the read, the delete, and the JobValues cleanup.
                            var removedOccurrences = dbContext
                                .Set<CronJobOccurrenceEntity>()
                                .Where(o => ((IEnumerable<Guid>)removedIds).Contains(o.CronJobId));
                            await removedOccurrences
                                .ExecuteUpdateAsync(
                                    setter => setter.SetProperty(x => x.Status, x => x.Status),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            var pendingOccurrenceIds = await removedOccurrences
                                .Where(o => o.Status == JobStatus.Idle || o.Status == JobStatus.Queued)
                                .Select(o => o.Id)
                                .ToArrayAsync(cancellationToken)
                                .ConfigureAwait(false);
                            await removedOccurrences
                                .Where(o => o.Status == JobStatus.Idle || o.Status == JobStatus.Queued)
                                .ExecuteDeleteAsync(cancellationToken)
                                .ConfigureAwait(false);
                            await DeleteOwnerValuesAsync(
                                    dbContext,
                                    JobValueOwnerKind.CronJobOccurrence,
                                    pendingOccurrenceIds,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            var runningIds = await removedOccurrences
                                .Where(o => o.Status == JobStatus.InProgress)
                                .Select(o => o.CronJobId)
                                .Distinct()
                                .ToListAsync(cancellationToken)
                                .ConfigureAwait(false);

                            foreach (var retired in ownedRows.Where(c => runningIds.Contains(c.Id)))
                            {
                                retired.IsPaused = true;
                                retired.InitIdentifier = JobsSeedId.RetiredMarker(retired.InitIdentifier!);
                                retired.UpdatedAt = now;
                            }

                            var seededToDelete = removedIds.Except(runningIds).ToArray();
                            var remainingOccurrenceIds = await removedOccurrences
                                .Where(o => ((IEnumerable<Guid>)seededToDelete).Contains(o.CronJobId))
                                .Select(o => o.Id)
                                .ToArrayAsync(cancellationToken)
                                .ConfigureAwait(false);
                            await removedOccurrences
                                .Where(o => ((IEnumerable<Guid>)seededToDelete).Contains(o.CronJobId))
                                .ExecuteDeleteAsync(cancellationToken)
                                .ConfigureAwait(false);
                            await DeleteOwnerValuesAsync(
                                    dbContext,
                                    JobValueOwnerKind.CronJobOccurrence,
                                    remainingOccurrenceIds,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            await cronSet
                                .Where(c => ((IEnumerable<Guid>)seededToDelete).Contains(c.Id))
                                .ExecuteDeleteAsync(cancellationToken)
                                .ConfigureAwait(false);
                        }

                        var changedDefinitionIds = new List<Guid>();
                        var insertedSeeds = orderedCronJobs
                            .Where(x => !existingById.ContainsKey(x.Id))
                            .ToDictionary(x => x.Id);

                        foreach (var entry in orderedCronJobs)
                        {
                            if (existingById.TryGetValue(entry.Id, out var cron))
                            {
                                // Code wins on the job, the expression, the zone, and a declaration's arguments. An entry
                                // without a request hash (an attribute cron) rewrites the payload only when the row names
                                // another job: a new registration version cannot relabel bytes an older writer stored.
                                if (JobsSeedDrift.Differs(cron, entry))
                                {
                                    // Row lock was already acquired in canonical id order above.
                                    await dbContext.Entry(cron).ReloadAsync(cancellationToken).ConfigureAwait(false);
                                    // Re-decided on the locked row: a concurrent seed may already have restored it.
                                    var wasRetired = JobsSeedId.IsRetiredMarkerOf(cron.InitIdentifier, entry.Marker);
                                    var payloadDiffers = JobsSeedDrift.PayloadDiffers(cron, entry);
                                    var requiresReset =
                                        JobsSeedDrift.ScheduleDiffers(cron, entry) || payloadDiffers || wasRetired;

                                    if (requiresReset)
                                    {
                                        cron.Expression = entry.Expression;
                                        cron.TimeZoneId = entry.TimeZoneId;
                                        cron.Culture = entry.Culture;
                                        cron.UICulture = entry.UICulture;

                                        if (wasRetired)
                                        {
                                            cron.InitIdentifier = entry.Marker;
                                            cron.IsPaused = false;
                                        }

                                        if (payloadDiffers)
                                        {
                                            // The payload and its version are rewritten together, in the same update that
                                            // bumps the revision, so stored bytes are never labelled with a version they
                                            // were not written under.
                                            cron.Function = entry.Function;
                                            cron.Request = entry.Request ?? [];
                                            cron.ContractVersion = entry.ContractVersion;
                                        }

                                        cron.ScheduleRevision++;
                                        cron.UpdatedAt = now;

                                        // The stored projection was derived under the OLD expression; left standing it
                                        // keeps selecting (or hiding) the definition by the stale schedule — a
                                        // yearly→minutes edit would not fire until next year. Reset the position to the
                                        // uninitialized sentinel so the next wake re-derives it by the same creation rule
                                        // under the new expression: anchored at the store instant, no interval replayed,
                                        // the edit effective on the next wake — matching the runtime edit path's observable
                                        // contract.
                                        cron.ReconciledThrough = default;
                                        cron.NextDueAt = default;
                                        cron.EvaluationFingerprint = entry.EvaluationFingerprint;
                                        cron.FingerprintFailureCount = 0;
                                        cron.FingerprintRetryAfter = null;
                                        changedDefinitionIds.Add(cron.Id);
                                    }
                                    else if (JobsSeedDrift.CultureDiffers(cron, entry))
                                    {
                                        // Culture-only drift updates the definition in place without bumping
                                        // ScheduleRevision or resetting the schedule position, matching runtime edits.
                                        cron.Culture = entry.Culture;
                                        cron.UICulture = entry.UICulture;
                                        cron.UpdatedAt = now;
                                    }
                                }
                            }
                            else
                            {
                                // Insert new seeded cron job. The id is DETERMINISTIC (derived from the owner's marker) so
                                // two nodes seeding the same new entry concurrently target the same primary key — the DB
                                // dedups to a single row instead of inserting two distinct-id rows and double-scheduling
                                // the function.
                                var entity = new CronJobEntity
                                {
                                    Id = entry.Id,
                                    Function = entry.Function,
                                    ContractVersion = entry.ContractVersion,
                                    Expression = entry.Expression,
                                    TimeZoneId = entry.TimeZoneId,
                                    Culture = entry.Culture,
                                    UICulture = entry.UICulture,
                                    InitIdentifier = entry.Marker,
                                    CreatedAt = now,
                                    UpdatedAt = now,
                                    Request = entry.Request ?? [],
                                    CorrelationId = entry.CorrelationId,
                                    CausationId = entry.CausationId,
                                    // Seeded at CREATION only. The expression-changed branch above deliberately leaves
                                    // these alone, so a value set later through ICronJobManager survives every redeploy and
                                    // is an operator override by construction — which is why no provenance marker is
                                    // persisted.
                                    OnMissedRun = entry.OnMissedRun,
                                    MissedRunGraceSeconds = entry.MissedRunGraceSeconds,
                                    OnOverlap = entry.OnOverlap,
                                    Retries = entry.Retries,
                                    RetryDelays = entry.RetryDelays?.ToArray(),
                                    OnNodeDeath = entry.OnNodeDeath,
                                    Description = entry.Description,
                                    EvaluationFingerprint = entry.EvaluationFingerprint,
                                };
                                await cronSet.AddAsync(entity, cancellationToken).ConfigureAwait(false);
                            }
                        }

                        try
                        {
                            await dbContext.SaveChangesAndStampAsync(cancellationToken).ConfigureAwait(false);

                            if (changedDefinitionIds.Count > 0)
                            {
                                await dbContext
                                    .Set<CronJobOccurrenceEntity>()
                                    .Where(x =>
                                        changedDefinitionIds.Contains(x.CronJobId)
                                        && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                                    )
                                    .ExecuteUpdateAsync(
                                        setter =>
                                            setter
                                                .SetChangedAt()
                                                .SetProperty(x => x.Status, JobStatus.Skipped)
                                                .SetProperty(x => x.ExecutedAt, now)
                                                .SetProperty(x => x.UpdatedAt, now)
                                                .SetProperty(x => x.SkippedReason, "Cron definition updated")
                                                // KTD1a: THE producer that owes a re-fire. Seeding retires the
                                                // old-expression rows without creating a replacement and resets the
                                                // projection to be re-derived, so the instant is unaccounted for and must
                                                // be materializable again. The runtime edit path writes the identical
                                                // SkippedReason but stamps Superseded, which is exactly why the accounting
                                                // rule reads this column and never that string.
                                                .SetProperty(
                                                    x => x.Disposition,
                                                    CronOccurrenceDisposition.ReplacementOwed
                                                )
                                                .EndLease(RowLeaseState.Revoked),
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false);
                            }

                            await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
                        }
                        catch (DbUpdateException ex)
                            when (_IsUniqueConstraintViolation(dbContext.Database.ProviderName, ex)
                                && insertedSeeds.Count != 0
                            )
                        {
                            await attempt.Transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                            dbContext.ChangeTracker.Clear();

                            await using var verificationContext = await DbContextFactory
                                .CreateDbContextAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                            var insertedIds = insertedSeeds.Keys.ToArray();
                            var winningSeeds = await verificationContext
                                .Set<CronJobEntity>()
                                .AsNoTracking()
                                .Where(x => ((IEnumerable<Guid>)insertedIds).Contains(x.Id))
                                .ToDictionaryAsync(x => x.Id, CancellationToken.None)
                                .ConfigureAwait(false);

                            if (
                                winningSeeds.Count == 0
                                || winningSeeds.Any(pair =>
                                {
                                    var expected = insertedSeeds[pair.Key];
                                    return !string.Equals(
                                            pair.Value.InitIdentifier,
                                            expected.Marker,
                                            StringComparison.Ordinal
                                        ) && !JobsSeedId.IsRetiredMarkerOf(pair.Value.InitIdentifier, expected.Marker);
                                })
                            )
                            {
                                throw;
                            }

                            var needsReconcile =
                                removedIds.Length > 0
                                || driftedIds.Length > 0
                                || winningSeeds.Count < insertedSeeds.Count
                                || winningSeeds.Any(pair => JobsSeedDrift.Differs(pair.Value, insertedSeeds[pair.Key]));

                            if (needsReconcile)
                            {
                                if (conflictAttempt >= maxSeedConflictRetries)
                                {
                                    throw;
                                }

                                Logger.LogCronSeedConflictDiscarded(ex);
                                retryConflict = true;
                                return;
                            }

                            // A concurrent first boot committed every deterministic seed we attempted with identical
                            // definitions and no other mutations were rolled back.
                            Logger.LogCronSeedConflictDiscarded(ex);
                            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!retryConflict)
            {
                break;
            }
        }
    }

    private static bool _IsUniqueConstraintViolation(string? providerName, DbUpdateException exception)
    {
        // Gated to the providers whose concurrent first boot was verified to raise exactly this race.
        return (
                string.Equals(providerName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal)
                || string.Equals(providerName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal)
            ) && RelationalFaults.IsUniqueViolation(exception);
    }

    public async Task<CronJobEntity[]> GetAllCronJobExpressionsAsync(CancellationToken cancellationToken = default)
    {
        if (Cache is null)
        {
            return await _LoadCronJobExpressionsAsync(cancellationToken).ConfigureAwait(false);
        }

        CronJobEntity[]? loaded = null;
        var factoryFailed = false;

        try
        {
            var result = await Cache
                .GetOrAddAsync(
                    _CronCache,
                    _CronExpressionsKey,
                    async ct =>
                    {
                        try
                        {
                            loaded = await _LoadCronJobExpressionsAsync(ct).ConfigureAwait(false);

                            return loaded;
                        }
                        catch
                        {
                            factoryFailed = true;

                            throw;
                        }
                    },
                    _CronExpressionsCacheOptions,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Contract: the registered ICache must never persist a null or empty cron-expressions entry. A hit of
            // CacheValue.Null (HasValue=true, Value=null) or NoValue collapses to [] here and is read as a genuinely
            // empty cron table — the factory does not re-run on a hit, so a misbehaving provider that cached a
            // null/empty value would silently suppress all cron scheduling until the entry's TTL elapses. Providers
            // must cache only the real DB result; Jobs intentionally trusts HasValue/Value rather than re-querying.
            return result.HasValue ? result.Value ?? [] : [];
        }
        catch (Exception exception) when (!factoryFailed && !_IsCallerCancellation(exception, cancellationToken))
        {
            // Cache read/write failures are non-authoritative for Jobs; the database remains the source of truth.
            // A cache-layer OperationCanceledException bound to a foreign/internal token (e.g. a Redis command
            // timeout) is an infrastructure failure and falls open to the DB; only genuine caller cancellation
            // propagates (see _IsCallerCancellation), matching FactoryCacheCoordinator's token-identity semantics.
            if (loaded is not null)
            {
                return loaded;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return await _LoadCronJobExpressionsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool _IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        // Mirrors FactoryCacheCoordinator.IsCallerCancellation (Headless.Caching, not a dependency here):
        // a cancellation is the caller's only when the caller token requested it or the OCE is bound to that exact
        // token. An OCE carrying a different/None token is a downstream timeout, not caller cancellation. Any other
        // exception is a cache failure, whether or not the caller has cancelled.
        if (exception is not OperationCanceledException operationCanceled)
        {
            return false;
        }

        return cancellationToken.IsCancellationRequested
            || (cancellationToken.CanBeCanceled && operationCanceled.CancellationToken == cancellationToken);
    }

    protected async Task InvalidateCronExpressionsCacheAsync()
    {
        if (Cache is null)
        {
            return;
        }

        try
        {
            // Best-effort housekeeping AFTER the cron write has committed: decoupled from the caller token so a
            // cancellation racing the commit-to-invalidate window cannot leave the cache stale for the full TTL.
            // Mirrors FactoryCacheCoordinator's restamp, which uses CancellationToken.None for the same reason.
            await Cache.RemoveAsync(_CronCache, _CronExpressionsKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Cache invalidation is best-effort; cron writes have already committed to the durable store. Log at
            // Warning so a recurring cache outage on the durable scheduler path (which would otherwise serve stale
            // cron expressions cluster-wide until the TTL elapses) is observable rather than silent.
            Logger.LogCronExpressionsCacheInvalidationFailed(exception, _CronCache.GetKey(_CronExpressionsKey));
        }
    }

    private Task<CronJobEntity[]> _LoadCronJobExpressionsAsync(CancellationToken cancellationToken)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
                dbContext
                    .Set<CronJobEntity>()
                    .AsNoTracking()
                    .Select(MappingExtensions.ForCronJobExpressions())
                    .ToArrayAsync(ct),
            cancellationToken
        );
    }

    public Task<CronFingerprintSweepPage> GetStaleFingerprintDefinitionsAsync(
        CronFingerprintSweepRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var known = request.CurrentFingerprints.ToArray();

        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                // Selects on STALENESS, never on due-ness — a rule change that moves an occurrence earlier hides behind
                // the stale later projection, so the definitions that most need rebasing are exactly the ones a
                // due-ness query would skip. Backed by IX_CronJobs_EvaluationFingerprint. A null fingerprint is a
                // definition positioned before fingerprinting existed and is swept in for the same treatment.
                var stale = dbContext
                    .Set<CronJobEntity>()
                    .AsNoTracking()
                    .Where(x => !x.IsPaused)
                    .Where(x => x.EvaluationFingerprint == null || !known.Contains(x.EvaluationFingerprint));
                var highWatermark = request.ThroughId
                    ?? await stale
                        .OrderByDescending(x => x.Id)
                        .Select(x => (Guid?)x.Id)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);
                var eligible = stale
                    .Where(x => highWatermark == null || x.Id.CompareTo(highWatermark.Value) <= 0)
                    .Where(x => x.FingerprintRetryAfter == null || x.FingerprintRetryAfter <= DateTime.UtcNow);
                var projected = eligible.Select(x => new
                {
                    x.Id,
                    x.Function,
                    x.Expression,
                    x.TimeZoneId,
                    x.ScheduleRevision,
                    x.ReconciledThrough,
                    x.NextDueAt,
                    x.Retries,
                    x.RetryDelays,
                    x.OnNodeDeath,
                    x.MissedRunGraceSeconds,
                    x.OnMissedRun,
                    x.EvaluationFingerprint,
                    x.FingerprintFailureCount,
                    x.FingerprintRetryAfter,
                    StoreNow = DateTime.UtcNow,
                });
                var forward = request.AfterId is null
                    ? projected
                    : projected.Where(x => x.Id.CompareTo(request.AfterId.Value) > 0);
                var rows = await forward
                    .OrderBy(x => x.Id)
                    .Take(request.Limit + 1)
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                var hasMore = rows.Length > request.Limit;
                var wrappedPage = false;
                if (hasMore)
                {
                    rows = rows[..request.Limit];
                }
                else if (request.AllowWrap && request.AfterId is not null)
                {
                    // One bounded wrap prevents a newly-stale low id from waiting behind a long-lived cursor. The fill
                    // remains within the caller's page limit and the +1 lookahead preserves an exact continuation signal.
                    var remaining = request.Limit - rows.Length;
                    var wrapped = await projected
                        .Where(x => x.Id.CompareTo(request.AfterId.Value) <= 0)
                        .OrderBy(x => x.Id)
                        .Take(remaining + 1)
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);
                    hasMore = wrapped.Length > remaining;
                    rows = [.. rows, .. wrapped.Take(remaining)];
                    // With no remaining capacity this query is only a wrapped lookahead. The next page retains
                    // permission to perform the one bounded wrap and return the candidate instead of losing it behind
                    // the high-water mark.
                    wrappedPage = remaining > 0;
                }

                var storeNow =
                    rows.Length > 0
                        ? JobsStoreClock.AsInstant(rows[0].StoreNow)
                        : await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);

                return new CronFingerprintSweepPage
                {
                    StoreNow = storeNow,
                    SnapshotHighWatermarkId = highWatermark,
                    HasMore = hasMore,
                    Wrapped = wrappedPage,
                    Candidates =
                    [
                        .. rows.Select(x => new CronDispatchCandidate
                        {
                            CronJobId = x.Id,
                            FunctionName = x.Function,
                            Expression = x.Expression,
                            TimeZoneId = x.TimeZoneId,
                            ScheduleRevision = x.ScheduleRevision,
                            ReconciledThrough = x.ReconciledThrough,
                            NextDueAt = x.NextDueAt,
                            Retries = x.Retries,
                            RetryDelays = x.RetryDelays,
                            OnNodeDeath = x.OnNodeDeath,
                            MissedRunGraceSeconds = x.MissedRunGraceSeconds,
                            OnMissedRun = x.OnMissedRun,
                            EvaluationFingerprint = x.EvaluationFingerprint,
                            FingerprintFailureCount = x.FingerprintFailureCount,
                            FingerprintRetryAfter = x.FingerprintRetryAfter,
                        }),
                    ],
                };
            },
            cancellationToken
        );
    }

    public async Task<bool> DeferStaleFingerprintDefinitionAsync(
        CronFingerprintDeferRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(request.InitialDelay);
        Argument.IsGreaterThanOrEqualTo(request.MaximumDelay, request.InitialDelay);

        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return await AmbientTransaction
            .RunSuppressedAsync((self: this, request, cancellationToken), static state =>
                state.self._DeferStaleFingerprintDefinitionCoreAsync(state.request, state.cancellationToken)
            )
            .ConfigureAwait(false);
    }

    private async Task<bool> _DeferStaleFingerprintDefinitionCoreAsync(
        CronFingerprintDeferRequest request,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var definitions = dbContext.Set<CronJobEntity>();
        var current = await dbContext
            .RunCancellableStatementAsync(
                ct =>
                    definitions
                        .AsNoTracking()
                        .Where(x =>
                            x.Id == request.CronJobId
                            && !x.IsPaused
                            && x.ScheduleRevision == request.ExpectedScheduleRevision
                            && x.ReconciledThrough == request.ObservedReconciledThrough
                            && x.EvaluationFingerprint == request.ObservedEvaluationFingerprint
                        )
                        .Select(x => new { x.FingerprintFailureCount, StoreNow = DateTime.UtcNow })
                        .SingleOrDefaultAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (current is null)
        {
            return false;
        }

        var nextFailureCount = checked(current.FingerprintFailureCount + 1);
        var shift = Math.Min(nextFailureCount - 1, 30);
        var maxTicks = request.MaximumDelay.Ticks;
        var initialTicks = request.InitialDelay.Ticks;
        var delayTicks = initialTicks > (maxTicks >> shift) ? maxTicks : initialTicks << shift;
        var storeNow = JobsStoreClock.AsInstant(current.StoreNow);
        // Microsecond precision fits PostgreSQL timestamptz, SQL Server datetimeoffset(7), and SQLite without rounding
        // past year 9999 or mapping to PostgreSQL infinity.
        var maxDeferralInstant = new DateTimeOffset(9999, 12, 31, 23, 59, 59, 999, 999, TimeSpan.Zero);
        var maxRemainingTicks = Math.Max(0L, (maxDeferralInstant - storeNow).Ticks);
        var retryAfter = storeNow.AddTicks(Math.Min(delayTicks, maxRemainingTicks));
        var affected = await dbContext
            .RunCancellableStatementAsync(
                ct =>
                    definitions
                        .Where(x =>
                            x.Id == request.CronJobId
                            && !x.IsPaused
                            && x.ScheduleRevision == request.ExpectedScheduleRevision
                            && x.ReconciledThrough == request.ObservedReconciledThrough
                            && x.EvaluationFingerprint == request.ObservedEvaluationFingerprint
                            && x.FingerprintFailureCount == current.FingerprintFailureCount
                        )
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.FingerprintFailureCount, nextFailureCount)
                                    .SetProperty(x => x.FingerprintRetryAfter, retryAfter),
                            ct
                        ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return affected == 1;
    }

    public async Task<CronRecoveryResult?> ApplyCronRecoveryAsync(
        CronRecoveryRequest request,
        CancellationToken cancellationToken = default
    )
    {
        // One transaction, unlike the ordinary advance. The occurrence resolution and the watermark move must not
        // interleave: a crash between them would leave the backlog partly resolved with the watermark already past it,
        // and nothing to re-derive the remainder from. Safe here precisely because the recovery instant is a
        // caller-supplied store instant, so no database-clock expression is frozen at transaction open (a concern
        // that applies to clock EXPRESSIONS inside transactions, not transactions as such).
        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, CronRecoveryResult?>(
                DbContextFactory,
                async (attempt, _) =>
                {
                    var dbContext = attempt.DbContext;

                    var definitions = dbContext.Set<CronJobEntity>();
                    var initialRecoveredThrough = request.RecoveredThrough;
                    var initialNextDueAt = request.NextDueAt;
                    var fingerprint = request.EvaluationFingerprint;

                    var advanced = await definitions
                        .WhereScheduleAdvanceFenceHolds(
                            request.CronJobId,
                            request.ObservedReconciledThrough,
                            request.ObservedNextDueAt,
                            request.ExpectedScheduleRevision
                        )
                        .ExecuteUpdateAsync(
                            setter =>
                            {
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.ReconciledThrough, initialRecoveredThrough)
                                    .SetProperty(x => x.NextDueAt, initialNextDueAt);
                                setter.SetCronEvaluationFingerprint(fingerprint);
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (advanced == 0)
                    {
                        // Another node recovered this backlog first. Nothing was written; the transaction rolls back on
                        // dispose.
                        return null;
                    }

                    var occurrences = dbContext.Set<CronJobOccurrenceEntity>();
                    var cronJobId = request.CronJobId;
                    var window = CronRecoveryPlanner.GetInspectionWindow(request);
                    var windowStart = window.StartExclusive;
                    var windowEnd = window.EndInclusive;

                    // Every row in the missed window, whatever its state: the non-terminal ones are the policy's to
                    // resolve, and the terminal ones still matter because a terminal row occupying the earliest missed
                    // instant means that instant already ran and must not be materialized a second time.
                    //
                    // Projected through the SHARED accounting selector, the same one
                    // MaterializeCronScheduleOccurrenceAsync uses. Reading bare Status here is what let the two paths
                    // disagree — recovery treated every non-live row as occupying the instant while the native claim
                    // path re-materialized the identical row. It also keeps the raw status out of materialization, so a
                    // value written by a newer binary cannot throw here.
                    CronRecoveryPlan plan;
                    CronJobOccurrenceEntity? coalescedRun = null;
                    var preservedOccurrenceId = Guid.Empty;
                    var maxPlanAttempts = Math.Max(1, request.MissedInstants.Count + 1);

                    for (var planAttempt = 0; ; planAttempt++)
                    {
                        var inWindow = await occurrences
                            .AsNoTracking()
                            .Where(x =>
                                x.CronJobId == cronJobId && x.ScheduledAt > windowStart && x.ScheduledAt <= windowEnd
                            )
                            .Select(CronOccurrenceAccounting.InstantViewSelector())
                            .ToArrayAsync(cancellationToken)
                            .ConfigureAwait(false);

                        // The decision itself is storage-agnostic and shared with every other provider. What remains
                        // below is this backend's mechanics: fenced writes inside the transaction already open.
                        plan = CronRecoveryPlanner.CreatePlan(request, inWindow);
                        var retryAfterCreateConflict = false;

                        foreach (var step in plan.RunSteps)
                        {
                            var stepInstant = step.ScheduledAt;

                            if (step.Kind is CronRecoveryRunStepKind.Create)
                            {
                                var candidateRun = new CronJobOccurrenceEntity
                                {
                                    Id = step.OccurrenceId,
                                    CronJobId = cronJobId,
                                    Status = JobStatus.Idle,
                                    ScheduledAt = stepInstant,
                                    RecoveredFrom = stepInstant,
                                    OnNodeDeath = request.OnNodeDeath,
                                    CreatedAt = request.AuditAt,
                                    UpdatedAt = request.AuditAt,
                                };

                                var definition = await dbContext
                                    .Set<CronJobEntity>()
                                    .AsNoTracking()
                                    .SingleAsync(x => x.Id == cronJobId, cancellationToken)
                                    .ConfigureAwait(false);
                                candidateRun.SnapshotContract(definition);

                                if (
                                    await _TryInsertCronOccurrenceInTransactionAsync(
                                            attempt,
                                            candidateRun,
                                            "jobs_cron_recovery_insert",
                                            cancellationToken
                                        )
                                        .ConfigureAwait(false)
                                )
                                {
                                    coalescedRun = candidateRun;
                                    preservedOccurrenceId = candidateRun.Id;
                                    break;
                                }

                                // A concurrent RunNow or occurrence insert committed a live row at stepInstant after
                                // the unlocked window read. Re-read and re-plan so an Idle/Queued row is repurposed
                                // and an executing row steps recovery forward to the next missed instant.
                                retryAfterCreateConflict = planAttempt + 1 < maxPlanAttempts;
                                break;
                            }

                            // Revoking the lease is the whole mechanism. The claim path's in-progress transition is
                            // fenced on the claim's generation, so a prior owner that was holding this row simply fails
                            // that fence and drops it — no new machinery, and no cost on the normal execution path.
                            //
                            // The status predicate makes this a CAS rather than a blind write: the window read above
                            // takes no lock, so the row can begin executing between the read and this statement. Zero
                            // rows affected means exactly that — the instant is now accounted for, and the walk moves
                            // on to the planner's next step.
                            var candidateId = step.OccurrenceId;
                            var repurposed = await occurrences
                                .Where(x =>
                                    x.Id == candidateId && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                                )
                                .ExecuteUpdateAsync(
                                    setter =>
                                        setter
                                            .SetChangedAt()
                                            .SetProperty(x => x.Status, JobStatus.Idle)
                                            .EndLease(RowLeaseState.Revoked)
                                            .SetProperty(x => x.RecoveredFrom, stepInstant)
                                            .SetProperty(x => x.UpdatedAt, request.AuditAt),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            if (repurposed == 0)
                            {
                                continue;
                            }

                            preservedOccurrenceId = candidateId;
                            coalescedRun = await occurrences
                                .AsNoTracking()
                                .Include(x => x.CronJob)
                                .SingleAsync(x => x.Id == candidateId, cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        }

                        if (!retryAfterCreateConflict)
                        {
                            break;
                        }
                    }

                    // Everything else not yet executing in the window is retired: under skip because nothing may run,
                    // under coalesce because the single coalesced run already stands in for the whole backlog. Which
                    // window that is — the full recovery span, or only a saturated page's examined prefix — is the
                    // planner's call, not this provider's.
                    var resolution = coalescedRun is null ? plan.WhenNoRunEstablished : plan.WhenRunEstablished;
                    var resolutionStart = resolution.RetireFromExclusive;
                    var resolutionEnd = resolution.RetireThroughInclusive;
                    var toSkip = await occurrences
                        .AsNoTracking()
                        .Where(x =>
                            x.CronJobId == cronJobId
                            && x.ScheduledAt > resolutionStart
                            && x.ScheduledAt <= resolutionEnd
                            && x.Id != preservedOccurrenceId
                            && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                        )
                        .Select(x => x.Id)
                        .ToArrayAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var skippedCount = 0;

                    if (toSkip.Length > 0)
                    {
                        // Same CAS discipline as the repurpose: a row that began executing since the unlocked window
                        // read fails the status predicate and is left alone rather than blindly stamped Skipped over a
                        // running execution.
                        skippedCount = await occurrences
                            .Where(x =>
                                toSkip.Contains(x.Id) && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                            )
                            .ExecuteUpdateAsync(
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .SetProperty(x => x.Status, JobStatus.Skipped)
                                        .EndLease(RowLeaseState.Revoked)
                                        .SetProperty(x => x.ExecutedAt, request.AuditAt)
                                        .SetProperty(x => x.UpdatedAt, request.AuditAt)
                                        .SetProperty(
                                            x => x.SkippedReason,
                                            "Cron occurrence missed and resolved by recovery"
                                        )
                                        // Recovery resolves the backlog: the single coalesced run (or, under Skip,
                                        // deliberate nothing) stands in for these instants, so they are accounted for.
                                        .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    CronJobOccurrenceEntity? overlapSkippedRun = null;

                    if (coalescedRun is not null)
                    {
                        // Overlap is judged only after the backlog is resolved, so rows this recovery just retired no
                        // longer count as unfinished; whatever still does — an execution already running, or a retry
                        // waiting to re-run — was started before this recovery and would overlap the coalesced run.
                        var runId = coalescedRun.Id;
                        var onOverlap = await definitions
                            .AsNoTracking()
                            .Where(x => x.Id == cronJobId)
                            .Select(x => x.OnOverlap)
                            .SingleAsync(cancellationToken)
                            .ConfigureAwait(false);

                        if (
                            CronOverlapRule.ForbidsOverlap(onOverlap)
                            && await occurrences
                                .Where(CronOverlapRule.UnfinishedOccurrenceOf(cronJobId))
                                .AnyAsync(x => x.Id != runId, cancellationToken)
                                .ConfigureAwait(false)
                        )
                        {
                            var skippedRun = await occurrences
                                .Where(x => x.Id == runId && x.Status == JobStatus.Idle)
                                .ExecuteUpdateAsync(
                                    setter =>
                                        setter
                                            .SetChangedAt()
                                            .SetProperty(x => x.Status, JobStatus.Skipped)
                                            .SetProperty(x => x.ExecutedAt, request.AuditAt)
                                            .SetProperty(x => x.UpdatedAt, request.AuditAt)
                                            .SetProperty(x => x.SkippedReason, CronOverlapRule.SkippedReason)
                                            // The run stood in for the backlog, so skipping it still accounts for its
                                            // instant: a later recovery must not replay what this one resolved.
                                            .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            if (skippedRun > 0)
                            {
                                overlapSkippedRun = coalescedRun;
                                coalescedRun = null;
                            }
                        }
                    }

                    var finalRecoveredThrough = resolution.ReconciledThrough;
                    var finalNextDueAt = resolution.NextDueAt;

                    // The fence above already wrote the full-recovery position, which is what WhenRunEstablished asks
                    // for. Only a resolution that differs from it — a saturated page confined to its examined prefix —
                    // needs a second write.
                    if (finalRecoveredThrough != initialRecoveredThrough || finalNextDueAt != initialNextDueAt)
                    {
                        await definitions
                            .Where(x => x.Id == cronJobId)
                            .ExecuteUpdateAsync(
                                setter =>
                                    setter
                                        .SetChangedAt()
                                        .SetProperty(x => x.ReconciledThrough, finalRecoveredThrough)
                                        .SetProperty(x => x.NextDueAt, finalNextDueAt),
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }

                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return new CronRecoveryResult
                    {
                        CoalescedRun = coalescedRun,
                        SkippedOccurrenceCount = skippedCount,
                        OverlapSkippedRun = overlapSkippedRun,
                        ReconciledThrough = finalRecoveredThrough,
                        NextDueAt = finalNextDueAt,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<CronDispatchCandidates?> GetEarliestCronDispatchCandidatesAsync(
        int limit,
        CronDispatchCandidateCursor? after = null,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var selectable = dbContext
                    .Set<CronJobEntity>()
                    .AsNoTracking()
                    .Where(x => !x.IsPaused && x.FingerprintRetryAfter == null)
                    .WhereDefinitionRunnable(RunFilter);

                if (after is { } cursor)
                {
                    var cursorNextDueAt = cursor.NextDueAt;
                    var cursorId = cursor.CronJobId;

                    // Seeks on the SAME (NextDueAt, Id) ordering the scan is sorted by, so a resumed read continues
                    // exactly where the previous one stopped and the range scan is still indexed. Applied here — BEFORE
                    // Take — is the whole point: filtering the truncated page instead would let a page of definitions
                    // the caller cannot use hide every healthy definition behind it, forever (#830). Guid ordering is
                    // the database's, matching the ORDER BY, so the two agree even where that ordering differs from the
                    // CLR's.
                    selectable = selectable.Where(x =>
                        x.NextDueAt > cursorNextDueAt
                        || (x.NextDueAt == cursorNextDueAt && x.Id.CompareTo(cursorId) > 0)
                    );
                }

                // One indexed range scan over (IsPaused, NextDueAt). The store instant rides along in the same
                // statement, so the caller's due-ness comparison is made against the server's clock rather than this
                // node's, with no extra round trip. Uncached by construction — the schedule position moves on every
                // advance.
                var rows = await selectable
                    .OrderBy(x => x.NextDueAt)
                    .ThenBy(x => x.Id)
                    .Take(limit)
                    .Select(x => new
                    {
                        x.Id,
                        x.Function,
                        x.Expression,
                        x.TimeZoneId,
                        x.ScheduleRevision,
                        x.ReconciledThrough,
                        x.NextDueAt,
                        x.Retries,
                        x.RetryDelays,
                        x.OnNodeDeath,
                        x.MissedRunGraceSeconds,
                        x.OnMissedRun,
                        x.EvaluationFingerprint,
                        StoreNow = DateTime.UtcNow,
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);

                if (rows.Length == 0)
                {
                    return null;
                }

                return new CronDispatchCandidates
                {
                    StoreNow = JobsStoreClock.AsInstant(rows[0].StoreNow),
                    Candidates =
                    [
                        .. rows.Select(x => new CronDispatchCandidate
                        {
                            CronJobId = x.Id,
                            FunctionName = x.Function,
                            Expression = x.Expression,
                            TimeZoneId = x.TimeZoneId,
                            ScheduleRevision = x.ScheduleRevision,
                            ReconciledThrough = x.ReconciledThrough,
                            NextDueAt = x.NextDueAt,
                            Retries = x.Retries,
                            RetryDelays = x.RetryDelays,
                            OnNodeDeath = x.OnNodeDeath,
                            MissedRunGraceSeconds = x.MissedRunGraceSeconds,
                            OnMissedRun = x.OnMissedRun,
                            EvaluationFingerprint = x.EvaluationFingerprint,
                        }),
                    ],
                };
            },
            cancellationToken
        );
    }

    public Task<CronScheduleAdvanceResult?> AdvanceCronScheduleAsync(
        CronScheduleAdvance advance,
        CancellationToken cancellationToken = default
    )
    {
        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return AmbientTransaction.RunSuppressedAsync((self: this, advance, cancellationToken), static state =>
            state.self._AdvanceCronScheduleCoreAsync(state.advance, state.cancellationToken)
        );
    }

    private async Task<CronScheduleAdvanceResult?> _AdvanceCronScheduleCoreAsync(
        CronScheduleAdvance advance,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var definitions = dbContext.Set<CronJobEntity>();

        var fenced = definitions.WhereScheduleAdvanceFenceHolds(
            advance.CronJobId,
            advance.ObservedReconciledThrough,
            advance.ObservedNextDueAt,
            advance.ExpectedScheduleRevision
        );

        if (advance.RequireProjectionDue)
        {
            fenced = fenced.WhereProjectionIsDueUsingDatabaseClock();
        }

        // AUTOCOMMIT BY CONSTRUCTION — do not wrap this in an explicit transaction. The due-ness arm of the fence and
        // the store instant returned below are both server-clock reads, and PostgreSQL's now() is TRANSACTION-START
        // time: inside a transaction the comparison and the returned instant would both be stale by the transaction's
        // age, so a definition would look due (or not) as of when the transaction opened rather than now. See the
        // class-level lease-clock note above.
        //
        // A single UPDATE needs no transaction to be atomic, and the watermark equality in the fence is a value CAS —
        // so a losing racer matches zero rows, returns null, and leaves nothing to roll back. Atomicity with the
        // occurrence work that accompanies an advance is provided by self-healing rather than by this statement: a
        // crash in between leaves a watermark with no occurrence, and the next wake re-derives the projection from the
        // persisted watermark and materializes it, idempotently against the filtered uniqueness index.
        var affected = await dbContext
            .RunCancellableStatementAsync(
                ct => fenced.ExecuteUpdateAsync(setter => setter.SetCronSchedulePosition(advance), ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (affected == 0)
        {
            return null;
        }

        // Read the committed values back instead of echoing the request, so the caller sees exactly what the
        // store decided: both providers truncate to their column precision. DateTime.UtcNow in this projection is
        // translated to server time, which is how the store's clock reaches the caller without a scalar clock query
        // and without hijacking UpdatedAt — that column is observational time and stays on the injected TimeProvider.
        var committed = await dbContext
            .RunCancellableStatementAsync(
                ct =>
                    definitions
                        .AsNoTracking()
                        .Where(x => x.Id == advance.CronJobId)
                        .Select(x => new
                        {
                            x.ReconciledThrough,
                            x.NextDueAt,
                            StoreNow = DateTime.UtcNow,
                        })
                        .SingleOrDefaultAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        // The definition can be deleted between the advance and this read-back. That is the same "this advance no
        // longer applies" outcome a lost fence produces, so report it the same way rather than throwing out of the
        // scheduler's poll.
        if (committed is null)
        {
            return null;
        }

        // Deliberately NOT invalidating the cron-expressions cache: its projection
        // (MappingExtensions.ForCronJobExpressions) carries no schedule-position field, so it cannot serve a stale
        // watermark, and dropping the entry on every advance would evict it on every scheduler tick — the opposite of
        // why it exists. Any future field added to that projection must revisit this.
        return new CronScheduleAdvanceResult
        {
            ReconciledThrough = committed.ReconciledThrough,
            NextDueAt = committed.NextDueAt,
            StoreNow = JobsStoreClock.AsInstant(committed.StoreNow),
        };
    }

    public async Task<CronScheduleMaterializationResult> MaterializeCronScheduleOccurrenceAsync(
        CronScheduleMaterialization materialization,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var advance = materialization.Advance;

        Argument.IsTrue(
            materialization.ScheduledAt == advance.ReconciledThrough,
            "The occurrence instant must equal the schedule position's reconciled-through instant.",
            nameof(materialization)
        );
        Argument.IsTrue(
            materialization.ScheduledAt == advance.ObservedNextDueAt,
            "The occurrence instant must equal the observed projection it materializes.",
            nameof(materialization)
        );

        // Authorize due-ness in autocommit before opening the atomic write transaction. PostgreSQL translates
        // DateTime.UtcNow to now(), whose value is frozen at transaction start; evaluating it here gives the current
        // statement clock and avoids a row-lock wait making a newly due projection look future. Time is monotonic, and
        // the transaction below repeats every position/revision/projection fence, so an authorized projection cannot
        // become "not due" while a competitor can only turn the later write into LostFence.
        var eligibility = await ExecuteReadWithDeadlockRetryAsync(
                (eligibilityContext, ct) =>
                    eligibilityContext
                        .Set<CronJobEntity>()
                        .AsNoTracking()
                        .WhereScheduleAdvanceFenceHolds(
                            advance.CronJobId,
                            advance.ObservedReconciledThrough,
                            advance.ObservedNextDueAt,
                            advance.ExpectedScheduleRevision
                        )
                        .Select(x => new { IsDue = x.NextDueAt <= DateTime.UtcNow, StoreNow = DateTime.UtcNow })
                        .SingleOrDefaultAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (eligibility is null)
        {
            return new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.LostFence };
        }

        if (!eligibility.IsDue)
        {
            return new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.NotDue };
        }

        return await JobsStoreTransaction
            .ExecuteAsync<TDbContext, CronScheduleMaterializationResult>(
                DbContextFactory,
                async (attempt, _) =>
                {
                    var dbContext = attempt.DbContext;
                    var definitions = dbContext.Set<CronJobEntity>();

                    // The fenced UPDATE is deliberately first: its row lock is held through commit and is the
                    // per-definition mutex for every conforming materializer. Read committed therefore gives one winner
                    // without PostgreSQL's expected serialization aborts, while occurrence arbitration and the position
                    // remain one transaction. The due decision above is safe to omit here because it was already true
                    // and the repeated exact-position fence rejects every intervening definition transition.

                    var fenced = definitions.WhereScheduleAdvanceFenceHolds(
                        advance.CronJobId,
                        advance.ObservedReconciledThrough,
                        advance.ObservedNextDueAt,
                        advance.ExpectedScheduleRevision
                    );

                    var affected = await fenced
                        .ExecuteUpdateAsync(setter => setter.SetCronSchedulePosition(advance), cancellationToken)
                        .ConfigureAwait(false);

                    if (affected == 0)
                    {
                        return new CronScheduleMaterializationResult
                        {
                            Outcome = CronScheduleMaterializationOutcome.LostFence,
                        };
                    }

                    var committedDefinition = await definitions
                        .AsNoTracking()
                        .Where(x => x.Id == advance.CronJobId)
                        .SingleAsync(cancellationToken)
                        .ConfigureAwait(false);

                    var occurrences = dbContext.Set<CronJobOccurrenceEntity>();

                    // KTD1c: every row at the instant, projected through the SHARED accounting selector that
                    // ApplyCronRecoveryAsync also uses, so the two paths cannot reach opposite verdicts about one row.
                    // All rows rather than the first, because accounting is an aggregate: several rows may share an
                    // instant (the filtered unique index constrains only the live ones), and any single accounting row
                    // takes it. The raw status is never materialized, so a value written by a newer binary fails closed
                    // instead of throwing.
                    Guid occurrenceId = Guid.Empty;
                    DateTimeOffset occurrenceCreatedAt = default;
                    CronScheduleMaterializationOutcome outcome = default;

                    for (var materializeAttempt = 0; ; materializeAttempt++)
                    {
                        var rowsAtInstant = await occurrences
                            .AsNoTracking()
                            .Where(x =>
                                x.CronJobId == advance.CronJobId && x.ScheduledAt == materialization.ScheduledAt
                            )
                            .Select(CronOccurrenceAccounting.InstantViewSelector())
                            .ToArrayAsync(cancellationToken)
                            .ConfigureAwait(false);

                        // Live-first, then CreatedAt/Id: ordering by CreatedAt alone lets an older terminal row mask a
                        // live one sharing the instant and report the wrong occurrence identity to the dispatcher.
                        var existing = rowsAtInstant
                            .OrderBy(CronOccurrenceAccounting.LiveFirstRank)
                            .ThenBy(x => x.CreatedAt)
                            .ThenBy(x => x.Id)
                            .FirstOrDefault();

                        if (!CronOccurrenceAccounting.IsInstantAccountedFor(rowsAtInstant))
                        {
                            // Nothing here accounts for the instant — either no row at all, or only rows a seeding
                            // migration retired without a replacement. Both owe the fire, so both materialize. The
                            // definition row lock taken by the fenced update above is also what makes the overlap check
                            // sound: no other scheduled occurrence of this definition can be created until this
                            // transaction ends.
                            var skipForOverlap =
                                CronOverlapRule.ForbidsOverlap(committedDefinition.OnOverlap)
                                && await occurrences
                                    .AnyAsync(
                                        CronOverlapRule.UnfinishedOccurrenceOf(advance.CronJobId),
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false);

                            var now = TimeProvider.GetUtcNow();
                            var created = new CronJobOccurrenceEntity
                            {
                                Id = GuidGenerator.Create(),
                                CronJobId = advance.CronJobId,
                                ScheduledAt = materialization.ScheduledAt,
                                Status = skipForOverlap ? JobStatus.Skipped : JobStatus.Idle,
                                OnNodeDeath = committedDefinition.OnNodeDeath,
                                CreatedAt = now,
                                UpdatedAt = now,
                            };

                            if (skipForOverlap)
                            {
                                // A durable skipped row, not just a moved watermark: the instant is visibly accounted
                                // for, so neither recovery nor a claim-time insert fires it later, and the dashboard
                                // shows why it did not run.
                                created.ExecutedAt = now;
                                created.SkippedReason = CronOverlapRule.SkippedReason;
                                created.Disposition = CronOccurrenceDisposition.Accounted;
                            }

                            created.SnapshotContract(committedDefinition);
                            if (
                                await _TryInsertCronOccurrenceInTransactionAsync(
                                        attempt,
                                        created,
                                        "jobs_cron_materialize_insert",
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false)
                            )
                            {
                                occurrenceId = created.Id;
                                occurrenceCreatedAt = created.CreatedAt;
                                outcome = skipForOverlap
                                    ? CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap
                                    : CronScheduleMaterializationOutcome.OccurrenceCreated;
                                break;
                            }

                            // Another writer inserted a live occurrence at this instant after our unlocked read; re-read
                            // to resolve against the committed row.
                            if (materializeAttempt == 0)
                            {
                                continue;
                            }

                            throw new InvalidOperationException(
                                $"Could not materialize cron occurrence for definition '{advance.CronJobId}' at '{materialization.ScheduledAt:O}' after concurrent unique conflicts."
                            );
                        }

                        occurrenceId = existing!.Id;
                        occurrenceCreatedAt = existing.CreatedAt;
                        outcome = existing.IsLive
                            ? CronScheduleMaterializationOutcome.OccurrenceExists
                            : CronScheduleMaterializationOutcome.OccurrenceAlreadyTerminal;

                        // A live row created ahead of its instant has not been judged for overlap yet; judge it now,
                        // when due. Only a still-idle row is retired: one already claimed or running has started and is
                        // left alone.
                        var existingId = existing.Id;
                        if (
                            existing.IsLive
                            && CronOverlapRule.ForbidsOverlap(committedDefinition.OnOverlap)
                            && await occurrences
                                .Where(CronOverlapRule.UnfinishedOccurrenceOf(advance.CronJobId))
                                .AnyAsync(x => x.Id != existingId, cancellationToken)
                                .ConfigureAwait(false)
                        )
                        {
                            var skippedAt = TimeProvider.GetUtcNow();
                            var retired = await occurrences
                                .Where(x => x.Id == existingId && x.Status == JobStatus.Idle)
                                .ExecuteUpdateAsync(
                                    setter =>
                                        setter
                                            .SetChangedAt()
                                            .SetProperty(x => x.Status, JobStatus.Skipped)
                                            .EndLease(RowLeaseState.Revoked)
                                            .SetProperty(x => x.ExecutedAt, skippedAt)
                                            .SetProperty(x => x.UpdatedAt, skippedAt)
                                            .SetProperty(x => x.SkippedReason, CronOverlapRule.SkippedReason)
                                            .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted),
                                    cancellationToken
                                )
                                .ConfigureAwait(false);

                            if (retired > 0)
                            {
                                outcome = CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap;
                            }
                        }

                        break;
                    }

                    await attempt.CommitAsync(cancellationToken).ConfigureAwait(false);

                    return new CronScheduleMaterializationResult
                    {
                        Outcome = outcome,
                        SchedulePosition = new CronScheduleAdvanceResult
                        {
                            ReconciledThrough = committedDefinition.ReconciledThrough,
                            NextDueAt = committedDefinition.NextDueAt,
                            StoreNow = JobsStoreClock.AsInstant(eligibility.StoreNow),
                        },
                        OccurrenceId = occurrenceId,
                        OccurrenceCreatedAt = occurrenceCreatedAt,
                        OnNodeDeath = committedDefinition.OnNodeDeath,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<bool> _TryInsertCronOccurrenceInTransactionAsync(
        JobsStoreTransactionAttempt<TDbContext> attempt,
        CronJobOccurrenceEntity occurrence,
        string savepointName,
        CancellationToken cancellationToken
    )
    {
        var dbContext = attempt.DbContext;
        await dbContext.Set<CronJobOccurrenceEntity>().AddAsync(occurrence, cancellationToken).ConfigureAwait(false);

        // Guard single-row SaveChanges with an explicit savepoint so a PostgreSQL unique violation never leaves the
        // surrounding recovery/materialization transaction aborted.
        var useSavepoint = attempt.Transaction.SupportsSavepoints;
        if (useSavepoint)
        {
            await attempt.Transaction.CreateSavepointAsync(savepointName, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await dbContext.SaveChangesAndStampAsync(cancellationToken).ConfigureAwait(false);
            if (useSavepoint)
            {
                await attempt.Transaction.ReleaseSavepointAsync(savepointName, cancellationToken).ConfigureAwait(false);
            }

            dbContext.Entry(occurrence).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException ex) when (RelationalFaults.IsUniqueViolation(ex))
        {
            if (useSavepoint)
            {
                await attempt
                    .Transaction.RollbackToSavepointAsync(savepointName, cancellationToken)
                    .ConfigureAwait(false);
                await attempt.Transaction.ReleaseSavepointAsync(savepointName, cancellationToken).ConfigureAwait(false);
            }

            dbContext.Entry(occurrence).State = EntityState.Detached;
            return false;
        }
    }

    #endregion

    #region Core_Cron_TickerOccurrence_Methods

    public async Task<int> UpdateCronJobOccurrenceAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken
    )
    {
        // Completion fence (see UpdateTimeJobAsync).
        if (functionContext.ClaimedRow is not { } row)
        {
            return 0;
        }

        Task<ClaimedWriteOutcome> write(TDbContext dbContext, CancellationToken ct) =>
            JobsClaimedWrite.ApplyAsync(
                JobsLeaseRows.CronOccurrences(dbContext),
                dbContext,
                row,
                functionContext,
                MappingExtensions.CronOccurrenceWrite(dbContext, functionContext),
                ct
            );

        var endedAttempt = _EndedAttempt(functionContext);
        var isSuccessSettlement =
            functionContext.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && functionContext.Status is JobStatus.Succeeded or JobStatus.DueDone;
        var needsAttempt = endedAttempt is not null && AttemptsMapped<CronJobOccurrenceAttemptEntity>();
        var needsValues = isSuccessSettlement && JobValuesMapped();

        if (needsAttempt || needsValues)
        {
            return await ExecuteTransactionWithDeadlockRetryAsync(
                    async (attempt, markCommitStarted, ct) =>
                    {
                        var outcome = await write(attempt.DbContext, ct).ConfigureAwait(false);
                        if (outcome == ClaimedWriteOutcome.Rejected)
                        {
                            return 0;
                        }

                        if (outcome == ClaimedWriteOutcome.Applied)
                        {
                            if (needsAttempt)
                            {
                                await JobsAttemptLedger
                                    .CloseAsync<CronJobOccurrenceAttemptEntity>(
                                        attempt.DbContext,
                                        [(functionContext.JobId, functionContext.ClaimOwner)],
                                        endedAttempt!,
                                        insertWhenMissing: true,
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            if (needsValues)
                            {
                                await ApplySuccessValuesAsync(
                                        attempt.DbContext,
                                        JobValueOwnerKind.CronJobOccurrence,
                                        functionContext.JobId,
                                        pendingStepResult: null,
                                        ct
                                    )
                                    .ConfigureAwait(false);
                            }

                            markCommitStarted();
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                        }

                        return 1;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await _ExecuteAutonomousWithDeadlockRetryAsync(
                async (dbContext, ct) =>
                    await write(dbContext, ct).ConfigureAwait(false) != ClaimedWriteOutcome.Rejected ? 1 : 0,
                maxDuration: null,
                includeSerializationConflict: false,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public IAsyncEnumerable<CronJobOccurrenceEntity> QueueTimedOutCronJobOccurrencesAsync(
        CancellationToken cancellationToken = default
    )
    {
        return _ClaimOutsideCallerScopeAsync(
            claimStrategy.ClaimTimedOutCronJobOccurrencesAsync(cancellationToken),
            cancellationToken
        );
    }

    public async Task<JobReclaimCounts> ReleaseDeadNodeOccurrenceResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        // Cancellation is honored only until the reclaim starts; its writes then run to completion.
        cancellationToken.ThrowIfCancellationRequested();

        // #316 clock-skew: InProgress lease-deferral arms judge the lease deadline by the DB clock (see
        // ReleaseDeadNodeTimeJobResourcesAsync).

        // See ReleaseDeadNodeTimeJobResourcesAsync: strict WhereOwnedBy, one transaction so a crash between the
        // writes can't leave a half-reclaimed row, and CancellationToken.None for the reclaim writes.
        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    // Per-policy dead-node transition (#315, #316) — mirrors ReleaseDeadNodeTimeJobResourcesAsync.
                    // Idle/Queued reclaimed immediately; InProgress arms defer to the lease deadline so a
                    // still-leased running occurrence survives a membership blip and is recovered by the stalled-lease
                    // reclaim once its lease lapses. Split by attempt state: only the started (InProgress) Retry arm
                    // consumes a retry-budget unit.
                    var releasedNotStarted = await dbContext
                        .Set<CronJobOccurrenceEntity>()
                        .WhereOwnedBy(instanceIdentifier)
                        .Where(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued)
                        .ExecuteUpdateAsync(
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.Status, JobStatus.Idle)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);

                    var releasedInterrupted = await _MoveRunningRowsAsync<
                        CronJobOccurrenceEntity,
                        CronJobOccurrenceAttemptEntity
                    >(
                            dbContext,
                            dbContext
                                .Set<CronJobOccurrenceEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Retry)
                                .WhereLeaseExpiredUsingDatabaseClock(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.Status, JobStatus.Idle)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(JobAttemptOutcome.Lost, _NodeNotAliveReason),
                            chargeAttemptInFlight: true
                        )
                        .ConfigureAwait(false);

                    var released = releasedNotStarted + releasedInterrupted;

                    var failed = await _MoveRunningRowsAsync<CronJobOccurrenceEntity, CronJobOccurrenceAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<CronJobOccurrenceEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x =>
                                    x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.MarkFailed
                                )
                                .WhereLeaseExpiredUsingDatabaseClock(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Failed)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.ExceptionMessage, _NodeNotAliveReason)
                                    .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.NodeNotAlive)
                                    .SetProperty(x => x.ExecutedAt, _ => DateTime.UtcNow)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                _NodeNotAliveReason,
                                JobFailureFingerprints.NodeNotAlive
                            )
                        )
                        .ConfigureAwait(false);

                    var skipped = await _MoveRunningRowsAsync<CronJobOccurrenceEntity, CronJobOccurrenceAttemptEntity>(
                            dbContext,
                            dbContext
                                .Set<CronJobOccurrenceEntity>()
                                .WhereOwnedBy(instanceIdentifier)
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Skip)
                                .WhereLeaseExpiredUsingDatabaseClock(),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Skipped)
                                    .EndLease(RowLeaseState.Revoked)
                                    .SetProperty(x => x.SkippedReason, _NodeNotAliveReason)
                                    // KTD1b: the occurrence never executed, but re-running it is the reclaim/recovery
                                    // path's job. Materializing a fresh row at the same instant would race that path,
                                    // so the dead owner's row still accounts for its instant.
                                    .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted)
                                    .SetProperty(x => x.ExecutedAt, _ => DateTime.UtcNow)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(JobAttemptOutcome.Skipped, _NodeNotAliveReason)
                        )
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return new JobReclaimCounts
                    {
                        Released = released,
                        MarkedFailed = failed,
                        Skipped = skipped,
                    };
                },
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    public Task<bool> UpdateCronJobOccurrenceProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        // A handler may report progress inside its own TransactionScope, whose rollback must not undo the report.
        return AmbientTransaction.RunSuppressedAsync(
            (self: this, row, progress, cancellationToken),
            static async state =>
            {
                await using var dbContext = await state
                    .self.DbContextFactory.CreateDbContextAsync(state.cancellationToken)
                    .ConfigureAwait(false);

                return await JobsClaimedWrite
                    .WriteRunningAsync(
                        JobsLeaseRows.CronOccurrences(dbContext),
                        dbContext,
                        state.row,
                        _ProgressWrite(JobsRowSet.For<CronJobOccurrenceEntity>(dbContext), state.progress),
                        state.cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        );
    }

    public Task<JobLeaseRenewalResult> RenewCronJobOccurrenceLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        // The cron mirror of RenewTimeJobLeaseAsync.
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        return _ExecuteLeaseRenewalWithDeadlockRetryAsync(
            (dbContext, ct) =>
            {
                if (!_IsLiveOwner(claimOwner))
                {
                    return Task.FromResult(JobLeaseRenewalResult.Lost);
                }

                return JobsClaimedWrite.RenewRunningAsync<CronJobOccurrenceEntity>(
                    JobsSqlDialects.Resolve(dbContext),
                    dbContext,
                    row,
                    LeaseDuration,
                    readCancellation: false,
                    ct
                );
            },
            cancellationToken
        );
    }

    public async Task<JobReclaimCounts> ReclaimStalledCronJobOccurrencesAsync(
        CancellationToken cancellationToken = default
    )
    {
        // #316 — cron mirror of ReclaimStalledTimeJobsAsync. Reclaim lapsed-lease InProgress occurrences on any node.

        // #316 clock-skew: lease-expiry is decided by the DB clock, never the reclaiming node's TimeProvider.

        return await ExecuteTransactionWithDeadlockRetryAsync(
                async (attempt, markCommitStarted, _) =>
                {
                    var dbContext = attempt.DbContext;

                    var set = dbContext.Set<CronJobOccurrenceEntity>();

                    // Reclaim writes under CancellationToken.None (see ReclaimStalledTimeJobsAsync). The Retry arm
                    // increments RetryCount — a lapsed-lease InProgress occurrence is a started attempt that was lost,
                    // and it consumes one retry-budget unit (see ReclaimStalledTimeJobsAsync for the crash-loop
                    // rationale).
                    var released = await _MoveRunningRowsAsync<CronJobOccurrenceEntity, CronJobOccurrenceAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Retry),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.Status, JobStatus.Idle)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(JobAttemptOutcome.Lost, _LeaseLapsedReason),
                            chargeAttemptInFlight: true
                        )
                        .ConfigureAwait(false);

                    var failed = await _MoveRunningRowsAsync<CronJobOccurrenceEntity, CronJobOccurrenceAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x =>
                                    x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.MarkFailed
                                ),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Failed)
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.ExceptionMessage, _LeaseLapsedReason)
                                    .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.LeaseLapsed)
                                    .SetProperty(x => x.ExecutedAt, _ => DateTime.UtcNow)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                _LeaseLapsedReason,
                                JobFailureFingerprints.LeaseLapsed
                            )
                        )
                        .ConfigureAwait(false);

                    var skipped = await _MoveRunningRowsAsync<CronJobOccurrenceEntity, CronJobOccurrenceAttemptEntity>(
                            dbContext,
                            set.WhereLeaseExpiredUsingDatabaseClock()
                                .Where(x => x.Status == JobStatus.InProgress && x.OnNodeDeath == NodeDeathPolicy.Skip),
                            setter =>
                                setter
                                    .SetChangedAt()
                                    .SetProperty(x => x.Status, JobStatus.Skipped)
                                    .EndLease(RowLeaseState.Abandoned)
                                    .SetProperty(x => x.SkippedReason, _LeaseLapsedReason)
                                    // An ordinary retirement: the instant is spent and nothing owes it a replacement.
                                    .SetProperty(x => x.Disposition, CronOccurrenceDisposition.Accounted)
                                    .SetProperty(x => x.ExecutedAt, _ => DateTime.UtcNow)
                                    .SetProperty(x => x.UpdatedAt, _ => DateTime.UtcNow),
                            StoreAttemptEnd(JobAttemptOutcome.Skipped, _LeaseLapsedReason)
                        )
                        .ConfigureAwait(false);

                    markCommitStarted();
                    await attempt.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                    return new JobReclaimCounts
                    {
                        Released = released,
                        MarkedFailed = failed,
                        Skipped = skipped,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task ReleaseAcquiredCronJobOccurrencesAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return;
        }

        await _ReleaseAcquiredAsync(
                rows,
                static context => JobsLeaseRows.CronOccurrences(context),
                static (context, ids) =>
                    context
                        .Set<CronJobOccurrenceEntity>()
                        .AsNoTracking()
                        .Where(x => ((IEnumerable<Guid>)ids).Contains(x.Id) && x.Status == JobStatus.Queued)
                        .Select(x => x.Id),
                static context => JobsRowSet.For<CronJobOccurrenceEntity>(context),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The cron graceful-stop writes follow the time-job ones above, without a due instant to move.
    public async Task<int> ReleaseInProgressCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // As for a time job: the handler never started, so an open attempt closes and none is inserted.
        return await _EndInterruptedCronOccurrenceAsync(
                row,
                NodeDeathPolicy.Retry,
                reason: null,
                closeAttempt: _ => StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
                insertAttemptWhenMissing: false
            )
            .ConfigureAwait(false);
    }

    public async Task<int> SettleInterruptedCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(reason);
        cancellationToken.ThrowIfCancellationRequested();

        return await _EndInterruptedCronOccurrenceAsync(
                row,
                policy: null,
                reason,
                closeAttempt: settled => _SettledAttemptEnd(settled, reason),
                insertAttemptWhenMissing: true
            )
            .ConfigureAwait(false);
    }

    // See _EndInterruptedTimeJobAsync.
    private async Task<int> _EndInterruptedCronOccurrenceAsync(
        FencedRow<Guid> row,
        NodeDeathPolicy? policy,
        string? reason,
        Func<JobStatus, JobAttemptEnd> closeAttempt,
        bool insertAttemptWhenMissing
    )
    {
        string? holder = null;
        var settled = JobStatus.Idle;

        async Task<int> write(TDbContext dbContext, CancellationToken ct)
        {
            var running = await dbContext
                .Set<CronJobOccurrenceEntity>()
                .AsNoTracking()
                .Where(x => x.Id == row.Key && x.Lease.Generation == row.Generation && x.Status == JobStatus.InProgress)
                .Select(x => new { x.OnNodeDeath, x.Lease.Holder })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (running is null)
            {
                return 0;
            }

            holder = running.Holder;
            var effective = policy ?? running.OnNodeDeath;
            settled = _InterruptedStatus(effective);
            var set = JobsRowSet.For<CronJobOccurrenceEntity>(dbContext);

            if (effective == NodeDeathPolicy.Skip)
            {
                // As in the dead-node sweep: a skipped row still accounts for its instant, so recovery never
                // materializes a second occurrence at the same time.
                set.Value(nameof(CronJobOccurrenceEntity.Disposition), CronOccurrenceDisposition.Accounted);
            }
            else if (effective == NodeDeathPolicy.MarkFailed)
            {
                set.Value(
                    nameof(CronJobOccurrenceEntity.FailureFingerprint),
                    JobFailureFingerprints.InterruptedByShutdown
                );
            }

            var actualStatus = await JobsClaimedWrite
                .EndInterruptedAsync<CronJobOccurrenceEntity>(
                    JobsLeaseRows.CronOccurrences(dbContext),
                    dbContext,
                    row,
                    effective,
                    set,
                    reason ?? string.Empty,
                    retryAfter: null,
                    settleCancelledWorkflowOrGroup: false,
                    ct
                )
                .ConfigureAwait(false);

            return actualStatus is not null ? 1 : 0;
        }

        return await _WriteEndingAttemptAsync<CronJobOccurrenceAttemptEntity>(
                write,
                (dbContext, ct) =>
                    JobsAttemptLedger.CloseAsync<CronJobOccurrenceAttemptEntity>(
                        dbContext,
                        [(row.Key, holder)],
                        closeAttempt(settled),
                        insertAttemptWhenMissing,
                        ct
                    ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    // Cron-occurrence creation is intentionally NOT guarded by a coarse 'jobs.cron-occurrence-creation'
    // distributed lock. First creation is deduplicated by (ScheduledAt, CronJobId); requeues of known occurrences
    // update by id. Storage-level dedup is the correctness boundary here. A coarse lock would only serialize
    // independent occurrences for no benefit. Revisit only if evidence shows storage dedup is insufficient.
    public IAsyncEnumerable<CronJobOccurrenceEntity> QueueCronJobOccurrencesAsync(
        (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        return _ClaimOutsideCallerScopeAsync(
            claimStrategy.ClaimCronJobOccurrencesAsync(cronJobOccurrences, cancellationToken),
            cancellationToken
        );
    }

    public Task<CronJobOccurrenceEntity> GetEarliestAvailableCronOccurrenceAsync(
        Guid[] ids,
        CancellationToken cancellationToken = default
    )
    {
        // A node without an owner identity cannot claim, so it has nothing to peek for.
        if (!OwnerIdentity.TryGetStampOwner(out _))
        {
            return Task.FromResult<CronJobOccurrenceEntity>(null!);
        }

        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                string[] saturated = ClusterConcurrency.HasLimits
                    ? await JobsClusterClaim.SaturatedAsync(dbContext, ClusterConcurrency, ct).ConfigureAwait(false)
                    : [];

                var peekable = JobsSqlDialects.SkippingLocked<CronJobOccurrenceEntity>(dbContext);
                if (saturated.Length != 0)
                {
                    peekable = peekable.Where(x => !saturated.Contains(x.Function));
                }

                // Match GetEarliestTimeJobsAsync: start the 1-second main scheduler window at the earlier of the
                // database clock and the node clock so a node leading the database does not miss due occurrences.
                var nodeWindowStart = TimeProvider.GetUtcNow().UtcDateTime.AddSeconds(-1);

                var occurrence = await peekable
                    // An empty id set searches every definition, per the interface contract and the in-memory provider.
                    // The scheduler relies on that: it no longer enumerates all definitions to build this filter, so
                    // passing the full id set would reintroduce exactly the load-everything read the projection path
                    // removed. The remaining predicates (window, pause, acquirability) plus OrderBy/FirstOrDefault
                    // already bound the scan.
                    .Where(x => ids.Length == 0 || ((IEnumerable<Guid>)ids).Contains(x.CronJobId))
                    .Where(x => !x.CronJob.IsPaused)
                    .Where(x =>
                        x.ScheduledAt
                        >= (DateTimeOffset)(
                            DateTime.UtcNow.AddSeconds(-1) < nodeWindowStart
                                ? DateTime.UtcNow.AddSeconds(-1)
                                : nodeWindowStart
                        )
                    )
                    .WhereRunnable(RunFilter)
                    .WhereCanPeekUsingDatabaseClock()
                    .OrderBy(x => x.ScheduledAt)
                    .Select(MappingExtensions.ForLatestQueuedCronJobOccurrence())
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                return occurrence!;
            },
            cancellationToken
        );
    }

    public Task<byte[]> GetCronJobOccurrenceRequestAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var request = await dbContext
                    .Set<CronJobOccurrenceEntity>()
                    .AsNoTracking()
                    .Where(x => x.Id == jobId)
                    .Select(x => x.Request)
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                return request ?? [];
            },
            cancellationToken
        );
    }

    public Task<Guid[]> UpdateCronJobOccurrencesWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        return _ApplyClaimedWritesAsync(
            rows,
            functionContext,
            static context => JobsLeaseRows.CronOccurrences(context),
            static (context, state) => MappingExtensions.CronOccurrenceWrite(context, state),
            cancellationToken,
            startGuard: _LockUnpausedDefinitionsAsync
        );
    }

    // A start fences every definition against a concurrent pause: it locks each definition that is not paused, and
    // refuses the whole start when one is, so the caller rolls the transaction back.
    private static async Task<bool> _LockUnpausedDefinitionsAsync(
        DbContext dbContext,
        Guid[] occurrenceIds,
        CancellationToken cancellationToken
    )
    {
        var definitionIds = await dbContext
            .Set<CronJobOccurrenceEntity>()
            .AsNoTracking()
            .Where(x => ((IEnumerable<Guid>)occurrenceIds).Contains(x.Id))
            .Select(x => x.CronJobId)
            .Distinct()
            .Order()
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var definitionId in definitionIds)
        {
            var active = await dbContext
                .Set<CronJobEntity>()
                .Where(x => x.Id == definitionId && !x.IsPaused)
                .ExecuteUpdateAsync(
                    setter => setter.SetProperty(x => x.ScheduleRevision, x => x.ScheduleRevision),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (active == 0)
            {
                return false;
            }
        }

        return true;
    }

    #endregion
}

internal static partial class BasePersistenceProviderLog
{
    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Warning,
        Message = "Cron-expressions cache invalidation failed for key '{Key}'; stale cron expressions may be served "
            + "until the cache entry's TTL elapses. Cache is fail-open and the database remains authoritative."
    )]
    internal static partial void LogCronExpressionsCacheInvalidationFailed(
        this ILogger logger,
        Exception exception,
        string key
    );

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Debug,
        Message = "Cron-seed migration hit a DbUpdateException and discarded its redundant inserts. The expected cause "
            + "is a concurrent first-boot losing the deterministic-id primary-key race (benign — the winner's rows "
            + "stand); any other cause leaves this node's schedule unseeded until the next boot reconciles it."
    )]
    internal static partial void LogCronSeedConflictDiscarded(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3005,
        EventName = "ImmediateClaimStopped",
        Level = LogLevel.Warning,
        Message = "A grant statement failed after {GrantedCount} of {CandidateCount} rows were claimed for immediate "
            + "dispatch; the claimed rows are dispatched and the rest are left for the scheduler."
    )]
    internal static partial void LogImmediateClaimStopped(
        this ILogger logger,
        Exception exception,
        int grantedCount,
        int candidateCount
    );
}
