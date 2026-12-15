// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;

namespace Headless.Jobs.Coordination;

/// <summary>
/// Jobs reclaim sink for the shared dead-owner recovery bridge. Releases the
/// operational-store resources owned by a dead node identity; the skip-in-flight policy lives inside
/// <see cref="IInternalJobManager.ReleaseDeadNodeResources(IReadOnlyCollection{string}, CancellationToken)"/>.
/// </summary>
internal sealed class JobsDeadOwnerReclaimer(
    IInternalJobManager internalJobManager,
    SchedulerOptionsBuilder optionsBuilder,
    JobsMetrics? metrics = null
) : IDeadOwnerReclaimer
{
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;

    private readonly IInternalJobManager _internalJobManager = internalJobManager;

    /// <summary>The configured reconcile cadence; the bridge, and the fallback service's orphaned-owner sweep, clamp it.</summary>
    public TimeSpan? ReconcileInterval => optionsBuilder.DeadNodeReconcileInterval;

    public async Task ReclaimAsync(IReadOnlyCollection<string> owners, CancellationToken cancellationToken)
    {
        // IDeadOwnerReclaimer contract: a reclaim racing host shutdown must complete, so the durable batch
        // uses CancellationToken.None and does not re-thread the incoming token (matches MessagingDeadOwnerReclaimer).
        //
        // Intentionally NOT distributed-lock guarded (#267 review): the bridge marks each owner reclaimed *before*
        // calling us and only un-marks on a thrown exception, so a skip-on-contention that returned normally would
        // pin the owner and strand its dead-node Idle/Queued rows — this sweep is their only exact-owner release
        // path (the stalled-lease sweep independently recovers InProgress rows once their lease lapses). Exact-owner
        // predicates already make a repeated sweep touch zero rows, so a coarse lock would only remove redundant
        // concurrent sweeps on rare node deaths — never worth making this the correctness boundary it must not be.
        //
        // The manager continues past per-owner failures, aggregates them for bridge retry, and performs the global
        // terminal-child reconciliation once for the whole disruption rather than once per dead owner.
        try
        {
            var reclaimed = await _internalJobManager
                .ReleaseDeadNodeResources(owners, CancellationToken.None)
                .ConfigureAwait(false);
            _metrics.Reclaims(JobsMetrics.ReclaimReasonDeadNode, reclaimed);
        }
        catch (JobReclaimException exception)
        {
            // The rows the owners that succeeded moved stay moved, and the bridge's retry finds them already moved, so
            // count them now; rethrowing keeps the failed owners for that retry.
            _metrics.Reclaims(JobsMetrics.ReclaimReasonDeadNode, exception.Reclaimed);
            throw;
        }
    }
}
