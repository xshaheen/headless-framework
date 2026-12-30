// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider : IJobPersistenceProvider, IJobImmediateAdmission
{
    private const int _MaxFallbackClaimBatchSize = 100;

    // Publication barrier: while a batch is being installed, every row is parked under an active lease with no holder
    // and this far-future expiry (plus Status=InProgress) so EVERY claim/reclaim/reconcile predicate excludes it.
    // Fixed and large so it excludes rows regardless of the configured LeaseDuration; publication is synchronous (no
    // awaits between park and reveal), so no injected clock can advance past it mid-publish.
    private static readonly TimeSpan _PublicationBarrierLease = TimeSpan.FromDays(365);

    private readonly ConcurrentDictionary<Guid, TimeJobEntity> _timeJobs = new();

    // Index of parent -> child ids for fast hierarchy lookup in memory
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, byte>> _childrenIndex = new();

    // E1: the incremental candidate index for the terminal-timed-child reconcile — the ids currently satisfying
    // (Status == Idle AND ScheduledAt != null AND ParentId != null AND a parent-terminal-gated RunCondition).
    // Maintained at every _timeJobs write so _ReconcileTerminalTimedChildren iterates this small set instead of
    // scanning all _timeJobs.Values each scheduler tick. The reconcile re-verifies each entry against the live row and
    // prunes stale ids, so the index only needs to stay a SUPERSET of the true candidates.
    private readonly ConcurrentDictionary<Guid, byte> _reconcileCandidates = new();

    // Incremental candidate index of Skipped parents that have at least one child in _childrenIndex, so
    // FinishInterruptedSkipCascadesAsync returns immediately when empty without locking or scanning _timeJobs.Values.
    private readonly ConcurrentDictionary<Guid, byte> _skippedCascadeParents = new();

    private readonly ConcurrentDictionary<Guid, CronJobEntity> _cronJobs = new();
    private readonly Lock _cronJobIdIndexLock = new();
    private readonly SortedSet<Guid> _cronJobIds = [];
    private readonly Lock _cronJobDueIndexLock = new();
    private readonly SortedSet<(DateTimeOffset NextDueAt, Guid CronJobId)> _cronJobsByNextDue = [];
    private readonly Dictionary<Guid, (DateTimeOffset NextDueAt, Guid CronJobId)> _cronJobDueEntries = [];

    private readonly ConcurrentDictionary<Guid, CronJobOccurrenceEntity> _cronOccurrences = new();

    private readonly object[] _cronDefinitionLocks = [.. Enumerable.Range(0, 256).Select(static _ => new object())];

    private readonly TimeProvider _timeProvider;
    private readonly IGuidGenerator _guidGenerator;
    private readonly string _ownerId;
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _signalTombstoneRetention;
    private readonly TimeSpan _workflowCancellationGrace;
    private readonly TimeSpan _workflowDispatchGrace;
    private readonly ILogger? _logger;

    private const string _CompensationAttemptTimedOutReason =
        "Compensation attempt exceeded its configured attempt timeout.";

    // The maximum number of nodes on a root-to-leaf path that claim and hydration traverse (root = depth 1).
    // A timed descendant (ScheduledAt != null) is a boundary — excluded from the in-tree walk and claimed
    // independently — so the walk descends only through non-timed children to this depth.
    private readonly int _maxChainDepth;

    // Which functions this host claims. Applied to every root claim, acquire, sweep, and next-occurrence read, never to
    // an in-tree descendant, which runs with the root that claimed it.
    private readonly JobsRunFilter _runFilter;

    public JobsInMemoryPersistenceProvider(IServiceProvider serviceProvider)
    {
        _timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
        _guidGenerator = serviceProvider.GetRequiredService<IGuidGenerator>();
        var optionsBuilder = serviceProvider.GetService<SchedulerOptionsBuilder>();
        _ownerId = optionsBuilder?.NodeId ?? Environment.MachineName;
        _leaseDuration = optionsBuilder?.LeaseDuration ?? TimeSpan.FromMinutes(5);
        _signalTombstoneRetention = optionsBuilder?.SignalTombstoneRetention
            ?? JobValueLimits.DefaultSignalTombstoneRetention;
        _workflowCancellationGrace = optionsBuilder?.WorkflowCancellationGrace
            ?? JobValueLimits.DefaultWorkflowCancellationGrace;
        _workflowDispatchGrace = optionsBuilder?.WorkflowDispatchGrace ?? JobValueLimits.DefaultWorkflowDispatchGrace;
        _logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<JobsInMemoryPersistenceProvider>();
        _maxChainDepth = optionsBuilder?.MaxChainDepth ?? SchedulerOptionsBuilder.DefaultMaxChainDepth;
        _runFilter = serviceProvider.GetService<JobsRunFilter>() ?? JobsRunFilter.All;
        _clusterConcurrency = serviceProvider.GetService<JobsClusterConcurrency>() ?? JobsClusterConcurrency.None;
    }

    // An ended lease keeps its holder for diagnostics, so ownership is the holder of an ACTIVE lease, never the holder
    // field alone.
    private static bool _IsHeldBy(RowLeaseSnapshot lease, string? owner) =>
        owner is { Length: > 0 }
        && lease.State == RowLeaseState.Active
        && string.Equals(lease.Holder, owner, StringComparison.Ordinal);

    private static bool _IsLeaseLive(RowLeaseSnapshot lease, DateTimeOffset now) =>
        lease.State == RowLeaseState.Active && lease.ExpiresAt > now;

    // An active lease whose expiry passed: its attempt stopped renewing, so a sweep may abandon it.
    private static bool _IsLeaseLapsed(RowLeaseSnapshot lease, DateTimeOffset now) =>
        lease.State == RowLeaseState.Active && lease.ExpiresAt <= now;

    // Ends a lapsed attempt's lease so its late completion judges Abandoned and is refused.
    private static RowLeaseSnapshot _Abandoned(RowLeaseSnapshot lease, DateTimeOffset now) =>
        RowLeaseRules.AbandonIfExpired(lease, now).Next;

    // Whether a fresh claim may take the row: an idle or ended lease, an expired one, or this node's own live lease
    // (handed back unchanged, so a re-claim keeps its generation).
    private static bool _CanGrant(RowLeaseSnapshot lease, string owner, DateTimeOffset now) =>
        !_IsLeaseLive(lease, now) || _IsHeldBy(lease, owner);

    // Grants the row to this node. Only Granted (a fresh lease, or this node's own live one handed back) and Takeover
    // (an expired attempt replaced) claim the row; a lease another holder keeps live is Held.
    private bool _TryGrant(RowLeaseSnapshot lease, DateTimeOffset now, out RowLeaseSnapshot granted)
    {
        var transition = RowLeaseRules.Grant(lease, now, _leaseDuration, new LeaseGrantOptions { Holder = _ownerId });
        granted = transition.Next;

        return transition.Status is LeaseGrantStatus.Granted or LeaseGrantStatus.Takeover;
    }

    private bool _TryGrantForJob(TimeJobEntity job, DateTimeOffset now, out RowLeaseSnapshot granted)
    {
        var duration = _leaseDuration;

        if (job.IsCompensationJob && job.CompensationAttemptTimeoutTicks is > 0)
        {
            var timeout = TimeSpan.FromTicks(job.CompensationAttemptTimeoutTicks.Value);
            if (timeout < duration)
            {
                duration = timeout;
            }
        }

        // A workflow or fan-out group member with durable cancellation requested must never be newly claimed or
        // re-claimed; if its prior queued lease expired before starting, the stalled-reclaim sweep transitions it
        // directly to Cancelled.
        if (_IsCancelledWorkflowOrGroupMember(job))
        {
            granted = default;
            return false;
        }

        var transition = RowLeaseRules.Grant(job.Lease, now, duration, new LeaseGrantOptions { Holder = _ownerId });
        granted = transition.Next;

        return transition.Status is LeaseGrantStatus.Granted or LeaseGrantStatus.Takeover;
    }

    private bool _ClampLeaseForWorkflowLimits(
        TimeJobEntity job,
        RowLeaseSnapshot lease,
        DateTimeOffset now,
        out RowLeaseSnapshot clamped
    )
    {
        DateTimeOffset? cutoff = null;

        if (job.WorkflowId is not null && job.CancelRequested && job.CancelRequestedAt is { } cancelAt)
        {
            var cancelCutoff = JobContract.SafeAddOffset(cancelAt, _workflowCancellationGrace);
            if (now >= cancelCutoff)
            {
                clamped = default;
                return false;
            }

            cutoff = cancelCutoff;
        }

        if (job.IsCompensationJob && job.CompensationAttemptTimeoutTicks is > 0 && job.AttemptStartedAt is { } started)
        {
            var attemptCutoff = JobContract.SafeAddOffset(
                started,
                TimeSpan.FromTicks(job.CompensationAttemptTimeoutTicks.Value)
            );
            if (now >= attemptCutoff)
            {
                clamped = default;
                return false;
            }

            if (cutoff is null || attemptCutoff < cutoff.Value)
            {
                cutoff = attemptCutoff;
            }
        }

        if (cutoff is { } limit && lease.ExpiresAt is { } expiresAt && expiresAt > limit)
        {
            clamped = lease with { ExpiresAt = limit };
            return true;
        }

        clamped = lease;
        return true;
    }

    private static bool _IsUndoAttemptTimedOut(TimeJobEntity job, DateTimeOffset now) =>
        job.IsCompensationJob
        && job.CompensationAttemptTimeoutTicks is > 0
        && job.AttemptStartedAt is { } started
        && JobContract.SafeAddOffset(started, TimeSpan.FromTicks(job.CompensationAttemptTimeoutTicks.Value)) <= now;

    private static TimeSpan _GetRetryDelay(TimeJobEntity job, int nextRetryCount) =>
        job.RetryDelays is { Length: > 0 } delays
            ? JobRetryDelayRules.GetDelay(delays, nextRetryCount - 1)
            : TimeSpan.Zero;

    // A descendant runs under its root's claim: the root's holder and expiry, with the descendant's own next
    // generation so each node fences its own writes. Counts a takeover as Grant would when it replaces an expired
    // attempt.
    private static RowLeaseSnapshot _DescendantLease(RowLeaseSnapshot childLease, RowLeaseSnapshot rootLease) =>
        new(
            childLease.Generation + 1,
            RowLeaseState.Active,
            rootLease.ExpiresAt,
            rootLease.Holder,
            childLease.State == RowLeaseState.Active ? childLease.TakeoverCount + 1 : childLease.TakeoverCount
        );

    // An out-of-band write (cancel, edit, requeue, dead-node release, sweep) ends any active attempt in the same step,
    // so that attempt's late completion is refused.
    private static RowLeaseSnapshot _Revoked(RowLeaseSnapshot lease) => RowLeaseRules.Revoke(lease).Next;

    // How a claimed run's own write moves its lease, judged on the row as the write would leave it: a terminal status
    // settles the attempt, a hand-back to Idle or an explicit lock release releases it, and any other write keeps the
    // lease and needs the generation to be current. Null when the generation may no longer write; callers answer
    // a replay through _IsReplayedEnd first.
    private static RowLeaseSnapshot? _ClaimedWriteLease(
        RowLeaseSnapshot lease,
        long generation,
        JobStatus resultingStatus,
        JobExecutionState context,
        DateTimeOffset now
    )
    {
        if (ChainRunConditionRules.IsTerminal(resultingStatus))
        {
            var settled = RowLeaseRules.Settle(lease, generation, now);
            return settled.Wrote ? settled.Next : null;
        }

        if (
            resultingStatus == JobStatus.Idle
            || context.PropertiesToUpdate.Contains(nameof(JobExecutionState.ReleaseLock))
        )
        {
            var released = RowLeaseRules.Release(lease, generation, now);
            return released.Wrote ? released.Next : null;
        }

        return RowLeaseRules.Judge(lease, generation, now) == LeaseFenceStatus.Current ? lease : null;
    }

    // The publication barrier parks a row under an active lease no node holds, so no claim, renewal, or completion
    // can take it, and the stalled-lease reclaim does not match it before the far-future expiry.
    private static RowLeaseSnapshot _BarrierLease(RowLeaseSnapshot lease, DateTimeOffset deadline) =>
        new(lease.Generation, RowLeaseState.Active, deadline, Holder: null, TakeoverCount: 0);

    // A write that ends a claim (a terminal status or a hand-back) is sent again when its answer was lost. The
    // generation did end the claim, so it is told so, and nothing is written.
    private static bool _IsReplayedEnd(
        RowLeaseSnapshot lease,
        long generation,
        JobExecutionState context,
        DateTimeOffset now
    )
    {
        var writesStatus = context.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status));

        if (writesStatus && ChainRunConditionRules.IsTerminal(context.Status))
        {
            return RowLeaseRules.Settle(lease, generation, now)
                is { Status: LeaseSettlementStatus.Settled, Wrote: false };
        }

        return (
                (writesStatus && context.Status == JobStatus.Idle)
                || context.PropertiesToUpdate.Contains(nameof(JobExecutionState.ReleaseLock))
            )
            && RowLeaseRules.Release(lease, generation, now)
                is { Status: LeaseSettlementStatus.Released, Wrote: false };
    }

    private static bool _StartsExecution(JobExecutionState context) =>
        context.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status)) && context.Status == JobStatus.InProgress;

    private static bool _IsNonTerminal(JobStatus status) =>
        status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress;

    // Renewal and progress touch a RUNNING attempt only: extending an Idle/Queued row would read as "lease held" and
    // suppress cancel-on-loss.
    private static bool _IsCurrentRun(JobStatus status, RowLeaseSnapshot lease, long generation, DateTimeOffset now) =>
        status == JobStatus.InProgress && RowLeaseRules.Judge(lease, generation, now) == LeaseFenceStatus.Current;

    // The in-memory store has no membership, so its live identity is the configured node id.
    private bool _IsLiveOwner(string? claimOwner)
    {
        return string.Equals(claimOwner, _ownerId, StringComparison.Ordinal);
    }

    // Claim gate: a timed descendant (ParentId != null AND ScheduledAt != null) with a parent-terminal-gated
    // run condition is claimable only once its parent reached the MATCHING terminal state. Roots (ParentId == null),
    // non-timed children (ScheduledAt == null, walked in-tree), and InProgress/null-condition timed children stay
    // ungated. Mirrors the EF WhereClaimableUnderParentTerminalGate correlated-subquery predicate; the coherent
    // single-process map is this provider's authority (no DB clock).
    private bool _ParentGateAllowsClaim(TimeJobEntity job)
    {
        if (
            job.ParentId is not { } parentId
            || (
                job.ScheduledAt is null
                && job.RunCondition != RunCondition.OnDecision
                && !JobContract.IsWorkflowWaitFunction(job.Function)
            )
            || !ChainRunConditionRules.IsParentTerminalGated(job.RunCondition)
        )
        {
            return true;
        }

        return _timeJobs.TryGetValue(parentId, out var parent)
            && ChainRunConditionRules.ParentTerminalMatches(
                job.RunCondition,
                parent.Status,
                parent.SelectedDecisionPath,
                job.DecisionPath
            )
            && _JoinGroupComplete(job);
    }

    // A fan-out's join is claimable only once no branch of its group is still waiting or running. Claim-only: the
    // reconcile's match and skip split leaves it out, so a join whose fan-out node matched is never skipped for it.
    private bool _JoinGroupComplete(TimeJobEntity job)
    {
        if (job.JoinPolicy is null)
        {
            return true;
        }

        foreach (var row in _timeJobs.Values)
        {
            if (row.JoinId == job.Id && !ChainRunConditionRules.IsTerminal(row.Status))
            {
                return false;
            }
        }

        return true;
    }

    // A reclaim hands an untimed chain descendant back without the claim that would have run it in-tree, and no claim
    // selects a row with no scheduled time. Stamping the store's now makes it a timed descendant: the parent-terminal
    // gate still holds it until its parent reaches the matching state, and the timed-child reconcile skips it when the
    // parent ends in the other one. Ungated conditions stay untimed, because the gate would not stop them running before
    // their parent. Mirrors the EF StampUntimedChainDescendant setter.
    private static void _StampUntimedChainDescendant(TimeJobEntity job, DateTimeOffset now)
    {
        if (
            job.ParentId is not null
            && job.ScheduledAt is null
            && ChainRunConditionRules.IsParentTerminalGated(job.RunCondition)
        )
        {
            job.ScheduledAt = now;
        }
    }

    // A started member handed back to run again waits anew, so its dispatch grace restarts. A member that never started
    // keeps its stamp, or the lack of one while its parent still runs.
    private static void _RestampEligibleAt(TimeJobEntity job, DateTimeOffset now)
    {
        if (job.WorkflowId is not null && !JobContract.IsReservedWorkflowFunction(job.Function))
        {
            job.EligibleAt = _ComputeEligibleAt(job, now);
        }
    }

    // E1: the reconcile-candidate predicate — a row currently eligible for the terminal-timed-child reconcile. Mirrors
    // the first filter in _ReconcileTerminalTimedChildren exactly so the index and the reconcile agree on membership.
    // Unarmed workflow wait rows (ScheduledAt == null) are included so parent settlement recovery and non-matching
    // parent reconciliation find them too.
    private static bool _IsReconcileCandidate(TimeJobEntity job)
    {
        return job.Status == JobStatus.Idle
            && (job.ScheduledAt is not null || JobContract.IsWorkflowWaitFunction(job.Function))
            && job.ParentId is not null
            && ChainRunConditionRules.IsParentTerminalGated(job.RunCondition);
    }

    // E1: keep _reconcileCandidates in sync with a just-written row. Called after every successful _timeJobs write.
    //
    // Converge on the CURRENT live row (re-read by id after the CAS), NOT on this caller's written value. With
    // interleaved writers to the same id, syncing against a stale local value can drop a live candidate from the index
    // (an older writer's remove landing after a newer writer's add) — and the reconcile loop only visits ids already
    // in the index, so it prunes false positives but never re-adds a wrongly-removed candidate. The index must stay a
    // SUPERSET of the true candidates; a false negative permanently strands a candidate. Re-reading points every
    // syncer at live state, and the post-remove re-check re-adds the row if a concurrent writer re-made it a candidate
    // between our read and our remove — so once writes on the id quiesce, the last index operation is an add whenever
    // the live row is a candidate, and no live candidate is ever left out of the index.
    private void _SyncReconcileCandidate(TimeJobEntity job)
    {
        var jobId = job.Id;

        if (_timeJobs.TryGetValue(jobId, out var live) && _IsReconcileCandidate(live))
        {
            _reconcileCandidates.TryAdd(jobId, 0);
        }
        else
        {
            _reconcileCandidates.TryRemove(jobId, out _);

            // A concurrent writer may have re-made the row a candidate between our re-read and our remove; re-check the
            // live row and re-add so the remove can never drop a candidate that is live again.
            if (_timeJobs.TryGetValue(jobId, out var afterRemove) && _IsReconcileCandidate(afterRemove))
            {
                _reconcileCandidates.TryAdd(jobId, 0);
            }
        }

        _SyncSkippedCascadeParent(jobId);

        _SyncDispatchGraceIndex(_timeJobs.TryGetValue(jobId, out var latestRow) ? latestRow : null, jobId);

        // If a child returns to Idle (via claim release/reclaim) or is edited into an eligible condition under an
        // already-Skipped parent that was previously evicted from _skippedCascadeParents, re-index that parent.
        if (
            _timeJobs.TryGetValue(jobId, out var current)
            && current.Status == JobStatus.Idle
            && current.ParentId is { } parentId
        )
        {
            _SyncSkippedCascadeParent(parentId);
        }
    }

    private void _SyncSkippedCascadeParent(Guid jobId)
    {
        if (
            _timeJobs.TryGetValue(jobId, out var live)
            && live.Status == JobStatus.Skipped
            && _childrenIndex.TryGetValue(jobId, out var children)
            && !children.IsEmpty
        )
        {
            _skippedCascadeParents.TryAdd(jobId, 0);
            return;
        }

        _skippedCascadeParents.TryRemove(jobId, out _);

        if (
            _timeJobs.TryGetValue(jobId, out var afterRemove)
            && afterRemove.Status == JobStatus.Skipped
            && _childrenIndex.TryGetValue(jobId, out var childrenAfter)
            && !childrenAfter.IsEmpty
        )
        {
            _skippedCascadeParents.TryAdd(jobId, 0);
        }
    }

    #region Time Job Methods

    public async IAsyncEnumerable<TimeJobEntity> QueueTimeJobsAsync(
        TimeJobEntity[] timeJobs,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();

        foreach (var timeJob in timeJobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Serialize workflow member and wait claims (including descendant pre-leasing) with signal/timeout/cancel/
            // deadline/rollback transitions under _keyedOperations so claims never race multi-row workflow writes.
            bool claimed;
            RowLeaseSnapshot granted;
            HashSet<Guid>? claimedIds = null;
            var claimNow = now;
            if (timeJob.WorkflowId is not null || JobContract.IsWorkflowWaitFunction(timeJob.Function))
            {
                lock (_keyedOperations)
                {
                    claimNow = _timeProvider.GetUtcNow();
                    claimed = _TryQueueSingleTimeJob(timeJob, claimNow, out granted);
                    if (claimed)
                    {
                        claimedIds = _ClaimIdleDescendants(timeJob.Id, granted, claimNow);
                    }
                }
            }
            else
            {
                claimed = _TryQueueSingleTimeJob(timeJob, claimNow, out granted);
                if (claimed)
                {
                    claimedIds = _ClaimIdleDescendants(timeJob.Id, granted, claimNow);
                }
            }

            if (claimed && claimedIds is not null)
            {
                timeJob.UpdatedAt = claimNow;
                timeJob.ChangedAt = _NextChangeMarker();
                timeJob.Lease = granted;
                timeJob.Status = JobStatus.Queued;

                // The peek-hydrated tree may include non-idle nodes (and their tails) the claim did not
                // lease; execute strictly the claimed set so nothing runs unclaimed.
                TimeJobSubtreeOperations.PruneToClaimedSet(timeJob, claimedIds);

                // The peek read the descendants before the claim leased them, so each one's generation is
                // re-read from the store: every descendant fences its writes on its own generation.
                _RefreshDescendantLeases(timeJob);

                yield return timeJob;
            }
        }
    }

    private bool _TryQueueSingleTimeJob(TimeJobEntity timeJob, DateTimeOffset now, out RowLeaseSnapshot granted)
    {
        granted = default;
        if (!_timeJobs.TryGetValue(timeJob.Id, out var existingTicker))
        {
            return false;
        }

        // Check if we can update (similar to optimistic concurrency). The due test reads the stored row, so
        // a reschedule after the peek that kept its stamp still keeps the row from running early.
        if (
            existingTicker.UpdatedAt != timeJob.UpdatedAt
            || !_IsDue(existingTicker, now)
            || !_CanAcquire(existingTicker)
            || _IsIncompatibleBackedOff(existingTicker, now)
            || !_WorkflowDeadlineAllowsClaim(existingTicker, now)
            || !_ParentGateAllowsClaim(existingTicker)
            || !_WorkflowCompletionAllowsClaim(existingTicker)
            || !_TryGrantForJob(existingTicker, now, out granted)
        )
        {
            return false;
        }

        var updatedTicker = _CloneTicker(existingTicker);
        updatedTicker.Lease = granted;
        updatedTicker.UpdatedAt = now;
        updatedTicker.ChangedAt = _NextChangeMarker();
        updatedTicker.Status = JobStatus.Queued;

        if (
            !_TryClaimWithinClusterLimit(existingTicker.Function, now, () =>
                _TryUpdateTimeJob(timeJob.Id, updatedTicker, existingTicker)
            )
        )
        {
            return false;
        }

        _SyncReconcileCandidate(updatedTicker);
        return true;
    }

    private void _RefreshDescendantLeases(TimeJobEntity node)
    {
        foreach (var child in node.Children)
        {
            if (_timeJobs.TryGetValue(child.Id, out var stored))
            {
                child.Lease = stored.Lease;
            }

            _RefreshDescendantLeases(child);
        }
    }

    private static bool _IsDue(TimeJobEntity timeJob, DateTimeOffset now)
    {
        if (timeJob.ScheduledAt is not { } due)
        {
            // Unarmed workflow wait rows (ScheduledAt == null) must never be claimed as due.
            return !JobContract.IsWorkflowWaitFunction(timeJob.Function);
        }

        // Wait timeouts never claim early under JobsDueSlack: a signal arriving right before due must still win.
        if (JobContract.IsWorkflowWaitFunction(timeJob.Function))
        {
            return due <= now;
        }

        return due <= now.Add(JobsDueSlack.Duration);
    }

    private HashSet<Guid> _ClaimIdleDescendants(Guid rootId, RowLeaseSnapshot rootLease, DateTimeOffset now)
    {
        // A workflow wait root is settled by the system timeout handler rather than executing its children in-tree,
        // so it must never pre-lease its Catch or OnSuccess descendants.
        if (_timeJobs.TryGetValue(rootId, out var root) && JobContract.IsWorkflowWaitFunction(root.Function))
        {
            return [rootId];
        }

        // Lease the non-timed in-tree subtree down to MaxChainDepth (root is depth 1) and return the exact
        // set of claimed ids (root + descendants). A timed child or a workflow wait node is a boundary (not descended
        // into, claimed independently); a non-idle child (terminalized by a sweep, or running) is ALSO a boundary —
        // the frontier stops there so a node below an unclaimable one is never leased and never executed. The caller
        // rebuilds the returned tree strictly from this set.
        var claimed = new HashSet<Guid> { rootId };
        var frontier = new List<Guid> { rootId };

        for (var depth = 1; frontier.Count != 0 && depth < _maxChainDepth; depth++)
        {
            var next = new List<Guid>();

            foreach (var parentId in frontier)
            {
                foreach (var childId in _GetChildrenIds(parentId))
                {
                    if (
                        !_timeJobs.TryGetValue(childId, out var child)
                        || child.ScheduledAt is not null
                        || JobContract.IsWorkflowWaitFunction(child.Function)
                        || !_WorkflowDeadlineAllowsClaim(child, now)
                    )
                    {
                        continue;
                    }

                    // Only descend into children we actually leased (were idle); stop at a non-idle frontier.
                    if (_ClaimIdleJob(childId, rootLease, now))
                    {
                        claimed.Add(childId);
                        next.Add(childId);
                    }
                }
            }

            frontier = next;
        }

        return claimed;
    }

    private bool _ClaimIdleJob(Guid jobId, RowLeaseSnapshot rootLease, DateTimeOffset now)
    {
        while (_timeJobs.TryGetValue(jobId, out var existing) && existing.Status == JobStatus.Idle)
        {
            var claimed = _CloneTicker(existing);
            claimed.Lease = _DescendantLease(existing.Lease, rootLease);
            claimed.UpdatedAt = now;
            claimed.ChangedAt = _NextChangeMarker();

            if (_TryUpdateTimeJob(jobId, claimed, existing))
            {
                _SyncReconcileCandidate(claimed);
                return true;
            }
        }

        return false;
    }

    public async IAsyncEnumerable<TimeJobEntity> QueueTimedOutTimeJobsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        var fallbackThreshold = now.AddSeconds(-1); // Fallback picks up tasks older than main 1-second window
        var saturated = _SaturatedClusterFunctions(now);

        // First, get the time jobs that need to be updated (matching EF query)
        // NOTE: we project to the raw job here and only build the full
        //       TimeJobEntity graph after we successfully acquire the lock.
        var timeJobsToUpdate = _timeJobs
            .Values.Where(x =>
                x.ScheduledAt != null
                && _CanFallbackClaim(x.Status, x.Lease, now)
                && !_IsCancelledWorkflowOrGroupMember(x)
                && _runFilter.Allows(x.Function)
                && !_IsIncompatibleBackedOff(x, now)
                && !saturated.Contains(x.Function)
                && x.ScheduledAt <= fallbackThreshold
                && _WorkflowDeadlineAllowsClaim(x, now)
                && _ParentGateAllowsClaim(x) // The fallback claims timed rows directly, so it is gated too
                && _WorkflowCompletionAllowsClaim(x)
            ) // Only tasks older than 1 second
            .OrderBy(x => x.ScheduledAt)
            .ThenBy(x => x.Id)
            .Take(_MaxFallbackClaimBatchSize)
            .ToArray();

        foreach (var job in timeJobsToUpdate)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeJobEntity? updatedTicker = null;
            RowLeaseSnapshot granted = default;
            HashSet<Guid>? claimedIds = null;
            if (job.WorkflowId is not null || JobContract.IsWorkflowWaitFunction(job.Function))
            {
                lock (_keyedOperations)
                {
                    var claimNow = _timeProvider.GetUtcNow();
                    updatedTicker = _TryQueueTimedOutSingleTimeJob(job, claimNow.AddSeconds(-1), claimNow, out granted);
                    if (updatedTicker is not null)
                    {
                        claimedIds = _ClaimIdleDescendants(job.Id, granted, claimNow);
                    }
                }
            }
            else
            {
                updatedTicker = _TryQueueTimedOutSingleTimeJob(job, fallbackThreshold, now, out granted);
                if (updatedTicker is not null)
                {
                    claimedIds = _ClaimIdleDescendants(job.Id, granted, now);
                }
            }

            if (updatedTicker is not null && claimedIds is not null)
            {
                // Only build the full hierarchy for successfully acquired jobs, pruned to the claimed set
                // so a non-idle node the claim stopped at — and its tail — never executes unclaimed.
                var hydrated = _ForQueueTimeJobs(updatedTicker);
                TimeJobSubtreeOperations.PruneToClaimedSet(hydrated, claimedIds);

                yield return hydrated;
            }
        }
    }

    private TimeJobEntity? _TryQueueTimedOutSingleTimeJob(
        TimeJobEntity job,
        DateTimeOffset fallbackThreshold,
        DateTimeOffset now,
        out RowLeaseSnapshot granted
    )
    {
        granted = default;
        if (!_timeJobs.TryGetValue(job.Id, out var existingTicker))
        {
            return null;
        }

        // Check if we can update (matching EF's Where condition)
        if (
            existingTicker.UpdatedAt != job.UpdatedAt
            || existingTicker.ScheduledAt > fallbackThreshold
            || !_CanFallbackClaim(existingTicker.Status, existingTicker.Lease, now)
            || !_runFilter.Allows(existingTicker.Function)
            || _IsIncompatibleBackedOff(existingTicker, now)
            || !_WorkflowDeadlineAllowsClaim(existingTicker, now)
            || !_ParentGateAllowsClaim(existingTicker)
            || !_WorkflowCompletionAllowsClaim(existingTicker)
            || !_TryGrantForJob(existingTicker, now, out granted)
        )
        {
            return null;
        }

        var updatedTicker = _CloneTicker(existingTicker);
        updatedTicker.Lease = granted;
        updatedTicker.UpdatedAt = now;
        updatedTicker.ChangedAt = _NextChangeMarker();
        updatedTicker.Status = JobStatus.Queued;

        if (
            !_TryClaimWithinClusterLimit(existingTicker.Function, now, () =>
                _TryUpdateTimeJob(job.Id, updatedTicker, existingTicker)
            )
        )
        {
            return null;
        }

        _SyncReconcileCandidate(updatedTicker);
        return updatedTicker;
    }

    public Task<CancelledReleasedTimeJob[]> ReleaseAcquiredTimeJobsAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return Task.FromResult(Array.Empty<CancelledReleasedTimeJob>());
        }

        var now = _timeProvider.GetUtcNow();
        List<CancelledReleasedTimeJob>? cancelled = null;

        foreach (var row in rows)
        {
            var id = row.Key;
            var targetGeneration = row.Generation;
            while (_timeJobs.TryGetValue(id, out var job))
            {
                // Release only this owner's claimed-but-not-started rows (the EF WhereReleasableBy mirror). Idle
                // leased rows are running chains' descendants — stripping them would break continuations.
                if (!_IsReleasable(job.Status, job.Lease, claimOwner))
                {
                    break;
                }

                if (_IsCancelledWorkflowOrGroupMember(job))
                {
                    if (RowLeaseRules.Settle(job.Lease, targetGeneration, now) is not { Wrote: true } settled)
                    {
                        break;
                    }

                    var cancelledTicker = _CloneTicker(job);
                    cancelledTicker.Lease = settled.Next;
                    cancelledTicker.Status = JobStatus.Cancelled;
                    cancelledTicker.ExecutedAt = now;
                    cancelledTicker.UpdatedAt = now;
                    cancelledTicker.ChangedAt = _NextChangeMarker();

                    if (_TryUpdateTimeJob(id, cancelledTicker, job))
                    {
                        if (JobContract.IsWorkflowWaitFunction(job.Function))
                        {
                            lock (_keyedOperations)
                            {
                                _CloseSignalKeysForJobsLocked([id], now);
                            }
                        }

                        _SyncReconcileCandidate(cancelledTicker);
                        _SettleUntimedChildrenOfEndedRow(id, now);
                        (cancelled ??= []).Add(
                            new CancelledReleasedTimeJob
                            {
                                Id = job.Id,
                                Function = job.Function,
                                ParentId = job.ParentId,
                                WorkflowId = job.WorkflowId,
                                JoinId = job.JoinId,
                                RetryCount = job.RetryCount,
                            }
                        );
                        break;
                    }

                    continue;
                }

                if (RowLeaseRules.Release(job.Lease, targetGeneration, now) is not { Wrote: true } released)
                {
                    break;
                }

                var updatedTicker = _CloneTicker(job);
                updatedTicker.Lease = released.Next;
                updatedTicker.Status = JobStatus.Idle;
                updatedTicker.UpdatedAt = now;
                updatedTicker.ChangedAt = _NextChangeMarker();

                if (_TryUpdateTimeJob(id, updatedTicker, job))
                {
                    _SyncReconcileCandidate(updatedTicker);
                    break;
                }
            }
        }

        return Task.FromResult(cancelled is null ? Array.Empty<CancelledReleasedTimeJob>() : [.. cancelled]);
    }

    // Graceful-stop releases: the dead-node transitions without the RetryCount + 1, fenced on an InProgress row whose
    // live lease is still the claimed generation. A lost compare-and-swap re-reads the row, so a concurrent writer that
    // left the attempt current does not turn the release into a miss.
    public Task<JobStatus?> ReleaseInProgressTimeJobAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            _SettleInterruptedTimeJob(
                row,
                reason: null,
                retryAfter: null,
                NodeDeathPolicy.Retry,
                insertAttemptWhenMissing: false
            )
        );
    }

    public Task<JobStatus?> SettleInterruptedTimeJobAsync(
        FencedRow<Guid> row,
        string reason,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNullOrEmpty(reason);
        Argument.IsPositiveOrZero(retryAfter);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(
            _SettleInterruptedTimeJob(row, reason, retryAfter, policyOverride: null, insertAttemptWhenMissing: true)
        );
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

    public Task<JobStatus?> RescheduleTimeJobRetryAsync(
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

        return Task.FromResult(
            _SettleInterruptedTimeJob(
                row,
                reason: null,
                retryAfter,
                NodeDeathPolicy.Retry,
                insertAttemptWhenMissing: true,
                retryCount,
                failedAttempt
            )
        );
    }

    // A policy override settles the row as that policy; without one, the row's own node-death policy decides. Retry
    // releases the attempt so the row is claimable at once; the terminal policies settle it. A retry count, when
    // given, replaces the stored one on the Retry path (a failed run rescheduled to wait out its delay). A workflow or
    // fan-out member with CancelRequested set always settles Cancelled under the same lease fence.
    private JobStatus? _SettleInterruptedTimeJob(
        FencedRow<Guid> row,
        string? reason,
        TimeSpan? retryAfter,
        NodeDeathPolicy? policyOverride,
        bool insertAttemptWhenMissing,
        int? retryCount = null,
        JobAttemptEnd? failedAttempt = null
    )
    {
        while (_timeJobs.TryGetValue(row.Key, out var current) && current.Status == JobStatus.InProgress)
        {
            var now = _timeProvider.GetUtcNow();
            if (_IsCancelledWorkflowOrGroupMember(current))
            {
                var settledCancel = RowLeaseRules.Settle(current.Lease, row.Generation, now);
                if (!settledCancel.Wrote)
                {
                    return null;
                }

                var cancelled = _CloneTicker(current);
                cancelled.Lease = settledCancel.Next;
                cancelled.Status = JobStatus.Cancelled;
                cancelled.AttemptStartedAt = null;
                cancelled.ExecutedAt = now;
                cancelled.UpdatedAt = now;
                cancelled.ChangedAt = _NextChangeMarker();

                if (_TryUpdateTimeJob(row.Key, cancelled, current))
                {
                    if (JobContract.IsWorkflowWaitFunction(current.Function))
                    {
                        lock (_keyedOperations)
                        {
                            _CloseSignalKeysForJobsLocked([row.Key], now);
                        }
                    }

                    _CloseAttempt(
                        _timeJobAttempts,
                        row.Key,
                        current.Lease.Holder,
                        new JobAttemptEnd
                        {
                            Outcome = JobAttemptOutcome.Cancelled,
                            EndedAt = now,
                            ExceptionMessage = reason,
                        },
                        insertWhenMissing: insertAttemptWhenMissing
                    );
                    _SyncReconcileCandidate(cancelled);
                    _SettleUntimedChildrenOfEndedRow(row.Key, now);
                    if (current.WorkflowId is { } cancelledWorkflowId)
                    {
                        _ReleaseReadyWorkflowCompletion(cancelledWorkflowId, now);
                    }

                    return JobStatus.Cancelled;
                }

                continue;
            }

            var policy = policyOverride ?? current.OnNodeDeath;
            var transition = policy is NodeDeathPolicy.MarkFailed or NodeDeathPolicy.Skip
                ? RowLeaseRules.Settle(current.Lease, row.Generation, now)
                : RowLeaseRules.Release(current.Lease, row.Generation, now);

            if (!transition.Wrote)
            {
                return null;
            }

            var updated = _CloneTicker(current);
            updated.Lease = transition.Next;
            updated.AttemptStartedAt = null;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            switch (policy)
            {
                case NodeDeathPolicy.MarkFailed:
                    updated.Status = JobStatus.Failed;
                    updated.ExceptionMessage = reason;
                    updated.FailureFingerprint = JobFailureFingerprints.InterruptedByShutdown;
                    updated.ExecutedAt = now;
                    break;
                case NodeDeathPolicy.Skip:
                    updated.Status = JobStatus.Skipped;
                    updated.SkippedReason = reason;
                    updated.ExecutedAt = now;
                    break;
                default:
                    updated.Status = JobStatus.Idle;
                    if (retryCount is { } count)
                    {
                        updated.RetryCount = count;
                    }

                    if (failedAttempt?.FailureFingerprint is { } fingerprint)
                    {
                        updated.FailureFingerprint = fingerprint;
                    }

                    // The remaining wait runs from the settle's instant.
                    if (retryAfter is { } remaining)
                    {
                        updated.ScheduledAt = JobContract.SafeAddOffset(now, remaining);
                    }

                    _RestampEligibleAt(updated, now);
                    break;
            }

            bool swapped;
            if (JobContract.IsWorkflowCompletionFunction(current.Function))
            {
                // Serialize workflow completion-row transitions with _DrainWorkflowForTerminationLocked and
                // CompleteWorkflowAsync so a completion CAS never races an active workflow drain.
                lock (_keyedOperations)
                {
                    swapped = _TryUpdateTimeJob(row.Key, updated, current);
                }
            }
            else
            {
                swapped = _TryUpdateTimeJob(row.Key, updated, current);
            }

            if (swapped)
            {
                if (failedAttempt is not null)
                {
                    // A deferred retry: the failed attempt closes with its own end, as the executor's retry write
                    // would have closed it.
                    _CloseAttempt(
                        _timeJobAttempts,
                        row.Key,
                        current.Lease.Holder,
                        failedAttempt,
                        insertWhenMissing: true
                    );
                    _SyncReconcileCandidate(updated);
                    return updated.Status;
                }

                _CloseInterruptedAttempt(
                    _timeJobAttempts,
                    row.Key,
                    current.Lease.Holder,
                    reason,
                    policyOverride,
                    current.OnNodeDeath,
                    now,
                    insertAttemptWhenMissing
                );
                _SyncReconcileCandidate(updated);

                // The executor keeps a settled row's children for the next owner, but a row settled Failed or Skipped
                // has none: it is never claimed again.
                if (updated.Status is JobStatus.Failed or JobStatus.Skipped)
                {
                    _SettleUntimedChildrenOfEndedRow(row.Key, now);
                    if (current.WorkflowId is { } settledWorkflowId)
                    {
                        _ReleaseReadyWorkflowCompletion(settledWorkflowId, now);
                    }
                }

                return updated.Status;
            }
        }

        return null;
    }

    private static bool _IsReleasable(JobStatus status, RowLeaseSnapshot lease, string claimOwner)
    {
        return status == JobStatus.Queued && _IsHeldBy(lease, claimOwner);
    }

    public Task<EarliestTimeJobs> GetEarliestTimeJobsAsync(CancellationToken cancellationToken = default)
    {
        // This provider IS the store, so its own TimeProvider is the store clock — there is no node/store skew to
        // reconcile here, and reporting the instant keeps the caller's wake arithmetic identical across providers.
        var now = _timeProvider.GetUtcNow();
        var oneSecondAgo = now.AddSeconds(-1);
        var saturated = _SaturatedClusterFunctions(now);

        // Base query: same filter as EF provider, but over the snapshot. A timed descendant surfaces here as
        // its own candidate (excluded from the in-tree walk), so the parent gate keeps it out until its parent matched.
        var baseQuery = _timeJobs
            .Values.Where(x =>
                x.ScheduledAt != null
                && _CanPeek(x, now)
                && x.ScheduledAt >= oneSecondAgo
                && !saturated.Contains(x.Function)
                && _WorkflowDeadlineAllowsClaim(x, now)
                && _ParentGateAllowsClaim(x)
                && _WorkflowCompletionAllowsClaim(x)
            )
            .ToArray();

        // Get minimum scheduled time: a single pass, not a sort of every peekable row
        var minScheduledAt = baseQuery.Min(x => x.ScheduledAt);

        if (minScheduledAt == null)
        {
            return Task.FromResult(new EarliestTimeJobs { StoreNow = now });
        }

        // Round the minimum scheduled time down to its second
        var minSecond = minScheduledAt.Value.TruncateToSeconds();
        var atMaxSecond = DateTimeOffset.MaxValue - minSecond < TimeSpan.FromSeconds(1);

        // Fetch all jobs within that complete second and map using the children lookup
        var result = (
            atMaxSecond
                ? baseQuery.Where(x => x.ScheduledAt >= minSecond)
                : baseQuery.Where(x => x.ScheduledAt >= minSecond && x.ScheduledAt < minSecond.AddSeconds(1))
        )
            .OrderBy(x => x.ScheduledAt)
            .Select(_ForQueueTimeJobs)
            .ToArray();

        return Task.FromResult(new EarliestTimeJobs { StoreNow = now, Jobs = result });
    }

    public Task<int> UpdateTimeJobAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        if (functionContext.ClaimedRow is not { } row)
        {
            return Task.FromResult(0);
        }

        // Retry a lost compare-and-swap: a concurrent write to the same running row (a renewal, a progress write, a
        // cancellation request) is not a lost lease, and only the generation fence below may answer 0.
        while (_timeJobs.TryGetValue(row.Key, out var job))
        {
            if (_IsReplayedEnd(job.Lease, row.Generation, functionContext, _timeProvider.GetUtcNow()))
            {
                return Task.FromResult(1);
            }

            // Completion fence: only the claimed generation may write a non-terminal row, so a swept, reclaimed, or
            // revoked attempt's late completion does not clobber the row.
            if (!_IsNonTerminal(job.Status))
            {
                return Task.FromResult(0);
            }

            // A start needs a row not yet running, so a duplicate start of the same claim cannot restart it.
            if (_StartsExecution(functionContext) && !ChainRunConditionRules.CanStart(job.Status, job.ParentId))
            {
                return Task.FromResult(0);
            }

            if (functionContext.RequireNotCancelRequested && job.CancelRequested)
            {
                return Task.FromResult(0);
            }

            var updatedTicker = _CloneTicker(job);
            _ApplyFunctionContextToTicker(updatedTicker, functionContext);

            var now = _timeProvider.GetUtcNow();
            if (
                _ClaimedWriteLease(job.Lease, row.Generation, updatedTicker.Status, functionContext, now)
                is not { } lease
            )
            {
                return Task.FromResult(0);
            }

            if (_StartsExecution(functionContext))
            {
                updatedTicker.AttemptStartedAt = now;
                if (!_ClampLeaseForWorkflowLimits(updatedTicker, lease, now, out lease))
                {
                    return Task.FromResult(0);
                }
            }
            else if (functionContext.ResetAttemptStartedAt && updatedTicker.Status == JobStatus.InProgress)
            {
                updatedTicker.AttemptStartedAt = now;
            }
            else if (updatedTicker.Status == JobStatus.Idle || !_IsNonTerminal(updatedTicker.Status))
            {
                updatedTicker.AttemptStartedAt = null;
            }

            updatedTicker.Lease = lease;

            var isSuccessTransition = updatedTicker.Status is JobStatus.Succeeded or JobStatus.DueDone;
            var requiresKeyedLock = isSuccessTransition || updatedTicker.WorkflowId is not null;
            bool swapped;
            List<DiscardedWaitEarlyReply>? discardedEarlyReplies = null;
            if (requiresKeyedLock)
            {
                lock (_keyedOperations)
                {
                    swapped = _TryUpdateTimeJob(row.Key, updatedTicker, job);
                    if (swapped && isSuccessTransition)
                    {
                        var pendingResult = functionContext.PropertiesToUpdate.Contains(
                            nameof(JobExecutionState.PendingStepResult)
                        )
                            ? functionContext.PendingStepResult
                            : null;
                        _ApplySuccessValuesLocked(JobValueOwnerKind.TimeJob, row.Key, pendingResult, now);
                        if (updatedTicker.WorkflowId is not null)
                        {
                            discardedEarlyReplies = [];
                            _ArmMatchingChildWaitsLocked(row.Key, updatedTicker, now, discarded: discardedEarlyReplies);
                        }
                    }
                }
            }
            else
            {
                swapped = _TryUpdateTimeJob(row.Key, updatedTicker, job);
            }

            if (swapped)
            {
                _LogDiscardedEarlyReplies(discardedEarlyReplies);
                _CloseExecutorAttempt(_timeJobAttempts, functionContext);
                _SyncReconcileCandidate(updatedTicker);
                return Task.FromResult(1);
            }
        }

        return Task.FromResult(0);
    }

    public Task<byte[]> GetTimeJobRequestAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_timeJobs.TryGetValue(id, out var job))
        {
            return Task.FromResult(job.Request?.ToArray() ?? []);
        }

        return Task.FromResult(Array.Empty<byte>());
    }

    public Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (true)
            {
                if (
                    !_timeJobs.TryGetValue(jobId, out var job)
                    || JobContract.IsWorkflowCompletionFunction(job.Function)
                    || job.IsCompensationJob
                )
                {
                    return Task.FromResult(false);
                }

                if (
                    job.CancelRequested
                    || job.Status is not (JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress)
                )
                {
                    return Task.FromResult(false);
                }

                var now = _timeProvider.GetUtcNow();
                var updated = _CloneTicker(job);
                updated.CancelRequested = true;
                updated.CancelRequestedAt = now;
                updated.UpdatedAt = now;
                updated.ChangedAt = _NextChangeMarker();

                if (
                    job.Status == JobStatus.Idle
                    && (job.BusinessKey is null || job.Lease.State != RowLeaseState.Active)
                )
                {
                    // A cancel that terminalizes the row ends any attempt still leased on it.
                    updated.Status = JobStatus.Cancelled;
                    updated.ExecutedAt = now;
                    updated.AttemptStartedAt = null;
                    updated.Lease = _Revoked(job.Lease);
                }
                else if (
                    job.WorkflowId is not null
                    && updated.Lease.State == RowLeaseState.Active
                    && updated.Lease.ExpiresAt is { } expiresAt
                )
                {
                    var graceDeadline = JobContract.SafeAddOffset(now, _workflowCancellationGrace);
                    if (expiresAt > graceDeadline)
                    {
                        updated.Lease = updated.Lease with { ExpiresAt = graceDeadline };
                    }
                }

                if (!_TryUpdateTimeJob(jobId, updated, job))
                {
                    continue;
                }

                _SyncReconcileCandidate(updated);

                if (updated.Status == JobStatus.Cancelled && JobContract.IsWorkflowWaitFunction(updated.Function))
                {
                    _CloseSignalKeysForJobsLocked([jobId], now);
                }

                if (job.Status == JobStatus.Idle)
                {
                    // Non-timed children keep the existing cancellation handling. The cancelled parent's TIMED
                    // children are reconciled by ApplyParentTerminalRunConditionsAsync, driven post-cancellation by the
                    // manager so the released-child scheduler wake is threaded through the same path as the executor/sweep
                    // reconcile (and by the poll-time / sweep reconcile as a backstop).
                    _ApplyCancelledParentRunConditions(jobId, now);
                }

                if (job.WorkflowId is { } workflowId)
                {
                    _BringFutureWorkflowCompletionForward(workflowId, now);
                }

                return Task.FromResult(true);
            }
        }
    }

    public Task<JoinGroupCancellation> RequestJoinGroupCancellationAsync(
        Guid fanOutId,
        CancellationToken cancellationToken = default
    )
    {
        lock (_keyedOperations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (
                !_timeJobs.TryGetValue(fanOutId, out var fanOut)
                || fanOut.Status is not (JobStatus.Succeeded or JobStatus.DueDone)
            )
            {
                return Task.FromResult(JoinGroupCancellation.Refused);
            }

            var join = _timeJobs.Values.FirstOrDefault(x => x.ParentId == fanOutId && x.JoinPolicy is not null);
            if (join is null || join.Status is not (JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress))
            {
                return Task.FromResult(JoinGroupCancellation.Refused);
            }

            var now = _timeProvider.GetUtcNow();
            var accepted = false;
            List<Guid> cancelled = [];

            // The join first, then its branches, the order the relational providers lock them in.
            var members = new[] { join.Id }.Concat(
                _timeJobs.Values.Where(x => x.JoinId == join.Id).Select(x => x.Id).Order()
            );

            foreach (var memberId in members)
            {
                switch (_RequestGroupMemberCancellation(memberId, now))
                {
                    case GroupMemberCancel.Cancelled:
                        accepted = true;
                        cancelled.Add(memberId);
                        _ApplyCancelledParentRunConditions(memberId, now);
                        break;
                    case GroupMemberCancel.Requested:
                        accepted = true;
                        break;
                }
            }

            if (accepted && fanOut.WorkflowId is { } workflowId)
            {
                _BringFutureWorkflowCompletionForward(workflowId, now);
            }

            return Task.FromResult(
                accepted ? new JoinGroupCancellation { Accepted = true, CancelledIds = cancelled } : default
            );
        }
    }

    private enum GroupMemberCancel
    {
        Unchanged,
        Requested,
        Cancelled,
    }

    // The single-row cancel's transition for one group row, retried against a row that changed under the swap.
    private GroupMemberCancel _RequestGroupMemberCancellation(Guid jobId, DateTimeOffset now)
    {
        while (true)
        {
            if (
                !_timeJobs.TryGetValue(jobId, out var job)
                || job.IsCompensationJob
                || job.CancelRequested
                || job.Status is not (JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress)
            )
            {
                return GroupMemberCancel.Unchanged;
            }

            var updated = _CloneTicker(job);
            updated.CancelRequested = true;
            updated.CancelRequestedAt = now;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            var ends =
                job.Status == JobStatus.Idle && (job.BusinessKey is null || job.Lease.State != RowLeaseState.Active);
            if (ends)
            {
                updated.Status = JobStatus.Cancelled;
                updated.ExecutedAt = now;
                updated.AttemptStartedAt = null;
                updated.Lease = _Revoked(job.Lease);
            }
            else if (
                job.WorkflowId is not null
                && updated.Lease.State == RowLeaseState.Active
                && updated.Lease.ExpiresAt is { } expiresAt
            )
            {
                var graceDeadline = JobContract.SafeAddOffset(now, _workflowCancellationGrace);
                if (expiresAt > graceDeadline)
                {
                    updated.Lease = updated.Lease with { ExpiresAt = graceDeadline };
                }
            }

            if (!_TryUpdateTimeJob(jobId, updated, job))
            {
                continue;
            }

            _SyncReconcileCandidate(updated);
            return ends ? GroupMemberCancel.Cancelled : GroupMemberCancel.Requested;
        }
    }

    public Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (
            !_timeJobs.TryGetValue(jobId, out var job)
            || job.Status != JobStatus.InProgress
            || !_IsHeldBy(job.Lease, _ownerId)
        )
        {
            return Task.FromResult<bool?>(null);
        }

        return Task.FromResult<bool?>(job.CancelRequested);
    }

    private void _ApplyCancelledParentRunConditions(Guid parentId, DateTimeOffset now)
    {
        _SettleUntimedChildren(
            parentId,
            _RunsAfterCancelled,
            ChainRunConditionRules.ParentCancelledSkipReason,
            ChainRunConditionRules.ParentCancelledCascadeSkipReason,
            now,
            closeSignalKeys: true
        );
    }

    // Settles the untimed children of a row that a reclaim or a shutdown settle ended Failed or Skipped. The executor
    // runs or skips a parent's untimed children in-process once the parent's terminal write lands, so a parent that
    // ends any other way leaves them Idle with no due time, which no claim selects. A gated child gets a due time and
    // its lease revoked, so it waits behind the parent-terminal gate as a timed child: the timed-child reconcile
    // releases it when the parent's state matches its run condition and skips its subtree when it does not. A child
    // the gate does not hold would run without waiting, so it is skipped with its subtree, as the executor skips it
    // after a terminal parent. Mirrors the EF provider's settle of the same rows.
    private void _SettleUntimedChildrenOfEndedRow(Guid parentId, DateTimeOffset now)
    {
        _SettleUntimedChildren(
            parentId,
            ChainRunConditionRules.IsParentTerminalGated,
            "Parent job ended outside the executor and did not satisfy the job run condition.",
            "Ancestor job was skipped after its parent ended outside the executor.",
            now,
            closeSignalKeys: false
        );
    }

    // Gives each Idle untimed child of parentId whose run condition passes releases a due time of now, and skips every
    // other one with its subtree. Unarmed wait nodes are never stamped with ScheduledAt here — they are armed or
    // skipped through the wait arm/reconcile path so a Reserved key is never stamped due.
    private void _SettleUntimedChildren(
        Guid parentId,
        Func<RunCondition?, bool> releases,
        string skipReason,
        string cascadeReason,
        DateTimeOffset now,
        bool closeSignalKeys = false
    )
    {
        foreach (var childId in _GetChildrenIds(parentId))
        {
            while (_timeJobs.TryGetValue(childId, out var child))
            {
                if (child.Status != JobStatus.Idle || child.ScheduledAt is not null)
                {
                    break;
                }

                if (JobContract.IsWorkflowWaitFunction(child.Function))
                {
                    if (!releases(child.RunCondition))
                    {
                        _SkipRejectedBranch(
                            childId,
                            now,
                            skipReason,
                            cascadeReason,
                            requireUnscheduled: true,
                            closeSignalKeys: closeSignalKeys
                        );
                    }

                    break;
                }

                if (releases(child.RunCondition))
                {
                    var released = _CloneTicker(child);
                    released.ScheduledAt = now;
                    released.Lease = _Revoked(child.Lease);
                    released.UpdatedAt = now;
                    released.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(childId, released, child))
                    {
                        continue;
                    }

                    // The re-stamped non-timed child now carries a ScheduledAt, so it enters the reconcile-candidate
                    // state (E1) — index it so the terminal-timed-child reconcile can still reach it.
                    _SyncReconcileCandidate(released);
                    break;
                }

                _SkipRejectedBranch(
                    childId,
                    now,
                    skipReason,
                    cascadeReason,
                    requireUnscheduled: true,
                    closeSignalKeys: closeSignalKeys
                );
                break;
            }
        }
    }

    // Settles any Idle untimed child of an already-terminal parent whose claim lapsed or was released, mirroring EF's
    // ReclaimStalledTimeJobsAsync. Re-checks every invariant against the live row inside the CAS loop so a concurrent
    // live child claim or transition is never overwritten. Unarmed workflow wait rows are never pre-leased, so stranded
    // wait recovery includes them regardless of Lease.State and routes matching ones through the wait arm path.
    private void _SettleStrandedUntimedChildren(DateTimeOffset now)
    {
        var candidateIds = _timeJobs
            .Values.Where(x =>
                x.Status == JobStatus.Idle
                && x.ScheduledAt is null
                && x.ParentId is { } parentId
                && (
                    JobContract.IsWorkflowWaitFunction(x.Function)
                    || (x.Lease.State != RowLeaseState.Idle && !_IsLeaseLive(x.Lease, now))
                )
                && _timeJobs.TryGetValue(parentId, out var parent)
                && ChainRunConditionRules.IsTerminal(parent.Status)
            )
            .Select(x => x.Id)
            .ToArray();

        foreach (var childId in candidateIds)
        {
            while (_timeJobs.TryGetValue(childId, out var child))
            {
                if (
                    child.Status != JobStatus.Idle
                    || child.ScheduledAt is not null
                    || child.ParentId is not { } parentId
                    || !_timeJobs.TryGetValue(parentId, out var parent)
                    || !ChainRunConditionRules.IsTerminal(parent.Status)
                )
                {
                    break;
                }

                if (JobContract.IsWorkflowWaitFunction(child.Function))
                {
                    List<DiscardedWaitEarlyReply>? discarded = null;
                    lock (_keyedOperations)
                    {
                        if (
                            !_timeJobs.TryGetValue(childId, out var liveWait)
                            || liveWait.Status != JobStatus.Idle
                            || liveWait.ScheduledAt is not null
                            || !_timeJobs.TryGetValue(parentId, out var liveParent)
                            || !ChainRunConditionRules.IsTerminal(liveParent.Status)
                        )
                        {
                            break;
                        }

                        if (
                            ChainRunConditionRules.ParentTerminalMatches(
                                liveWait.RunCondition,
                                liveParent.Status,
                                liveParent.SelectedDecisionPath,
                                liveWait.DecisionPath
                            )
                        )
                        {
                            discarded = [];
                            _ArmWaitLocked(liveWait.Id, liveParent.ExecutedAt ?? now, now, discarded: discarded);
                        }
                        else if (liveParent.Status != JobStatus.Skipped)
                        {
                            var isCancelSkip = liveParent.Status == JobStatus.Cancelled;
                            var isDecisionMismatch = liveWait.RunCondition == RunCondition.OnDecision;
                            _SkipRejectedBranch(
                                liveWait.Id,
                                now,
                                isCancelSkip ? ChainRunConditionRules.ParentCancelledSkipReason
                                    : isDecisionMismatch ? ChainRunConditionRules.DecisionPathNotSelectedReason
                                    : ChainRunConditionRules.RunConditionMismatchReason,
                                isCancelSkip ? ChainRunConditionRules.ParentCancelledCascadeSkipReason
                                    : isDecisionMismatch ? ChainRunConditionRules.DecisionDescendantSkippedReason
                                    : _AncestorSkippedReason,
                                closeSignalKeys: ChainRunConditionRules.ShouldCloseWaitSignalForNonSkippedAncestor(
                                    liveParent.Status,
                                    liveParent.Function
                                )
                            );
                        }
                    }

                    _LogDiscardedEarlyReplies(discarded);
                    break;
                }

                if (child.Lease.State == RowLeaseState.Idle || _IsLeaseLive(child.Lease, now))
                {
                    break;
                }

                if (ChainRunConditionRules.IsParentTerminalGated(child.RunCondition))
                {
                    var released = _CloneTicker(child);
                    released.ScheduledAt = now;
                    if (released.WorkflowId is not null && !JobContract.IsReservedWorkflowFunction(released.Function))
                    {
                        released.EligibleAt ??= _ComputeEligibleAt(released, now);
                    }

                    released.Lease = _Abandoned(child.Lease, now);
                    released.UpdatedAt = now;
                    released.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(childId, released, child))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(released);
                    break;
                }

                var skipped = _CloneTicker(child);
                skipped.Status = JobStatus.Skipped;
                skipped.ExecutedAt = now;
                skipped.Lease = _Abandoned(child.Lease, now);
                skipped.SkippedReason = ChainRunConditionRules.RunConditionMismatchReason;
                skipped.UpdatedAt = now;
                skipped.ChangedAt = _NextChangeMarker();
                if (!_TryUpdateTimeJob(childId, skipped, child))
                {
                    continue;
                }

                _SyncReconcileCandidate(skipped);
                var skippedIds = new List<Guid> { childId };
                foreach (var descendantId in _GetChildrenIds(childId))
                {
                    _SkipRejectedBranchCore(
                        descendantId,
                        now,
                        _AncestorSkippedReason,
                        _AncestorSkippedReason,
                        requireUnscheduled: false,
                        skippedIds
                    );
                }

                OnPrunedRowsSkipped?.Invoke(skippedIds);

                break;
            }
        }
    }

    /// <summary>
    /// Extension hook invoked right after pruned rows transition to <see cref="JobStatus.Skipped"/>.
    /// Waits and signal-key closure will attach here to close reserved signal keys atomically with the prune.
    /// </summary>
    internal Action<IReadOnlyCollection<Guid>>? OnPrunedRowsSkipped { get; set; }

    // Skips an idle branch and cascades the skip to its whole subtree, returning the number of rows skipped. The node
    // uses <paramref name="reason"/>; every descendant uses <paramref name="cascadeReason"/>. When
    // <paramref name="requireUnscheduled"/> is set the node is skipped only if it has no ScheduledAt (the
    // cancellation path's non-timed filter); the cascade always skips regardless (a skipped node's whole tail dies).
    private int _SkipRejectedBranch(
        Guid jobId,
        DateTimeOffset now,
        string reason,
        string cascadeReason,
        bool requireUnscheduled = false,
        bool closeSignalKeys = false
    )
    {
        var skippedIds = new List<Guid>();
        if (closeSignalKeys)
        {
            // Hold _keyedOperations across both the Skipped transition and signal-key closure so a concurrent
            // SignalAsync can never observe a skipped wait's key still Reserved and acknowledge a reply that is
            // immediately discarded.
            lock (_keyedOperations)
            {
                _SkipRejectedBranchCore(jobId, now, reason, cascadeReason, requireUnscheduled, skippedIds);
                if (skippedIds.Count > 0)
                {
                    _CloseSignalKeysForJobsLocked(skippedIds, now);
                }
            }
        }
        else
        {
            _SkipRejectedBranchCore(jobId, now, reason, cascadeReason, requireUnscheduled, skippedIds);
        }

        if (skippedIds.Count > 0)
        {
            OnPrunedRowsSkipped?.Invoke(skippedIds);
        }

        return skippedIds.Count;
    }

    private void _SkipRejectedBranchCore(
        Guid jobId,
        DateTimeOffset now,
        string reason,
        string cascadeReason,
        bool requireUnscheduled,
        List<Guid> skippedIds,
        bool excludeUngatedTimed = false
    )
    {
        while (_timeJobs.TryGetValue(jobId, out var job))
        {
            if (
                job.Status != JobStatus.Idle
                || (requireUnscheduled && job.ScheduledAt is not null)
                || (
                    excludeUngatedTimed
                    && job.ScheduledAt is not null
                    && job.RunCondition is null or RunCondition.InProgress
                )
            )
            {
                return;
            }

            var skipped = _CloneTicker(job);
            skipped.Status = JobStatus.Skipped;
            skipped.ExecutedAt = now;
            skipped.Lease = _Revoked(job.Lease);
            skipped.SkippedReason = reason;
            skipped.UpdatedAt = now;
            skipped.ChangedAt = _NextChangeMarker();
            if (_TryUpdateTimeJob(jobId, skipped, job))
            {
                _SyncReconcileCandidate(skipped);
                skippedIds.Add(jobId);
                break;
            }
        }

        foreach (var childId in _GetChildrenIds(jobId))
        {
            _SkipRejectedBranchCore(
                childId,
                now,
                cascadeReason,
                cascadeReason,
                requireUnscheduled: false,
                skippedIds,
                excludeUngatedTimed
            );
        }
    }

    private static bool _RunsAfterCancelled(RunCondition? runCondition) =>
        runCondition
            is RunCondition.OnCancelled
                or RunCondition.OnFailureOrCancelled
                or RunCondition.OnAnyCompletedStatus;

    // Cascade skip-reason for descendants of a timed child whose parent's run condition did not match; the
    // direct-child mismatch reason is the shared ChainRunConditionRules.RunConditionMismatchReason.
    private const string _AncestorSkippedReason =
        "Ancestor job was skipped after its parent's run condition did not match.";

    public Task<DateTimeOffset?> ApplyParentTerminalRunConditionsAsync(
        Guid? parentId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        var (earliest, _) = _ReconcileTerminalTimedChildren(parentId, skipOnly: false, now);

        return Task.FromResult(earliest);
    }

    public Task<DateTimeOffset?> ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();

        foreach (var childId in _GetChildrenIds(fanOutId))
        {
            if (
                _timeJobs.TryGetValue(childId, out var join)
                && join.JoinPolicy is not null
                && join.Status == JobStatus.Idle
                && join.ScheduledAt is not null
                && _ParentGateAllowsClaim(join)
            )
            {
                return Task.FromResult(_ReleaseMatchingTimedChild(join.Id, now));
            }
        }

        return Task.FromResult<DateTimeOffset?>(null);
    }

    public Task<int> SkipStrandedTimedChildrenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        var (_, skipped) = _ReconcileTerminalTimedChildren(parentId: null, skipOnly: true, now);

        return Task.FromResult(skipped);
    }

    public Task<int> CascadeSkipDescendantsAsync(
        Guid[] skippedParentIds,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(skippedParentIds);
        Argument.IsNotNullOrWhiteSpace(reason);
        cancellationToken.ThrowIfCancellationRequested();

        if (skippedParentIds.Length == 0)
        {
            return Task.FromResult(0);
        }

        var now = _timeProvider.GetUtcNow();
        var skippedIds = new List<Guid>();

        lock (_keyedOperations)
        {
            foreach (var parentId in skippedParentIds)
            {
                foreach (var childId in _GetChildrenIds(parentId))
                {
                    _SkipRejectedBranchCore(
                        childId,
                        now,
                        reason,
                        reason,
                        requireUnscheduled: false,
                        skippedIds,
                        excludeUngatedTimed: true
                    );
                }
            }

            if (skippedIds.Count > 0)
            {
                // Close signal keys atomically under _keyedOperations for any skipped wait whose first non-Skipped
                // ancestor is a closing cause, keeping Reserved keys under failed non-wait parents.
                var closingIds = skippedIds
                    .Where(id =>
                        _timeJobs.TryGetValue(id, out var row)
                        && JobContract.IsWorkflowWaitFunction(row.Function)
                        && _ShouldCloseSignalKeysForSkippedRow(id, reason)
                    )
                    .ToList();
                if (closingIds.Count > 0)
                {
                    _CloseSignalKeysForJobsLocked(closingIds, now);
                }
            }
        }

        if (skippedIds.Count > 0)
        {
            OnPrunedRowsSkipped?.Invoke(skippedIds);
        }

        return Task.FromResult(skippedIds.Count);
    }

    private bool _HasPendingCascadeChild(Guid parentId)
    {
        if (
            !_timeJobs.TryGetValue(parentId, out var parent)
            || parent.Status != JobStatus.Skipped
            || !_childrenIndex.TryGetValue(parentId, out var childMap)
            || childMap.IsEmpty
        )
        {
            return false;
        }

        foreach (var childId in childMap.Keys)
        {
            if (
                _timeJobs.TryGetValue(childId, out var child)
                && child.Status == JobStatus.Idle
                && (child.ScheduledAt is null || (child.RunCondition is not null and not RunCondition.InProgress))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsInterruptedCascadeEligible(TimeJobEntity job, DateTimeOffset now) =>
        job.Status == JobStatus.Idle
        && (job.ScheduledAt is null || (job.RunCondition is not null and not RunCondition.InProgress))
        && !_IsLeaseLive(job.Lease, now);

    public Task<int> FinishInterruptedSkipCascadesAsync(int maxBatchSize, CancellationToken cancellationToken = default)
    {
        Argument.IsPositive(maxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        if (_skippedCascadeParents.IsEmpty)
        {
            return Task.FromResult(0);
        }

        var now = _timeProvider.GetUtcNow();
        var skippedIds = new List<Guid>(Math.Min(maxBatchSize, 64));
        var affectedWorkflows = new HashSet<Guid>();

        try
        {
            while (skippedIds.Count < maxBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var movedInRound = 0;

                // Enumerate the ConcurrentDictionary directly (no .Keys snapshot, no full-backlog sort) and stop as
                // soon as maxBatchSize rows transition. Partially-visited parents remain indexed for the next pass.
                foreach (var parentEntry in _skippedCascadeParents)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var parentId = parentEntry.Key;
                    if (
                        !_timeJobs.TryGetValue(parentId, out var parent)
                        || parent.Status != JobStatus.Skipped
                        || !_childrenIndex.TryGetValue(parentId, out var childMap)
                        || childMap.IsEmpty
                    )
                    {
                        _skippedCascadeParents.TryRemove(parentId, out _);
                        _SyncSkippedCascadeParent(parentId);
                        continue;
                    }

                    var visitedAllChildren = true;
                    var hasAnyPendingEligibleChild = false;
                    var hasAnyIdleLeaseHeldChild = false;

                    foreach (var childEntry in childMap)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (skippedIds.Count >= maxBatchSize)
                        {
                            visitedAllChildren = false;
                            break;
                        }

                        var childId = childEntry.Key;
                        if (!_timeJobs.TryGetValue(childId, out var child) || child.Status != JobStatus.Idle)
                        {
                            continue;
                        }

                        if (child.ParentId != parentId)
                        {
                            continue;
                        }

                        if (child.ScheduledAt is not null && child.RunCondition is null or RunCondition.InProgress)
                        {
                            continue;
                        }

                        if (_IsLeaseLive(child.Lease, now))
                        {
                            hasAnyIdleLeaseHeldChild = true;
                            continue;
                        }

                        var transitioned = false;
                        while (_timeJobs.TryGetValue(childId, out var current))
                        {
                            // Re-verify expected parent membership and skipped parent status on every CAS attempt so
                            // a concurrent reparenting edit to a pending parent cannot be discarded.
                            if (
                                current.ParentId != parentId
                                || !_timeJobs.TryGetValue(parentId, out var currentParent)
                                || currentParent.Status != JobStatus.Skipped
                                || !_IsInterruptedCascadeEligible(current, now)
                            )
                            {
                                break;
                            }

                            var skipped = _CloneTicker(current);
                            skipped.Status = JobStatus.Skipped;
                            skipped.ExecutedAt = now;
                            skipped.Lease = _Revoked(current.Lease);
                            skipped.SkippedReason = ChainRunConditionRules.InterruptedCascadeSkippedReason;
                            skipped.UpdatedAt = now;
                            skipped.ChangedAt = _NextChangeMarker();
                            var isWait = JobContract.IsWorkflowWaitFunction(current.Function);
                            bool updated;
                            if (isWait)
                            {
                                // Hold _keyedOperations across skip + key closure so a concurrent send never sees
                                // Skipped with a still-Reserved key.
                                lock (_keyedOperations)
                                {
                                    updated = _TryUpdateTimeJob(childId, skipped, current);
                                    if (updated && _ShouldCloseSignalKeysForSkippedRow(childId, reason: null))
                                    {
                                        _CloseSignalKeysForJobsLocked([childId], now);
                                    }
                                }
                            }
                            else
                            {
                                updated = _TryUpdateTimeJob(childId, skipped, current);
                            }

                            if (updated)
                            {
                                _SyncReconcileCandidate(skipped);
                                skippedIds.Add(childId);
                                movedInRound++;
                                transitioned = true;
                                if (skipped.WorkflowId is { } workflowId)
                                {
                                    affectedWorkflows.Add(workflowId);
                                }

                                break;
                            }
                        }

                        if (
                            !transitioned
                            && _timeJobs.TryGetValue(childId, out var postAttempt)
                            && postAttempt.ParentId == parentId
                            && postAttempt.Status == JobStatus.Idle
                            && !(
                                postAttempt.ScheduledAt is not null
                                && postAttempt.RunCondition is null or RunCondition.InProgress
                            )
                        )
                        {
                            if (_IsLeaseLive(postAttempt.Lease, now))
                            {
                                hasAnyIdleLeaseHeldChild = true;
                            }
                            else
                            {
                                hasAnyPendingEligibleChild = true;
                            }
                        }
                    }

                    if (visitedAllChildren && !hasAnyPendingEligibleChild && !hasAnyIdleLeaseHeldChild)
                    {
                        _skippedCascadeParents.TryRemove(parentId, out _);

                        // Re-check after removal (matching _SyncReconcileCandidate) so a child that transitioned to an
                        // eligible Idle state concurrently cannot be stranded by a stale eviction.
                        if (_HasPendingCascadeChild(parentId))
                        {
                            _skippedCascadeParents.TryAdd(parentId, 0);
                        }
                    }

                    if (skippedIds.Count >= maxBatchSize)
                    {
                        break;
                    }
                }

                if (movedInRound == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            if (skippedIds.Count > 0)
            {
                var closingIds = skippedIds.Where(id => _ShouldCloseSignalKeysForSkippedRow(id, reason: null)).ToList();
                if (closingIds.Count > 0)
                {
                    lock (_keyedOperations)
                    {
                        _CloseSignalKeysForJobsLocked(closingIds, now);
                    }
                }
            }

            if (affectedWorkflows.Count > 0)
            {
                lock (_keyedOperations)
                {
                    foreach (var workflowId in affectedWorkflows)
                    {
                        _ReleaseReadyWorkflowCompletion(workflowId, now);
                    }
                }
            }

            if (skippedIds.Count > 0)
            {
                OnPrunedRowsSkipped?.Invoke(skippedIds);
            }
        }

        return Task.FromResult(skippedIds.Count);
    }

    // The set-based release/skip reconcile, single-process form. For every IDLE timed child whose parent has
    // reached a terminal state: a MATCHING run condition releases (re-stamping a past-due child to now so the
    // staleness-filtered main peek claims it promptly); a NON-matching one is skipped with its subtree. parentId
    // constrains to one parent (post-terminal, from the executor/cancellation); null reconciles all terminal parents
    // (the sweep follow-up). skipOnly is the poll-time safety net that never releases. Returns the earliest released
    // ScheduledAt (for RestartIfNeeded) and the number of rows skipped.
    private (DateTimeOffset? Earliest, int Skipped) _ReconcileTerminalTimedChildren(
        Guid? parentId,
        bool skipOnly,
        DateTimeOffset now
    )
    {
        DateTimeOffset? earliest = null;
        var skipped = 0;

        // E1: iterate the incremental candidate index instead of scanning all _timeJobs.Values each tick. Each entry is
        // re-verified against the live row here, so a stale id (the job left the candidate state after it was indexed)
        // is filtered and pruned — the index only needs to stay a SUPERSET of the true candidates.
        foreach (var candidateId in _reconcileCandidates.Keys)
        {
            if (
                !_timeJobs.TryGetValue(candidateId, out var child)
                || child.Status != JobStatus.Idle
                || (child.ScheduledAt is null && !JobContract.IsWorkflowWaitFunction(child.Function))
                || child.ParentId is not { } childParentId
                || !ChainRunConditionRules.IsParentTerminalGated(child.RunCondition)
            )
            {
                _reconcileCandidates.TryRemove(candidateId, out _);
                // Re-check after removal so a row re-added by a concurrent RetryWorkflowAsync is never lost.
                if (_timeJobs.TryGetValue(candidateId, out var latest))
                {
                    _SyncReconcileCandidate(latest);
                }

                continue;
            }

            if (parentId is { } target && childParentId != target)
            {
                continue;
            }

            List<DiscardedWaitEarlyReply>? discarded = null;
            List<Guid>? skippedIds = null;
            DateTimeOffset? candidateEarliest;

            if (child.WorkflowId is not null)
            {
                // Workflow rows serialize with RetryWorkflowAsync, CancelWorkflowAsync, SignalAsync, and
                // CompleteWorkflowAsync under _keyedOperations so a sweep never observes a half-published retry or
                // acts on a stale parent status.
                lock (_keyedOperations)
                {
                    candidateEarliest = _ReconcileTerminalTimedChildCore(
                        candidateId,
                        parentId,
                        skipOnly,
                        now,
                        holdsKeyedOperationsLock: true,
                        ref discarded,
                        ref skippedIds
                    );
                }
            }
            else
            {
                candidateEarliest = _ReconcileTerminalTimedChildCore(
                    candidateId,
                    parentId,
                    skipOnly,
                    now,
                    holdsKeyedOperationsLock: false,
                    ref discarded,
                    ref skippedIds
                );
            }

            if (discarded is { Count: > 0 })
            {
                _LogDiscardedEarlyReplies(discarded);
            }

            if (skippedIds is { Count: > 0 })
            {
                skipped += skippedIds.Count;
                OnPrunedRowsSkipped?.Invoke(skippedIds);
            }

            if (candidateEarliest is { } wake && (earliest is null || wake < earliest))
            {
                earliest = wake;
            }
        }

        // If a parent just consumed a held early reply on one of its wait children during UpdateTimeJobAsync,
        // surface the earliest released successor wake time so the scheduler wakes promptly.
        if (parentId is { } targetParent && !skipOnly)
        {
            var waitSuccessorWake = _FindEarliestWakeUnderSucceededWaitChildren(targetParent);
            if (waitSuccessorWake is { } candidate && (earliest is null || candidate < earliest))
            {
                earliest = candidate;
            }
        }

        return (earliest, skipped);
    }

    private DateTimeOffset? _ReconcileTerminalTimedChildCore(
        Guid candidateId,
        Guid? parentId,
        bool skipOnly,
        DateTimeOffset now,
        bool holdsKeyedOperationsLock,
        ref List<DiscardedWaitEarlyReply>? discarded,
        ref List<Guid>? skippedIds
    )
    {
        if (
            !_timeJobs.TryGetValue(candidateId, out var child)
            || child.Status != JobStatus.Idle
            || (child.ScheduledAt is null && !JobContract.IsWorkflowWaitFunction(child.Function))
            || child.ParentId is not { } childParentId
            || !ChainRunConditionRules.IsParentTerminalGated(child.RunCondition)
        )
        {
            _reconcileCandidates.TryRemove(candidateId, out _);
            if (!holdsKeyedOperationsLock && _timeJobs.TryGetValue(candidateId, out var latest))
            {
                _SyncReconcileCandidate(latest);
            }

            return null;
        }

        if (parentId is { } target && childParentId != target)
        {
            return null;
        }

        if (!_timeJobs.TryGetValue(childParentId, out var parent) || !ChainRunConditionRules.IsTerminal(parent.Status))
        {
            return null;
        }

        // All-parents reconciliation leaves workflow children of already-Skipped parents to the bounded
        // FinishInterruptedSkipCascadesAsync sweep so a large interrupted cascade stays bounded.
        if (parentId is null && child.WorkflowId is not null && parent.Status == JobStatus.Skipped)
        {
            return null;
        }

        if (
            ChainRunConditionRules.ParentTerminalMatches(
                child.RunCondition,
                parent.Status,
                parent.SelectedDecisionPath,
                child.DecisionPath
            )
        )
        {
            if (skipOnly || !_JoinGroupComplete(child))
            {
                return null;
            }

            // A fan-out branch row's ScheduledAt is only re-stamped by the reconcile of its own fan-out node,
            // but if the worker crashed after parent commit and before that callback ran, all-parent recovery must
            // still stamp missing EligibleAt so the dispatch-grace sweep can fail an unrunnable branch.
            if (parentId is null && child.JoinId is not null)
            {
                if (
                    child.WorkflowId is not null
                    && child.EligibleAt is null
                    && child.ScheduledAt is not null
                    && !JobContract.IsReservedWorkflowFunction(child.Function)
                )
                {
                    var stamped = _CloneTicker(child);
                    stamped.EligibleAt = _ComputeEligibleAt(stamped, now);
                    stamped.UpdatedAt = now;
                    stamped.ChangedAt = _NextChangeMarker();
                    if (_TryUpdateTimeJob(child.Id, stamped, child))
                    {
                        _SyncReconcileCandidate(stamped);
                    }
                }

                return null;
            }

            if (JobContract.IsWorkflowWaitFunction(child.Function) && child.ScheduledAt is null)
            {
                discarded ??= [];
                if (holdsKeyedOperationsLock)
                {
                    return _ArmWaitLocked(child.Id, parent.ExecutedAt ?? now, now, discarded: discarded);
                }

                lock (_keyedOperations)
                {
                    return _ArmWaitLocked(child.Id, parent.ExecutedAt ?? now, now, discarded: discarded);
                }
            }

            // The all-parents pass repeats, so it leaves a child written within the scheduler's one-second peek
            // window alone: re-stamping it there would make the claim lose its UpdatedAt check and keep the child
            // too young for the fallback sweep.
            var peekWindowStart = now.AddSeconds(-1);
            return
                parentId is null
                && child.ScheduledAt is { } due
                && due <= now
                && due > peekWindowStart
                && child.ChangedAt > peekWindowStart
                && (
                    child.EligibleAt is not null
                    || child.WorkflowId is null
                    || JobContract.IsReservedWorkflowFunction(child.Function)
                )
                ? due
                : _ReleaseMatchingTimedChild(child.Id, now);
        }

        var isDecisionMismatch = child.RunCondition == RunCondition.OnDecision;
        var isCancelSkip = parent.Status == JobStatus.Cancelled;
        var reason =
            isCancelSkip ? ChainRunConditionRules.ParentCancelledSkipReason
            : isDecisionMismatch ? ChainRunConditionRules.DecisionPathNotSelectedReason
            : ChainRunConditionRules.RunConditionMismatchReason;
        var cascadeReason =
            isCancelSkip ? ChainRunConditionRules.ParentCancelledCascadeSkipReason
            : isDecisionMismatch ? ChainRunConditionRules.DecisionDescendantSkippedReason
            : _AncestorSkippedReason;
        var closeSignalKeys = ChainRunConditionRules.ShouldCloseWaitSignalForNonSkippedAncestor(
            parent.Status,
            parent.Function
        );

        skippedIds ??= [];
        if (holdsKeyedOperationsLock)
        {
            _SkipRejectedBranchCore(child.Id, now, reason, cascadeReason, requireUnscheduled: false, skippedIds);
            if (skippedIds.Count > 0 && closeSignalKeys)
            {
                _CloseSignalKeysForJobsLocked(skippedIds, now);
            }
        }
        else if (closeSignalKeys)
        {
            lock (_keyedOperations)
            {
                _SkipRejectedBranchCore(child.Id, now, reason, cascadeReason, requireUnscheduled: false, skippedIds);
                if (skippedIds.Count > 0)
                {
                    _CloseSignalKeysForJobsLocked(skippedIds, now);
                }
            }
        }
        else
        {
            _SkipRejectedBranchCore(child.Id, now, reason, cascadeReason, requireUnscheduled: false, skippedIds);
        }

        return null;
    }

    private DateTimeOffset? _FindEarliestWakeUnderSucceededWaitChildren(Guid parentId)
    {
        DateTimeOffset? earliest = null;
        var frontier = new Queue<Guid>();
        frontier.Enqueue(parentId);

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && frontier.Count > 0; hop++)
        {
            var levelCount = frontier.Count;
            for (var i = 0; i < levelCount; i++)
            {
                var currentId = frontier.Dequeue();
                foreach (var childId in _GetChildrenIds(currentId))
                {
                    if (!_timeJobs.TryGetValue(childId, out var child))
                    {
                        continue;
                    }

                    if (JobContract.IsWorkflowWaitFunction(child.Function) && child.Status == JobStatus.Succeeded)
                    {
                        frontier.Enqueue(child.Id);
                    }
                    else if (
                        currentId != parentId
                        && child.Status == JobStatus.Idle
                        && child.ScheduledAt is { } due
                        && (earliest is null || due < earliest)
                    )
                    {
                        earliest = due;
                    }
                }
            }
        }

        return earliest;
    }

    // Releases a matching idle timed child: the gate now passes (parent terminal-matched), so it is claimable at its
    // own ScheduledAt. A future time is left untouched (it runs at its scheduled time); a past-due time is re-stamped
    // to now so the staleness-filtered main peek claims it promptly rather than the slow fallback. Returns the
    // effective (post-restamp) ScheduledAt so the scheduler can be woken for it.
    private DateTimeOffset? _ReleaseMatchingTimedChild(Guid childId, DateTimeOffset now)
    {
        while (_timeJobs.TryGetValue(childId, out var child))
        {
            if (child.Status != JobStatus.Idle || child.ScheduledAt is null)
            {
                return null;
            }

            // Preserve an armed wait's exact timeout deadline (parentTerminalAt + timeout) without re-stamping it.
            if (JobContract.IsWorkflowWaitFunction(child.Function))
            {
                return child.ScheduledAt.Value > now ? child.ScheduledAt.Value : now;
            }

            if (child.ScheduledAt.Value > now)
            {
                if (
                    child.WorkflowId is not null
                    && !JobContract.IsReservedWorkflowFunction(child.Function)
                    && child.EligibleAt is null
                )
                {
                    var stamped = _CloneTicker(child);
                    stamped.EligibleAt = _ComputeEligibleAt(stamped, now);
                    stamped.UpdatedAt = now;
                    stamped.ChangedAt = _NextChangeMarker();
                    if (_TryUpdateTimeJob(childId, stamped, child))
                    {
                        _SyncReconcileCandidate(stamped);
                        return stamped.ScheduledAt!.Value;
                    }

                    continue;
                }

                return child.ScheduledAt.Value;
            }

            var released = _CloneTicker(child);
            released.ScheduledAt = now;
            if (released.WorkflowId is not null && !JobContract.IsReservedWorkflowFunction(released.Function))
            {
                released.EligibleAt ??= _ComputeEligibleAt(released, now);
            }

            released.Lease = _Revoked(child.Lease);
            released.UpdatedAt = now;
            released.ChangedAt = _NextChangeMarker();
            if (_TryUpdateTimeJob(childId, released, child))
            {
                _SyncReconcileCandidate(released);
                return now;
            }
        }

        return null;
    }

    public Task<Guid[]> UpdateTimeJobsWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);

        // Every id the fence accepted, and the ones this call wrote: a replay is acknowledged without its side effects.
        var acceptedIds = new List<Guid>(rows.Length);
        var updatedIds = new List<Guid>(rows.Length);

        // A state with no claim owner stamps nothing.
        if (functionContext.ClaimOwner is not { Length: > 0 })
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        // Starting execution needs the node to still be the claim owner.
        if (functionContext.Status == JobStatus.InProgress && !_IsLiveOwner(functionContext.ClaimOwner))
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        var now = _timeProvider.GetUtcNow();

        foreach (var row in rows.DistinctBy(x => x.Key))
        {
            while (_timeJobs.TryGetValue(row.Key, out var job))
            {
                if (_IsReplayedEnd(job.Lease, row.Generation, functionContext, now))
                {
                    acceptedIds.Add(row.Key);
                    break;
                }

                // #316 claim→start recheck: the claimed generation must still be current under the claim owner, and
                // the InProgress transition needs a row not yet running so a duplicate same-owner scheduler wrapper
                // cannot revalidate a running row. Starting keeps the lease as it is.
                var canTransitionToInProgress =
                    functionContext.Status != JobStatus.InProgress
                    || ChainRunConditionRules.CanStart(job.Status, job.ParentId);

                if (
                    !_IsNonTerminal(job.Status)
                    || !_IsHeldBy(job.Lease, functionContext.ClaimOwner)
                    || !canTransitionToInProgress
                    || (functionContext.RequireNotCancelRequested && job.CancelRequested)
                )
                {
                    break;
                }

                var updatedTicker = _CloneTicker(job);
                _ApplyFunctionContextToTicker(updatedTicker, functionContext);

                if (
                    _ClaimedWriteLease(job.Lease, row.Generation, updatedTicker.Status, functionContext, now)
                    is not { } lease
                )
                {
                    break;
                }

                if (functionContext.Status == JobStatus.InProgress)
                {
                    updatedTicker.AttemptStartedAt = now;
                    if (!_ClampLeaseForWorkflowLimits(updatedTicker, lease, now, out lease))
                    {
                        break;
                    }
                }
                else if (updatedTicker.Status == JobStatus.Idle || !_IsNonTerminal(updatedTicker.Status))
                {
                    updatedTicker.AttemptStartedAt = null;
                }

                updatedTicker.Lease = lease;

                if (_TryUpdateTimeJob(row.Key, updatedTicker, job))
                {
                    _SyncReconcileCandidate(updatedTicker);
                    acceptedIds.Add(row.Key);
                    updatedIds.Add(row.Key);
                    break;
                }
            }
        }

        if (functionContext.Status == JobStatus.Skipped && updatedIds.Count > 0)
        {
            var reason = functionContext.ExceptionDetails;
            var closingIds = updatedIds
                .Where(id =>
                    _timeJobs.TryGetValue(id, out var row)
                    && JobContract.IsWorkflowWaitFunction(row.Function)
                    && _ShouldCloseSignalKeysForSkippedRow(id, reason)
                )
                .ToList();
            if (closingIds.Count > 0)
            {
                lock (_keyedOperations)
                {
                    _CloseSignalKeysForJobsLocked(closingIds, now);
                }
            }

            OnPrunedRowsSkipped?.Invoke(updatedIds);
        }

        return Task.FromResult(acceptedIds.ToArray());
    }

    Task<TimeJobEntity[]> IJobImmediateAdmission.QueueImmediateTimeJobsAsync(
        Guid[] ids,
        CancellationToken cancellationToken
    ) => _AcquireImmediateTimeJobsAsync(ids, JobStatus.Queued, cancellationToken);

    public Task<TimeJobEntity[]> AcquireImmediateTimeJobsAsync(
        Guid[]? ids,
        CancellationToken cancellationToken = default
    ) => _AcquireImmediateTimeJobsAsync(ids, JobStatus.InProgress, cancellationToken);

    private Task<TimeJobEntity[]> _AcquireImmediateTimeJobsAsync(
        Guid[]? ids,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (ids == null || ids.Length == 0)
        {
            return Task.FromResult(Array.Empty<TimeJobEntity>());
        }

        var now = _timeProvider.GetUtcNow();
        var acquired = new List<TimeJobEntity>();

        foreach (var id in ids)
        {
            // A claim cannot be taken back, so a cancel after the first one ends the loop and returns what it holds.
            if (acquired.Count > 0 && cancellationToken.IsCancellationRequested)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_timeJobs.TryGetValue(id, out var probeJob))
            {
                continue;
            }

            TimeJobEntity? updatedTicker;
            RowLeaseSnapshot granted;
            HashSet<Guid>? claimedIds = null;
            if (probeJob.WorkflowId is not null || JobContract.IsWorkflowWaitFunction(probeJob.Function))
            {
                lock (_keyedOperations)
                {
                    var claimNow = _timeProvider.GetUtcNow();
                    updatedTicker = _TryAcquireImmediateSingleTimeJob(id, status, claimNow, out granted);
                    if (updatedTicker is not null)
                    {
                        claimedIds = _ClaimIdleDescendants(id, granted, claimNow);
                    }
                }
            }
            else
            {
                updatedTicker = _TryAcquireImmediateSingleTimeJob(id, status, now, out granted);
                if (updatedTicker is not null)
                {
                    claimedIds = _ClaimIdleDescendants(id, granted, now);
                }
            }

            if (updatedTicker is not null && claimedIds is not null)
            {
                // Lease the non-timed subtree before returning the root for execution. The executor runs a chain by
                // in-process recursion and fences every node on lease renewal before invoking it, so a
                // hydrated-but-unleased descendant fails that fence and is stranded Idle forever — the immediate
                // path owes the same pre-lease as the scheduled tree claim.
                var hydrated = _ForQueueTimeJobs(updatedTicker);

                // The hydrated tree may include nodes the walk stopped at; execute strictly the claimed set.
                TimeJobSubtreeOperations.PruneToClaimedSet(hydrated, claimedIds);
                acquired.Add(hydrated);
            }
        }

        return Task.FromResult(acquired.ToArray());
    }

    private TimeJobEntity? _TryAcquireImmediateSingleTimeJob(
        Guid id,
        JobStatus status,
        DateTimeOffset now,
        out RowLeaseSnapshot granted
    )
    {
        granted = default;
        if (!_timeJobs.TryGetValue(id, out var job))
        {
            return null;
        }

        // A cluster-limited row is left for the scheduler's claim, the one path that counts it against the limit.
        if (
            !_IsDue(job, now)
            || !_CanAcquire(job)
            || _IsIncompatibleBackedOff(job, now)
            || !_WorkflowDeadlineAllowsClaim(job, now)
            || !_ParentGateAllowsClaim(job)
            || !_WorkflowCompletionAllowsClaim(job)
            || _clusterConcurrency.IsLimited(job.Function)
            || !_TryGrantForJob(job, now, out granted)
        )
        {
            return null;
        }

        var updatedTicker = _CloneTicker(job);
        updatedTicker.Status = status;
        if (status == JobStatus.InProgress)
        {
            updatedTicker.AttemptStartedAt = now;
            if (!_ClampLeaseForWorkflowLimits(updatedTicker, granted, now, out granted))
            {
                return null;
            }
        }

        updatedTicker.Lease = granted;
        updatedTicker.UpdatedAt = now;
        updatedTicker.ChangedAt = _NextChangeMarker();

        if (!_TryUpdateTimeJob(id, updatedTicker, job))
        {
            return null;
        }

        _SyncReconcileCandidate(updatedTicker);
        return updatedTicker;
    }

    public Task<JobLeaseRenewalResult> RenewTimeJobLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        bool slideDescendants = true,
        CancellationToken cancellationToken = default
    )
    {
        // #316 sliding lease (mirror EF RenewTimeJobLeaseAsync): slide the claimed generation's expiry forward while
        // it is still current under the claim owner. A lost, reclaimed, revoked, or terminalized attempt returns Lost ->
        // cancel-on-loss.
        Argument.IsNotNull(row);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        var now = _timeProvider.GetUtcNow();

        // Read before _keyedOperations, which is never held while taking _attemptsLock. Only the claim being renewed can
        // open this row's next attempt, so the answer cannot change underneath the renewal.
        var neverAttempted = !_HasTimeJobAttempt(row.Key);

        // Serialize workflow-member renewals with cancel/rollback transitions under _keyedOperations so renewal
        // always observes the stamped CancelRequestedAt and hard grace / attempt-timeout cutoffs atomically.
        if (_timeJobs.TryGetValue(row.Key, out var probe) && probe.WorkflowId is not null)
        {
            lock (_keyedOperations)
            {
                return Task.FromResult(_RenewTimeJobLeaseCore(row, claimOwner, slideDescendants, neverAttempted, now));
            }
        }

        return Task.FromResult(_RenewTimeJobLeaseCore(row, claimOwner, slideDescendants, neverAttempted, now));
    }

    private JobLeaseRenewalResult _RenewTimeJobLeaseCore(
        FencedRow<Guid> row,
        string claimOwner,
        bool slideDescendants,
        bool neverAttempted,
        DateTimeOffset now
    )
    {
        // Retry a lost compare-and-swap: a concurrent write to the same running row (a renewal, a progress write, a
        // cancellation request) is not a lost lease, and only the ownership fence below may answer Lost.
        while (_timeJobs.TryGetValue(row.Key, out var job))
        {
            // Renewal slides a RUNNING lease only: extending an Idle/Queued row would return Active ("lease held") and
            // suppress cancel-on-loss. Mirror the EF RenewTimeJobLeaseAsync InProgress fence.
            if (job.Status != JobStatus.InProgress || !_IsHeldBy(job.Lease, claimOwner))
            {
                return JobLeaseRenewalResult.Lost;
            }

            var renewed = RowLeaseRules.Renew(job.Lease, row.Generation, now, _leaseDuration);

            if (renewed.Status != LeaseRenewalStatus.Renewed)
            {
                return JobLeaseRenewalResult.Lost;
            }

            if (!_ClampLeaseForWorkflowLimits(job, renewed.Next, now, out var clampedLease))
            {
                return JobLeaseRenewalResult.Lost;
            }

            var updatedTicker = _CloneTicker(job);
            updatedTicker.Lease = clampedLease;
            updatedTicker.UpdatedAt = now;

            if (_TryUpdateTimeJob(row.Key, updatedTicker, job))
            {
                _SyncReconcileCandidate(updatedTicker);
                if (slideDescendants)
                {
                    _SlideClaimedDescendants(row.Key, claimOwner, clampedLease.ExpiresAt, now);
                }

                var hasWorkflowDeadline = false;
                var deadlineExpired = false;
                if (
                    updatedTicker.WorkflowId is { } wfId
                    && !updatedTicker.IsCompensationJob
                    && !JobContract.IsWorkflowCompletionFunction(updatedTicker.Function)
                    && _workflowInstances.TryGetValue(wfId, out var instance)
                    && instance.DeadlineAt is { } deadlineAt
                )
                {
                    hasWorkflowDeadline = true;
                    deadlineExpired = now >= deadlineAt;
                }

                return new JobLeaseRenewalResult(
                    Renewed: true,
                    CancellationRequested: updatedTicker.CancelRequested,
                    DeadlineExpired: deadlineExpired,
                    HasWorkflowDeadline: hasWorkflowDeadline
                )
                {
                    LatenessExpired = !deadlineExpired && neverAttempted && _IsPastMaxLateness(updatedTicker, now),
                };
            }
        }

        return JobLeaseRenewalResult.Lost;
    }

    // A chain's continuations wait Idle under the claim, with the deadline of the node that runs before them, until it
    // ends. Renewal slides only the running row, so the subtree this owner still holds slides with it here; otherwise a
    // node that runs longer than one lease leaves its descendants' leases expired and their start or skip refused.
    // Mirrors the EF JobsSubtreeLeaseWalk.SlideClaimedDescendantsAsync: a live lease of the same holder only, through
    // idle non-timed nodes only, down to MaxChainDepth.
    private void _SlideClaimedDescendants(Guid nodeId, string claimOwner, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        // A wait root does not own an in-tree execution subtree; never slide leases onto its descendants.
        if (_timeJobs.TryGetValue(nodeId, out var root) && JobContract.IsWorkflowWaitFunction(root.Function))
        {
            return;
        }

        var frontier = new List<Guid> { nodeId };

        for (var depth = 1; frontier.Count != 0 && depth < _maxChainDepth; depth++)
        {
            var next = new List<Guid>();

            foreach (var parentId in frontier)
            {
                foreach (var childId in _GetChildrenIds(parentId))
                {
                    if (_SlideClaimedJob(childId, claimOwner, expiresAt, now))
                    {
                        next.Add(childId);
                    }
                }
            }

            frontier = next;
        }
    }

    private bool _SlideClaimedJob(Guid jobId, string claimOwner, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        while (
            _timeJobs.TryGetValue(jobId, out var existing)
            && existing.Status == JobStatus.Idle
            && existing.ScheduledAt is null
            && _IsHeldBy(existing.Lease, claimOwner)
            && _IsLeaseLive(existing.Lease, now)
        )
        {
            var slid = _CloneTicker(existing);
            slid.Lease = existing.Lease with { ExpiresAt = expiresAt };

            if (_TryUpdateTimeJob(jobId, slid, existing))
            {
                return true;
            }
        }

        return false;
    }

    public Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default)
    {
        // An ended lease keeps its holder, so only an active lease names an owner the dead-node sweep must consider.
        var owners = _timeJobs
            .Values.Where(x => x.Lease is { State: RowLeaseState.Active, Holder: not null })
            .Select(x => x.Lease.Holder!)
            .Concat(
                _cronOccurrences
                    .Values.Where(x => x.Lease is { State: RowLeaseState.Active, Holder: not null })
                    .Select(x => x.Lease.Holder!)
            )
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return Task.FromResult(owners);
    }

    public Task<JobReclaimCounts> ReclaimStalledTimeJobsAsync(CancellationToken cancellationToken = default)
    {
        // #316 (mirror EF ReclaimStalledTimeJobsAsync): reclaim InProgress rows whose lease lapsed on ANY node, per
        // OnNodeDeath. Not owner-scoped — the trigger is a stalled lease, not a declared node death. A healthy
        // renewing job keeps its lease live and never matches. Each arm abandons the lapsed lease in the same swap,
        // so the lost attempt's late completion is refused.
        var now = _timeProvider.GetUtcNow();
        var released = 0;
        var failed = 0;
        var skipped = 0;
        var cancelled = 0;
        HashSet<Guid>? affectedWorkflows = null;

        // Swap against the row the decision was made on, not a fresh read: a terminal write or a lease renewal that
        // lands after the scan replaces the row, so the swap fails and the job is left alone, as the EF reclaim's
        // predicate-guarded UPDATE leaves it.
        bool tryApply(TimeJobEntity decidedOn, JobAttemptEnd? attemptEnd, Action<TimeJobEntity> mutate)
        {
            var updated = _CloneTicker(decidedOn);
            mutate(updated);
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();
            bool swapped;
            if (decidedOn.WorkflowId is not null)
            {
                lock (_keyedOperations)
                {
                    swapped = _TryUpdateTimeJob(decidedOn.Id, updated, decidedOn);
                }
            }
            else
            {
                swapped = _TryUpdateTimeJob(decidedOn.Id, updated, decidedOn);
            }

            if (!swapped)
            {
                return false;
            }

            // A run handed back between in-process retries has no attempt in flight, so none is closed or inserted.
            if (attemptEnd is not null)
            {
                _CloseAttempt(
                    _timeJobAttempts,
                    decidedOn.Id,
                    decidedOn.Lease.Holder,
                    attemptEnd,
                    insertWhenMissing: true
                );
            }

            _SyncReconcileCandidate(updated);
            if (decidedOn.WorkflowId is { } wfId && !_IsNonTerminal(updated.Status))
            {
                (affectedWorkflows ??= []).Add(wfId);
            }

            return true;
        }

        var stalled = _timeJobs
            .Values.Where(x =>
                (
                    x.Status == JobStatus.InProgress
                    || (x.Status == JobStatus.Queued && _IsCancelledWorkflowOrGroupMember(x))
                ) && _IsLeaseLapsed(x.Lease, now)
            )
            .ToArray();

        foreach (var job in stalled)
        {
            // A cancelled fan-out group must not run again or fail its catch, so its rows end Cancelled whatever their
            // node-death policy.
            if (_IsCancelledWorkflowOrGroupMember(job))
            {
                var attemptEnd =
                    job.Status == JobStatus.InProgress
                        ? _StoreAttemptEnd(JobAttemptOutcome.Cancelled, now, _LeaseLapsedReason)
                        : null;
                if (tryApply(job, attemptEnd, t =>
                    {
                        t.Status = JobStatus.Cancelled;
                        t.Lease = _Abandoned(t.Lease, now);
                        t.AttemptStartedAt = null;
                        t.ExecutedAt = now;
                    }))
                {
                    cancelled++;
                    if (JobContract.IsWorkflowWaitFunction(job.Function))
                    {
                        lock (_keyedOperations)
                        {
                            _CloseSignalKeysForJobsLocked([job.Id], now);
                        }
                    }

                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                }

                continue;
            }

            // An undo attempt that hit its hard attempt lifetime consumes one retry-budget unit; when retries are
            // exhausted it fails with CompensationAttemptTimedOut, otherwise it returns Idle with its retry delay.
            if (_IsUndoAttemptTimedOut(job, now))
            {
                var nextRetryCount = job.RetryCount + 1;
                if (nextRetryCount > job.Retries)
                {
                    if (
                        tryApply(
                            job,
                            _StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                now,
                                _CompensationAttemptTimedOutReason,
                                JobFailureFingerprints.CompensationAttemptTimedOut
                            ),
                            t =>
                            {
                                t.Status = JobStatus.Failed;
                                t.Lease = _Abandoned(t.Lease, now);
                                t.AttemptStartedAt = null;
                                t.ExceptionMessage = _CompensationAttemptTimedOutReason;
                                t.FailureFingerprint = JobFailureFingerprints.CompensationAttemptTimedOut;
                                t.ExecutedAt = now;
                            }
                        )
                    )
                    {
                        failed++;
                    }
                }
                else
                {
                    var delay = _GetRetryDelay(job, nextRetryCount);
                    if (
                        tryApply(
                            job,
                            _StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                now,
                                _CompensationAttemptTimedOutReason,
                                JobFailureFingerprints.CompensationAttemptTimedOut
                            ),
                            t =>
                            {
                                t.Status = JobStatus.Idle;
                                t.Lease = _Abandoned(t.Lease, now);
                                t.AttemptStartedAt = null;
                                t.IncompatibleBackoffUntil = null;
                                t.RetryCount = nextRetryCount;
                                t.ScheduledAt = JobContract.SafeAddOffset(now, delay);
                                t.EligibleAt = _ComputeEligibleAt(t, now);
                                t.ExceptionMessage = _CompensationAttemptTimedOutReason;
                                t.FailureFingerprint = JobFailureFingerprints.CompensationAttemptTimedOut;
                            }
                        )
                    )
                    {
                        released++;
                    }
                }

                continue;
            }

            // Read after the scan: an open that lands later changes the row, so the swap below refuses it.
            var attemptInFlight = _HasAttemptInFlight(_timeJobAttempts, job.Id, job.Lease.Holder);

            switch (job.OnNodeDeath)
            {
                // The Retry arm consumes one retry-budget unit (RetryCount + 1) for the attempt in flight: a
                // lapsed-lease InProgress row is a STARTED attempt that was lost — mirrors the EF reclaim so a
                // crash-looping job cannot re-run forever with a fresh budget each cycle. A run lapsed between
                // in-process retries was already charged by the retry write, so it goes back uncharged.
                case NodeDeathPolicy.Retry
                    when tryApply(
                        job,
                        attemptInFlight ? _StoreAttemptEnd(JobAttemptOutcome.Lost, now, _LeaseLapsedReason) : null,
                        t =>
                        {
                            t.Lease = _Abandoned(t.Lease, now);
                            t.Status = JobStatus.Idle;
                            t.AttemptStartedAt = null;
                            _StampUntimedChainDescendant(t, now);
                            _RestampEligibleAt(t, now);
                            if (attemptInFlight)
                            {
                                t.RetryCount++;
                            }
                        }
                    ):
                    released++;
                    break;
                case NodeDeathPolicy.MarkFailed
                    when tryApply(
                        job,
                        _StoreAttemptEnd(
                            JobAttemptOutcome.Failed,
                            now,
                            _LeaseLapsedReason,
                            JobFailureFingerprints.LeaseLapsed
                        ),
                        t =>
                        {
                            t.Status = JobStatus.Failed;
                            t.Lease = _Abandoned(t.Lease, now);
                            t.AttemptStartedAt = null;
                            t.ExceptionMessage = _LeaseLapsedReason;
                            t.FailureFingerprint = JobFailureFingerprints.LeaseLapsed;
                            t.ExecutedAt = now;
                        }
                    ):
                    failed++;
                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                    break;
                case NodeDeathPolicy.Skip
                    when tryApply(job, _StoreAttemptEnd(JobAttemptOutcome.Skipped, now, _LeaseLapsedReason), t =>
                    {
                        t.Status = JobStatus.Skipped;
                        t.Lease = _Abandoned(t.Lease, now);
                        t.AttemptStartedAt = null;
                        t.SkippedReason = _LeaseLapsedReason;
                        t.ExecutedAt = now;
                    }):
                    skipped++;
                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                    break;
            }
        }

        _SettleStrandedUntimedChildren(now);

        if (affectedWorkflows is not null)
        {
            foreach (var wfId in affectedWorkflows)
            {
                _ReleaseReadyWorkflowCompletion(wfId, now);
            }
        }

        return Task.FromResult(
            new JobReclaimCounts
            {
                Released = released,
                MarkedFailed = failed,
                Skipped = skipped,
                Cancelled = cancelled,
            }
        );
    }

    private static bool _IsCancelledWorkflowOrGroupMember(TimeJobEntity job) =>
        job.CancelRequested && (job.WorkflowId is not null || job.JoinPolicy is not null || job.JoinId is not null);

    public Task<TimeJobEntity?> GetTimeJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (_timeJobs.TryGetValue(id, out var job) && !JobContract.IsWorkflowCompletionFunction(job.Function))
        {
            var result = _BuildTickerHierarchy(job);
            return Task.FromResult<TimeJobEntity?>(result);
        }

        return Task.FromResult<TimeJobEntity?>(null);
    }

    public Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var branches = _timeJobs
            .Values.Where(x => x.JoinId == joinId)
            .Select(x => new JobJoinBranch(x.Id, x.Function, x.Status))
            .OrderBy(x => x.Id)
            .ToArray();

        return Task.FromResult(branches);
    }

    public Task<TimeJobEntity[]> GetTimeJobsAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var compiledPredicate = predicate?.Compile();
        var query = _timeJobs.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        // Match EF Core - only return root items (ParentId == null) with nested children, excluding internal completion rows
        var results = query
            .Where(x => x.ParentId == null && !JobContract.IsWorkflowCompletionFunction(x.Function))
            .OrderByDescending(x => x.ScheduledAt) // Match EF Core's OrderByDescending(x => x.ScheduledAt)
            .Select(_BuildTickerHierarchy)
            .ToArray();

        return Task.FromResult(results);
    }

    public Task<PaginationResult<TimeJobEntity>> GetTimeJobsPaginatedAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000);

        var compiledPredicate = predicate?.Compile();
        var query = _timeJobs.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        // Match EF Core - only count and paginate root items, excluding internal completion rows
        query = query.Where(x => x.ParentId == null && !JobContract.IsWorkflowCompletionFunction(x.Function));

        // Materialize once: totalCount and the page must derive from a single snapshot (Values is
        // re-snapshotted on each enumeration) and the compiled predicate should run only once.
        var materialized = query.ToArray();
        var totalCount = materialized.Length;

        var offset = (long)(pageNumber - 1) * pageSize;
        var items =
            offset >= totalCount
                ? []
                : materialized
                    .OrderByDescending(x => x.ScheduledAt) // Match EF Core: scheduled time, then Id to break ties
                    .ThenByDescending(x => x.Id)
                    .Skip((int)offset)
                    .Take(pageSize)
                    .Select(_BuildTickerHierarchy)
                    .ToArray();

        return Task.FromResult(
            new PaginationResult<TimeJobEntity>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pageNumber,
                PageSize = pageSize,
            }
        );
    }

    public Task<IList<(JobStatus Status, int Count)>> GetTimeJobStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Root-only, matching GetTimeJobsAsync; counts roots of every function, matching a null predicate there.
        var counts = _timeJobs
            .Values.Where(x => x.ParentId == null && !JobContract.IsWorkflowCompletionFunction(x.Function))
            .GroupBy(x => x.Status)
            .Select(group => (Status: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
            .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
            .Select(x => (x.Status, x.Count))
            .ToList();

        return Task.FromResult<IList<(JobStatus Status, int Count)>>(counts);
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetTimeJobDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startDay = startDate.Date;
        var endDay = endDate.Date;
        var counts = _timeJobs
            .Values.Where(x =>
                x.ParentId == null
                && !JobContract.IsWorkflowCompletionFunction(x.Function)
                && x.ScheduledAt != null
                && x.ScheduledAt.Value.UtcDateTime.Date >= startDay
                && x.ScheduledAt.Value.UtcDateTime.Date <= endDay
            )
            .GroupBy(x => new { x.ScheduledAt!.Value.UtcDateTime.Date, x.Status })
            .Select(group => (group.Key.Date, group.Key.Status, group.Count()))
            .ToList();

        return Task.FromResult<IList<(DateTime Date, JobStatus Status, int Count)>>(counts);
    }

    public Task<IList<(string OwnerId, int Count)>> GetTimeJobLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var counts = _timeJobs
            .Values.Where(x =>
                x.ParentId == null
                && !JobContract.IsWorkflowCompletionFunction(x.Function)
                && x.Lease is { State: RowLeaseState.Active, Holder: not null }
            )
            .GroupBy(x => x.Lease.Holder!)
            .Select(group => (OwnerId: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
            .OrderByDescending(x => x.LastSeen ?? DateTimeOffset.MinValue)
            .Select(x => (x.OwnerId, x.Count))
            .ToList();

        return Task.FromResult<IList<(string OwnerId, int Count)>>(counts);
    }

    public Task<int> AddTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_AddTimeJobs(jobs, seeder: null).AffectedRows);
    }

    public Task<TimeJobDueTimeSeedResult> AddTimeJobsAsync(
        TimeJobEntity[] jobs,
        TimeJobDueTimeSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(seeder);
        return Task.FromResult(_AddTimeJobs(jobs, seeder));
    }

    private TimeJobDueTimeSeedResult _AddTimeJobs(TimeJobEntity[] jobs, TimeJobDueTimeSeeder? seeder)
    {
        lock (_keyedOperations)
        {
            // Cross-root all-or-nothing (IJobPersistenceProvider.AddTimeJobsAsync contract): the WHOLE call — every
            // root AND every descendant across ALL chains — is one atomic unit. Phase 1 flattens every subtree and validates
            // ids (unique within this call — whether in the same or another root's subtree — AND absent from stored state);
            // phase 2 commits. A collision anywhere leaves NOTHING from the call visible, so one bad root can never strand a
            // sibling root's tree (the old per-root loop committed each subtree independently and violated this).
            var flattened = new List<TimeJobEntity>();
            foreach (var job in jobs)
            {
                JobIntentFingerprint.RejectOrdinaryMutation(job);
                _CollectSubtree(job, parentId: null, flattened);
            }

            var seen = new HashSet<Guid>(flattened.Count);
            foreach (var node in flattened)
            {
                if (node.WorkflowId is not null)
                {
                    throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
                }

                if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(node))
                {
                    throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
                }

                if (JobContract.IsWorkflowCompletionFunction(node.Function))
                {
                    throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                }

                JobContract.ValidateName(node.Function);
                JobContract.ValidateVersion(node.ContractVersion);
                _RejectKeyedParent(node.ParentId);
                _RejectFanOutAttach(node, addedToStoredParent: false);
                if (!seen.Add(node.Id) || _timeJobs.ContainsKey(node.Id))
                {
                    // Duplicate id within the call, or a collision with an existing row — reject the whole call.
                    return default;
                }
            }

            // Read once under the lock so every root of the call shares one anchor.
            DateTimeOffset? storeNow = null;
            if (seeder is not null)
            {
                storeNow = _timeProvider.GetUtcNow();
                TimeJobDueTimeSeeding.Apply(jobs, seeder, storeNow.Value);
            }

            return new TimeJobDueTimeSeedResult
            {
                StoreNow = storeNow,
                AffectedRows = _CommitValidatedSubtrees(flattened),
            };
        }
    }

    // A fan-out group is written whole at enqueue. A row may not hang under a stored branch or join, and a subtree an
    // edit adds under a stored row may not carry a group of its own, because nothing links it to a join then.
    private void _RejectFanOutAttach(TimeJobEntity node, bool addedToStoredParent)
    {
        // ReSharper disable once InconsistentlySynchronizedField -- _timeJobs is a ConcurrentDictionary; lock (_keyedOperations) coordinates compound index updates, not dictionary thread-safety.
        if (node.ParentId is { } id && _timeJobs.TryGetValue(id, out var parent))
        {
            if (parent.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowAttachRefused();
            }

            if (parent.JoinId is not null || parent.JoinPolicy is not null)
            {
                throw TimeJobEditGuard.FanOutAttachRefused();
            }
        }

        if (addedToStoredParent && (node.JoinId is not null || node.JoinPolicy is not null))
        {
            throw TimeJobEditGuard.FanOutAttachRefused();
        }
    }

    private int _AddTickerWithChildren(TimeJobEntity job, Guid? parentId = null)
    {
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        // All-or-nothing: validate the WHOLE subtree — structure and id uniqueness, both within the subtree and
        // against already-stored rows — BEFORE mutating any shared dictionary, so a collision anywhere leaves nothing
        // visible (never a partially-added parent). Flattening also stamps each node's ParentId.
        var flattened = new List<TimeJobEntity>();
        _CollectSubtree(job, parentId, flattened);

        var seen = new HashSet<Guid>(flattened.Count);
        foreach (var node in flattened)
        {
            if (node.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(node))
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            if (JobContract.IsWorkflowCompletionFunction(node.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            JobContract.ValidateName(node.Function);
            JobContract.ValidateVersion(node.ContractVersion);
            _RejectKeyedParent(node.ParentId);
            _RejectFanOutAttach(node, addedToStoredParent: parentId is not null);
            if (!seen.Add(node.Id) || _timeJobs.ContainsKey(node.Id))
            {
                // Duplicate id within the subtree, or a collision with an existing row — reject the whole tree.
                return 0;
            }
        }

        return _CommitValidatedSubtrees(flattened);
    }

    // Commits a pre-validated, pre-order-flattened node set (each subtree is a root followed by its descendants) as ONE
    // reader-visible unit, via a publication barrier.
    //
    // PARK (any order): install every node under the barrier state — Status=InProgress + an active, holderless,
    // far-future synthetic lease — which EVERY claim/reclaim/reconcile predicate already excludes (Idle|Queued claim &
    // fallback filters, the Idle reconcile-candidacy filter, the lapsed-lease stalled-reclaim filter, and the
    // holder-scoped completion/renew/dead-node paths, since no owner is the holder of a holderless lease). The _childrenIndex is installed here too. Because nothing in the batch is
    // claimable while parked, a mid-install collision can safely roll the WHOLE batch back — no concurrent claimer can
    // be holding any row — closing the window where an earlier version published a row before a later cross-root
    // collision returned 0.
    //
    // REVEAL (reverse pre-order, descendants before their ancestor): swap each barrier row for the real row. Reverse
    // order guarantees that when a node becomes claimable, its non-timed in-tree children are already Idle so the
    // node's atomic claim leases them (root-first would let a concurrent root claim miss a still-parked non-timed child
    // and orphan it). A parked ancestor keeps a gated timed descendant unclaimable (parent not terminal) throughout;
    // an ungated timed descendant becomes independently claimable on its own reveal, after the batch is fully
    // committed, so no rollback can ever strip a row a claimer already took.
    private int _CommitValidatedSubtrees(List<TimeJobEntity> flattened)
    {
        var barrierDeadline = _timeProvider.GetUtcNow().Add(_PublicationBarrierLease);
        var barriers = new List<TimeJobEntity>(flattened.Count);

        for (var index = 0; index < flattened.Count; index++)
        {
            var node = flattened[index];

            var barrierRow = _CloneTicker(node);
            barrierRow.Status = JobStatus.InProgress;
            barrierRow.Lease = _BarrierLease(node.Lease, barrierDeadline);

            if (!_TryAddTimeJob(node.Id, barrierRow))
            {
                // A concurrent add raced us on this id after the phase-1 pre-check; roll the whole batch back. Every
                // installed row is still parked (unclaimable), so nothing can hold it — the conditional removes win.
                for (var installed = 0; installed < barriers.Count; installed++)
                {
                    var installedNode = flattened[installed];

                    // Conditional (KeyValuePair) remove: pull the row ONLY while the map still holds the exact barrier
                    // instance we inserted. Unwind the child index only for the rows we actually removed.
                    if (_TryRemoveTimeJob(new KeyValuePair<Guid, TimeJobEntity>(installedNode.Id, barriers[installed])))
                    {
                        if (installedNode.ParentId.HasValue)
                        {
                            _RemoveChildIndex(installedNode.ParentId.Value, installedNode.Id);
                        }
                    }
                }

                return 0;
            }

            if (node.ParentId.HasValue)
            {
                _AddChildIndex(node.ParentId.Value, node.Id);
            }

            barriers.Add(barrierRow);
        }

        for (var index = flattened.Count - 1; index >= 0; index--)
        {
            var node = flattened[index];

            // Nothing else can mutate a parked barrier row (every predicate excludes it), so this swap always wins.
            // The reveal is the write readers see, so it carries its own marker: the barrier's marker stamped a row
            // that is now replaced, and a change read that already passed it must still see the revealed row.
            node.ChangedAt = _NextChangeMarker();
            var stored = _CloneTicker(node);
            _TryUpdateTimeJob(node.Id, stored, barriers[index]);
            _SyncReconcileCandidate(stored);
        }

        return flattened.Count;
    }

    private static void _CollectSubtree(TimeJobEntity job, Guid? parentId, List<TimeJobEntity> collector)
    {
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        _CollectSubtreeCore(job, parentId, collector, visited);
    }

    private static void _CollectSubtreeCore(
        TimeJobEntity job,
        Guid? parentId,
        List<TimeJobEntity> collector,
        HashSet<TimeJobEntity> visited
    )
    {
        if (!visited.Add(job))
        {
            throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
        }

        // Set the parent ID if this is a child
        if (parentId.HasValue)
        {
            job.ParentId = parentId.Value;
        }

        collector.Add(job);

        if (job.Children is { Count: > 0 })
        {
            foreach (var child in job.Children)
            {
                // Cast to TimeJobEntity since Children is ICollection<TimeJobEntity>
                if (child is { } childTicker)
                {
                    _CollectSubtreeCore(childTicker, job.Id, collector, visited);
                }
            }
        }
    }

    private static void _RejectCallerWorkflowMetadata(TimeJobEntity job)
    {
        var pending = new Stack<TimeJobEntity>();
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        pending.Push(job);

        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

            if (JobContract.IsWorkflowCompletionFunction(current.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            if (current.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(current))
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            foreach (var child in current.Children)
            {
                pending.Push(child);
            }
        }
    }

    public Task<int> UpdateTimeJobsAsync(TimeJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        lock (_keyedOperations)
        {
            _RejectKeyedTreeUpdates(jobs);

            // Check the whole call before writing any row, so a refused row leaves every other row as it was.
            var rootOwners = new Dictionary<Guid, string?>(jobs.Length);
            foreach (var job in jobs)
            {
                if (!_timeJobs.TryGetValue(job.Id, out var stored))
                {
                    throw TimeJobEditGuard.Refused();
                }

                if (JobContract.IsWorkflowCompletionFunction(stored.Function))
                {
                    throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                }

                if (stored.WorkflowId is not null)
                {
                    throw TimeJobEditGuard.WorkflowMemberEditRefused();
                }

                if (!TimeJobEditGuard.IsEditable(stored))
                {
                    throw TimeJobEditGuard.Refused();
                }

                // An ended lease keeps its holder, so only an active lease names the owner a carried descendant may
                // share with the root.
                var rootOwner = stored.Lease.State == RowLeaseState.Active ? stored.Lease.Holder : null;
                rootOwners[job.Id] = rootOwner;
                _ValidateEditGraphWorkflowAndParentGuards(job);
                _EnsureCarriedDescendantsEditable(job, rootOwner);
            }

            var now = _timeProvider.GetUtcNow();
            var count = 0;
            foreach (var job in jobs)
            {
                count += _UpdateTickerWithChildren(job, rootOwners[job.Id], now);
            }

            return Task.FromResult(count);
        }
    }

    private void _ValidateEditGraphWorkflowAndParentGuards(TimeJobEntity root)
    {
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(TimeJobEntity Node, Guid? EffectiveParentId, bool AddedToStoredParent)>();
        pending.Push((root, root.ParentId, false));

        while (pending.TryPop(out var entry))
        {
            var (node, effectiveParentId, addedToStoredParent) = entry;
            if (!visited.Add(node))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

            if (JobContract.IsWorkflowCompletionFunction(node.Function))
            {
                throw TimeJobEditGuard.WorkflowCompletionRowRefused();
            }

            JobContract.ValidateName(node.Function);
            JobContract.ValidateVersion(node.ContractVersion);

            var isStored = _timeJobs.TryGetValue(node.Id, out var storedNode);

            if (node.WorkflowId is not null)
            {
                throw isStored
                    ? TimeJobEditGuard.WorkflowMemberEditRefused()
                    : TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (
                isStored
                    ? TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(node)
                    : TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(node)
            )
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            if (isStored && storedNode is not null)
            {
                if (JobContract.IsWorkflowCompletionFunction(storedNode.Function))
                {
                    throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                }

                if (storedNode.WorkflowId is not null)
                {
                    throw TimeJobEditGuard.WorkflowMemberEditRefused();
                }

                if (TimeJobEditGuard.ChangesFanOutShape(storedNode, node))
                {
                    throw TimeJobEditGuard.FanOutShapeRefused();
                }
            }
            else
            {
                JobIntentFingerprint.RejectOrdinaryMutation(node);
                _RejectKeyedParent(effectiveParentId);
            }

            if (effectiveParentId is { } parentId && _timeJobs.TryGetValue(parentId, out var storedParent))
            {
                if (JobContract.IsWorkflowCompletionFunction(storedParent.Function))
                {
                    throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                }

                if (storedParent.WorkflowId is not null)
                {
                    throw isStored
                        ? TimeJobEditGuard.WorkflowMemberEditRefused()
                        : TimeJobEditGuard.WorkflowAttachRefused();
                }

                if (storedParent.JoinId is not null || storedParent.JoinPolicy is not null)
                {
                    throw TimeJobEditGuard.FanOutAttachRefused();
                }
            }

            if (addedToStoredParent && (node.JoinId is not null || node.JoinPolicy is not null))
            {
                throw TimeJobEditGuard.FanOutAttachRefused();
            }

            foreach (var child in node.Children)
            {
                var childAddedToStoredParent = !_timeJobs.ContainsKey(child.Id) && (addedToStoredParent || isStored);
                pending.Push((child, node.Id, childAddedToStoredParent));
            }
        }
    }

    private void _EnsureCarriedDescendantsEditable(TimeJobEntity root, string? rootOwnerBeforeEdit)
    {
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance) { root };
        var pending = new Stack<TimeJobEntity>(root.Children);
        while (pending.TryPop(out var descendant))
        {
            if (!visited.Add(descendant))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

            if (
                _timeJobs.TryGetValue(descendant.Id, out var stored)
                && !TimeJobEditGuard.IsCarriedDescendantEditable(stored, rootOwnerBeforeEdit)
            )
            {
                throw TimeJobEditGuard.Refused();
            }

            foreach (var child in descendant.Children)
            {
                pending.Push(child);
            }
        }
    }

    private int _UpdateTickerWithChildren(
        TimeJobEntity job,
        string? rootOwnerBeforeEdit,
        DateTimeOffset now,
        Guid? parentId = null
    )
    {
        JobContract.ValidateName(job.Function);
        JobContract.ValidateVersion(job.ContractVersion);
        if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadata(job))
        {
            throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
        }

        var count = 0;

        // Set the parent ID if this is a child
        if (parentId.HasValue)
        {
            job.ParentId = parentId.Value;
        }

        if (!_timeJobs.TryGetValue(job.Id, out var existing))
        {
            // An edited row that vanished since the check was deleted concurrently; a missing descendant is a new child.
            if (parentId is null)
            {
                throw TimeJobEditGuard.Refused();
            }

            return _AddTickerWithChildren(job, parentId);
        }

        // Claims and lifecycle writes swap rows without this lock, so re-check the rule against each row the write
        // would replace; a row that moved on since the check is refused rather than overwritten.
        while (true)
        {
            var editable = parentId is null
                ? TimeJobEditGuard.IsEditable(existing)
                : TimeJobEditGuard.IsCarriedDescendantEditable(existing, rootOwnerBeforeEdit);

            if (!editable)
            {
                throw TimeJobEditGuard.Refused();
            }

            if (TimeJobEditGuard.ChangesFanOutShape(existing, job))
            {
                throw TimeJobEditGuard.FanOutShapeRefused();
            }

            var replacesWork = _ReplacesWork(existing, job);
            _KeepStoredStateAndRelease(job, existing, now);
            var stored = _CloneTicker(job);

            if (_TryUpdateTimeJob(job.Id, stored, existing))
            {
                if (replacesWork)
                {
                    lock (_keyedOperations)
                    {
                        _RemoveOwnerCheckpointsLocked(JobValueOwnerKind.TimeJob, job.Id);
                    }
                }

                _SyncReconcileCandidate(stored);
                break;
            }

            if (!_timeJobs.TryGetValue(job.Id, out existing))
            {
                throw TimeJobEditGuard.Refused();
            }
        }

        if (existing.ParentId != job.ParentId)
        {
            if (existing.ParentId.HasValue)
            {
                _RemoveChildIndex(existing.ParentId.Value, job.Id);
            }

            if (job.ParentId.HasValue)
            {
                _AddChildIndex(job.ParentId.Value, job.Id);
            }
        }

        count++;

        foreach (var child in job.Children)
        {
            count += _UpdateTickerWithChildren(child, rootOwnerBeforeEdit, now, job.Id);
        }

        return count;
    }

    // An edit writes only what the caller schedules. Ownership, business lineage, and the scheduling trace context are
    // captured at scheduling, and the run state belongs to the scheduler and the executing node, so they come from the
    // stored row; then the edit revokes any claim, which the rule above only allows on a not-yet-started row, so the
    // claiming node's start on the old generation is refused.
    private void _KeepStoredStateAndRelease(TimeJobEntity job, TimeJobEntity stored, DateTimeOffset now)
    {
        job.TenantId = stored.TenantId;
        job.Culture = stored.Culture;
        job.UICulture = stored.UICulture;
        job.CorrelationId = stored.CorrelationId;
        job.CausationId = stored.CausationId;
        job.TraceParent = stored.TraceParent;
        job.RetryCount = stored.RetryCount;
        job.CreatedAt = stored.CreatedAt;
        job.ExecutedAt = stored.ExecutedAt;
        job.ElapsedMilliseconds = stored.ElapsedMilliseconds;
        job.ExceptionMessage = stored.ExceptionMessage;
        job.FailureFingerprint = stored.FailureFingerprint;
        job.SkippedReason = stored.SkippedReason;
        job.ProgressPercent = stored.ProgressPercent;
        job.ProgressMessage = stored.ProgressMessage;
        job.ProgressUpdatedAt = stored.ProgressUpdatedAt;
        job.CancelRequested = stored.CancelRequested;
        job.CancelRequestedAt = stored.CancelRequestedAt;
        job.EligibleAt = stored.EligibleAt;
        job.IncompatibleBackoffUntil = stored.IncompatibleBackoffUntil;
        job.AttemptStartedAt = stored.AttemptStartedAt;
        job.WorkflowId = stored.WorkflowId;
        job.JoinId = stored.JoinId;
        job.JoinPolicy = stored.JoinPolicy;
        job.StepName = stored.StepName;
        job.ResultName = stored.ResultName;
        job.ResultVersion = stored.ResultVersion;
        job.DecisionPath = stored.DecisionPath;
        job.DeclaredDecisionPaths = stored.DeclaredDecisionPaths?.ToArray();
        job.SelectedDecisionPath = stored.SelectedDecisionPath;
        job.SignalName = stored.SignalName;
        job.SignalVersion = stored.SignalVersion;
        job.SignalOccurrence = stored.SignalOccurrence;
        job.WaitTimeoutTicks = stored.WaitTimeoutTicks;
        job.MaxLatenessTicks = stored.MaxLatenessTicks;
        job.WaitArmedAt = stored.WaitArmedAt;
        job.AuthoredScheduledAt = stored.AuthoredScheduledAt;
        job.HasDirectWaitChild = stored.HasDirectWaitChild;
        job.HasStaticCompensation = stored.HasStaticCompensation;
        job.CompensationForStepId = stored.CompensationForStepId;
        job.CompensationOrdinal = stored.CompensationOrdinal;
        job.CompensationRound = stored.CompensationRound;
        job.CompensationAttemptTimeoutTicks = stored.CompensationAttemptTimeoutTicks;
        job.Status = JobStatus.Idle;
        job.Lease = _Revoked(stored.Lease);
        job.UpdatedAt = now;
        job.ChangedAt = _NextChangeMarker();
    }

    // A branch or join is deleted only with its fan-out node, whose subtree is the whole group: removing part of it
    // would leave a join waiting on a group that no longer matches what was enqueued.
    private void _RejectPartialFanOutDelete(Guid[] jobIds)
    {
        var deleted = new HashSet<Guid>(jobIds);
        var pending = new Stack<Guid>(jobIds);
        while (pending.TryPop(out var id))
        {
            foreach (var childId in _GetChildrenIds(id))
            {
                if (deleted.Add(childId))
                {
                    pending.Push(childId);
                }
            }
        }

        foreach (var id in deleted)
        {
            if (
                _timeJobs.TryGetValue(id, out var row)
                && (row.JoinId is not null || row.JoinPolicy is not null)
                && (row.ParentId is not { } fanOutId || !deleted.Contains(fanOutId))
            )
            {
                throw TimeJobEditGuard.FanOutPartialDeleteRefused();
            }
        }
    }

    public Task<int> RemoveTimeJobsAsync(Guid[] jobIds, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_RemoveTimeJobs(jobIds));
    }

    private int _RemoveTimeJobs(Guid[] jobIds)
    {
        int count;
        List<Guid>? removedIds;

        lock (_keyedOperations)
        {
            count = _RemoveTimeJobsLocked(jobIds, out removedIds);
        }

        // Release _keyedOperations before taking _attemptsLock so attempt cleanup stays off the keyed lock.
        if (removedIds is not null)
        {
            for (var i = 0; i < removedIds.Count; i++)
            {
                _RemoveAttempts(_timeJobAttempts, removedIds[i]);
            }
        }

        return count;
    }

    private int _RemoveTimeJobsLocked(Guid[] jobIds, out List<Guid>? removedIds)
    {
        removedIds = null;
        HashSet<Guid>? workflowsToDelete = null;

        foreach (var candidateId in jobIds)
        {
            if (_timeJobs.TryGetValue(candidateId, out var candidate))
            {
                if (JobContract.IsWorkflowCompletionFunction(candidate.Function))
                {
                    throw TimeJobEditGuard.WorkflowCompletionRowRefused();
                }

                if (candidate.IsCompensationJob)
                {
                    throw TimeJobEditGuard.CompensationJobMutationRefused();
                }

                if (candidate.WorkflowId is { } workflowId)
                {
                    if (candidate.ParentId is not null)
                    {
                        throw TimeJobEditGuard.WorkflowMemberDeleteRefused();
                    }

                    if (_workflowInstances.TryGetValue(workflowId, out var instance) && !instance.Status.IsFinal())
                    {
                        throw TimeJobEditGuard.WorkflowRunningDeleteRefused();
                    }

                    (workflowsToDelete ??= []).Add(workflowId);
                }

                JobIntentFingerprint.RejectOrdinaryMutation(_BuildTickerHierarchy(candidate));
            }
        }

        _RejectPartialFanOutDelete(jobIds);

        var count = 0;

        // Deletes the WHOLE subtree, not just the direct children — parity with the EF provider, where a surviving
        // grandchild is either permanently unreachable (non-timed) or escapes the parent-terminal gate (timed). The
        // visited set keeps a corrupted parent cycle from looping forever.
        var visited = new HashSet<Guid>(jobIds);
        var pending = new Stack<Guid>(jobIds);

        if (workflowsToDelete is not null)
        {
            foreach (var workflowId in workflowsToDelete)
            {
                if (_workflowMembers.TryGetValue(workflowId, out var memberIds))
                {
                    foreach (var memberId in memberIds.Keys)
                    {
                        if (visited.Add(memberId))
                        {
                            pending.Push(memberId);
                        }
                    }
                }
            }
        }

        while (pending.TryPop(out var id))
        {
            foreach (var childId in _GetChildrenIds(id))
            {
                if (visited.Add(childId))
                {
                    pending.Push(childId);
                }
            }

            if (!_TryRemoveTimeJobLocked(id, out var removed))
            {
                continue;
            }

            (removedIds ??= []).Add(id);

            if (!JobContract.IsWorkflowCompletionFunction(removed.Function))
            {
                count++;
            }

            _reconcileCandidates.TryRemove(id, out _);

            // Clean children index
            if (removed.ParentId.HasValue)
            {
                _RemoveChildIndex(removed.ParentId.Value, removed.Id);

                // A deleted row leaves no marker behind, so the surviving parent carries the change: its chain
                // lost a member. Stamped in place, as the marker alone changes and the row's other fields stay.
                if (
                    !visited.Contains(removed.ParentId.Value)
                    && _timeJobs.TryGetValue(removed.ParentId.Value, out var parent)
                )
                {
                    parent.ChangedAt = _NextChangeMarker();
                }
            }
        }

        if (workflowsToDelete is not null)
        {
            _DetachSignalKeysForDeletedWorkflowsLocked(workflowsToDelete, _timeProvider.GetUtcNow());

            foreach (var workflowId in workflowsToDelete)
            {
                _workflowInstances.TryRemove(workflowId, out _);
                _SyncPurgeIndex(instance: null, workflowId);
                _SyncDeadlineIndex(instance: null, workflowId);
                _workflowMembers.TryRemove(workflowId, out _);
                _workflowCompensations.Remove(workflowId);
                _workflowEvents.Remove(workflowId);
            }
        }

        return count;
    }

    public Task<JobReclaimCounts> ReleaseDeadNodeTimeJobResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        var released = 0;
        var failed = 0;
        var skipped = 0;
        var cancelled = 0;
        HashSet<Guid>? affectedWorkflows = null;

        // Swap against the row the decision was made on, not a fresh read: a terminal write or a lease renewal that
        // lands after the scan replaces the row, so the swap fails and the job is left alone, as the EF reclaim's
        // predicate-guarded UPDATE leaves it.
        bool tryApply(TimeJobEntity decidedOn, JobAttemptEnd? attemptEnd, Action<TimeJobEntity> mutate)
        {
            var updated = _CloneTicker(decidedOn);
            mutate(updated);
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();
            bool swapped;
            if (decidedOn.WorkflowId is not null)
            {
                lock (_keyedOperations)
                {
                    swapped = _TryUpdateTimeJob(decidedOn.Id, updated, decidedOn);
                }
            }
            else
            {
                swapped = _TryUpdateTimeJob(decidedOn.Id, updated, decidedOn);
            }

            if (!swapped)
            {
                return false;
            }

            // Only a started (InProgress) row has an attempt to close; an Idle or Queued release passes none.
            if (attemptEnd is not null)
            {
                _CloseAttempt(
                    _timeJobAttempts,
                    decidedOn.Id,
                    decidedOn.Lease.Holder,
                    attemptEnd,
                    insertWhenMissing: true
                );
            }

            _SyncReconcileCandidate(updated);
            if (decidedOn.WorkflowId is { } wfId && !_IsNonTerminal(updated.Status))
            {
                (affectedWorkflows ??= []).Add(wfId);
            }

            return true;
        }

        // Per-policy dead-node transition (#315, #316) — mirrors EF ReleaseDeadNodeTimeJobResourcesAsync. Idle/Queued
        // reclaimed immediately; InProgress arms defer to the lease (until it lapses) so a still-leased running job
        // survives a membership blip and is recovered by the stalled-lease reclaim once its lease lapses. Each arm
        // revokes the dead node's lease in the same swap.
        var owned = _timeJobs.Values.Where(x => _IsHeldBy(x.Lease, instanceIdentifier)).ToArray();

        foreach (var job in owned)
        {
            var inProgressLapsed = job.Status == JobStatus.InProgress && !_IsLeaseLive(job.Lease, now);

            // A cancelled fan-out group must not run again or fail its catch, so its rows end Cancelled whatever their
            // node-death policy. A running row still waits for its lease, as every running row does here.
            if (
                (job.Status is JobStatus.Idle or JobStatus.Queued || inProgressLapsed)
                && _IsCancelledWorkflowOrGroupMember(job)
            )
            {
                var started = job.Status == JobStatus.InProgress;
                if (
                    tryApply(
                        job,
                        started ? _StoreAttemptEnd(JobAttemptOutcome.Cancelled, now, _NodeNotAliveReason) : null,
                        t =>
                        {
                            t.Status = JobStatus.Cancelled;
                            t.Lease = _Revoked(t.Lease);
                            t.AttemptStartedAt = null;
                            t.ExecutedAt = now;
                        }
                    )
                )
                {
                    cancelled++;
                    if (JobContract.IsWorkflowWaitFunction(job.Function))
                    {
                        lock (_keyedOperations)
                        {
                            _CloseSignalKeysForJobsLocked([job.Id], now);
                        }
                    }

                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                }

                continue;
            }

            if (inProgressLapsed && _IsUndoAttemptTimedOut(job, now))
            {
                var nextRetryCount = job.RetryCount + 1;
                if (nextRetryCount > job.Retries)
                {
                    if (
                        tryApply(
                            job,
                            _StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                now,
                                _CompensationAttemptTimedOutReason,
                                JobFailureFingerprints.CompensationAttemptTimedOut
                            ),
                            t =>
                            {
                                t.Status = JobStatus.Failed;
                                t.Lease = _Revoked(t.Lease);
                                t.AttemptStartedAt = null;
                                t.ExceptionMessage = _CompensationAttemptTimedOutReason;
                                t.FailureFingerprint = JobFailureFingerprints.CompensationAttemptTimedOut;
                                t.ExecutedAt = now;
                            }
                        )
                    )
                    {
                        failed++;
                    }
                }
                else
                {
                    var delay = _GetRetryDelay(job, nextRetryCount);
                    if (
                        tryApply(
                            job,
                            _StoreAttemptEnd(
                                JobAttemptOutcome.Failed,
                                now,
                                _CompensationAttemptTimedOutReason,
                                JobFailureFingerprints.CompensationAttemptTimedOut
                            ),
                            t =>
                            {
                                t.Status = JobStatus.Idle;
                                t.Lease = _Revoked(t.Lease);
                                t.AttemptStartedAt = null;
                                t.IncompatibleBackoffUntil = null;
                                t.RetryCount = nextRetryCount;
                                t.ScheduledAt = JobContract.SafeAddOffset(now, delay);
                                t.EligibleAt = _ComputeEligibleAt(t, now);
                                t.ExceptionMessage = _CompensationAttemptTimedOutReason;
                                t.FailureFingerprint = JobFailureFingerprints.CompensationAttemptTimedOut;
                            }
                        )
                    )
                    {
                        released++;
                    }
                }

                continue;
            }

            var release =
                job.Status is JobStatus.Idle or JobStatus.Queued
                || (inProgressLapsed && job.OnNodeDeath == NodeDeathPolicy.Retry);

            if (release)
            {
                // Only an attempt in flight consumes a retry-budget unit; Idle/Queued rows never invoked user code,
                // and a run waiting between in-process retries was already charged by the retry write — mirrors the
                // EF dead-node split.
                var consumesBudget =
                    inProgressLapsed && _HasAttemptInFlight(_timeJobAttempts, job.Id, job.Lease.Holder);
                if (
                    tryApply(
                        job,
                        consumesBudget ? _StoreAttemptEnd(JobAttemptOutcome.Lost, now, _NodeNotAliveReason) : null,
                        t =>
                        {
                            t.Lease = _Revoked(t.Lease);
                            t.Status = JobStatus.Idle;
                            t.AttemptStartedAt = null;
                            _StampUntimedChainDescendant(t, now);
                            if (inProgressLapsed)
                            {
                                _RestampEligibleAt(t, now);
                            }

                            if (consumesBudget)
                            {
                                t.RetryCount++;
                            }
                        }
                    )
                )
                {
                    released++;
                }
            }
            else if (inProgressLapsed && job.OnNodeDeath == NodeDeathPolicy.MarkFailed)
            {
                if (
                    tryApply(
                        job,
                        _StoreAttemptEnd(
                            JobAttemptOutcome.Failed,
                            now,
                            _NodeNotAliveReason,
                            JobFailureFingerprints.NodeNotAlive
                        ),
                        t =>
                        {
                            t.Status = JobStatus.Failed;
                            t.Lease = _Revoked(t.Lease);
                            t.AttemptStartedAt = null;
                            t.ExceptionMessage = _NodeNotAliveReason;
                            t.FailureFingerprint = JobFailureFingerprints.NodeNotAlive;
                            t.ExecutedAt = now;
                        }
                    )
                )
                {
                    failed++;
                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                }
            }
            else if (inProgressLapsed && job.OnNodeDeath == NodeDeathPolicy.Skip)
            {
                if (tryApply(job, _StoreAttemptEnd(JobAttemptOutcome.Skipped, now, _NodeNotAliveReason), t =>
                    {
                        t.Status = JobStatus.Skipped;
                        t.Lease = _Revoked(t.Lease);
                        t.AttemptStartedAt = null;
                        t.SkippedReason = _NodeNotAliveReason;
                        t.ExecutedAt = now;
                    }))
                {
                    skipped++;
                    _SettleUntimedChildrenOfEndedRow(job.Id, now);
                }
            }
        }

        if (affectedWorkflows is not null)
        {
            foreach (var wfId in affectedWorkflows)
            {
                _ReleaseReadyWorkflowCompletion(wfId, now);
            }
        }

        return Task.FromResult(
            new JobReclaimCounts
            {
                Released = released,
                MarkedFailed = failed,
                Skipped = skipped,
                Cancelled = cancelled,
            }
        );
    }

    #endregion

    #region Cron Job Methods

    public Task MigrateDefinedCronJobsAsync(
        string seedOwner,
        CronSeedDefinition[] cronJobs,
        CancellationToken cancellationToken = default
    )
    {
        JobsSeedId.ValidateEntries(seedOwner, cronJobs);
        var now = _timeProvider.GetUtcNow();
        var ownerPrefix = JobsSeedId.OwnerMarkerPrefix(seedOwner);
        var declaredIds = cronJobs.Select(x => x.Id).ToHashSet();

        // A row at a declared id that does not carry that entry's marker is not this owner's seeded row, so it is
        // refused rather than adopted, as the relational provider's insert collision is. Checked before any write,
        // since this store has no transaction to roll back a partial reconcile.
        foreach (var entry in cronJobs)
        {
            if (
                _cronJobs.TryGetValue(entry.Id, out var occupant)
                && !string.Equals(occupant.InitIdentifier, entry.Marker, StringComparison.Ordinal)
                && !JobsSeedId.IsRetiredMarkerOf(occupant.InitIdentifier, entry.Marker)
            )
            {
                throw new InvalidOperationException(
                    $"Cron definition '{entry.Id}' occupies the id of seed entry '{entry.Marker}' without its marker, so the seed will not adopt it."
                );
            }
        }

        // Remove this owner's undeclared rows, but keep a paused definition while an occurrence is running so the
        // worker can still complete it. Runtime rows and another owner's rows are never selected.
        var removedIds = _cronJobs
            .Values.Where(x =>
                x.InitIdentifier?.StartsWith(ownerPrefix, StringComparison.Ordinal) == true
                && !declaredIds.Contains(x.Id)
            )
            .Select(x => x.Id)
            .ToArray();

        foreach (var removedId in removedIds)
        {
            lock (_GetCronDefinitionLock(removedId))
            {
                foreach (var pair in _cronOccurrences.Where(x => x.Value.CronJobId == removedId).ToArray())
                {
                    if (pair.Value.Status is JobStatus.Idle or JobStatus.Queued)
                    {
                        _TryRemoveOccurrence(pair.Key);
                    }
                }

                if (
                    _cronOccurrences.Values.Any(x => x.CronJobId == removedId && x.Status == JobStatus.InProgress)
                    || _HasUnfinishedRecurringWorkflow(removedId)
                )
                {
                    if (_cronJobs.TryGetValue(removedId, out var current))
                    {
                        var retired = _CloneCronJob(current);
                        retired.IsPaused = true;
                        retired.InitIdentifier = JobsSeedId.RetiredMarker(current.InitIdentifier!);
                        retired.UpdatedAt = now;
                        retired.ChangedAt = _NextChangeMarker();
                        _SetCronJob(retired);
                    }

                    continue;
                }

                _TryRemoveCronJobLocked(removedId, out _);
            }
        }

        foreach (var entry in cronJobs)
        {
            if (_cronJobs.TryGetValue(entry.Id, out var existing))
            {
                // Code wins on the job, the expression, the zone, and a declaration's arguments. An entry without a
                // request hash (an attribute cron) rewrites the payload only when the row names another job: a new
                // registration version cannot relabel bytes an older writer stored.
                if (JobsSeedDrift.Differs(existing, entry))
                {
                    lock (_GetCronDefinitionLock(entry.Id))
                    {
                        // Re-decided on the locked row, as the relational provider does after its row lock: a
                        // concurrent seed may already have restored it, and restoring again would bump the revision
                        // and reset the schedule position a second time.
                        if (!_cronJobs.TryGetValue(entry.Id, out var current) || !JobsSeedDrift.Differs(current, entry))
                        {
                            continue;
                        }

                        var updated = _CloneCronJob(current);
                        updated.Culture = entry.Culture;
                        updated.UICulture = entry.UICulture;
                        updated.UpdatedAt = now;
                        updated.ChangedAt = _NextChangeMarker();

                        if (JobsSeedDrift.RequiresScheduleReset(current, entry))
                        {
                            updated.Expression = entry.Expression;
                            updated.TimeZoneId = entry.TimeZoneId;
                            updated.SchedulePolicyName = entry.SchedulePolicyName;
                            updated.SchedulePolicyVersion = 0;

                            if (JobsSeedId.IsRetiredMarkerOf(current.InitIdentifier, entry.Marker))
                            {
                                updated.InitIdentifier = entry.Marker;
                                updated.IsPaused = false;
                            }

                            if (JobsSeedDrift.PayloadDiffers(current, entry))
                            {
                                // The payload and its version are rewritten together, so the stored bytes are never
                                // labelled with a version they were not written under.
                                updated.Function = entry.Function;
                                updated.Request = entry.Request?.ToArray() ?? [];
                                updated.ContractVersion = entry.ContractVersion;

                                // A workflow's retry columns mirror its root step, so they follow the declaration.
                                if (entry.WorkflowTemplate is not null)
                                {
                                    updated.Retries = entry.Retries;
                                    updated.RetryDelays = entry.RetryDelays?.ToArray();
                                    updated.OnNodeDeath = entry.OnNodeDeath;
                                }

                                updated.WorkflowTemplate = entry.WorkflowTemplate?.ToArray();
                                updated.WorkflowTemplateHash = entry.WorkflowTemplateHash;
                            }

                            updated.ScheduleRevision++;

                            // The stored projection was derived under the OLD expression. Reset the position to
                            // the uninitialized sentinel so the next wake re-derives it by the creation rule under
                            // the new expression — matching the relational provider's migrate path.
                            updated.ReconciledThrough = default;
                            updated.NextDueAt = default;
                            updated.EvaluationFingerprint = entry.EvaluationFingerprint;
                            updated.FingerprintFailureCount = 0;
                            updated.FingerprintRetryAfter = null;

                            foreach (var pair in _cronOccurrences.Where(x => x.Value.CronJobId == entry.Id).ToArray())
                            {
                                if (pair.Value.Status is not (JobStatus.Idle or JobStatus.Queued))
                                {
                                    continue;
                                }

                                var skipped = _CloneCronOccurrence(pair.Value);
                                skipped.Status = JobStatus.Skipped;
                                skipped.ExecutedAt = now;
                                skipped.UpdatedAt = now;
                                skipped.ChangedAt = _NextChangeMarker();
                                skipped.SkippedReason = "Cron definition updated";
                                // KTD1a: THE producer that owes a re-fire. Seeding retires the old-expression rows
                                // without creating a replacement and resets the projection to be re-derived, so the
                                // instant is unaccounted for and must be materializable again. The runtime edit path
                                // writes the identical SkippedReason but stamps Superseded, which is exactly why the
                                // accounting rule reads this column and never that string.
                                skipped.Disposition = CronOccurrenceDisposition.ReplacementOwed;
                                skipped.Lease = _Revoked(skipped.Lease);
                                _SetCronOccurrence(pair.Key, skipped);
                            }
                        }

                        _SetCronJob(updated);
                    }
                }

                continue;
            }

            var cronJob = new CronJobEntity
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
                ChangedAt = _NextChangeMarker(),
                // A copy, so the stored row never aliases the caller's buffer.
                Request = entry.Request?.ToArray() ?? [],
                CorrelationId = entry.CorrelationId,
                CausationId = entry.CausationId,
                // Seeded at CREATION only. The update branch above deliberately leaves these alone, so a value
                // set later through ICronJobManager survives every redeploy and is an operator override by
                // construction — which is why no provenance marker is persisted.
                OnMissedRun = entry.OnMissedRun,
                MissedRunGraceSeconds = entry.MissedRunGraceSeconds,
                OnOverlap = entry.OnOverlap,
                Retries = entry.Retries,
                RetryDelays = entry.RetryDelays?.ToArray(),
                OnNodeDeath = entry.OnNodeDeath,
                SchedulePolicyName = entry.SchedulePolicyName,
                Description = entry.Description,
                EvaluationFingerprint = entry.EvaluationFingerprint,
                WorkflowTemplate = entry.WorkflowTemplate?.ToArray(),
                WorkflowTemplateHash = entry.WorkflowTemplateHash,
            };

            lock (_cronJobIdIndexLock)
            {
                if (_TryAddCronJob(cronJob))
                {
                    _cronJobIds.Add(entry.Id);
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<CronJobEntity[]> GetAllCronJobExpressionsAsync(CancellationToken cancellationToken = default)
    {
        var result = _cronJobs.Values.Select(_CloneCronJob).ToArray();

        return Task.FromResult(result);
    }

    public Task<CronJobEntity?> GetCronJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _cronJobs.TryGetValue(id, out var job);

        return Task.FromResult(job is null ? null : _CloneCronJob(job));
    }

    public Task<CronFingerprintSweepPage> GetStaleFingerprintDefinitionsAsync(
        CronFingerprintSweepRequest request,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var known = request.CurrentFingerprints.ToHashSet(StringComparer.Ordinal);
        var now = _timeProvider.GetUtcNow();
        Guid? highWatermark;
        var candidateRows = new List<CronDispatchCandidate>(request.Limit + 1);
        var wrapped = false;

        lock (_cronJobIdIndexLock)
        {
            highWatermark = request.ThroughId ?? _FindStaleFingerprintHighWatermark(known);
            if (highWatermark is { } boundary)
            {
                if (request.AfterId is null || request.AfterId.Value.CompareTo(boundary) <= 0)
                {
                    var forward = _cronJobIds.GetViewBetween(request.AfterId ?? Guid.Empty, boundary);
                    foreach (var id in forward)
                    {
                        if (id == request.AfterId)
                        {
                            continue;
                        }

                        _TryAddFingerprintCandidate(id, known, now, candidateRows);
                        if (candidateRows.Count > request.Limit)
                        {
                            break;
                        }
                    }
                }

                if (candidateRows.Count <= request.Limit && request.AllowWrap && request.AfterId is { } cursor)
                {
                    var remaining = request.Limit - candidateRows.Count;
                    var wrapBoundary = cursor.CompareTo(boundary) < 0 ? cursor : boundary;
                    foreach (var id in _cronJobIds.GetViewBetween(Guid.Empty, wrapBoundary))
                    {
                        if (id == cursor)
                        {
                            continue;
                        }

                        _TryAddFingerprintCandidate(id, known, now, candidateRows);
                        if (candidateRows.Count > request.Limit)
                        {
                            break;
                        }
                    }

                    // A full forward page may only probe the wrapped range. Report continuation without claiming the
                    // bounded wrap until a later page can actually return at least one wrapped candidate.
                    wrapped = remaining > 0;
                }
            }
        }

        var hasMore = candidateRows.Count > request.Limit;
        if (hasMore)
        {
            candidateRows.RemoveAt(candidateRows.Count - 1);
        }

        return Task.FromResult(
            new CronFingerprintSweepPage
            {
                Candidates = candidateRows,
                StoreNow = now,
                SnapshotHighWatermarkId = highWatermark,
                HasMore = hasMore,
                Wrapped = wrapped,
            }
        );
    }

    private Guid? _FindStaleFingerprintHighWatermark(HashSet<string> known)
    {
        foreach (var id in _cronJobIds.Reverse())
        {
            if (
                _cronJobs.TryGetValue(id, out var definition)
                && !definition.IsPaused
                && (definition.EvaluationFingerprint is null || !known.Contains(definition.EvaluationFingerprint))
            )
            {
                return id;
            }
        }

        return null;
    }

    private void _TryAddFingerprintCandidate(
        Guid id,
        HashSet<string> known,
        DateTimeOffset now,
        List<CronDispatchCandidate> candidates
    )
    {
        if (
            !_cronJobs.TryGetValue(id, out var definition)
            || definition.IsPaused
            || (definition.EvaluationFingerprint is not null && known.Contains(definition.EvaluationFingerprint))
            || (definition.FingerprintRetryAfter is not null && definition.FingerprintRetryAfter > now)
        )
        {
            return;
        }

        candidates.Add(_FingerprintCandidate(definition));
    }

    private static CronDispatchCandidate _FingerprintCandidate(CronJobEntity definition) =>
        new()
        {
            CronJobId = definition.Id,
            FunctionName = definition.Function,
            Expression = definition.Expression,
            TimeZoneId = definition.TimeZoneId,
            ScheduleRevision = definition.ScheduleRevision,
            ReconciledThrough = definition.ReconciledThrough,
            NextDueAt = definition.NextDueAt,
            Retries = definition.Retries,
            RetryDelays = definition.RetryDelays,
            OnNodeDeath = definition.OnNodeDeath,
            MissedRunGraceSeconds = definition.MissedRunGraceSeconds,
            OnMissedRun = definition.OnMissedRun,
            IsWorkflow = definition.WorkflowTemplate is not null,
            EvaluationFingerprint = definition.EvaluationFingerprint,
            FingerprintFailureCount = definition.FingerprintFailureCount,
            FingerprintRetryAfter = definition.FingerprintRetryAfter,
        };

    public Task<bool> DeferStaleFingerprintDefinitionAsync(
        CronFingerprintDeferRequest request,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Argument.IsPositive(request.InitialDelay);
        Argument.IsGreaterThanOrEqualTo(request.MaximumDelay, request.InitialDelay);

        lock (_GetCronDefinitionLock(request.CronJobId))
        {
            if (
                !_cronJobs.TryGetValue(request.CronJobId, out var current)
                || current.IsPaused
                || current.ScheduleRevision != request.ExpectedScheduleRevision
                || current.ReconciledThrough != request.ObservedReconciledThrough
                || !string.Equals(
                    current.EvaluationFingerprint,
                    request.ObservedEvaluationFingerprint,
                    StringComparison.Ordinal
                )
            )
            {
                return Task.FromResult(false);
            }

            var failureCount = checked(current.FingerprintFailureCount + 1);
            var shift = Math.Min(failureCount - 1, 30);
            var maxTicks = request.MaximumDelay.Ticks;
            var initialTicks = request.InitialDelay.Ticks;
            var delayTicks = initialTicks > (maxTicks >> shift) ? maxTicks : initialTicks << shift;
            var storeNow = _timeProvider.GetUtcNow();
            // Microsecond precision matches relational providers without rounding past year 9999.
            var maxDeferralInstant = new DateTimeOffset(9999, 12, 31, 23, 59, 59, 999, 999, TimeSpan.Zero);
            var maxRemainingTicks = Math.Max(0L, (maxDeferralInstant - storeNow).Ticks);
            var updated = _CloneCronJob(current);
            updated.FingerprintFailureCount = failureCount;
            updated.FingerprintRetryAfter = storeNow.AddTicks(Math.Min(delayTicks, maxRemainingTicks));
            updated.ChangedAt = _NextChangeMarker();
            _SetCronJob(updated);

            return Task.FromResult(true);
        }
    }

    public Task<CronRecoveryResult?> ApplyCronRecoveryAsync(
        CronRecoveryRequest request,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The per-definition lock is this provider's equivalent of the relational transaction: the fence check, the
        // occurrence resolution, and the watermark move are one indivisible step, so no interleaving can leave the
        // backlog partly resolved with the watermark already past it.
        lock (_GetCronDefinitionLock(request.CronJobId))
        {
            if (
                !_cronJobs.TryGetValue(request.CronJobId, out var current)
                || current.IsPaused
                || current.ScheduleRevision != request.ExpectedScheduleRevision
                || current.ReconciledThrough != request.ObservedReconciledThrough
                || current.NextDueAt != request.ObservedNextDueAt
            )
            {
                return Task.FromResult<CronRecoveryResult?>(null);
            }

            // KTD1c: the SAME accounting projection the relational providers and the materialization path use,
            // compiled rather than translated. Reading bare Status here is what let the paths disagree.
            var window = CronRecoveryPlanner.GetInspectionWindow(request);
            var projector = CronOccurrenceAccounting.InstantViewProjector();
            var inWindow = _cronOccurrences
                .Values.Where(x =>
                    x.CronJobId == request.CronJobId
                    && x.ScheduledAt > window.StartExclusive
                    && x.ScheduledAt <= window.EndInclusive
                )
                .Select(projector)
                .ToArray();

            // The decision itself is storage-agnostic and shared with every other provider (#834). What remains below
            // is this backend's mechanics, applied under the per-definition lock already held.
            var plan = CronRecoveryPlanner.CreatePlan(request, inWindow);
            var isWorkflow = current.WorkflowTemplate is not null;

            if (plan.RunSteps.Count > 0 && isWorkflow != (request.Workflow is not null))
            {
                return Task.FromResult<CronRecoveryResult?>(null);
            }

            CronJobOccurrenceEntity? coalescedRun = null;
            var preservedOccurrenceId = Guid.Empty;

            foreach (var step in plan.RunSteps)
            {
                if (step.Kind is CronRecoveryRunStepKind.Create)
                {
                    var created = new CronJobOccurrenceEntity
                    {
                        Id = step.OccurrenceId,
                        CronJobId = request.CronJobId,
                        Status = JobStatus.Idle,
                        ScheduledAt = step.ScheduledAt,
                        RecoveredFrom = step.ScheduledAt,
                        OnNodeDeath = request.OnNodeDeath,
                        CreatedAt = request.AuditAt,
                        UpdatedAt = request.AuditAt,
                        ChangedAt = _NextChangeMarker(),
                        // Execution reads Function off this navigation; the relational provider gets it from an
                        // Include on the claim read, so attach it here to keep the two providers interchangeable.
                        CronJob = current,
                    };

                    created.SnapshotContract(current);

                    // Readers take no lock, so a workflow's run is published only once it is a finished receipt or a
                    // skip: an idle row would be claimable and would run the root step alone.
                    if (!isWorkflow)
                    {
                        _SetCronOccurrence(created.Id, created);
                    }

                    coalescedRun = _CloneCronOccurrence(created);
                    preservedOccurrenceId = created.Id;
                    break;
                }

                // Revoking the lease is the whole mechanism — the claim path's in-progress transition requires the
                // claimed generation to be current, so the prior owner fails that fence and drops the row. Unlike the relational
                // provider no re-check CAS is needed, so no repurpose step is ever lost here: the per-definition lock
                // already serializes this against every status transition.
                preservedOccurrenceId = step.OccurrenceId;
                var repurposed = _CloneCronOccurrence(_cronOccurrences[step.OccurrenceId]);
                repurposed.Status = JobStatus.Idle;
                repurposed.Lease = _Revoked(repurposed.Lease);
                repurposed.RecoveredFrom = step.ScheduledAt;
                repurposed.UpdatedAt = request.AuditAt;
                repurposed.ChangedAt = _NextChangeMarker();
                repurposed.CronJob ??= current;

                if (!isWorkflow)
                {
                    _SetCronOccurrence(repurposed.Id, repurposed);
                }

                coalescedRun = _CloneCronOccurrence(repurposed);
                break;
            }

            var skippedCount = 0;

            // Which rows this pass may retire — the full recovery span, or only a saturated page's examined prefix —
            // is the planner's call, not this provider's.
            var resolution = coalescedRun is null ? plan.WhenNoRunEstablished : plan.WhenRunEstablished;
            var toResolve = _cronOccurrences
                .Values.Where(x =>
                    x.CronJobId == request.CronJobId
                    && x.ScheduledAt > resolution.RetireFromExclusive
                    && x.ScheduledAt <= resolution.RetireThroughInclusive
                )
                .ToArray();

            foreach (var occurrence in toResolve)
            {
                if (
                    occurrence.Id == preservedOccurrenceId
                    || occurrence.Status is not (JobStatus.Idle or JobStatus.Queued)
                )
                {
                    continue;
                }

                var skipped = _CloneCronOccurrence(occurrence);
                skipped.Status = JobStatus.Skipped;
                skipped.Lease = _Revoked(skipped.Lease);
                skipped.ExecutedAt = request.AuditAt;
                skipped.UpdatedAt = request.AuditAt;
                skipped.ChangedAt = _NextChangeMarker();
                skipped.SkippedReason = "Cron occurrence missed and resolved by recovery";
                // Recovery resolves the backlog: the single coalesced run (or, under Skip, deliberate nothing)
                // stands in for these instants, so they are accounted for.
                skipped.Disposition = CronOccurrenceDisposition.Accounted;
                _SetCronOccurrence(skipped.Id, skipped);
                skippedCount++;
            }

            CronJobOccurrenceEntity? overlapSkippedRun = null;

            // Judged after the backlog is resolved, as in the relational provider: rows just retired no longer count,
            // and whatever is still unfinished was started before this recovery and would overlap the coalesced run.
            if (
                coalescedRun is not null
                && CronOverlapRule.ForbidsOverlap(current.OnOverlap)
                && (
                    _cronOccurrences.Values.Any(x =>
                        x.CronJobId == request.CronJobId
                        && x.Id != coalescedRun.Id
                        && CronOverlapRule.IsUnfinished(x.Status)
                    ) || (isWorkflow && _HasUnfinishedRecurringWorkflow(request.CronJobId))
                )
            )
            {
                var skippedRun = _CloneCronOccurrence(coalescedRun);
                skippedRun.Status = JobStatus.Skipped;
                skippedRun.ExecutedAt = request.AuditAt;
                skippedRun.UpdatedAt = request.AuditAt;
                skippedRun.ChangedAt = _NextChangeMarker();
                skippedRun.SkippedReason = CronOverlapRule.SkippedReason;
                skippedRun.Disposition = CronOccurrenceDisposition.Accounted;
                skippedRun.IsWorkflowOccurrence = isWorkflow;
                _SetCronOccurrence(skippedRun.Id, skippedRun);
                overlapSkippedRun = _CloneCronOccurrence(skippedRun);
                coalescedRun = null;
            }

            // Started last: a workflow cannot be taken back, so the backlog and the overlap rule are settled first.
            if (coalescedRun is not null && request.Workflow is { } workflow)
            {
                var receipt = _CloneCronOccurrence(coalescedRun);
                _StartRecurringWorkflow(receipt, workflow, _timeProvider.GetUtcNow());
                receipt.Lease = _Revoked(receipt.Lease);
                receipt.ChangedAt = _NextChangeMarker();
                _SetCronOccurrence(receipt.Id, receipt);
                coalescedRun = _CloneCronOccurrence(receipt);
            }

            var updated = _CloneCronJob(current);
            updated.ReconciledThrough = resolution.ReconciledThrough;
            updated.NextDueAt = resolution.NextDueAt;
            _ApplyEvaluationFingerprint(updated, request.EvaluationFingerprint);
            _SetCronJob(updated);

            return Task.FromResult<CronRecoveryResult?>(
                new CronRecoveryResult
                {
                    CoalescedRun = coalescedRun,
                    SkippedOccurrenceCount = skippedCount,
                    OverlapSkippedRun = overlapSkippedRun,
                    ReconciledThrough = updated.ReconciledThrough,
                    NextDueAt = updated.NextDueAt,
                }
            );
        }
    }

    public Task<CronDispatchCandidates?> GetEarliestCronDispatchCandidatesAsync(
        int limit,
        CronDispatchCandidateCursor? after = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        CronDispatchCandidate[] candidates;
        lock (_cronJobDueIndexLock)
        {
            // Every definition write updates this ordered projection while holding the same lock. Revalidate each
            // entry against the live row anyway so selection remains correct if future maintenance ever leaves a
            // stale entry behind; the scheduler only walks enough ordered entries to fill its bounded page.
            IEnumerable<(DateTimeOffset NextDueAt, Guid CronJobId)> selectable = _cronJobsByNextDue;
            if (after is { } cursor)
            {
                var cursorEntry = (cursor.NextDueAt, cursor.CronJobId);
                if (
                    _cronJobsByNextDue.Count == 0
                    || _cronJobsByNextDue.Comparer.Compare(cursorEntry, _cronJobsByNextDue.Max) > 0
                )
                {
                    selectable = [];
                }
                else
                {
                    var remaining = _cronJobsByNextDue.GetViewBetween(cursorEntry, _cronJobsByNextDue.Max);
                    selectable = _cronJobsByNextDue.Contains(cursorEntry) ? remaining.Skip(1) : remaining;
                }
            }

            candidates =
            [
                .. selectable
                    .Select(x =>
                        _cronJobs.TryGetValue(x.CronJobId, out var definition)
                        && _IsCronDispatchSelectable(definition)
                        && _runFilter.Allows(definition.Function)
                        && definition.NextDueAt == x.NextDueAt
                            ? definition
                            : null
                    )
                    .Where(static x => x is not null)
                    .Take(limit)
                    .Select(x => new CronDispatchCandidate
                    {
                        CronJobId = x!.Id,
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
                        IsWorkflow = x.WorkflowTemplate is not null,
                        SchedulePolicyName = x.SchedulePolicyName,
                        SchedulePolicyVersion = x.SchedulePolicyVersion,
                    }),
            ];
        }

        if (candidates.Length == 0)
        {
            return Task.FromResult<CronDispatchCandidates?>(null);
        }

        return Task.FromResult<CronDispatchCandidates?>(
            new CronDispatchCandidates { Candidates = candidates, StoreNow = _timeProvider.GetUtcNow() }
        );
    }

    public Task<CronScheduleAdvanceResult?> AdvanceCronScheduleAsync(
        CronScheduleAdvance advance,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The per-definition lock is this provider's equivalent of the relational value CAS: it makes the fence check
        // and the position write one indivisible step, so concurrent advances from the same observed watermark produce
        // exactly one winner here too. The lock is per definition, so advancing one never blocks or mutates a sibling.
        lock (_GetCronDefinitionLock(advance.CronJobId))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (
                !_cronJobs.TryGetValue(advance.CronJobId, out var current)
                || current.IsPaused
                || current.ScheduleRevision != advance.ExpectedScheduleRevision
                || current.ReconciledThrough != advance.ObservedReconciledThrough
                || current.NextDueAt != advance.ObservedNextDueAt
            )
            {
                return Task.FromResult<CronScheduleAdvanceResult?>(null);
            }

            // TimeProvider is the coherent single-process authority for this provider — there is no separate
            // store whose clock could disagree — and it is the deterministic seam FakeTimeProvider drives in tests.
            var storeNow = _timeProvider.GetUtcNow();

            if (advance.RequireProjectionDue && current.NextDueAt > storeNow)
            {
                return Task.FromResult<CronScheduleAdvanceResult?>(null);
            }

            // Copy-on-write, matching every other definition transition in this provider: a reader holding the prior
            // instance keeps a coherent snapshot instead of observing a half-updated position.
            var updated = _CloneCronJob(current);
            updated.ReconciledThrough = advance.ReconciledThrough;
            updated.NextDueAt = advance.NextDueAt;
            updated.SchedulePolicyVersion = advance.SchedulePolicyVersion ?? updated.SchedulePolicyVersion;
            _ApplyEvaluationFingerprint(updated, advance.EvaluationFingerprint);

            _SetCronJob(updated);

            // Read back off the stored instance rather than echoing the request, so this provider's result is
            // indistinguishable in shape and origin from the relational read-back.
            return Task.FromResult<CronScheduleAdvanceResult?>(
                new CronScheduleAdvanceResult
                {
                    ReconciledThrough = updated.ReconciledThrough,
                    NextDueAt = updated.NextDueAt,
                    StoreNow = storeNow,
                }
            );
        }
    }

    public Task<CronScheduleMaterializationResult> MaterializeCronScheduleOccurrenceAsync(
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

        lock (_GetCronDefinitionLock(advance.CronJobId))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (
                !_cronJobs.TryGetValue(advance.CronJobId, out var current)
                || current.IsPaused
                || current.ScheduleRevision != advance.ExpectedScheduleRevision
                || current.ReconciledThrough != advance.ObservedReconciledThrough
                || current.NextDueAt != advance.ObservedNextDueAt
                || (current.WorkflowTemplate is not null) != (materialization.Workflow is not null)
            )
            {
                return Task.FromResult(
                    new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.LostFence }
                );
            }

            var storeNow = _timeProvider.GetUtcNow();
            if (current.NextDueAt > storeNow)
            {
                return Task.FromResult(
                    new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.NotDue }
                );
            }

            // KTD1c: every row at the instant, through the SHARED accounting projection the relational providers and
            // ApplyCronRecoveryAsync also use, so no two paths can reach opposite verdicts about one row. All rows
            // rather than the first, because accounting is an aggregate: several rows may share an instant and any
            // single accounting row takes it.
            var rowsAtInstant = _cronOccurrences
                .Values.Where(x => x.CronJobId == advance.CronJobId && x.ScheduledAt == materialization.ScheduledAt)
                .Select(CronOccurrenceAccounting.InstantViewProjector())
                .ToArray();

            // R3a: live-first, THEN CreatedAt/Id, so an older terminal row cannot mask a live one at the instant.
            var existing = rowsAtInstant
                .OrderBy(CronOccurrenceAccounting.LiveFirstRank)
                .ThenBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .FirstOrDefault();

            Guid occurrenceId;
            DateTimeOffset occurrenceCreatedAt;
            CronScheduleMaterializationOutcome outcome;
            Guid? workflowInstanceId = null;

            if (!CronOccurrenceAccounting.IsInstantAccountedFor(rowsAtInstant))
            {
                // Nothing here accounts for the instant — either no row at all, or only rows a seeding migration
                // retired without a replacement. Both owe the fire, so both materialize.
                // The per-definition lock held here is the materialization mutex the overlap rule relies on.
                var skipForOverlap =
                    CronOverlapRule.ForbidsOverlap(current.OnOverlap)
                    && (
                        _cronOccurrences.Values.Any(x =>
                            x.CronJobId == current.Id && CronOverlapRule.IsUnfinished(x.Status)
                        ) || (materialization.Workflow is not null && _HasUnfinishedRecurringWorkflow(current.Id))
                    );
                CronJobOccurrenceEntity created;

                do
                {
                    created = new CronJobOccurrenceEntity
                    {
                        Id = _guidGenerator.Create(),
                        CronJobId = current.Id,
                        CronJob = current,
                        ScheduledAt = materialization.ScheduledAt,
                        Status = skipForOverlap ? JobStatus.Skipped : JobStatus.Idle,
                        OnNodeDeath = current.OnNodeDeath,
                        CreatedAt = storeNow,
                        UpdatedAt = storeNow,
                        ChangedAt = _NextChangeMarker(),
                    };

                    if (skipForOverlap)
                    {
                        created.ExecutedAt = storeNow;
                        created.SkippedReason = CronOverlapRule.SkippedReason;
                        created.Disposition = CronOccurrenceDisposition.Accounted;
                    }

                    created.SnapshotContract(current);
                    created.IsWorkflowOccurrence = materialization.Workflow is not null;
                } while (_cronOccurrences.ContainsKey(created.Id));

                // Started before the row is published, so no reader or claim ever sees it idle.
                if (!skipForOverlap && materialization.Workflow is { } workflow)
                {
                    _StartRecurringWorkflow(created, workflow, storeNow);
                    created.ChangedAt = _NextChangeMarker();
                    workflowInstanceId = created.WorkflowInstanceId;
                }

                if (!_TryAddCronOccurrence(created.Id, created))
                {
                    throw new InvalidOperationException($"Cron occurrence '{created.Id}' already exists.");
                }

                occurrenceId = created.Id;
                occurrenceCreatedAt = created.CreatedAt;
                outcome = skipForOverlap
                    ? CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap
                    : CronScheduleMaterializationOutcome.OccurrenceCreated;
            }
            else
            {
                occurrenceId = existing!.Id;
                occurrenceCreatedAt = existing.CreatedAt;
                outcome = existing.IsLive
                    ? CronScheduleMaterializationOutcome.OccurrenceExists
                    : CronScheduleMaterializationOutcome.OccurrenceAlreadyTerminal;

                // A live row created ahead of its instant is judged for overlap now, when due; only a still-idle row
                // is retired, as in the relational provider.
                var existingId = existing.Id;
                if (
                    existing.IsLive
                    && CronOverlapRule.ForbidsOverlap(current.OnOverlap)
                    && _cronOccurrences.TryGetValue(existingId, out var existingRow)
                    && existingRow.Status == JobStatus.Idle
                    && _cronOccurrences.Values.Any(x =>
                        x.CronJobId == current.Id && x.Id != existingId && CronOverlapRule.IsUnfinished(x.Status)
                    )
                )
                {
                    var retired = _CloneCronOccurrence(existingRow);
                    retired.Status = JobStatus.Skipped;
                    retired.Lease = _Revoked(retired.Lease);
                    retired.ExecutedAt = storeNow;
                    retired.UpdatedAt = storeNow;
                    retired.ChangedAt = _NextChangeMarker();
                    retired.SkippedReason = CronOverlapRule.SkippedReason;
                    retired.Disposition = CronOccurrenceDisposition.Accounted;
                    _SetCronOccurrence(existingId, retired);
                    outcome = CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap;
                }
            }

            // No cancellation or fallible work is allowed between publishing the durable outcome and advancing the
            // position. The per-definition lock is this provider's single-process transaction boundary.
            var updated = _CloneCronJob(current);
            updated.ReconciledThrough = advance.ReconciledThrough;
            updated.NextDueAt = advance.NextDueAt;
            updated.SchedulePolicyVersion = advance.SchedulePolicyVersion ?? updated.SchedulePolicyVersion;
            _ApplyEvaluationFingerprint(updated, advance.EvaluationFingerprint);
            _SetCronJob(updated);

            return Task.FromResult(
                new CronScheduleMaterializationResult
                {
                    Outcome = outcome,
                    SchedulePosition = new CronScheduleAdvanceResult
                    {
                        ReconciledThrough = updated.ReconciledThrough,
                        NextDueAt = updated.NextDueAt,
                        StoreNow = storeNow,
                    },
                    OccurrenceId = occurrenceId,
                    OccurrenceCreatedAt = occurrenceCreatedAt,
                    OnNodeDeath = current.OnNodeDeath,
                    WorkflowInstanceId = workflowInstanceId,
                }
            );
        }
    }

    public Task<CronJobEntity?> PauseCronJobAsync(
        Guid cronJobId,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_GetCronDefinitionLock(cronJobId))
        {
            if (!_cronJobs.TryGetValue(cronJobId, out var current) || current.IsPaused)
            {
                return Task.FromResult<CronJobEntity?>(null);
            }

            var updated = _CloneCronJob(current);
            updated.IsPaused = true;
            updated.ScheduleRevision++;
            updated.UpdatedAt = auditAt;
            updated.ChangedAt = _NextChangeMarker();

            foreach (var pair in _cronOccurrences.Where(x => x.Value.CronJobId == cronJobId).ToArray())
            {
                if (pair.Value.Status is not (JobStatus.Idle or JobStatus.Queued))
                {
                    continue;
                }

                var skipped = _CloneCronOccurrence(pair.Value);
                skipped.Status = JobStatus.Skipped;
                skipped.ExecutedAt = auditAt;
                skipped.UpdatedAt = auditAt;
                skipped.ChangedAt = _NextChangeMarker();
                skipped.SkippedReason = "Cron definition paused";
                // A paused definition must not fire; resume creates its own occurrence. Nothing is owed at this
                // instant, so the retired row accounts for it.
                skipped.Disposition = CronOccurrenceDisposition.Accounted;
                skipped.Lease = _Revoked(skipped.Lease);
                _SetCronOccurrence(pair.Key, skipped);
            }

            _SetCronJob(updated);
            return Task.FromResult<CronJobEntity?>(_CloneCronJob(updated));
        }
    }

    public Task<CronJobEntity?> ResumeCronJobAsync(
        Guid cronJobId,
        long expectedScheduleRevision,
        Func<DateTimeOffset, CronJobOccurrenceEntity?> nextOccurrenceFactory,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_GetCronDefinitionLock(cronJobId))
        {
            if (
                !_cronJobs.TryGetValue(cronJobId, out var current)
                || !current.IsPaused
                || current.ScheduleRevision != expectedScheduleRevision
            )
            {
                return Task.FromResult<CronJobEntity?>(null);
            }

            var scheduleAnchor = _timeProvider.GetUtcNow();
            var nextOccurrence = nextOccurrenceFactory(scheduleAnchor);
            if (
                nextOccurrence is null
                || nextOccurrence.CronJobId != cronJobId
                || _cronOccurrences.ContainsKey(nextOccurrence.Id)
            )
            {
                return Task.FromResult<CronJobEntity?>(null);
            }

            var updated = _CloneCronJob(current);
            updated.IsPaused = false;
            updated.ScheduleRevision++;
            updated.UpdatedAt = auditAt;
            updated.ChangedAt = _NextChangeMarker();
            // The position moves with the pause state and revision, so a resumed definition never carries a
            // pre-pause watermark that would read as a backlog spanning the whole pause.
            updated.ReconciledThrough = scheduleAnchor;
            updated.NextDueAt = nextOccurrence.ScheduledAt;
            updated.EvaluationFingerprint = nextOccurrence.CronJob?.EvaluationFingerprint;
            updated.SchedulePolicyVersion = nextOccurrence.CronJob?.SchedulePolicyVersion ?? 0;
            updated.FingerprintFailureCount = 0;
            updated.FingerprintRetryAfter = null;

            // A workflow definition owes no row in advance: an ordinary one would run the root step alone.
            if (updated.WorkflowTemplate is null && !_DefersReplacementToMaterialization(cronJobId, updated.OnOverlap))
            {
                var replacement = _CloneCronOccurrence(nextOccurrence);
                replacement.CronJob = updated;
                replacement.SnapshotContract(updated);
                replacement.ChangedAt = _NextChangeMarker();
                _SetCronOccurrence(nextOccurrence.Id, replacement);
            }

            _SetCronJob(updated);

            return Task.FromResult<CronJobEntity?>(_CloneCronJob(updated));
        }
    }

    public Task<CronJobEntity[]?> UpdateCronJobsAtomicallyAsync(
        CronJobAtomicUpdate[] updates,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (updates.Select(x => x.Definition.Id).ToHashSet().Count != updates.Length)
        {
            return Task.FromResult<CronJobEntity[]?>(null);
        }

        var lockIndexes = updates
            .Select(x => _GetCronDefinitionLockIndex(x.Definition.Id))
            .Distinct()
            .Order()
            .ToArray();
        var locks = lockIndexes.Select(index => _cronDefinitionLocks[index]).ToArray();
        var acquiredLockCount = 0;

        try
        {
            foreach (var definitionLock in locks)
            {
                Monitor.Enter(definitionLock);
                acquiredLockCount++;
            }

            var prepared = new List<(CronJobEntity Definition, CronJobOccurrenceEntity? Replacement, bool Changed)>();

            foreach (var update in updates)
            {
                if (
                    !_cronJobs.TryGetValue(update.Definition.Id, out var current)
                    || current.ScheduleRevision != update.ExpectedScheduleRevision
                )
                {
                    return Task.FromResult<CronJobEntity[]?>(null);
                }

                var changed =
                    !string.Equals(current.Expression, update.Definition.Expression, StringComparison.Ordinal)
                    || !string.Equals(current.TimeZoneId, update.Definition.TimeZoneId, StringComparison.Ordinal)
                    || !string.Equals(
                        current.SchedulePolicyName,
                        update.Definition.SchedulePolicyName,
                        StringComparison.Ordinal
                    );
                var recoveryChanged =
                    current.OnMissedRun != update.Definition.OnMissedRun
                    || current.MissedRunGraceSeconds != update.Definition.MissedRunGraceSeconds;
                var revisionChanged = changed || recoveryChanged;

                if (changed && !current.IsPaused && update.NextOccurrenceFactory is null)
                {
                    return Task.FromResult<CronJobEntity[]?>(null);
                }

                var definition = _CloneCronJob(update.Definition);
                JobContract.ValidateName(definition.Function);
                JobContract.ValidateVersion(definition.ContractVersion);
                definition.CorrelationId = current.CorrelationId;
                definition.CausationId = current.CausationId;
                // The seed marker belongs to the seed: a runtime edit built from an entity that lacks it must not
                // strip the row's seed ownership.
                definition.InitIdentifier = current.InitIdentifier;
                // So does the workflow: an edit built from an entity that lacks it would turn the definition ordinary.
                definition.WorkflowTemplate = current.WorkflowTemplate?.ToArray();
                definition.WorkflowTemplateHash = current.WorkflowTemplateHash;
                definition.IsPaused = current.IsPaused;
                definition.ScheduleRevision = revisionChanged ? current.ScheduleRevision + 1 : current.ScheduleRevision;
                definition.CreatedAt = current.CreatedAt;
                definition.UpdatedAt = auditAt;
                definition.ChangedAt = _NextChangeMarker();

                // Rebase the position on a schedule-changing edit so the old expression's projection cannot
                // survive it; a metadata-only edit leaves the position exactly where it was. The provider supplies
                // its clock to the factory while every definition lock is held, so the pair is one atomic transition.
                CronJobOccurrenceEntity? replacement = null;
                if (changed && !current.IsPaused)
                {
                    var scheduleAnchor = _timeProvider.GetUtcNow();
                    replacement = update.NextOccurrenceFactory!(scheduleAnchor);
                    if (replacement is null)
                    {
                        return Task.FromResult<CronJobEntity[]?>(null);
                    }

                    definition.ReconciledThrough = scheduleAnchor;
                    definition.NextDueAt = replacement.ScheduledAt;
                }
                else
                {
                    definition.ReconciledThrough = current.ReconciledThrough;
                    definition.NextDueAt = current.NextDueAt;
                }

                if (revisionChanged)
                {
                    definition.EvaluationFingerprint ??= current.EvaluationFingerprint;
                    definition.FingerprintFailureCount = 0;
                    definition.FingerprintRetryAfter = null;
                }
                else
                {
                    definition.EvaluationFingerprint = current.EvaluationFingerprint;
                    definition.FingerprintFailureCount = current.FingerprintFailureCount;
                    definition.FingerprintRetryAfter = current.FingerprintRetryAfter;
                }

                if (changed && !current.IsPaused)
                {
                    replacement = _CloneCronOccurrence(replacement!);
                    replacement.CronJobId = definition.Id;
                    replacement.CronJob = definition;
                    replacement.SnapshotContract(definition);

                    if (_cronOccurrences.ContainsKey(replacement.Id))
                    {
                        return Task.FromResult<CronJobEntity[]?>(null);
                    }
                }

                prepared.Add((definition, replacement, changed));
            }

            foreach (var (definition, replacement, changed) in prepared)
            {
                if (changed)
                {
                    foreach (var pair in _cronOccurrences.Where(x => x.Value.CronJobId == definition.Id).ToArray())
                    {
                        if (pair.Value.Status is not (JobStatus.Idle or JobStatus.Queued))
                        {
                            continue;
                        }

                        var skipped = _CloneCronOccurrence(pair.Value);
                        skipped.Status = JobStatus.Skipped;
                        skipped.ExecutedAt = auditAt;
                        skipped.UpdatedAt = auditAt;
                        skipped.ChangedAt = _NextChangeMarker();
                        skipped.SkippedReason = "Cron definition updated";
                        // KTD1a: the SAME SkippedReason the seeding migration writes, and the opposite accounting
                        // answer. This path rebases the projection and installs the replacement occurrence itself
                        // just below (or leaves a paused definition idle until resume), so stamping ReplacementOwed
                        // would double-run every expression edit.
                        skipped.Disposition = CronOccurrenceDisposition.Superseded;
                        skipped.Lease = _Revoked(skipped.Lease);
                        _SetCronOccurrence(pair.Key, skipped);
                    }

                    // Judged after the idle and queued rows above are retired, as in the relational provider.
                    if (
                        replacement is not null
                        && definition.WorkflowTemplate is null
                        && !_DefersReplacementToMaterialization(definition.Id, definition.OnOverlap)
                    )
                    {
                        replacement.ChangedAt = _NextChangeMarker();
                        _SetCronOccurrence(replacement.Id, replacement);
                    }
                }

                _SetCronJob(definition);
            }

            return Task.FromResult<CronJobEntity[]?>([.. prepared.Select(x => _CloneCronJob(x.Definition))]);
        }
        finally
        {
            for (var index = acquiredLockCount - 1; index >= 0; index--)
            {
                Monitor.Exit(locks[index]);
            }
        }
    }

    public Task<CronJobEntity[]> GetCronJobsAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var compiledPredicate = predicate?.Compile();
        var query = _cronJobs.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        var results = query.OrderByDescending(x => x.CreatedAt).Select(_CloneCronJob).ToArray();

        return Task.FromResult(results);
    }

    public Task<PaginationResult<CronJobEntity>> GetCronJobsPaginatedAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000);

        var compiledPredicate = predicate?.Compile();
        var query = _cronJobs.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        // Materialize once so totalCount and the page share one snapshot and the predicate runs only once.
        var materialized = query.ToArray();
        var totalCount = materialized.Length;

        var offset = (long)(pageNumber - 1) * pageSize;
        var items =
            offset >= totalCount
                ? []
                : materialized
                    .OrderByDescending(x => x.CreatedAt)
                    .ThenByDescending(x => x.Id)
                    .Skip((int)offset)
                    .Take(pageSize)
                    .Select(_CloneCronJob)
                    .ToArray();

        return Task.FromResult(
            new PaginationResult<CronJobEntity>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pageNumber,
                PageSize = pageSize,
            }
        );
    }

    public Task<int> InsertCronJobsAsync(CronJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var job in jobs)
        {
            lock (_cronJobIdIndexLock)
            {
                if (_TryAddCronJob(job))
                {
                    _cronJobIds.Add(job.Id);
                    count++;
                }
            }
        }

        return Task.FromResult(count);
    }

    public Task<CronSchedulePositionSeedResult> InsertCronJobsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobs);
        Argument.IsNotNull(seeder);

        if (jobs.Length == 0)
        {
            return Task.FromResult(CronSchedulePositionSeedResult.Empty);
        }

        // This provider IS the store, so its TimeProvider is the store's statement clock by construction — there is no
        // transaction to be frozen at the start of, and no node/store divergence to escape.
        var storeNow = _timeProvider.GetUtcNow();
        var count = 0;
        DateTimeOffset? earliestNextDueAt = null;

        foreach (var job in jobs)
        {
            var seed = seeder(job, storeNow);
            job.ReconciledThrough = seed.ReconciledThrough;
            job.NextDueAt = seed.NextDueAt;
            job.EvaluationFingerprint = seed.EvaluationFingerprint;

            lock (_cronJobIdIndexLock)
            {
                if (!_TryAddCronJob(job))
                {
                    continue;
                }

                _cronJobIds.Add(job.Id);
            }

            count++;

            if (earliestNextDueAt is null || seed.NextDueAt < earliestNextDueAt.Value)
            {
                earliestNextDueAt = seed.NextDueAt;
            }
        }

        return Task.FromResult(
            new CronSchedulePositionSeedResult
            {
                StoreNow = storeNow,
                AffectedRows = count,
                EarliestNextDueAt = earliestNextDueAt,
            }
        );
    }

    public Task<int> UpdateCronJobsAsync(CronJobEntity[] cronJob, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(cronJob);

        if (cronJob.Length == 0)
        {
            return Task.FromResult(0);
        }

        var distinctJobs = _DistinctLastById(cronJob, static x => x.Id);
        var count = 0;
        foreach (var job in distinctJobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_GetCronDefinitionLock(job.Id))
            {
                if (_cronJobs.TryGetValue(job.Id, out var existing))
                {
                    var updated = _CloneCronJob(job);
                    updated.CorrelationId = existing.CorrelationId;
                    updated.CausationId = existing.CausationId;
                    // The seed marker belongs to the seed: a runtime edit built from an entity that lacks it must not
                    // strip the row's seed ownership.
                    updated.InitIdentifier = existing.InitIdentifier;
                    updated.WorkflowTemplate = existing.WorkflowTemplate?.ToArray();
                    updated.WorkflowTemplateHash = existing.WorkflowTemplateHash;
                    updated.ChangedAt = _NextChangeMarker();
                    if (_TryUpdateCronJob(updated, existing))
                    {
                        count++;
                    }
                }
            }
        }

        return Task.FromResult(count);
    }

    private static T[] _DistinctLastById<T>(T[] items, Func<T, Guid> getId)
    {
        var lastIndexById = new Dictionary<Guid, int>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            lastIndexById[getId(items[i])] = i;
        }

        var distinct = new List<T>(lastIndexById.Count);
        for (var i = 0; i < items.Length; i++)
        {
            if (lastIndexById[getId(items[i])] == i)
            {
                distinct.Add(items[i]);
            }
        }

        return [.. distinct];
    }

    public Task<int> RemoveCronJobsAsync(Guid[] cronJobIds, CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var id in cronJobIds)
        {
            lock (_GetCronDefinitionLock(id))
            {
                if (_TryRemoveCronJobLocked(id, out _))
                {
                    count++;
                }
            }
        }

        return Task.FromResult(count);
    }

    #endregion

    #region Cron Occurrence Methods

    public Task<CronJobOccurrenceEntity> GetEarliestAvailableCronOccurrenceAsync(
        Guid[] ids,
        CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        var mainSchedulerThreshold = now.AddSeconds(-1); // Main scheduler handles items within the 1-second window
        var saturated = _SaturatedClusterFunctions(now);

        var query = _cronOccurrences.Values.AsEnumerable();

        if (ids is { Length: > 0 })
        {
            query = query.Where(x => ids.Contains(x.CronJobId));
        }

        var occurrence = query
            // Only recent/upcoming tasks (not heavily overdue) whose function has cluster capacity.
            .Where(x =>
                _CanPeekCronOccurrence(x, now)
                && !saturated.Contains(x.Function)
                && x.ScheduledAt >= mainSchedulerThreshold
            )
            // MinBy keeps the first of equal instants, as the stable sort it replaces did, without sorting every row.
            .MinBy(x => x.ScheduledAt);

        return Task.FromResult(occurrence is null ? null! : _CloneCronOccurrence(occurrence));
    }

    // Cron-occurrence creation is intentionally NOT guarded by a coarse 'jobs.cron-occurrence-creation'
    // distributed lock. The durable provider deduplicates first creation by (ScheduledAt, CronJobId) and requeues
    // existing occurrences by id; storage-level dedup is the correctness boundary. A coarse lock would add no
    // correctness and only serialize independent occurrences. Revisit only if evidence shows storage dedup is
    // insufficient.
    public async IAsyncEnumerable<CronJobOccurrenceEntity> QueueCronJobOccurrencesAsync(
        (DateTimeOffset Key, JobManagerDispatchContext[] Items) cronJobOccurrences,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();

        foreach (var context in cronJobOccurrences.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_GetCronDefinitionLock(context.Id))
            {
                if (
                    !_cronJobs.TryGetValue(context.Id, out var currentDefinition)
                    || !_runFilter.Allows(currentDefinition.Function)
                    || currentDefinition.IsPaused
                    || context.IsPaused
                    || currentDefinition.ScheduleRevision != context.ScheduleRevision
                )
                {
                    continue;
                }

                var liveOccurrence = _cronOccurrences.Values.FirstOrDefault(x =>
                    x.CronJobId == context.Id
                    && x.ScheduledAt == cronJobOccurrences.Key
                    && x.Status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress
                );
                if (liveOccurrence is not null && liveOccurrence.Id != context.NextCronOccurrence?.Id)
                {
                    continue;
                }

                // With no reuse row carried, a row that ACCOUNTS for this instant — including a
                // terminal one the live filter above ignores — means the advance stands; materializing again would
                // run the tick twice. The one row that does NOT account is the seeding migration's ReplacementOwed
                // retirement, whose fire is still owed. Mirrors the relational claim path's occupied-instant guard.
                if (
                    context.NextCronOccurrence is null
                    && CronOccurrenceAccounting.IsInstantAccountedFor(
                        _cronOccurrences
                            .Values.Where(x => x.CronJobId == context.Id && x.ScheduledAt == cronJobOccurrences.Key)
                            .Select(CronOccurrenceAccounting.InstantViewProjector())
                    )
                )
                {
                    continue;
                }

                // Each cron occurrence should have a unique ID
                var occurrenceId = context.NextCronOccurrence?.Id ?? _guidGenerator.Create();

                // Check if this specific occurrence already exists
                if (_cronOccurrences.TryGetValue(occurrenceId, out var existingOccurrence))
                {
                    if (
                        existingOccurrence.CronJobId != context.Id
                        || existingOccurrence.ScheduledAt != cronJobOccurrences.Key
                        || !_CanAcquireCronOccurrence(existingOccurrence)
                        || !_TryGrant(existingOccurrence.Lease, now, out var granted)
                    )
                    {
                        continue;
                    }

                    // Update existing occurrence (should be rare - only if re-queuing). A re-claim of this node's own
                    // live lease keeps its generation; anything else gets the next one.
                    var updatedOccurrence = _CloneCronOccurrence(existingOccurrence);
                    updatedOccurrence.Lease = granted;
                    updatedOccurrence.UpdatedAt = now;
                    updatedOccurrence.ChangedAt = _NextChangeMarker();
                    updatedOccurrence.Status = JobStatus.Queued;
                    // #464: re-stamp the policy from the cron def (context) so EF and in-memory agree on re-queue.
                    updatedOccurrence.OnNodeDeath = context.OnNodeDeath;
                    // Execution reads Function off this navigation. A row created by a path that did not attach it
                    // (recovery, or any future inserter) would otherwise null-ref at dispatch rather than here, so
                    // re-attach on the way out instead of trusting every producer to have done it.
                    updatedOccurrence.CronJob ??= currentDefinition;

                    // With no free slot the occurrence is left for the fallback sweep, which claims it once one frees.
                    if (
                        _TryClaimWithinClusterLimit(currentDefinition.Function, now, () =>
                            _TryUpdateCronOccurrence(occurrenceId, updatedOccurrence, existingOccurrence)
                        )
                    )
                    {
                        yield return _CloneCronOccurrence(updatedOccurrence);
                    }
                }
                else
                {
                    // Create new occurrence (normal case - each scheduled time gets its own occurrence)
                    var newOccurrence = new CronJobOccurrenceEntity
                    {
                        Id = occurrenceId,
                        CronJobId = context.Id,
                        ScheduledAt = cronJobOccurrences.Key,
                        Status = JobStatus.Queued,
                        // A new row's first lease: generation 1 under this node.
                        Lease = RowLeaseRules
                            .Grant(default, now, _leaseDuration, new LeaseGrantOptions { Holder = _ownerId })
                            .Next,
                        // Death policy comes from the JobManagerDispatchContext (canonical, sourced from the cron def via
                        // _EarliestCronJobGroup) — set unconditionally so a MarkFailed/Skip cron never degrades to the
                        // Retry enum default when the cron row is absent from _cronJobs. Mirrors the EF QueueCronJobOccurrencesAsync
                        // projection, which always stamps item.OnNodeDeath.
                        OnNodeDeath = context.OnNodeDeath,
                        CreatedAt = context.NextCronOccurrence?.CreatedAt ?? now,
                        UpdatedAt = now,
                        ChangedAt = _NextChangeMarker(),
                        RetryCount = 0,
                        CronJob = currentDefinition,
                    };

                    newOccurrence.SnapshotContract(currentDefinition);

                    // Attach the cron navigation when the definition is in the in-memory map (execution needs Function).
                    if (
                        _TryClaimWithinClusterLimit(newOccurrence.Function, now, () =>
                            _TryAddCronOccurrence(newOccurrence.Id, newOccurrence)
                        )
                    )
                    {
                        yield return _CloneCronOccurrence(newOccurrence);
                    }
                    else if (_clusterConcurrency.IsLimited(newOccurrence.Function))
                    {
                        // No free slot: materialize the occurrence Idle and unleased so the fallback sweep runs it
                        // once a slot frees, as the relational providers do.
                        newOccurrence.Status = JobStatus.Idle;
                        newOccurrence.Lease = default;
                        _TryAddCronOccurrence(newOccurrence.Id, newOccurrence);
                    }
                }
            }
        }
    }

    public async IAsyncEnumerable<CronJobOccurrenceEntity> QueueTimedOutCronJobOccurrencesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        var fallbackThreshold = now.AddSeconds(-1); // Fallback picks up tasks older than main 1-second window
        var saturated = _SaturatedClusterFunctions(now);

        var occurrencesToUpdate = _cronOccurrences
            .Values.Where(x =>
                _CanFallbackClaim(x.Status, x.Lease, now)
                && _runFilter.Allows(x.Function)
                && !saturated.Contains(x.Function)
                && x.ScheduledAt <= fallbackThreshold
                // A deleted or paused definition's occurrence must not be claimed, matching relational providers.
                && _cronJobs.TryGetValue(x.CronJobId, out var definition)
                && !definition.IsPaused
            ) // Only tasks older than 1 second
            .OrderBy(x => x.ScheduledAt)
            .ThenBy(x => x.Id)
            .Take(_MaxFallbackClaimBatchSize)
            .ToArray();

        foreach (var occurrence in occurrencesToUpdate)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CronJobOccurrenceEntity? claimed = null;
            lock (_GetCronDefinitionLock(occurrence.CronJobId))
            {
                if (
                    _cronJobs.TryGetValue(occurrence.CronJobId, out var currentDefinition)
                    && !currentDefinition.IsPaused
                    && _cronOccurrences.TryGetValue(occurrence.Id, out var existingOccurrence)
                    && existingOccurrence.UpdatedAt <= occurrence.UpdatedAt
                    && _CanFallbackClaim(existingOccurrence.Status, existingOccurrence.Lease, now)
                    && _runFilter.Allows(existingOccurrence.Function)
                    && _TryGrant(existingOccurrence.Lease, now, out var granted)
                )
                {
                    var updatedOccurrence = _CloneCronOccurrence(existingOccurrence);
                    updatedOccurrence.Lease = granted;
                    updatedOccurrence.UpdatedAt = now;
                    updatedOccurrence.ChangedAt = _NextChangeMarker();
                    updatedOccurrence.Status = JobStatus.Queued;

                    if (
                        _TryClaimWithinClusterLimit(existingOccurrence.Function, now, () =>
                            _TryUpdateCronOccurrence(occurrence.Id, updatedOccurrence, existingOccurrence)
                        )
                    )
                    {
                        claimed = _CloneCronOccurrence(updatedOccurrence);
                    }
                }
            }

            if (claimed is not null)
            {
                yield return claimed;
            }
        }
    }

    public Task<int> UpdateCronJobOccurrenceAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        // #5 completion fence: only the claimed generation may write, and only while it is current. A write without a
        // claimed row has no attempt to fence on.
        if (functionContext.ClaimedRow is not { } row)
        {
            return Task.FromResult(0);
        }

        // Retry a lost compare-and-swap: a concurrent write to the same running row (a renewal, a progress write, a
        // cancellation request) is not a lost lease, and only the lease fence below may answer 0.
        while (_cronOccurrences.TryGetValue(row.Key, out var occurrence))
        {
            if (_IsReplayedEnd(occurrence.Lease, row.Generation, functionContext, _timeProvider.GetUtcNow()))
            {
                return Task.FromResult(1);
            }

            if (!_IsNonTerminal(occurrence.Status))
            {
                return Task.FromResult(0);
            }

            var updatedOccurrence = _CloneCronOccurrence(occurrence);
            _ApplyFunctionContextToCronOccurrence(updatedOccurrence, functionContext);

            var now = _timeProvider.GetUtcNow();
            if (
                _ClaimedWriteLease(occurrence.Lease, row.Generation, updatedOccurrence.Status, functionContext, now)
                is not { } lease
            )
            {
                return Task.FromResult(0);
            }

            updatedOccurrence.Lease = lease;

            // Return 1 only when the completion was actually applied (mirror EF affected-row count).
            var isSuccessTransition = updatedOccurrence.Status is JobStatus.Succeeded or JobStatus.DueDone;
            bool swapped;
            if (isSuccessTransition)
            {
                lock (_keyedOperations)
                {
                    swapped = _TryUpdateCronOccurrence(row.Key, updatedOccurrence, occurrence);
                    if (swapped)
                    {
                        _ApplySuccessValuesLocked(
                            JobValueOwnerKind.CronJobOccurrence,
                            row.Key,
                            pendingResult: null,
                            now
                        );
                    }
                }
            }
            else
            {
                swapped = _TryUpdateCronOccurrence(row.Key, updatedOccurrence, occurrence);
            }

            if (swapped)
            {
                _CloseExecutorAttempt(_occurrenceAttempts, functionContext);
                return Task.FromResult(1);
            }
        }

        return Task.FromResult(0);
    }

    public Task<JobLeaseRenewalResult> RenewCronJobOccurrenceLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        // #316 sliding lease (mirror EF RenewCronJobOccurrenceLeaseAsync). Lost/reclaimed/revoked/terminalized -> Lost.
        Argument.IsNotNull(row);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        var now = _timeProvider.GetUtcNow();

        // Retry a lost compare-and-swap: a concurrent write to the same running row (a renewal, a progress write, a
        // cancellation request) is not a lost lease, and only the ownership fence below may answer Lost.
        while (_cronOccurrences.TryGetValue(row.Key, out var occurrence))
        {
            // Renewal slides a RUNNING lease only (see RenewTimeJobLeaseAsync InProgress fence).
            if (occurrence.Status != JobStatus.InProgress || !_IsHeldBy(occurrence.Lease, claimOwner))
            {
                return Task.FromResult(JobLeaseRenewalResult.Lost);
            }

            var renewed = RowLeaseRules.Renew(occurrence.Lease, row.Generation, now, _leaseDuration);

            if (renewed.Status != LeaseRenewalStatus.Renewed)
            {
                return Task.FromResult(JobLeaseRenewalResult.Lost);
            }

            var updatedOccurrence = _CloneCronOccurrence(occurrence);
            updatedOccurrence.Lease = renewed.Next;
            updatedOccurrence.UpdatedAt = now;

            if (_TryUpdateCronOccurrence(row.Key, updatedOccurrence, occurrence))
            {
                return Task.FromResult(JobLeaseRenewalResult.Active);
            }
        }

        return Task.FromResult(JobLeaseRenewalResult.Lost);
    }

    public Task<bool> UpdateTimeJobProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();

        // Same generation fence and compare-and-swap retry as RenewTimeJobLeaseAsync; the lease itself is unchanged.
        while (_timeJobs.TryGetValue(row.Key, out var job))
        {
            if (!_IsCurrentRun(job.Status, job.Lease, row.Generation, now))
            {
                return Task.FromResult(false);
            }

            var updated = _CloneTicker(job);
            updated.ProgressPercent = progress.Percent;
            updated.ProgressMessage = progress.Message;
            updated.ProgressUpdatedAt = now;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            if (_TryUpdateTimeJob(row.Key, updated, job))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<bool> UpdateCronJobOccurrenceProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();

        // Same generation fence and compare-and-swap retry as RenewCronJobOccurrenceLeaseAsync.
        while (_cronOccurrences.TryGetValue(row.Key, out var occurrence))
        {
            if (!_IsCurrentRun(occurrence.Status, occurrence.Lease, row.Generation, now))
            {
                return Task.FromResult(false);
            }

            var updated = _CloneCronOccurrence(occurrence);
            updated.ProgressPercent = progress.Percent;
            updated.ProgressMessage = progress.Message;
            updated.ProgressUpdatedAt = now;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            if (_TryUpdateCronOccurrence(row.Key, updated, occurrence))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<JobReclaimCounts> ReclaimStalledCronJobOccurrencesAsync(CancellationToken cancellationToken = default)
    {
        // #316 — cron mirror of ReclaimStalledTimeJobsAsync.
        var now = _timeProvider.GetUtcNow();
        var released = 0;
        var failed = 0;
        var skipped = 0;

        // Swap against the row the decision was made on, not a fresh read (see the time-job reclaim).
        bool tryApply(
            CronJobOccurrenceEntity decidedOn,
            JobAttemptEnd? attemptEnd,
            Action<CronJobOccurrenceEntity> mutate
        )
        {
            var updated = _CloneCronOccurrence(decidedOn);
            mutate(updated);
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();
            if (!_TryUpdateCronOccurrence(decidedOn.Id, updated, decidedOn))
            {
                return false;
            }

            // A run handed back between in-process retries has no attempt in flight, so none is closed or inserted.
            if (attemptEnd is not null)
            {
                _CloseAttempt(
                    _occurrenceAttempts,
                    decidedOn.Id,
                    decidedOn.Lease.Holder,
                    attemptEnd,
                    insertWhenMissing: true
                );
            }

            return true;
        }

        var stalled = _cronOccurrences
            .Values.Where(x => x.Status == JobStatus.InProgress && _IsLeaseLapsed(x.Lease, now))
            .ToArray();

        foreach (var occurrence in stalled)
        {
            var attemptInFlight = _HasAttemptInFlight(_occurrenceAttempts, occurrence.Id, occurrence.Lease.Holder);

            switch (occurrence.OnNodeDeath)
            {
                // Started attempt lost to a lapsed lease — consumes one retry-budget unit (mirrors EF); a run lapsed
                // between in-process retries was already charged by the retry write.
                case NodeDeathPolicy.Retry
                    when tryApply(
                        occurrence,
                        attemptInFlight ? _StoreAttemptEnd(JobAttemptOutcome.Lost, now, _LeaseLapsedReason) : null,
                        t =>
                        {
                            t.Lease = _Abandoned(t.Lease, now);
                            t.Status = JobStatus.Idle;
                            if (attemptInFlight)
                            {
                                t.RetryCount++;
                            }
                        }
                    ):
                    released++;
                    break;
                case NodeDeathPolicy.MarkFailed
                    when tryApply(
                        occurrence,
                        _StoreAttemptEnd(
                            JobAttemptOutcome.Failed,
                            now,
                            _LeaseLapsedReason,
                            JobFailureFingerprints.LeaseLapsed
                        ),
                        t =>
                        {
                            t.Status = JobStatus.Failed;
                            t.Lease = _Abandoned(t.Lease, now);
                            t.ExceptionMessage = _LeaseLapsedReason;
                            t.FailureFingerprint = JobFailureFingerprints.LeaseLapsed;
                            t.ExecutedAt = now;
                        }
                    ):
                    failed++;
                    break;
                case NodeDeathPolicy.Skip
                    when tryApply(occurrence, _StoreAttemptEnd(JobAttemptOutcome.Skipped, now, _LeaseLapsedReason), t =>
                    {
                        t.Status = JobStatus.Skipped;
                        t.Lease = _Abandoned(t.Lease, now);
                        t.SkippedReason = _LeaseLapsedReason;
                        // An ordinary retirement: the instant is spent and nothing owes it a replacement.
                        t.Disposition = CronOccurrenceDisposition.Accounted;
                        t.ExecutedAt = now;
                    }):
                    skipped++;
                    break;
            }
        }

        return Task.FromResult(
            new JobReclaimCounts
            {
                Released = released,
                MarkedFailed = failed,
                Skipped = skipped,
            }
        );
    }

    public Task ReleaseAcquiredCronJobOccurrencesAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return Task.CompletedTask;
        }

        var now = _timeProvider.GetUtcNow();

        foreach (var row in rows)
        {
            var id = row.Key;
            while (_cronOccurrences.TryGetValue(id, out var occurrence))
            {
                // Owner-scoped release, mirroring ReleaseAcquiredTimeJobsAsync (never the acquire predicate): release
                // only the listed row at its claimed generation.
                if (
                    !_IsReleasable(occurrence.Status, occurrence.Lease, claimOwner)
                    || RowLeaseRules.Release(occurrence.Lease, row.Generation, now) is not { Wrote: true } released
                )
                {
                    break;
                }

                var updatedOccurrence = _CloneCronOccurrence(occurrence);
                updatedOccurrence.Lease = released.Next;
                updatedOccurrence.Status = JobStatus.Idle;
                updatedOccurrence.UpdatedAt = now;
                updatedOccurrence.ChangedAt = _NextChangeMarker();

                if (_TryUpdateCronOccurrence(id, updatedOccurrence, occurrence))
                {
                    break;
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> ReleaseInProgressCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_SettleInterruptedOccurrence(row, reason: null, NodeDeathPolicy.Retry));
    }

    public Task<int> SettleInterruptedCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNullOrEmpty(reason);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_SettleInterruptedOccurrence(row, reason, policyOverride: null));
    }

    // The cron mirror of _SettleInterruptedTimeJob: Retry releases the claimed generation, the terminal policies settle
    // it, and a generation that is no longer current writes nothing.
    private int _SettleInterruptedOccurrence(FencedRow<Guid> row, string? reason, NodeDeathPolicy? policyOverride)
    {
        while (_cronOccurrences.TryGetValue(row.Key, out var current) && current.Status == JobStatus.InProgress)
        {
            var now = _timeProvider.GetUtcNow();
            var policy = policyOverride ?? current.OnNodeDeath;
            var transition = policy is NodeDeathPolicy.MarkFailed or NodeDeathPolicy.Skip
                ? RowLeaseRules.Settle(current.Lease, row.Generation, now)
                : RowLeaseRules.Release(current.Lease, row.Generation, now);

            if (!transition.Wrote)
            {
                return 0;
            }

            var updated = _CloneCronOccurrence(current);
            updated.Lease = transition.Next;
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();

            switch (policy)
            {
                case NodeDeathPolicy.MarkFailed:
                    updated.Status = JobStatus.Failed;
                    updated.ExceptionMessage = reason;
                    updated.FailureFingerprint = JobFailureFingerprints.InterruptedByShutdown;
                    updated.ExecutedAt = now;
                    break;
                case NodeDeathPolicy.Skip:
                    updated.Status = JobStatus.Skipped;
                    updated.SkippedReason = reason;
                    // As in the dead-node sweep: the skipped row still accounts for its instant.
                    updated.Disposition = CronOccurrenceDisposition.Accounted;
                    updated.ExecutedAt = now;
                    break;
                default:
                    updated.Status = JobStatus.Idle;
                    break;
            }

            if (_TryUpdateCronOccurrence(row.Key, updated, current))
            {
                _CloseInterruptedAttempt(
                    _occurrenceAttempts,
                    row.Key,
                    current.Lease.Holder,
                    reason,
                    policyOverride,
                    current.OnNodeDeath,
                    now,
                    insertWhenMissing: policyOverride is null
                );
                return 1;
            }
        }

        return 0;
    }

    public Task<byte[]> GetCronJobOccurrenceRequestAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(
            _cronOccurrences.TryGetValue(jobId, out var occurrence) ? occurrence.Request?.ToArray() ?? [] : []
        );
    }

    public Task<Guid[]> UpdateCronJobOccurrencesWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        var updatedIds = new List<Guid>(rows.Length);

        // A state with no claim owner stamps nothing.
        if (functionContext.ClaimOwner is not { Length: > 0 })
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        // Starting execution needs the node to still be the claim owner.
        if (functionContext.Status == JobStatus.InProgress && !_IsLiveOwner(functionContext.ClaimOwner))
        {
            return Task.FromResult(Array.Empty<Guid>());
        }

        var now = _timeProvider.GetUtcNow();

        foreach (var row in rows.DistinctBy(x => x.Key))
        {
            if (!_cronOccurrences.TryGetValue(row.Key, out var initial))
            {
                continue;
            }

            lock (_GetCronDefinitionLock(initial.CronJobId))
            {
                while (_cronOccurrences.TryGetValue(row.Key, out var occurrence))
                {
                    if (_IsReplayedEnd(occurrence.Lease, row.Generation, functionContext, now))
                    {
                        updatedIds.Add(row.Key);
                        break;
                    }

                    // #316 — cron mirror of the strict claim→start recheck: the claimed generation must still be
                    // current under the claim owner.
                    var ownedNonTerminal =
                        _IsNonTerminal(occurrence.Status) && _IsHeldBy(occurrence.Lease, functionContext.ClaimOwner);
                    var canTransitionToInProgress =
                        functionContext.Status != JobStatus.InProgress || occurrence.Status == JobStatus.Queued;
                    var definitionAllowsStart =
                        functionContext.Status != JobStatus.InProgress
                        || (_cronJobs.TryGetValue(occurrence.CronJobId, out var definition) && !definition.IsPaused);

                    if (!ownedNonTerminal || !canTransitionToInProgress || !definitionAllowsStart)
                    {
                        break;
                    }

                    var updatedOccurrence = _CloneCronOccurrence(occurrence);
                    _ApplyFunctionContextToCronOccurrence(updatedOccurrence, functionContext);

                    if (
                        _ClaimedWriteLease(
                            occurrence.Lease,
                            row.Generation,
                            updatedOccurrence.Status,
                            functionContext,
                            now
                        )
                        is not { } lease
                    )
                    {
                        break;
                    }

                    updatedOccurrence.Lease = lease;

                    if (_TryUpdateCronOccurrence(row.Key, updatedOccurrence, occurrence))
                    {
                        updatedIds.Add(row.Key);
                        break;
                    }
                }
            }
        }

        return Task.FromResult(updatedIds.ToArray());
    }

    public Task<JobReclaimCounts> ReleaseDeadNodeOccurrenceResourcesAsync(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        var now = _timeProvider.GetUtcNow();
        var released = 0;
        var failed = 0;
        var skipped = 0;

        // Swap against the row the decision was made on, not a fresh read (see the time-job reclaim).
        bool tryApply(
            CronJobOccurrenceEntity decidedOn,
            JobAttemptEnd? attemptEnd,
            Action<CronJobOccurrenceEntity> mutate
        )
        {
            var updated = _CloneCronOccurrence(decidedOn);
            mutate(updated);
            updated.UpdatedAt = now;
            updated.ChangedAt = _NextChangeMarker();
            if (!_TryUpdateCronOccurrence(decidedOn.Id, updated, decidedOn))
            {
                return false;
            }

            // Only a started (InProgress) row has an attempt to close; an Idle or Queued release passes none.
            if (attemptEnd is not null)
            {
                _CloseAttempt(
                    _occurrenceAttempts,
                    decidedOn.Id,
                    decidedOn.Lease.Holder,
                    attemptEnd,
                    insertWhenMissing: true
                );
            }

            return true;
        }

        // Per-policy dead-node transition (#315, #316) — mirrors EF ReleaseDeadNodeOccurrenceResourcesAsync.
        // Idle/Queued reclaimed immediately; InProgress arms defer to the lease (until it lapses) so a still-leased
        // running occurrence survives a membership blip and is recovered by the stalled-lease reclaim once its lease
        // lapses. Each arm revokes the dead node's lease in the same swap.
        var owned = _cronOccurrences.Values.Where(x => _IsHeldBy(x.Lease, instanceIdentifier)).ToArray();

        foreach (var occurrence in owned)
        {
            var inProgressLapsed = occurrence.Status == JobStatus.InProgress && !_IsLeaseLive(occurrence.Lease, now);

            var release =
                occurrence.Status is JobStatus.Idle or JobStatus.Queued
                || (inProgressLapsed && occurrence.OnNodeDeath == NodeDeathPolicy.Retry);

            if (release)
            {
                // Only an attempt in flight consumes a retry-budget unit (mirrors the EF split); a run waiting
                // between in-process retries was already charged by the retry write.
                var consumesBudget =
                    inProgressLapsed
                    && _HasAttemptInFlight(_occurrenceAttempts, occurrence.Id, occurrence.Lease.Holder);
                if (
                    tryApply(
                        occurrence,
                        consumesBudget ? _StoreAttemptEnd(JobAttemptOutcome.Lost, now, _NodeNotAliveReason) : null,
                        o =>
                        {
                            o.Lease = _Revoked(o.Lease);
                            o.Status = JobStatus.Idle;
                            if (consumesBudget)
                            {
                                o.RetryCount++;
                            }
                        }
                    )
                )
                {
                    released++;
                }
            }
            else if (inProgressLapsed && occurrence.OnNodeDeath == NodeDeathPolicy.MarkFailed)
            {
                if (
                    tryApply(
                        occurrence,
                        _StoreAttemptEnd(
                            JobAttemptOutcome.Failed,
                            now,
                            _NodeNotAliveReason,
                            JobFailureFingerprints.NodeNotAlive
                        ),
                        o =>
                        {
                            o.Status = JobStatus.Failed;
                            o.Lease = _Revoked(o.Lease);
                            o.ExceptionMessage = _NodeNotAliveReason;
                            o.FailureFingerprint = JobFailureFingerprints.NodeNotAlive;
                            o.ExecutedAt = now;
                        }
                    )
                )
                {
                    failed++;
                }
            }
            else if (inProgressLapsed && occurrence.OnNodeDeath == NodeDeathPolicy.Skip)
            {
                if (tryApply(occurrence, _StoreAttemptEnd(JobAttemptOutcome.Skipped, now, _NodeNotAliveReason), o =>
                    {
                        o.Status = JobStatus.Skipped;
                        o.Lease = _Revoked(o.Lease);
                        o.SkippedReason = _NodeNotAliveReason;
                        // KTD1b: the occurrence never executed, but re-running it is the reclaim/recovery path's
                        // job. Materializing a fresh row at the same instant would race that path, so the dead
                        // owner's row still accounts for its instant.
                        o.Disposition = CronOccurrenceDisposition.Accounted;
                        o.ExecutedAt = now;
                    }))
                {
                    skipped++;
                }
            }
        }

        return Task.FromResult(
            new JobReclaimCounts
            {
                Released = released,
                MarkedFailed = failed,
                Skipped = skipped,
            }
        );
    }

    public Task<CronJobOccurrenceEntity[]> GetAllCronJobOccurrencesAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var compiledPredicate = predicate?.Compile();
        var query = _cronOccurrences.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        var results = query.OrderByDescending(x => x.CreatedAt).Select(_CloneCronOccurrence).ToArray();

        return Task.FromResult(results);
    }

    public Task<CronOccurrenceStatusCount[]> GetCronOccurrenceGraphStatusCountsAsync(
        Guid cronJobId,
        DateTime today,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = _cronOccurrences.Values.Where(x => x.CronJobId == cronJobId).ToArray();
        var range = CronOccurrenceGraphRangeSelector.Select(snapshot.Select(x => x.ScheduledAt.UtcDateTime), today);
        var counts = snapshot
            .Where(x =>
                x.ScheduledAt.UtcDateTime.Date >= range.StartDate && x.ScheduledAt.UtcDateTime.Date <= range.EndDate
            )
            .GroupBy(x => new { x.ScheduledAt.UtcDateTime.Date, x.Status })
            .Select(group => new CronOccurrenceStatusCount
            {
                Date = group.Key.Date,
                Status = group.Key.Status,
                Count = group.Count(),
            });

        return Task.FromResult(CronOccurrenceGraphRangeSelector.AddRangeBoundaries(counts, range));
    }

    public Task<IList<(JobStatus Status, int Count)>> GetCronOccurrenceStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var counts = _cronOccurrences
            .Values.GroupBy(x => x.Status)
            .Select(group => (Status: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
            .OrderByDescending(x => x.LastSeen)
            .Select(x => (x.Status, x.Count))
            .ToList();

        return Task.FromResult<IList<(JobStatus Status, int Count)>>(counts);
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _GetCronOccurrenceDailyStatusCountsAsync(cronJobId: null, startDate, endDate, cancellationToken);
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        Guid cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _GetCronOccurrenceDailyStatusCountsAsync(cronJobId, startDate, endDate, cancellationToken);
    }

    private Task<IList<(DateTime Date, JobStatus Status, int Count)>> _GetCronOccurrenceDailyStatusCountsAsync(
        Guid? cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startDay = startDate.Date;
        var endDay = endDate.Date;
        var counts = _cronOccurrences
            .Values.Where(x =>
                (cronJobId is null || x.CronJobId == cronJobId)
                && x.ScheduledAt.UtcDateTime.Date >= startDay
                && x.ScheduledAt.UtcDateTime.Date <= endDay
            )
            .GroupBy(x => new { x.ScheduledAt.UtcDateTime.Date, x.Status })
            .Select(group => (group.Key.Date, group.Key.Status, group.Count()))
            .ToList();

        return Task.FromResult<IList<(DateTime Date, JobStatus Status, int Count)>>(counts);
    }

    public Task<IList<(string OwnerId, int Count)>> GetCronOccurrenceLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var counts = _cronOccurrences
            .Values.Where(x => x.Lease is { State: RowLeaseState.Active, Holder: not null })
            .GroupBy(x => x.Lease.Holder!)
            .Select(group => (OwnerId: group.Key, Count: group.Count(), LastSeen: group.Max(x => x.ScheduledAt)))
            .OrderByDescending(x => x.LastSeen)
            .Select(x => (x.OwnerId, x.Count))
            .ToList();

        return Task.FromResult<IList<(string OwnerId, int Count)>>(counts);
    }

    public Task<PaginationResult<CronJobOccurrenceEntity>> GetAllCronJobOccurrencesPaginatedAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000);

        var compiledPredicate = predicate?.Compile();
        var query = _cronOccurrences.Values.AsEnumerable();

        if (compiledPredicate != null)
        {
            query = query.Where(compiledPredicate);
        }

        // Materialize once so totalCount and the page share one snapshot and the predicate runs only once.
        var materialized = query.ToArray();
        var totalCount = materialized.Length;

        var offset = (long)(pageNumber - 1) * pageSize;
        var items =
            offset >= totalCount
                ? []
                : materialized
                    .OrderByDescending(x => x.CreatedAt)
                    .ThenByDescending(x => x.Id)
                    .Skip((int)offset)
                    .Take(pageSize)
                    .Select(_CloneCronOccurrence)
                    .ToArray();

        return Task.FromResult(
            new PaginationResult<CronJobOccurrenceEntity>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pageNumber,
                PageSize = pageSize,
            }
        );
    }

    public Task<int> InsertCronJobOccurrencesAsync(
        CronJobOccurrenceEntity[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        var count = 0;
        foreach (var occurrence in cronJobOccurrences)
        {
            lock (_GetCronDefinitionLock(occurrence.CronJobId))
            {
                if (!_cronJobs.TryGetValue(occurrence.CronJobId, out var definition))
                {
                    throw new InvalidOperationException("A cron occurrence requires an existing definition.");
                }

                occurrence.SnapshotContract(definition);
                occurrence.CronJob = definition;
                occurrence.ChangedAt = _NextChangeMarker();
                if (_TryAddCronOccurrence(occurrence.Id, _CloneCronOccurrence(occurrence)))
                {
                    count++;
                }
            }
        }

        return Task.FromResult(count);
    }

    public async Task<DateTimeOffset> InsertRunNowCronJobOccurrenceAsync(
        CronJobOccurrenceEntity occurrence,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(occurrence);
        occurrence.ScheduledAt = _timeProvider.GetUtcNow();
        await InsertCronJobOccurrencesAsync([occurrence], cancellationToken).ConfigureAwait(false);
        return occurrence.ScheduledAt;
    }

    public Task<RecurringWorkflowRunNowResult> MaterializeRunNowRecurringWorkflowAsync(
        CronJobOccurrenceEntity occurrence,
        RecurringWorkflowRun workflow,
        long expectedScheduleRevision,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(occurrence);
        Argument.IsNotNull(workflow);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_GetCronDefinitionLock(occurrence.CronJobId))
        {
            if (
                !_cronJobs.TryGetValue(occurrence.CronJobId, out var current)
                || current.WorkflowTemplate is null
                || current.ScheduleRevision != expectedScheduleRevision
            )
            {
                return Task.FromResult(
                    new RecurringWorkflowRunNowResult { Outcome = RecurringWorkflowRunNowOutcome.DefinitionChanged }
                );
            }

            if (
                CronOverlapRule.ForbidsOverlap(current.OnOverlap)
                && (
                    _cronOccurrences.Values.Any(x =>
                        x.CronJobId == current.Id && CronOverlapRule.IsUnfinished(x.Status)
                    ) || _HasUnfinishedRecurringWorkflow(current.Id)
                )
            )
            {
                return Task.FromResult(
                    new RecurringWorkflowRunNowResult { Outcome = RecurringWorkflowRunNowOutcome.Overlap }
                );
            }

            var storeNow = _timeProvider.GetUtcNow();
            var receipt = _CloneCronOccurrence(occurrence);
            receipt.CronJob = current;
            receipt.ScheduledAt = storeNow;
            receipt.OnNodeDeath = current.OnNodeDeath;
            receipt.SnapshotContract(current);
            _StartRecurringWorkflow(receipt, workflow, storeNow);
            receipt.ChangedAt = _NextChangeMarker();

            if (!_TryAddCronOccurrence(receipt.Id, receipt))
            {
                throw new InvalidOperationException($"Cron occurrence '{receipt.Id}' already exists.");
            }

            return Task.FromResult(
                new RecurringWorkflowRunNowResult
                {
                    Outcome = RecurringWorkflowRunNowOutcome.Started,
                    StartedAt = storeNow,
                }
            );
        }
    }

    public Task<bool> HasUnfinishedRecurringWorkflowAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_HasUnfinishedRecurringWorkflow(cronJobId));
    }

    public Task<int> RemoveCronJobOccurrencesAsync(
        Guid[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        var count = 0;
        foreach (var id in cronJobOccurrences)
        {
            if (_TryRemoveOccurrence(id))
            {
                count++;
            }
        }

        return Task.FromResult(count);
    }

    Task<CronJobOccurrenceEntity[]> IJobImmediateAdmission.QueueImmediateCronOccurrencesAsync(
        Guid[] occurrenceIds,
        CancellationToken cancellationToken
    ) => _AcquireImmediateCronOccurrencesAsync(occurrenceIds, JobStatus.Queued, cancellationToken);

    public Task<CronJobOccurrenceEntity[]> AcquireImmediateCronOccurrencesAsync(
        Guid[]? occurrenceIds,
        CancellationToken cancellationToken = default
    ) => _AcquireImmediateCronOccurrencesAsync(occurrenceIds, JobStatus.InProgress, cancellationToken);

    private Task<CronJobOccurrenceEntity[]> _AcquireImmediateCronOccurrencesAsync(
        Guid[]? occurrenceIds,
        JobStatus status,
        CancellationToken cancellationToken
    )
    {
        if (occurrenceIds == null || occurrenceIds.Length == 0)
        {
            return Task.FromResult(Array.Empty<CronJobOccurrenceEntity>());
        }

        var now = _timeProvider.GetUtcNow();
        var acquired = new List<CronJobOccurrenceEntity>();

        foreach (var id in occurrenceIds)
        {
            // A claim cannot be taken back, so a cancel after the first one ends the loop and returns what it holds.
            if (acquired.Count > 0 && cancellationToken.IsCancellationRequested)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_cronOccurrences.TryGetValue(id, out var observed))
            {
                continue;
            }

            // The dashboard's cron delete checks that no occurrence runs and removes them under this definition's
            // lock, so a start must take it too, and read the row again inside it: the definition and the row may
            // both be gone by then.
            lock (_GetCronDefinitionLock(observed.CronJobId))
            {
                if (
                    !_cronOccurrences.TryGetValue(id, out var occurrence)
                    || !_CanAcquireCronOccurrence(occurrence)
                    || _clusterConcurrency.IsLimited(occurrence.Function)
                    || !_TryGrant(occurrence.Lease, now, out var granted)
                )
                {
                    continue;
                }

                var updated = _CloneCronOccurrence(occurrence);
                updated.Lease = granted;
                updated.Status = status;
                updated.UpdatedAt = now;
                updated.ChangedAt = _NextChangeMarker();

                if (_TryUpdateCronOccurrence(id, updated, occurrence))
                {
                    acquired.Add(_CloneCronOccurrence(updated));
                }
            }
        }

        return Task.FromResult(acquired.ToArray());
    }

    #endregion

    #region Helper Methods

    private TimeJobEntity _BuildTickerHierarchy(TimeJobEntity job)
    {
        var root = _CloneTicker(job);
        root.Children = _BuildChildrenHierarchy(job.Id);
        return root;
    }

    private List<TimeJobEntity> _BuildChildrenHierarchy(Guid parentId)
    {
        if (!_childrenIndex.TryGetValue(parentId, out var children) || children.IsEmpty)
        {
            return [];
        }

        var results = new List<TimeJobEntity>(children.Count);

        foreach (var childId in children.Keys)
        {
            if (!_timeJobs.TryGetValue(childId, out var child))
            {
                continue;
            }

            var clonedChild = _CloneTicker(child);
            clonedChild.Children = _BuildChildrenHierarchy(child.Id);
            results.Add(clonedChild);
        }

        return results;
    }

    // Mirrors EF Core's flat-load + AttachNonTimedDescendantsAsync hydration but uses an in-memory children index.
    // Hydrate the non-timed in-tree subtree down to MaxChainDepth (root = depth 1), carrying the full field
    // set at every level (dropping RetryCount from any level silently resets the retry budget after restart, a
    // regression that shipped once). Timed descendants (ScheduledAt != null) stay excluded — claimed independently.
    private TimeJobEntity _ForQueueTimeJobs(TimeJobEntity job)
    {
        var root = new TimeJobEntity
        {
            Id = job.Id,
            Function = job.Function,
            ContractVersion = job.ContractVersion,
            CorrelationId = job.CorrelationId,
            CausationId = job.CausationId,
            TraceParent = job.TraceParent,
            Status = job.Status,
            Retries = job.Retries,
            RetryCount = job.RetryCount,
            TenantId = job.TenantId,
            Culture = job.Culture,
            UICulture = job.UICulture,
            RetryDelays = job.RetryDelays,
            CreatedAt = job.CreatedAt,
            UpdatedAt = job.UpdatedAt,
            ChangedAt = job.ChangedAt,
            ParentId = job.ParentId,
            WorkflowId = job.WorkflowId,
            JoinId = job.JoinId,
            JoinPolicy = job.JoinPolicy,
            StepName = job.StepName,
            ResultName = job.ResultName,
            ResultVersion = job.ResultVersion,
            DecisionPath = job.DecisionPath,
            DeclaredDecisionPaths = job.DeclaredDecisionPaths?.ToArray(),
            SelectedDecisionPath = job.SelectedDecisionPath,
            SignalName = job.SignalName,
            SignalVersion = job.SignalVersion,
            SignalOccurrence = job.SignalOccurrence,
            WaitTimeoutTicks = job.WaitTimeoutTicks,
            MaxLatenessTicks = job.MaxLatenessTicks,
            SchedulePolicyName = job.SchedulePolicyName,
            RequestedScheduledAt = job.RequestedScheduledAt,
            WaitArmedAt = job.WaitArmedAt,
            HasDirectWaitChild = job.HasDirectWaitChild,
            HasStaticCompensation = job.HasStaticCompensation,
            CompensationForStepId = job.CompensationForStepId,
            CompensationOrdinal = job.CompensationOrdinal,
            CompensationRound = job.CompensationRound,
            CompensationAttemptTimeoutTicks = job.CompensationAttemptTimeoutTicks,
            EligibleAt = job.EligibleAt,
            CancelRequestedAt = job.CancelRequestedAt,
            IncompatibleBackoffUntil = job.IncompatibleBackoffUntil,
            AttemptStartedAt = job.AttemptStartedAt,
            ScheduledAt = job.ScheduledAt,
            AuthoredScheduledAt = job.AuthoredScheduledAt,
            Lease = job.Lease,
            OnNodeDeath = job.OnNodeDeath,
            Children = [],
        };

        if (!JobContract.IsWorkflowWaitFunction(job.Function))
        {
            _AttachNonTimedChildren(root, job.Id, depth: 1);
        }

        return root;
    }

    private void _AttachNonTimedChildren(TimeJobEntity parentEntity, Guid parentId, int depth)
    {
        // A node at MaxChainDepth is the deepest in-tree node; do not load its children.
        if (depth >= _maxChainDepth)
        {
            return;
        }

        if (!_childrenIndex.TryGetValue(parentId, out var directChildren) || directChildren.IsEmpty)
        {
            return;
        }

        var children = new List<TimeJobEntity>(directChildren.Count);

        foreach (var childId in directChildren.Keys)
        {
            // Only children with null ScheduledAt and not workflow waits, matching the EF mapping (timed descendants
            // and wait nodes run via the parent gate and wait arming).
            if (
                !_timeJobs.TryGetValue(childId, out var ch)
                || ch.ScheduledAt is not null
                || JobContract.IsWorkflowWaitFunction(ch.Function)
            )
            {
                continue;
            }

            var childEntity = new TimeJobEntity
            {
                Id = ch.Id,
                Function = ch.Function,
                ContractVersion = ch.ContractVersion,
                CorrelationId = ch.CorrelationId,
                CausationId = ch.CausationId,
                TraceParent = ch.TraceParent,
                Retries = ch.Retries,
                RetryCount = ch.RetryCount,
                TenantId = ch.TenantId,
                Culture = ch.Culture,
                UICulture = ch.UICulture,
                RetryDelays = ch.RetryDelays,
                CreatedAt = ch.CreatedAt,
                UpdatedAt = ch.UpdatedAt,
                ChangedAt = ch.ChangedAt,
                ParentId = ch.ParentId,
                WorkflowId = ch.WorkflowId,
                StepName = ch.StepName,
                ResultName = ch.ResultName,
                ResultVersion = ch.ResultVersion,
                DecisionPath = ch.DecisionPath,
                DeclaredDecisionPaths = ch.DeclaredDecisionPaths?.ToArray(),
                SelectedDecisionPath = ch.SelectedDecisionPath,
                HasDirectWaitChild = ch.HasDirectWaitChild,
                HasStaticCompensation = ch.HasStaticCompensation,
                CompensationForStepId = ch.CompensationForStepId,
                CompensationOrdinal = ch.CompensationOrdinal,
                CompensationRound = ch.CompensationRound,
                CompensationAttemptTimeoutTicks = ch.CompensationAttemptTimeoutTicks,
                RunCondition = ch.RunCondition,
                // The descendant's own generation fences its writes, so the projection carries its lease.
                Lease = ch.Lease,
                OnNodeDeath = ch.OnNodeDeath,
                Children = [],
            };

            _AttachNonTimedChildren(childEntity, ch.Id, depth + 1);

            children.Add(childEntity);
        }

        parentEntity.Children = children;
    }

    private void _AddChildIndex(Guid parentId, Guid childId)
    {
        var children = _childrenIndex.GetOrAdd(parentId, static _ => new ConcurrentDictionary<Guid, byte>());
        children.TryAdd(childId, 0);
        _SyncSkippedCascadeParent(parentId);
    }

    // The fallback sweep takes an Idle row, or a Queued one whose claim went stale (its lease is no longer live).
    private static bool _CanFallbackClaim(JobStatus status, RowLeaseSnapshot lease, DateTimeOffset now)
    {
        return status == JobStatus.Idle || (status == JobStatus.Queued && !_IsLeaseLive(lease, now));
    }

    private void _RemoveChildIndex(Guid parentId, Guid childId)
    {
        if (!_childrenIndex.TryGetValue(parentId, out var children))
        {
            return;
        }

        children.TryRemove(childId, out _);

        // Optional: cleanup empty buckets
        if (children.IsEmpty)
        {
            _childrenIndex.TryRemove(parentId, out _);
        }
    }

    private Guid[] _GetChildrenIds(Guid parentId)
    {
        if (!_childrenIndex.TryGetValue(parentId, out var children))
        {
            return [];
        }

        return [.. children.Keys];
    }

    private bool _CanAcquire(TimeJobEntity job)
    {
        // Mirror EF WhereCanAcquire: (Status is Idle OR Queued) AND (mine OR never leased OR lease expired), whatever
        // the row's OnNodeDeath, since such a row never started. `now` comes from the injected TimeProvider
        // (application clock, not a DB clock) for InMemory↔SQL parity.
        var now = _timeProvider.GetUtcNow();

        return (job.Status == JobStatus.Idle || job.Status == JobStatus.Queued)
            && _runFilter.Allows(job.Function)
            && !_IsCancelledWorkflowOrGroupMember(job)
            && !_IsIncompatibleBackedOff(job, now)
            && _CanGrant(job.Lease, _ownerId, now);
    }

    private bool _CanPeek(TimeJobEntity job, DateTimeOffset now)
    {
        // Mirror EF WhereCanPeekUsingDatabaseClock: the acquire predicate without its owner arm.
        return (job.Status == JobStatus.Idle || job.Status == JobStatus.Queued)
            && _runFilter.Allows(job.Function)
            && !_IsCancelledWorkflowOrGroupMember(job)
            && !_IsIncompatibleBackedOff(job, now)
            && !_IsLeaseLive(job.Lease, now);
    }

    private bool _CanAcquireCronOccurrence(CronJobOccurrenceEntity occurrence)
    {
        // Mirror EF WhereCanAcquire: (Status is Idle OR Queued) AND (mine OR never leased OR lease expired).
        var now = _timeProvider.GetUtcNow();

        return _cronJobs.TryGetValue(occurrence.CronJobId, out var definition)
            && !definition.IsPaused
            && _runFilter.Allows(occurrence.Function)
            && (occurrence.Status == JobStatus.Idle || occurrence.Status == JobStatus.Queued)
            && _CanGrant(occurrence.Lease, _ownerId, now);
    }

    private bool _CanPeekCronOccurrence(CronJobOccurrenceEntity occurrence, DateTimeOffset now)
    {
        // Mirror EF WhereCanPeekUsingDatabaseClock: the acquire predicate without its owner arm, so an occurrence this
        // node already dispatched is not re-claimed and admitted again on every poll while it waits for a worker.
        return _cronJobs.TryGetValue(occurrence.CronJobId, out var definition)
            && !definition.IsPaused
            && _runFilter.Allows(occurrence.Function)
            && (occurrence.Status == JobStatus.Idle || occurrence.Status == JobStatus.Queued)
            && !_IsLeaseLive(occurrence.Lease, now);
    }

    private object _GetCronDefinitionLock(Guid cronJobId)
    {
        return _cronDefinitionLocks[_GetCronDefinitionLockIndex(cronJobId)];
    }

    private int _GetCronDefinitionLockIndex(Guid cronJobId)
    {
        return (int)((uint)cronJobId.GetHashCode() % (uint)_cronDefinitionLocks.Length);
    }

    private static bool _IsCronDispatchSelectable(CronJobEntity definition)
    {
        return !definition.IsPaused && definition.FingerprintRetryAfter is null;
    }

    private bool _TryAddCronJob(CronJobEntity definition)
    {
        JobContract.ValidateName(definition.Function);
        JobContract.ValidateVersion(definition.ContractVersion);
        lock (_cronJobDueIndexLock)
        {
            definition.ChangedAt = _NextChangeMarker();
            if (!_cronJobs.TryAdd(definition.Id, definition))
            {
                return false;
            }

            _AddCronJobDueIndexEntry(definition);
            return true;
        }
    }

    private bool _TryUpdateCronJob(CronJobEntity definition, CronJobEntity comparison)
    {
        JobContract.ValidateName(definition.Function);
        JobContract.ValidateVersion(definition.ContractVersion);
        lock (_cronJobDueIndexLock)
        {
            if (!_cronJobs.TryUpdate(definition.Id, definition, comparison))
            {
                return false;
            }

            _RemoveCronJobDueIndexEntry(comparison.Id);
            _AddCronJobDueIndexEntry(definition);
            return true;
        }
    }

    private void _SetCronJob(CronJobEntity definition)
    {
        JobContract.ValidateName(definition.Function);
        JobContract.ValidateVersion(definition.ContractVersion);
        lock (_cronJobDueIndexLock)
        {
            if (_cronJobs.TryGetValue(definition.Id, out var current))
            {
                _RemoveCronJobDueIndexEntry(current.Id);
            }

            _cronJobs[definition.Id] = definition;
            _AddCronJobDueIndexEntry(definition);
        }
    }

    // Caller must hold _GetCronDefinitionLock(cronJobId) so concurrent occurrence inserts serialize against the delete.
    private bool _TryRemoveCronJobLocked(Guid cronJobId, out int removedOccurrences)
    {
        removedOccurrences = 0;

        lock (_cronJobIdIndexLock)
        {
            lock (_cronJobDueIndexLock)
            {
                if (!_cronJobs.TryRemove(cronJobId, out var removed))
                {
                    return false;
                }

                _RemoveCronJobDueIndexEntry(removed.Id);
            }

            _cronJobIds.Remove(cronJobId);
        }

        // Mirror relational cascade delete: removing a cron definition removes its occurrences, attempts, and JobValues.
        foreach (var pair in _cronOccurrences)
        {
            if (pair.Value.CronJobId == cronJobId && _TryRemoveOccurrence(pair.Key))
            {
                removedOccurrences++;
            }
        }

        return true;
    }

    private void _AddCronJobDueIndexEntry(CronJobEntity definition)
    {
        if (_IsCronDispatchSelectable(definition))
        {
            var entry = (definition.NextDueAt, definition.Id);
            _cronJobsByNextDue.Add(entry);
            _cronJobDueEntries[definition.Id] = entry;
        }
    }

    private void _RemoveCronJobDueIndexEntry(Guid cronJobId)
    {
        if (_cronJobDueEntries.Remove(cronJobId, out var entry))
        {
            _cronJobsByNextDue.Remove(entry);
        }
    }

    /// <summary>
    /// Whether a schedule edit or resume must leave its next occurrence to materialization instead of inserting it now,
    /// because the definition forbids overlap and an occurrence is still unfinished. See the relational provider's
    /// <c>_DefersReplacementToMaterializationAsync</c> for why the pre-created row would otherwise escape the policy.
    /// </summary>
    private bool _DefersReplacementToMaterialization(Guid cronJobId, CronOverlapPolicy onOverlap) =>
        CronOverlapRule.ForbidsOverlap(onOverlap)
        && _cronOccurrences.Values.Any(x => x.CronJobId == cronJobId && CronOverlapRule.IsUnfinished(x.Status));

    // Null leaves the persisted fingerprint alone; a value is the rules the new position was derived under, and
    // clears any defer state those rules made obsolete.
    private static void _ApplyEvaluationFingerprint(CronJobEntity updated, string? fingerprint)
    {
        if (fingerprint is null)
        {
            return;
        }

        updated.EvaluationFingerprint = fingerprint;
        updated.FingerprintFailureCount = 0;
        updated.FingerprintRetryAfter = null;
    }

    private static CronJobEntity _CloneCronJob(CronJobEntity job)
    {
        var cloned = job.Clone();
        // Transient schedule-time flag; EF Core ignores it (CronJobConfigurations), so in-memory copies must not retain it.
        cloned.IsSystemJob = false;
        return cloned;
    }

    private static TimeJobEntity _CloneTicker(TimeJobEntity job)
    {
        var cloned = job.Clone();
        cloned.Parent = null;
        cloned.Children = [];
        // Transient schedule-time flag; EF Core ignores it (TimeJobConfigurations), so in-memory copies must not retain it.
        cloned.IsSystemJob = false;
        return cloned;
    }

    private static CronJobOccurrenceEntity _CloneCronOccurrence(CronJobOccurrenceEntity occurrence)
    {
        return new CronJobOccurrenceEntity
        {
            Id = occurrence.Id,
            WorkflowInstanceId = occurrence.WorkflowInstanceId,
            IsWorkflowOccurrence = occurrence.IsWorkflowOccurrence,
            Function = occurrence.Function,
            ContractVersion = occurrence.ContractVersion,
            Request = occurrence.Request?.ToArray(),
            CorrelationId = occurrence.CorrelationId,
            CausationId = occurrence.CausationId,
            TraceParent = occurrence.TraceParent,
            TenantId = occurrence.TenantId,
            Culture = occurrence.Culture,
            UICulture = occurrence.UICulture,
            CronJob = occurrence.CronJob is null ? null! : _CloneCronJob(occurrence.CronJob),
            CronJobId = occurrence.CronJobId,
            Status = occurrence.Status,
            RetryCount = occurrence.RetryCount,
            // The recovery stamp must survive every projection. Dropping it here would silently turn a coalesced
            // run back into an ordinary one the moment it round-trips — the same defect shape that once reset
            // RetryCount and handed a restarted job a fresh retry budget.
            RecoveredFrom = occurrence.RecoveredFrom,
            ScheduledAt = occurrence.ScheduledAt,
            Lease = occurrence.Lease,
            OnNodeDeath = occurrence.OnNodeDeath,
            ExceptionMessage = occurrence.ExceptionMessage,
            FailureFingerprint = occurrence.FailureFingerprint,
            SkippedReason = occurrence.SkippedReason,
            // Same reasoning as RecoveredFrom above: the occupied-instant rule reads this and nothing else, so a
            // clone that dropped it would silently turn a seeding-migration retirement into an ordinary one.
            Disposition = occurrence.Disposition,
            ElapsedMilliseconds = occurrence.ElapsedMilliseconds,
            ProgressPercent = occurrence.ProgressPercent,
            ProgressMessage = occurrence.ProgressMessage,
            ProgressUpdatedAt = occurrence.ProgressUpdatedAt,
            ExecutedAt = occurrence.ExecutedAt,
            CreatedAt = occurrence.CreatedAt,
            UpdatedAt = occurrence.UpdatedAt,
            ChangedAt = occurrence.ChangedAt,
        };
    }

    private void _ApplyFunctionContextToTicker(TimeJobEntity job, JobExecutionState context)
    {
        var propsToUpdate = context.PropertiesToUpdate;

        // STATUS / SKIPPED
        if (propsToUpdate.Contains(nameof(JobExecutionState.Status)) && context.Status != JobStatus.Skipped)
        {
            job.Status = context.Status;
        }
        else if (propsToUpdate.Contains(nameof(JobExecutionState.Status)))
        {
            job.Status = context.Status;
            job.SkippedReason = context.ExceptionDetails;
        }

        // SELECTED DECISION PATH — persisted only alongside a successful terminal status update.
        if (
            propsToUpdate.Contains(nameof(JobExecutionState.Status))
            && propsToUpdate.Contains(nameof(JobExecutionState.SelectedDecisionPath))
            && context.Status is JobStatus.Succeeded or JobStatus.DueDone
        )
        {
            job.SelectedDecisionPath = context.SelectedDecisionPath;
        }

        // EXECUTED_AT — always stamped from the store clock on terminal writes so skewed worker clocks cannot flip
        // workflow deadline or wait timeout verdicts (parity with EF MappingExtensions.DatabaseNow).
        var storeNow = _timeProvider.GetUtcNow();
        if (
            propsToUpdate.Contains(nameof(JobExecutionState.ExecutedAt))
            || (
                propsToUpdate.Contains(nameof(JobExecutionState.Status))
                && ChainRunConditionRules.IsTerminal(context.Status)
            )
        )
        {
            job.ExecutedAt = storeNow;
        }

        // EXCEPTION DETAILS
        if (propsToUpdate.Contains(nameof(JobExecutionState.ExceptionDetails)) && context.Status != JobStatus.Skipped)
        {
            job.ExceptionMessage = context.ExceptionDetails;
        }

        // FAILURE FINGERPRINT
        if (propsToUpdate.Contains(nameof(JobExecutionState.FailureFingerprint)))
        {
            job.FailureFingerprint = context.FailureFingerprint;
        }

        // ELAPSED_MILLISECONDS
        if (propsToUpdate.Contains(nameof(JobExecutionState.ElapsedMilliseconds)))
        {
            job.ElapsedMilliseconds = context.ElapsedMilliseconds;
        }

        // RETRY COUNT
        if (propsToUpdate.Contains(nameof(JobExecutionState.RetryCount)))
        {
            job.RetryCount = context.RetryCount;
        }

        // PROGRESS — the report the throttle had not written yet when the run ended
        if (propsToUpdate.Contains(nameof(JobExecutionState.Progress)) && context.Progress is { } progress)
        {
            job.ProgressPercent = progress.Percent;
            job.ProgressMessage = progress.Message;
            job.ProgressUpdatedAt = _timeProvider.GetUtcNow();
        }

        // RELEASE LOCK is a lease transition the caller judges against the claimed generation (_ClaimedWriteLease),
        // so applying the context leaves the lease alone.

        // UPDATED_AT ALWAYS
        job.UpdatedAt = _timeProvider.GetUtcNow();
        job.ChangedAt = _NextChangeMarker();
    }

    private void _ApplyFunctionContextToCronOccurrence(CronJobOccurrenceEntity occurrence, JobExecutionState context)
    {
        var propsToUpdate = context.PropertiesToUpdate;

        // STATUS / SKIPPED
        if (propsToUpdate.Contains(nameof(JobExecutionState.Status)) && context.Status != JobStatus.Skipped)
        {
            occurrence.Status = context.Status;
        }
        else if (propsToUpdate.Contains(nameof(JobExecutionState.Status)))
        {
            occurrence.Status = context.Status;
            occurrence.SkippedReason = context.ExceptionDetails;
            // A user-code skip is the occurrence's own verdict on its instant: it ran and chose not to act. Nothing
            // is owed, so the row accounts for the instant.
            occurrence.Disposition = CronOccurrenceDisposition.Accounted;
        }

        // EXECUTED_AT — stamped from the store clock on terminal writes for parity with the relational provider.
        if (
            propsToUpdate.Contains(nameof(JobExecutionState.ExecutedAt))
            || (
                propsToUpdate.Contains(nameof(JobExecutionState.Status))
                && ChainRunConditionRules.IsTerminal(context.Status)
            )
        )
        {
            occurrence.ExecutedAt = _timeProvider.GetUtcNow();
        }

        // EXCEPTION DETAILS
        if (propsToUpdate.Contains(nameof(JobExecutionState.ExceptionDetails)) && context.Status != JobStatus.Skipped)
        {
            occurrence.ExceptionMessage = context.ExceptionDetails;
        }

        // FAILURE FINGERPRINT
        if (propsToUpdate.Contains(nameof(JobExecutionState.FailureFingerprint)))
        {
            occurrence.FailureFingerprint = context.FailureFingerprint;
        }

        // ELAPSED_MILLISECONDS
        if (propsToUpdate.Contains(nameof(JobExecutionState.ElapsedMilliseconds)))
        {
            occurrence.ElapsedMilliseconds = context.ElapsedMilliseconds;
        }

        // RETRY COUNT
        if (propsToUpdate.Contains(nameof(JobExecutionState.RetryCount)))
        {
            occurrence.RetryCount = context.RetryCount;
        }

        // PROGRESS — the report the throttle had not written yet when the run ended
        if (propsToUpdate.Contains(nameof(JobExecutionState.Progress)) && context.Progress is { } progress)
        {
            occurrence.ProgressPercent = progress.Percent;
            occurrence.ProgressMessage = progress.Message;
            occurrence.ProgressUpdatedAt = _timeProvider.GetUtcNow();
        }

        // RELEASE LOCK is a lease transition the caller judges against the claimed generation (_ClaimedWriteLease),
        // so applying the context leaves the lease alone.

        // UPDATED_AT ALWAYS
        occurrence.UpdatedAt = _timeProvider.GetUtcNow();
        occurrence.ChangedAt = _NextChangeMarker();
    }

    #endregion
}
