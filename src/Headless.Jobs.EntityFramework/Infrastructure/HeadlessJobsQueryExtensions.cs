// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset comparison.
namespace Microsoft.EntityFrameworkCore;

public static class HeadlessJobsQueryExtensions
{
    /// <summary>
    /// Keeps only rows whose function this host runs. A no-op on an unfiltered host, so its queries keep claiming rows
    /// of every function, including ones it has not registered.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereRunnable(this IQueryable<TimeJobEntity> q, JobsRunFilter filter)
    {
        return filter.RunnableFunctions is { } runnable
            ? q.Where(e =>
                e.Function == JobContract.WorkflowCompletionFunction
                || e.Function == JobContract.WorkflowWaitFunction
                || runnable.Contains(e.Function)
            )
            : q;
    }

    /// <inheritdoc cref="WhereRunnable(IQueryable{TimeJobEntity},JobsRunFilter)"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereRunnable(
        this IQueryable<CronJobOccurrenceEntity> q,
        JobsRunFilter filter
    )
    {
        return filter.RunnableFunctions is { } runnable ? q.Where(e => runnable.Contains(e.Function)) : q;
    }

    /// <summary>
    /// Drops rows of cluster-limited functions. Immediate acquisition applies it so a limited run is always leased by
    /// the scheduler's claim, the one path that counts it against the limit.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereNotClusterLimited(
        this IQueryable<TimeJobEntity> q,
        JobsClusterConcurrency limits
    )
    {
        var limited = limits.LimitedFunctions;
        return limited.Length != 0 ? q.Where(e => !limited.Contains(e.Function)) : q;
    }

    /// <inheritdoc cref="WhereNotClusterLimited(IQueryable{TimeJobEntity},JobsClusterConcurrency)"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereNotClusterLimited(
        this IQueryable<CronJobOccurrenceEntity> q,
        JobsClusterConcurrency limits
    )
    {
        var limited = limits.LimitedFunctions;
        return limited.Length != 0 ? q.Where(e => !limited.Contains(e.Function)) : q;
    }

    /// <summary>Keeps only cron definitions whose function this host runs.</summary>
    internal static IQueryable<CronJobEntity> WhereDefinitionRunnable(
        this IQueryable<CronJobEntity> q,
        JobsRunFilter filter
    )
    {
        return filter.RunnableFunctions is { } runnable ? q.Where(e => runnable.Contains(e.Function)) : q;
    }

    /// <summary>
    /// Excludes workflow members currently inside an incompatibility backoff window so an incompatible host does not
    /// spin on rows another host can run, while keeping non-backed-off and standalone rows eligible. With no
    /// <paramref name="storeNow"/>, the statement compares against the database clock itself.
    /// </summary>
    /// <remarks>
    /// The inline clock is <c>DateTimeOffset.UtcNow</c>, not <c>DateTime.UtcNow</c>: SQL Server translates the first to
    /// <c>SYSUTCDATETIME()</c> and the second to <c>GETUTCDATE()</c>, which rounds to 3.33 ms and could end a window
    /// early. PostgreSQL translates both to <c>now()</c>.
    /// </remarks>
    internal static IQueryable<TimeJobEntity> WhereNotIncompatibleBackedOff(
        this IQueryable<TimeJobEntity> q,
        DateTimeOffset? storeNow
    )
    {
        return storeNow is { } now
            ? q.Where(e => e.IncompatibleBackoffUntil == null || e.IncompatibleBackoffUntil <= now)
            : q.Where(e => e.IncompatibleBackoffUntil == null || e.IncompatibleBackoffUntil <= DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Selects the rows a claim by <paramref name="ownerId"/> may take: non-terminal, not yet running, and either
    /// already leased to that owner (a crashed node re-picking its own rows) or with no live lease, judged by the
    /// database clock inside the statement.
    /// </summary>
    /// <remarks>
    /// The no-live-lease arm holds for every <c>OnNodeDeath</c> policy: an <c>Idle</c> or <c>Queued</c> row never
    /// invoked user code (a run starts only after its fenced admission to <c>InProgress</c>), so reclaiming it starts
    /// the job's first run, and the previous attempt's admission then fails its generation fence.
    /// </remarks>
    internal static IQueryable<TimeJobEntity> WhereCanAcquireUsingDatabaseClock(
        this IQueryable<TimeJobEntity> q,
        string ownerId
    )
    {
        return q.Where(
            JobsLeaseExpressions.Expand<TimeJobEntity>(e =>
                (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued)
                && !(e.CancelRequested && (e.WorkflowId != null || e.JoinPolicy != null || e.JoinId != null))
                && (
                    (e.Lease.State == RowLeaseState.Active && e.Lease.Holder == ownerId)
                    || !JobsLeaseExpressions.IsLive(e.Lease)
                )
            )
        );
    }

    /// <inheritdoc cref="WhereCanAcquireUsingDatabaseClock(IQueryable{TimeJobEntity},string)"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereCanAcquireUsingDatabaseClock(
        this IQueryable<CronJobOccurrenceEntity> q,
        string ownerId
    )
    {
        return q.Where(
            JobsLeaseExpressions.Expand<CronJobOccurrenceEntity>(e =>
                (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued)
                && (
                    (e.Lease.State == RowLeaseState.Active && e.Lease.Holder == ownerId)
                    || !JobsLeaseExpressions.IsLive(e.Lease)
                )
            )
        );
    }

    /// <summary>
    /// The time-job peek's predicate: the acquire predicate without its owner arm. A row this node already holds was
    /// dispatched by an earlier wake, so peeking it again would admit it to the pool twice; the claim keeps the owner
    /// arm so a crashed node still re-claims its own rows. Unlike the fallback predicate, an <c>Idle</c> row with a
    /// live foreign lease stays out, because no claim could take it.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereCanPeekUsingDatabaseClock(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(
            JobsLeaseExpressions.Expand<TimeJobEntity>(e =>
                (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued)
                && !JobsLeaseExpressions.IsLive(e.Lease)
                && !(e.CancelRequested && (e.WorkflowId != null || e.JoinPolicy != null || e.JoinId != null))
            )
        );
    }

    /// <summary>
    /// The stored cron-occurrence peek's predicate: the acquire predicate without its owner arm. An occurrence this
    /// node already holds was dispatched by an earlier wake and is waiting for a worker or a concurrency slot, so
    /// peeking it again would re-claim it and admit it to the pool once per scheduler poll.
    /// </summary>
    internal static IQueryable<CronJobOccurrenceEntity> WhereCanPeekUsingDatabaseClock(
        this IQueryable<CronJobOccurrenceEntity> q
    )
    {
        return q.Where(
            JobsLeaseExpressions.Expand<CronJobOccurrenceEntity>(e =>
                (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued) && !JobsLeaseExpressions.IsLive(e.Lease)
            )
        );
    }

    /// <summary>
    /// Selects the rows the fallback sweep may claim: <c>Idle</c>, or <c>Queued</c> with no live lease. Unlike the
    /// acquire predicate it is owner-agnostic.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereCanFallbackClaimUsingDatabaseClock(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(
            JobsLeaseExpressions.Expand<TimeJobEntity>(e =>
                (e.Status == JobStatus.Idle || (e.Status == JobStatus.Queued && !JobsLeaseExpressions.IsLive(e.Lease)))
                && !(e.CancelRequested && (e.WorkflowId != null || e.JoinPolicy != null || e.JoinId != null))
            )
        );
    }

    /// <inheritdoc cref="WhereCanFallbackClaimUsingDatabaseClock(IQueryable{TimeJobEntity})"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereCanFallbackClaimUsingDatabaseClock(
        this IQueryable<CronJobOccurrenceEntity> q
    )
    {
        return q.Where(
            JobsLeaseExpressions.Expand<CronJobOccurrenceEntity>(e =>
                e.Status == JobStatus.Idle || (e.Status == JobStatus.Queued && !JobsLeaseExpressions.IsLive(e.Lease))
            )
        );
    }

    /// <summary>
    /// The compare-and-advance fence for a cron definition's schedule position: the row still holds the watermark, the
    /// projection, and the schedule revision the caller observed, and is not paused. Advancement requires all four, so
    /// concurrent nodes advancing from the same observed position produce exactly one winner (the loser matches zero
    /// rows) and a node holding a stale definition snapshot cannot apply superseded settings.
    /// </summary>
    /// <remarks>
    /// The watermark equality is what serializes the racers — it is a value CAS, not a lock, so the losing node needs
    /// no rollback and raises nothing. The projection equality catches the one transition that keeps the watermark: a
    /// fingerprint rebase moves only the projection, and a writer that read the row before it must not commit a
    /// position derived from the replaced rules. Deliberately clock-free: due-ness is a separate, opt-in concern
    /// (<see cref="WhereProjectionIsDueUsingDatabaseClock"/>) because the fingerprint sweep must be able to
    /// rebase a definition whether or not its stale projection is due.
    /// </remarks>
    internal static IQueryable<CronJobEntity> WhereScheduleAdvanceFenceHolds(
        this IQueryable<CronJobEntity> q,
        Guid cronJobId,
        DateTimeOffset observedReconciledThrough,
        DateTimeOffset observedNextDueAt,
        long expectedScheduleRevision
    )
    {
        return q.Where(e =>
            e.Id == cronJobId
            && !e.IsPaused
            && e.ScheduleRevision == expectedScheduleRevision
            && e.ReconciledThrough == observedReconciledThrough
            && e.NextDueAt == observedNextDueAt
        );
    }

    /// <summary>
    /// Keeps only definitions whose projection the <i>database</i> considers due. <c>DateTime.UtcNow</c> is
    /// provider-translated to server time inside the statement, so a node whose wall clock runs ahead of the database
    /// cannot advance a definition that is not yet due, and one whose clock lags cannot stall one that is.
    /// </summary>
    /// <remarks>
    /// Never evaluate this into a local variable first: that reintroduces the application clock and adds a round trip
    /// whose latency lands the comparison on a different instant than the store's.
    /// </remarks>
    internal static IQueryable<CronJobEntity> WhereProjectionIsDueUsingDatabaseClock(this IQueryable<CronJobEntity> q)
    {
        return q.Where(e => e.NextDueAt <= DateTime.UtcNow);
    }

    /// <summary>
    /// Timed-descendant claim gate: keeps a timed chain descendant (<c>ParentId != null</c> AND
    /// <c>ScheduledAt != null</c>) with a parent-terminal-gated <c>RunCondition</c> out of the claim until its parent
    /// reached the MATCHING terminal state. Rows with no parent, no scheduled time, or a non-gated run condition
    /// (<c>InProgress</c> / <see langword="null"/>) pass untouched. The parent lookup is a correlated subquery over
    /// <paramref name="allJobs"/> (the same <c>DbSet</c>), so EF evaluates the whole predicate inside the atomic claim
    /// on the database — never a pre-evaluated local. Mirrors the in-memory <c>_ParentGateAllowsClaim</c> and the
    /// native-SQL <c>EXISTS</c> gate; the three must stay in lockstep.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereClaimableUnderParentTerminalGate(
        this IQueryable<TimeJobEntity> q,
        IQueryable<TimeJobEntity> allJobs
    )
    {
        return q.Where(e =>
            e.ParentId == null
            || (
                e.ScheduledAt == null
                && e.RunCondition != RunCondition.OnDecision
                && e.Function != JobContract.WorkflowWaitFunction
            )
            || (
                e.RunCondition != RunCondition.OnSuccess
                && e.RunCondition != RunCondition.OnFailure
                && e.RunCondition != RunCondition.OnCancelled
                && e.RunCondition != RunCondition.OnFailureOrCancelled
                && e.RunCondition != RunCondition.OnAnyCompletedStatus
                && e.RunCondition != RunCondition.OnDecision
            )
            || allJobs.Any(parent =>
                parent.Id == e.ParentId
                && (
                    (
                        e.RunCondition == RunCondition.OnSuccess
                        && (parent.Status == JobStatus.Succeeded || parent.Status == JobStatus.DueDone)
                    )
                    || (e.RunCondition == RunCondition.OnFailure && parent.Status == JobStatus.Failed)
                    || (e.RunCondition == RunCondition.OnCancelled && parent.Status == JobStatus.Cancelled)
                    || (
                        e.RunCondition == RunCondition.OnFailureOrCancelled
                        && (parent.Status == JobStatus.Failed || parent.Status == JobStatus.Cancelled)
                    )
                    || (
                        e.RunCondition == RunCondition.OnAnyCompletedStatus
                        && (
                            parent.Status == JobStatus.Succeeded
                            || parent.Status == JobStatus.DueDone
                            || parent.Status == JobStatus.Failed
                            || parent.Status == JobStatus.Cancelled
                        )
                    )
                    || (
                        e.RunCondition == RunCondition.OnDecision
                        && e.DecisionPath != null
                        && parent.SelectedDecisionPath != null
                        && (parent.Status == JobStatus.Succeeded || parent.Status == JobStatus.DueDone)
                        && parent.SelectedDecisionPath == e.DecisionPath
                    )
                )
            )
        );
    }

    /// <summary>
    /// Fan-out join gate: keeps a join (<c>JoinPolicy != null</c>) out of the claim while any branch of its group
    /// (<c>JoinId == join.Id</c>) is not terminal. Every other row passes untouched. Claim-only: the reconcile's
    /// match and skip split never uses it, so a join whose fan-out node matched is released later, never skipped.
    /// Mirrors the in-memory <c>_JoinGroupComplete</c> and the native-SQL <c>JoinGroupGateSql</c>.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereJoinGroupComplete(
        this IQueryable<TimeJobEntity> q,
        IQueryable<TimeJobEntity> allJobs
    )
    {
        return q.Where(e =>
            e.JoinPolicy == null
            || !allJobs.Any(branch =>
                branch.JoinId == e.Id
                && branch.Status != JobStatus.Succeeded
                && branch.Status != JobStatus.DueDone
                && branch.Status != JobStatus.Failed
                && branch.Status != JobStatus.Cancelled
                && branch.Status != JobStatus.Skipped
            )
        );
    }

    /// <summary>
    /// Workflow completion gate: keeps a hidden completion row out of every claim while any sibling member with the
    /// same <c>WorkflowId</c> is still <c>Idle</c>, <c>Queued</c>, or <c>InProgress</c>. Every other row passes
    /// untouched. Mirrors in-memory <c>_WorkflowCompletionAllowsClaim</c> and native <c>WorkflowCompletionGateSql</c>.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereWorkflowCompletionReady(
        this IQueryable<TimeJobEntity> q,
        IQueryable<TimeJobEntity> allJobs
    )
    {
        return q.Where(e =>
            e.Function != JobContract.WorkflowCompletionFunction
            || (
                e.WorkflowId != null
                && !allJobs.Any(member =>
                    member.WorkflowId == e.WorkflowId
                    && member.Id != e.Id
                    && member.Status != JobStatus.Succeeded
                    && member.Status != JobStatus.DueDone
                    && member.Status != JobStatus.Failed
                    && member.Status != JobStatus.Cancelled
                    && member.Status != JobStatus.Skipped
                )
            )
        );
    }

    /// <summary>
    /// Workflow deadline gate: excludes forward workflow members (excluding undo jobs and the internal completion row)
    /// once their owning workflow's <c>DeadlineAt</c> has elapsed at or before <paramref name="storeNow"/>,
    /// or by the statement's own database clock when it is <see langword="null"/>.
    /// Translates on PostgreSQL, SQL Server, and SQLite.
    /// </summary>
    /// <remarks>
    /// The inline clock is <c>DateTimeOffset.UtcNow</c> for the reason
    /// <see cref="WhereNotIncompatibleBackedOff(IQueryable{TimeJobEntity},DateTimeOffset?)"/> gives.
    /// </remarks>
    internal static IQueryable<TimeJobEntity> WhereWorkflowDeadlineNotExpired(
        this IQueryable<TimeJobEntity> q,
        DbContext dbContext,
        DateTimeOffset? storeNow
    )
    {
        if (dbContext.Model.FindEntityType(typeof(JobWorkflowInstanceEntity)) is null)
        {
            return q;
        }

        var instances = dbContext.Set<JobWorkflowInstanceEntity>();
        var expired = storeNow is { } now
            ? instances.Where(wi => wi.DeadlineAt != null && wi.DeadlineAt <= now)
            : instances.Where(wi => wi.DeadlineAt != null && wi.DeadlineAt <= DateTimeOffset.UtcNow);

        return q.Where(e =>
            e.WorkflowId == null
            || e.CompensationForStepId != null
            || e.Function == JobContract.WorkflowCompletionFunction
            || !expired.Any(wi => wi.Id == e.WorkflowId)
        );
    }

    /// <summary>Excludes internal workflow completion rows from public, dashboard, and change-feed reads.</summary>
    internal static IQueryable<TimeJobEntity> WhereVisibleTimeJob(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(e => e.Function != JobContract.WorkflowCompletionFunction);
    }

    /// <summary>
    /// Bounded-sweep helper: keeps only the rows the skip-only safety net actually mutates — a gated
    /// timed child whose parent reached a terminal state that does NOT satisfy the child's <c>RunCondition</c>. This
    /// is the exact negation of <see cref="WhereClaimableUnderParentTerminalGate"/>'s match arm intersected
    /// with "parent is terminal", so the poll-time sweep can bound its selection to the mismatched set — a page full
    /// of matching (release-side) children, which this skip path never touches, can never starve it. Assumes the
    /// caller already filtered to gated timed idle candidates (the escape arms — null parent / null time / non-gated
    /// condition — are excluded upstream).
    /// A <c>Skipped</c> parent is terminal and matches no run condition, so its children fall here and are skipped.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereParentTerminalRunConditionMismatched(
        this IQueryable<TimeJobEntity> q,
        IQueryable<TimeJobEntity> allJobs
    )
    {
        return q.Where(e =>
            allJobs.Any(parent =>
                parent.Id == e.ParentId
                && (
                    parent.Status == JobStatus.Succeeded
                    || parent.Status == JobStatus.DueDone
                    || parent.Status == JobStatus.Failed
                    || parent.Status == JobStatus.Cancelled
                    || parent.Status == JobStatus.Skipped
                )
                && !(
                    (
                        e.RunCondition == RunCondition.OnSuccess
                        && (parent.Status == JobStatus.Succeeded || parent.Status == JobStatus.DueDone)
                    )
                    || (e.RunCondition == RunCondition.OnFailure && parent.Status == JobStatus.Failed)
                    || (e.RunCondition == RunCondition.OnCancelled && parent.Status == JobStatus.Cancelled)
                    || (
                        e.RunCondition == RunCondition.OnFailureOrCancelled
                        && (parent.Status == JobStatus.Failed || parent.Status == JobStatus.Cancelled)
                    )
                    || (
                        e.RunCondition == RunCondition.OnAnyCompletedStatus
                        && (
                            parent.Status == JobStatus.Succeeded
                            || parent.Status == JobStatus.DueDone
                            || parent.Status == JobStatus.Failed
                            || parent.Status == JobStatus.Cancelled
                        )
                    )
                    || (
                        e.RunCondition == RunCondition.OnDecision
                        && e.DecisionPath != null
                        && parent.SelectedDecisionPath != null
                        && (parent.Status == JobStatus.Succeeded || parent.Status == JobStatus.DueDone)
                        && parent.SelectedDecisionPath == e.DecisionPath
                    )
                )
            )
        );
    }

    /// <summary>
    /// Selects the non-terminal rows whose active lease <paramref name="owner"/> holds, for dead-node reclaim and the
    /// owner's own settling writes. Unlike the acquire predicate it drops the no-live-lease arm: a survivor reacting to
    /// a dead incarnation reclaims only that incarnation's rows, never idle rows nobody holds nor a fast restart's
    /// freshly granted rows. Terminal rows are excluded.
    /// </summary>
    public static IQueryable<TimeJobEntity> WhereOwnedBy(this IQueryable<TimeJobEntity> q, string owner)
    {
        return q.Where(e =>
            (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued || e.Status == JobStatus.InProgress)
            && e.Lease.State == RowLeaseState.Active
            && e.Lease.Holder == owner
        );
    }

    /// <inheritdoc cref="WhereOwnedBy(System.Linq.IQueryable{TimeJobEntity},string)"/>
    public static IQueryable<CronJobOccurrenceEntity> WhereOwnedBy(
        this IQueryable<CronJobOccurrenceEntity> q,
        string owner
    )
    {
        return q.Where(e =>
            (e.Status == JobStatus.Idle || e.Status == JobStatus.Queued || e.Status == JobStatus.InProgress)
            && e.Lease.State == RowLeaseState.Active
            && e.Lease.Holder == owner
        );
    }

    /// <summary>
    /// Selects the rows <paramref name="owner"/> is running: <c>InProgress</c> under an active lease that owner holds.
    /// A row a sweep already reclaimed, terminalized, or handed to another owner matches nothing.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereRunningBy(this IQueryable<TimeJobEntity> q, string owner)
    {
        return q.Where(e =>
            e.Status == JobStatus.InProgress && e.Lease.State == RowLeaseState.Active && e.Lease.Holder == owner
        );
    }

    /// <inheritdoc cref="WhereRunningBy(System.Linq.IQueryable{TimeJobEntity},string)"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereRunningBy(
        this IQueryable<CronJobOccurrenceEntity> q,
        string owner
    )
    {
        return q.Where(e =>
            e.Status == JobStatus.InProgress && e.Lease.State == RowLeaseState.Active && e.Lease.Holder == owner
        );
    }

    /// <summary>
    /// Selects the rows whose attempt is still active but whose lease lapsed by the database clock: the attempts a
    /// sweep may end.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereLeaseExpiredUsingDatabaseClock(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(
            JobsLeaseExpressions.Expand<TimeJobEntity>(e =>
                e.Lease.State == RowLeaseState.Active && !JobsLeaseExpressions.IsLive(e.Lease)
            )
        );
    }

    /// <summary>
    /// Selects workflow or fan-out group rows that carry a cancellation request, which a reclaim ends
    /// <c>Cancelled</c> instead of applying their node-death policy.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereCancelledWorkflowOrGroupMember(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(e => e.CancelRequested && (e.WorkflowId != null || e.JoinPolicy != null || e.JoinId != null));
    }

    /// <summary>
    /// Excludes workflow or fan-out group rows that carry a cancellation request so competing reclaim/release arms
    /// never overwrite a mid-sweep cancellation with <c>Idle</c>, <c>Failed</c>, or <c>Skipped</c>.
    /// </summary>
    internal static IQueryable<TimeJobEntity> WhereNotCancelledWorkflowOrGroupMember(this IQueryable<TimeJobEntity> q)
    {
        return q.Where(e => !(e.CancelRequested && (e.WorkflowId != null || e.JoinPolicy != null || e.JoinId != null)));
    }

    /// <inheritdoc cref="WhereLeaseExpiredUsingDatabaseClock(IQueryable{TimeJobEntity})"/>
    internal static IQueryable<CronJobOccurrenceEntity> WhereLeaseExpiredUsingDatabaseClock(
        this IQueryable<CronJobOccurrenceEntity> q
    )
    {
        return q.Where(
            JobsLeaseExpressions.Expand<CronJobOccurrenceEntity>(e =>
                e.Lease.State == RowLeaseState.Active && !JobsLeaseExpressions.IsLive(e.Lease)
            )
        );
    }

    /// <summary>
    /// Selects the rows a release may return to <c>Idle</c>: <c>Queued</c> rows whose active lease this owner holds,
    /// claimed but not started. Never matches <c>InProgress</c> work, foreign or unheld rows, or <c>Idle</c> rows:
    /// chain descendants sit <c>Idle</c> under leases the root's owner holds while the root runs, so ending those
    /// leases would break the running chain's continuations. A released root's still-leased descendants self-heal: the
    /// next root claim grants every idle descendant again.
    /// </summary>
    public static IQueryable<TimeJobEntity> WhereReleasableBy(this IQueryable<TimeJobEntity> q, string owner)
    {
        return q.Where(e =>
            e.Status == JobStatus.Queued && e.Lease.State == RowLeaseState.Active && e.Lease.Holder == owner
        );
    }

    /// <inheritdoc cref="WhereReleasableBy(System.Linq.IQueryable{TimeJobEntity},string)"/>
    public static IQueryable<CronJobOccurrenceEntity> WhereReleasableBy(
        this IQueryable<CronJobOccurrenceEntity> q,
        string owner
    )
    {
        return q.Where(e =>
            e.Status == JobStatus.Queued && e.Lease.State == RowLeaseState.Active && e.Lease.Holder == owner
        );
    }
}
