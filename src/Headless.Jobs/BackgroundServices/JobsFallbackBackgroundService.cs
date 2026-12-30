// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs.Coordination;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs.BackgroundServices;

internal sealed class JobsFallbackBackgroundService(
    IInternalJobManager internalJobsManager,
    SchedulerOptionsBuilder schedulerOptions,
    JobsExecutionTaskHandler tickerExecutionTaskHandler,
    JobsTaskScheduler jobsTaskScheduler,
    IJobFunctionConcurrencyGate concurrencyGate,
    JobFunctionRegistry functionRegistry,
    TimeProvider timeProvider,
    IJobsOwnerIdentity ownerIdentity,
    JobsActivationBarrier activationBarrier,
    ILogger<JobsFallbackBackgroundService> logger,
    INodeMembership? membership = null,
    JobsDeadOwnerReclaimer? deadOwnerReclaimer = null,
    IOptions<CoordinationOptions>? coordinationOptions = null,
    JobsFallbackWake? wake = null,
    IClusterDutyElection? dutyElection = null,
    JobsMetrics? metrics = null,
    IOptions<JobsRetentionOptions>? retentionOptions = null
) : BackgroundService
{
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;

    internal const string StallReclaimDuty = "jobs.stall-reclaim";
    internal const string OrphanReclaimDuty = "jobs.orphan-reclaim";
    internal const string ReservationsDuty = "jobs.reservations";
    internal const string RetentionDuty = "jobs.retention";
    internal const string WorkflowRetentionDuty = "jobs.workflow-retention";

    private readonly JobsRetentionOptions _retention = retentionOptions?.Value ?? new JobsRetentionOptions();

    // Only the durable path shares its rows with other hosts. The in-memory store is this process's alone, so every
    // host must sweep its own even when coordination is registered for something else.
    private readonly IClusterDutyElection _dutyElection =
        deadOwnerReclaimer is null || dutyElection is null ? new LocalClusterDutyElection() : dutyElection;

    private IClusterDuty? _stallDuty;
    private IClusterDuty? _orphanDuty;
    private IClusterDuty? _reservationDuty;
    private IClusterDuty? _retentionDuty;
    private IClusterDuty? _workflowRetentionDuty;
    private int _started;
    private long _lastOrphanSweepTimestamp;
    private long _lastStallSweepTimestamp;
    private long _lastReservationSweepTimestamp;
    private long _lastRetentionSweepTimestamp;
    private long _lastWorkflowRetentionSweepTimestamp;
    private readonly TimeSpan _fallbackJobPeriod = schedulerOptions.FallbackIntervalChecker;

    // One cadence with the dead-owner bridge, which resolves the same value and logs the clamp. Only the durable path
    // registers the reclaimer, and only it runs on a coordination provider whose retention window bounds the cadence;
    // the in-memory path (which never sweeps) resolves without coordination options. Internal so tests can check it
    // matches the bridge's without driving a sweep loop through it.
    internal TimeSpan OrphanSweepInterval { get; } =
        DeadOwnerReconcileInterval.Resolve(
            schedulerOptions.DeadNodeReconcileInterval,
            deadOwnerReclaimer is null || membership is NullNodeMembership ? null : coordinationOptions?.Value
        );

    public override Task StartAsync(CancellationToken ct)
    {
        return Interlocked.CompareExchange(ref _started, 1, 0) != 0 ? Task.CompletedTask : base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One pass per incarnation, mirroring the main scheduler loop.
        while (await _RunUntilMembershipLostAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                if (!await ownerIdentity.WaitForMembershipAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            logger.LogJobsFallbackResumedOnRejoin(ownerIdentity.DisplayOwner);
        }
    }

    /// <summary>Runs the sweeps under the current incarnation; returns whether its loss is what ended them.</summary>
    private async Task<bool> _RunUntilMembershipLostAsync(CancellationToken stoppingToken)
    {
        // Fail-stop, mirroring the main scheduler loop: the reclaim sweep applies cluster-wide terminal
        // transitions (MarkFailed/Skip), so a node that lost coordination membership must stop sweeping other
        // live nodes' rows — under StopMembershipOnly nothing else would stop this loop. On the in-memory path
        // the token is None and never fires. Read once: after a rejoin the property returns the next incarnation's token.
        var membershipLostToken = ownerIdentity.MembershipLostToken;
        using var membershipLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            membershipLostToken
        );
        var loopToken = membershipLinkedCts.Token;

        // Same activation gate as the main scheduler loop: RunTimedOutTickers re-queues and dispatches cron
        // occurrences, so it must not select before the fingerprint drain has published one stable snapshot. The
        // barrier — not hosted-service start order — is what holds while the drain runs after the host start.
        Exception? activationFailure;
        try
        {
            activationFailure = await activationBarrier.WaitAsync(loopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Same diagnostic the tail below emits: under StopMembershipOnly the process keeps running with no
            // reclaim sweeps, and losing membership while still parked here must not be the one silent path.
            return _LogMembershipLossIfLost(membershipLostToken, stoppingToken);
        }

        if (activationFailure is not null)
        {
            logger.LogJobsFallbackStoppedOnActivationFailure(activationFailure);

            return false;
        }

        try
        {
            await _RunPassesAsync(loopToken).ConfigureAwait(false);
        }
        finally
        {
            _WithdrawDuties();
        }

        return _LogMembershipLossIfLost(membershipLostToken, stoppingToken);
    }

    private async Task _RunPassesAsync(CancellationToken loopToken)
    {
        while (!loopToken.IsCancellationRequested)
        {
            try
            {
                // If the scheduler is frozen or disposed (e.g., manual start mode or shutdown),
                // skip queuing fallback work to avoid throwing and stopping the host.
                if (jobsTaskScheduler.IsFrozen || jobsTaskScheduler.IsDisposed)
                {
                    // A frozen host sweeps nothing, so it stops publishing its duties and another host holds them at
                    // their normal cadence instead of waiting out a takeover window.
                    _WithdrawDuties();

                    // Waits on the wake too: a manual start resumes the pool mid-wait, and the scheduler's first late
                    // poll must not then wait out the rest of this period.
                    await _WaitForNextPassAsync(loopToken).ConfigureAwait(false);
                    continue;
                }

                _DeclareDuties();

                // #316: reclaim jobs stalled InProgress with a lapsed lease before re-queuing timed-out work, so
                // a Retry row released to Idle here is picked up by RunTimedOutTickers in the same tick. Closes the
                // gap where a job wedged on a still-live node is reclaimed by neither the claim predicate nor the
                // dead-node sweep. Every sweep logs its own failure and lets the pass go on, because no other loop
                // claims the timed-out work behind it.
                await _ReclaimStalledResourcesAsync(loopToken).ConfigureAwait(false);
                await _ReclaimOrphanedOwnersAsync(loopToken).ConfigureAwait(false);
                await _DeleteExpiredReservationsAsync(loopToken).ConfigureAwait(false);
                await _PurgeFinishedJobsAsync(loopToken).ConfigureAwait(false);
                await _PurgeExpiredWorkflowsAsync(loopToken).ConfigureAwait(false);

                var functions = await internalJobsManager.RunTimedOutTickers(loopToken).ConfigureAwait(false);

                if (functions.Length != 0)
                {
                    foreach (var function in functions)
                    {
                        // Attach cached delegates to the whole hydrated tree, not just the grandchild level, so a
                        // chain deeper than three levels also executes its tail on the timed-out fallback path.
                        // Runs before the dispatch sort below because it also stamps CachedPriority.
                        JobsExecutionContext.CacheFunctionReferences(function, functionRegistry);
                    }

                    var ordered = functions.OrderBy(x => x.CachedPriority.DispatchRank()).ToArray();
                    var queued = 0;
                    var refused = false;
                    var queuedOrdinary = false;

                    try
                    {
                        for (; queued < ordered.Length; queued++)
                        {
                            var function = ordered[queued];
                            var semaphore = concurrencyGate.GetSemaphoreOrNull(
                                function.FunctionName,
                                function.CachedMaxConcurrency
                            );

                            try
                            {
                                // The loop token governs only admission. A dispatched job follows the task
                                // scheduler's execution lifetime, like immediate dispatch: this service's StopAsync
                                // cancels the loop token as soon as the host stop begins, so running on it would cut
                                // the job off instead of letting the scheduler drain it within the stop budget.
                                // Membership loss still reaches a running job as lease loss through the handler's own
                                // MembershipLostToken registration.
                                var accepted = await jobsTaskScheduler
                                    .QueueAsync(
                                        JobsAdmissionWorkItem.Create(
                                            jobsTaskScheduler,
                                            internalJobsManager,
                                            tickerExecutionTaskHandler,
                                            logger,
                                            function,
                                            isDue: true
                                        ),
                                        function.CachedPriority,
                                        capacityCancellationToken: loopToken,
                                        executionCancellationToken: null,
                                        concurrencyGate: semaphore,
                                        notAdmitted: () => _ReleaseUnqueuedClaimsAsync([function]),
                                        claim: function
                                    )
                                    .ConfigureAwait(false);
                                refused |= !accepted;
                                queuedOrdinary |= function.CachedPriority != JobPriority.LongRunning;
                            }
                            catch (InvalidOperationException)
                                when (jobsTaskScheduler.IsFrozen || jobsTaskScheduler.IsDisposed)
                            {
                                // Scheduler is frozen/disposed – stop queuing; the finally hands the rest back.
                                break;
                            }
                        }
                    }
                    finally
                    {
                        // Every row in this batch is claimed Queued and leased to this node. A frozen pool, a stop or
                        // membership loss cancelling the loop token, or any other fault ends the queuing early, and the
                        // rows not yet queued would otherwise sit out a whole lease before the next sweep took them.
                        // Hand them back now, as the scheduler loop does with its own claims.
                        if (queued < ordered.Length)
                        {
                            await _ReleaseUnqueuedClaimsAsync(ordered[queued..]).ConfigureAwait(false);
                        }
                    }

                    // A full long-running backlog refuses the same rows again, so repeating at once would only claim
                    // and release them in a loop. The pool wakes this loop when the backlog has room. Ordinary jobs may
                    // have more timed-out work behind them, so a pass that queued any goes on.
                    if (refused && !queuedOrdinary)
                    {
                        await _WaitForNextPassAsync(loopToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await timeProvider.Delay(TimeSpan.FromMilliseconds(10), loopToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _WaitForNextPassAsync(loopToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
                when (loopToken.IsCancellationRequested && JobsStoreCancellation.Explains(exception))
            {
                break;
            }
            catch (Exception exception)
            {
                // Swallow unexpected exceptions so they don't bubble up and stop the host; wait a bit before retrying.
                // The wait ends early without throwing when the loop token fires: a cancellation thrown from inside
                // this catch would skip the arm above and fault ExecuteAsync, stopping the host on a membership loss.
                // It also ends when the scheduler requests a pass: only this loop claims the rows the request is for,
                // and no sweep is due again before its own period, so the early pass goes straight to them.
                logger.LogJobsFallbackTickFailed(exception, _fallbackJobPeriod);
                await _WaitForNextPassAsync(loopToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    // Declared on the first sweep pass rather than at construction, so a host still behind the activation barrier, or
    // frozen, never holds a duty it cannot run.
    private void _DeclareDuties()
    {
        _stallDuty ??= _dutyElection.Declare(StallReclaimDuty, _fallbackJobPeriod);
        _reservationDuty ??= _dutyElection.Declare(ReservationsDuty, _fallbackJobPeriod);

        // Without membership the orphan sweep never runs, so declaring it would only publish a duty that never moves.
        if (membership is not null)
        {
            _orphanDuty ??= _dutyElection.Declare(OrphanReclaimDuty, OrphanSweepInterval);
        }

        // Retention is opt-in per host, so only a host that would delete something competes for the duty.
        if (_retention.IsEnabled)
        {
            _retentionDuty ??= _dutyElection.Declare(RetentionDuty, _fallbackJobPeriod);
        }

        // Workflow retention is stamped per workflow as PurgeAfter (including by scheduling-only hosts), so every
        // worker host competes for the workflow retention duty; when no workflow carries PurgeAfter, the probe is one
        // cheap empty filtered-index read per period on one node of the cluster.
        _workflowRetentionDuty ??= _dutyElection.Declare(WorkflowRetentionDuty, _fallbackJobPeriod);
    }

    private void _WithdrawDuties()
    {
        _stallDuty?.Dispose();
        _stallDuty = null;
        _reservationDuty?.Dispose();
        _reservationDuty = null;
        _orphanDuty?.Dispose();
        _orphanDuty = null;
        _retentionDuty?.Dispose();
        _retentionDuty = null;
        _workflowRetentionDuty?.Dispose();
        _workflowRetentionDuty = null;
    }

    // Runs on the way out of the queuing loop, possibly while an exception unwinds, so it never throws: a fault here
    // would replace the one that ended the loop. A release that fails leaves the rows to the lease-lapse sweep. The
    // release fences on each row's claim owner and ignores the loop token, which may be what ended the loop.
    private async Task _ReleaseUnqueuedClaimsAsync(JobExecutionState[] unqueued)
    {
        try
        {
            await internalJobsManager.ReleaseAcquiredResources(unqueued, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogJobsFallbackReleaseFailed(exception, unqueued.Length);
        }
    }

    // The wait between passes, after a failed one too: one period, or less when the scheduler's poll lands too late for
    // its own peek and requests a pass for the rows that aged out of it, or when refused long-running jobs have room.
    private Task _WaitForNextPassAsync(CancellationToken cancellationToken)
    {
        return wake is null
            ? timeProvider.Delay(_fallbackJobPeriod, cancellationToken)
            : wake.WaitAsync(_fallbackJobPeriod, timeProvider, cancellationToken);
    }

    // Shared by the loop tail and the activation wait so neither path can exit membership-lost without a diagnostic.
    // Host shutdown stays quiet here; only a membership-loss exit leaves the process running without sweeps. Returns
    // whether it was one.
    private bool _LogMembershipLossIfLost(CancellationToken membershipLostToken, CancellationToken stoppingToken)
    {
        if (!membershipLostToken.IsCancellationRequested || stoppingToken.IsCancellationRequested)
        {
            return false;
        }

        logger.LogJobsFallbackStoppedOnMembershipLoss();

        return true;
    }

    // While timed-out work drains, the loop spins every 10 ms, and an ungated sweep would pay two stall scans and a
    // cluster-wide terminal-children reconcile on every spin. A stalled row only becomes reclaimable after its lease
    // lapses, and an idle loop already sweeps once per period, so sweeping once per period during a drain keeps the
    // same recovery bound. Stamped before the call so a failing sweep is not retried on the next spin either.
    private async Task _ReclaimStalledResourcesAsync(CancellationToken cancellationToken)
    {
        if (_lastStallSweepTimestamp != 0 && timeProvider.GetElapsedTime(_lastStallSweepTimestamp) < _fallbackJobPeriod)
        {
            return;
        }

        _lastStallSweepTimestamp = timeProvider.GetTimestamp();

        // Asked after the gate is stamped, so a host that skips keeps today's cadence and asks again next period.
        if (_stallDuty?.ShouldRun() == false)
        {
            return;
        }

        try
        {
            var reclaimed = await internalJobsManager.ReclaimStalledResources(cancellationToken).ConfigureAwait(false);
            _metrics.Reclaims(JobsMetrics.ReclaimReasonLeaseExpired, reclaimed);
            await internalJobsManager.SweepExpiredDispatchGraceAsync(cancellationToken).ConfigureAwait(false);
            _stallDuty?.RecordProgress();
        }
        catch (JobReclaimException exception)
        {
            // The rows that moved before the failure stay moved, and no retry finds them again, so count them now.
            _metrics.Reclaims(JobsMetrics.ReclaimReasonLeaseExpired, exception.Reclaimed);
            if (!cancellationToken.IsCancellationRequested || !JobsStoreCancellation.Explains(exception))
            {
                logger.LogJobsStallSweepFailed(exception, _fallbackJobPeriod);
            }

            // A stop or a membership loss ends the pass here. The next sweep would only stamp its gate and be cancelled,
            // and a node that rejoins would then wait out that sweep's interval.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogJobsStallSweepFailed(exception, _fallbackJobPeriod);
        }
    }

    // Idempotency reservations are only reused when their own key returns, so with distinct keys the store would keep
    // every key ever used. Gated like the stall sweep: once per period, also while timed-out work drains, and stamped
    // before the call so a failing sweep is not retried on the next spin.
    private async Task _DeleteExpiredReservationsAsync(CancellationToken cancellationToken)
    {
        if (
            _lastReservationSweepTimestamp != 0
            && timeProvider.GetElapsedTime(_lastReservationSweepTimestamp) < _fallbackJobPeriod
        )
        {
            return;
        }

        _lastReservationSweepTimestamp = timeProvider.GetTimestamp();

        if (_reservationDuty?.ShouldRun() == false)
        {
            return;
        }

        try
        {
            await internalJobsManager
                .DeleteExpiredIdempotencyReservationsAsync(cancellationToken)
                .ConfigureAwait(false);
            const int maxSignalSweepBatchesPerPass = 20;
            for (var pass = 0; pass < maxSignalSweepBatchesPerPass; pass++)
            {
                var sweep = await internalJobsManager
                    .SweepExpiredSignalKeysAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (
                    sweep is null
                    || (
                        sweep.ExpiredUnmatchedReplies.Count < JobValueLimits.DefaultSignalSweepBatchSize
                        && sweep.DeletedTombstones < JobValueLimits.DefaultSignalSweepBatchSize
                    )
                )
                {
                    break;
                }
            }

            _reservationDuty?.RecordProgress();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogJobsExpiredKeySweepFailed(exception, _fallbackJobPeriod);
        }
    }

    // Deletes finished runs past their retention window. Gated like the sweeps above, and bounded per pass so the first
    // sweep over a long history cannot hold back the timed-out work behind it.
    private async Task _PurgeFinishedJobsAsync(CancellationToken cancellationToken)
    {
        if (
            !_retention.IsEnabled
            || (
                _lastRetentionSweepTimestamp != 0
                && timeProvider.GetElapsedTime(_lastRetentionSweepTimestamp) < _fallbackJobPeriod
            )
        )
        {
            return;
        }

        _lastRetentionSweepTimestamp = timeProvider.GetTimestamp();

        if (_retentionDuty?.ShouldRun() == false)
        {
            return;
        }

        try
        {
            var purged = await internalJobsManager
                .PurgeFinishedJobsAsync(
                    new FinishedJobPurgeRequest
                    {
                        SucceededRetention = _retention.Succeeded,
                        FailedRetention = _retention.Failed,
                        CronOccurrenceSucceededRetention = _retention.CronOccurrenceSucceeded,
                        CronOccurrenceFailedRetention = _retention.CronOccurrenceFailed,
                        MaxBatchSize = _retention.BatchSize,
                        MaxBatches = _retention.MaxBatchesPerRun,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            _retentionDuty?.RecordProgress();

            _metrics.RetentionDeleted(JobsMetrics.RetentionKindTimeJob, purged.PurgedTimeJobs);
            _metrics.RetentionDeleted(JobsMetrics.RetentionKindCronOccurrence, purged.PurgedCronJobOccurrences);

            if (purged.PurgedTimeJobs + purged.PurgedCronJobOccurrences > 0)
            {
                logger.LogJobsRetentionSwept(purged.PurgedTimeJobs, purged.PurgedCronJobOccurrences);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogJobsRetentionSweepFailed(exception, _fallbackJobPeriod);
        }
    }

    // Deletes expired finished workflows past their stored PurgeAfter instant, in small bounded batches under a soft
    // pass time budget so a slow store never delays the timed-out work behind it. Isolated from finished-run retention
    // so a failure in either purge never blocks the other or timed-out re-dispatch.
    private async Task _PurgeExpiredWorkflowsAsync(CancellationToken cancellationToken)
    {
        if (
            _lastWorkflowRetentionSweepTimestamp != 0
            && timeProvider.GetElapsedTime(_lastWorkflowRetentionSweepTimestamp) < _fallbackJobPeriod
        )
        {
            return;
        }

        _lastWorkflowRetentionSweepTimestamp = timeProvider.GetTimestamp();

        if (_workflowRetentionDuty?.ShouldRun() == false)
        {
            return;
        }

        var passStarted = timeProvider.GetTimestamp();
        var totalPurged = 0;

        try
        {
            for (var batch = 0; batch < JobValueLimits.DefaultWorkflowPurgeMaxBatches; batch++)
            {
                var purged = await internalJobsManager
                    .PurgeExpiredWorkflowsAsync(cancellationToken)
                    .ConfigureAwait(false);
                _workflowRetentionDuty?.RecordProgress();
                totalPurged += purged.PurgedCount;

                if (
                    purged.PurgedCount < JobValueLimits.DefaultWorkflowPurgeBatchSize
                    || timeProvider.GetElapsedTime(passStarted) >= JobValueLimits.DefaultWorkflowPurgePassTimeBudget
                )
                {
                    break;
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogJobsWorkflowRetentionSweepFailed(exception, _fallbackJobPeriod);
        }
        finally
        {
            if (totalPurged > 0)
            {
                _metrics.RetentionDeleted(JobsMetrics.RetentionKindWorkflow, totalPurged);
                logger.LogJobsWorkflowRetentionSwept(totalPurged);
            }
        }
    }

    // Recovers rows stamped by an owner identity that is no longer a live member: a Dead identity, a superseded
    // incarnation (its successor's registration instantly filters it from every liveness snapshot, so it never
    // classifies Dead and the dead-owner bridge never sees it), or a dead identity pruned past its retention window.
    // Dead owners are included because the bridge reclaims each one once: a reclaim that ran before every row was
    // stamped, or a missed NodeLeft on Redis (which keeps Dead identities for RedisKnownNodeRetention, 7 days by
    // default), would otherwise strand rows that long. Idle/Queued rows with a null ScheduledAt (non-timed chain
    // descendants) are matched by no other sweep in that state — this reconcile is their only recovery path, per the
    // coordination contract ("consumers must also periodically reconcile rows whose owner identity is not live").
    private async Task _ReclaimOrphanedOwnersAsync(CancellationToken cancellationToken)
    {
        if (membership is null)
        {
            // In-memory path: single-process ownership with no incarnations — nothing can be orphaned.
            return;
        }

        if (
            _lastOrphanSweepTimestamp != 0
            && timeProvider.GetElapsedTime(_lastOrphanSweepTimestamp) < OrphanSweepInterval
        )
        {
            return;
        }

        _lastOrphanSweepTimestamp = timeProvider.GetTimestamp();

        // Only the decision to sweep may use the election's cached snapshot; the reclaim below still reads its own
        // fresh snapshot after the scan, or a node registering between the two reads would be reclaimed while alive.
        if (_orphanDuty?.ShouldRun() == false)
        {
            return;
        }

        try
        {
            await _SweepOrphanedOwnersAsync(membership, cancellationToken).ConfigureAwait(false);
        }
        catch (JobReclaimException exception)
        {
            // The rows that moved before the failure stay moved, and no retry finds them again, so count them now.
            _metrics.Reclaims(JobsMetrics.ReclaimReasonOrphanedOwner, exception.Reclaimed);
            if (!cancellationToken.IsCancellationRequested || !JobsStoreCancellation.Explains(exception))
            {
                logger.LogJobsOrphanSweepFailed(exception, OrphanSweepInterval);
            }

            // Ends a cancelled pass, as the stall sweep does. The release ignores the token, so it can fail after it.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogJobsOrphanSweepFailed(exception, OrphanSweepInterval);
        }
    }

    // The stamped-owner scan is read BEFORE the snapshot: stamping requires established membership, so every
    // owner in the scan registered no later than the scan, and one that is still live must appear Alive or Suspected
    // in the later snapshot. The reverse order is unsafe: a node that registers and stamps between the two reads would
    // be present in the scan but absent from the earlier snapshot, and this iteration acts on this iteration's diff,
    // so it would be reclaimed while alive. Suspected identities are excluded: they may still be alive and renewing.
    private async Task _SweepOrphanedOwnersAsync(INodeMembership nodeMembership, CancellationToken cancellationToken)
    {
        var stamped = await internalJobsManager.GetActiveOwnerIdsAsync(cancellationToken).ConfigureAwait(false);

        if (stamped.Length == 0)
        {
            _orphanDuty?.RecordProgress();

            return;
        }

        var snapshot = await nodeMembership.GetLivenessSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var clusterName = nodeMembership.ClusterName;
        var live = snapshot
            .Where(static x => x.State is NodeLivenessState.Alive or NodeLivenessState.Suspected)
            .Select(x => NodeOwnerTag.Format(clusterName, x.Identity))
            .ToHashSet(StringComparer.Ordinal);
        List<string> orphanedOwners = [];

        foreach (var owner in stamped)
        {
            // The snapshot speaks only for this cluster. Another app sharing the store under its own cluster stamps
            // owners this snapshot never lists, and treating them as orphaned would bounce that app's claimed work.
            if (!NodeOwnerTag.IsInCluster(owner, clusterName) || live.Contains(owner))
            {
                continue;
            }

            // Protective self-exclusion for registration gaps; a live self is in the set anyway.
            if (ownerIdentity.TryGetStampOwner(out var self) && string.Equals(owner, self, StringComparison.Ordinal))
            {
                continue;
            }

            orphanedOwners.Add(owner);
        }

        if (orphanedOwners.Count == 0)
        {
            _orphanDuty?.RecordProgress();

            return;
        }

        // The loop token, not the identity's current one: this pass read its snapshot under the incarnation it began in.
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        foreach (var owner in orphanedOwners)
        {
            logger.LogJobsOrphanedOwnerReclaimed(owner);
        }

        // Final membership fence immediately before the must-complete durable transition. Once started, the release
        // deliberately uses None so host shutdown cannot interrupt only part of the owner batch.
        var reclaimed = await internalJobsManager
            .ReleaseDeadNodeResources(orphanedOwners, CancellationToken.None)
            .ConfigureAwait(false);
        _metrics.Reclaims(JobsMetrics.ReclaimReasonOrphanedOwner, reclaimed);
        _orphanDuty?.RecordProgress();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _started, 0);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal static partial class JobsFallbackBackgroundServiceLog
{
    [LoggerMessage(
        EventId = 3200,
        Level = LogLevel.Warning,
        Message = "Jobs fallback tick failed; the service will retry within {FallbackPeriod}."
    )]
    internal static partial void LogJobsFallbackTickFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan fallbackPeriod
    );

    [LoggerMessage(
        EventId = 3201,
        Level = LogLevel.Warning,
        Message = "Jobs fallback service stopped because local coordination membership was lost; "
            + "reclaim sweeps and timed-out re-dispatch no longer run on this node."
    )]
    internal static partial void LogJobsFallbackStoppedOnMembershipLoss(this ILogger logger);

    [LoggerMessage(
        EventId = 3202,
        Level = LogLevel.Warning,
        Message = "Reclaiming rows stamped by owner '{Owner}', which is neither Alive nor Suspected in the coordination "
            + "liveness snapshot (dead, superseded, or pruned identity)."
    )]
    internal static partial void LogJobsOrphanedOwnerReclaimed(this ILogger logger, string owner);

    [LoggerMessage(
        EventId = 3203,
        Level = LogLevel.Warning,
        Message = "Jobs fallback service stopped because startup activation failed; reclaim sweeps and timed-out "
            + "re-dispatch will not run on this node. Host startup fails with the underlying error."
    )]
    internal static partial void LogJobsFallbackStoppedOnActivationFailure(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3204,
        Level = LogLevel.Warning,
        Message = "Jobs fallback could not hand back {Count} claimed rows it did not queue; they stay claimed until "
            + "their lease lapses and the next sweep takes them."
    )]
    internal static partial void LogJobsFallbackReleaseFailed(this ILogger logger, Exception exception, int count);

    [LoggerMessage(
        EventId = 3205,
        Level = LogLevel.Warning,
        Message = "The finished-run retention sweep failed; expired runs stay until it runs again in {FallbackPeriod}."
    )]
    internal static partial void LogJobsRetentionSweepFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan fallbackPeriod
    );

    [LoggerMessage(
        EventId = 3206,
        Level = LogLevel.Information,
        Message = "Deleted finished runs past their retention window: {TimeJobCount} time jobs and {OccurrenceCount} "
            + "cron occurrences."
    )]
    internal static partial void LogJobsRetentionSwept(this ILogger logger, int timeJobCount, int occurrenceCount);

    [LoggerMessage(
        EventId = 3207,
        Level = LogLevel.Information,
        Message = "Jobs fallback service resumed because the node rejoined coordination membership as {Owner}."
    )]
    internal static partial void LogJobsFallbackResumedOnRejoin(this ILogger logger, string owner);

    [LoggerMessage(
        EventId = 3208,
        Level = LogLevel.Warning,
        Message = "The workflow retention sweep failed; expired workflows stay until it runs again in {FallbackPeriod}."
    )]
    internal static partial void LogJobsWorkflowRetentionSweepFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan fallbackPeriod
    );

    [LoggerMessage(
        EventId = 3209,
        Level = LogLevel.Information,
        Message = "Deleted expired workflows past their retention window: {WorkflowCount} workflows."
    )]
    internal static partial void LogJobsWorkflowRetentionSwept(this ILogger logger, int workflowCount);

    [LoggerMessage(
        EventId = 3247,
        Level = LogLevel.Warning,
        Message = "The expired-key sweep failed; expired idempotency reservations and signal keys stay until it runs "
            + "again in {FallbackPeriod}."
    )]
    internal static partial void LogJobsExpiredKeySweepFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan fallbackPeriod
    );

    [LoggerMessage(
        EventId = 3248,
        Level = LogLevel.Warning,
        Message = "The stalled-run sweep failed; runs whose lease lapsed are not reclaimed until it runs again in "
            + "{FallbackPeriod}."
    )]
    internal static partial void LogJobsStallSweepFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan fallbackPeriod
    );

    [LoggerMessage(
        EventId = 3249,
        Level = LogLevel.Warning,
        Message = "The orphaned-owner sweep failed; runs a departed node still owns are not reclaimed until it runs "
            + "again in {SweepInterval}."
    )]
    internal static partial void LogJobsOrphanSweepFailed(
        this ILogger logger,
        Exception exception,
        TimeSpan sweepInterval
    );
}
