// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Headless.Context;
using Headless.Hosting;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.MultiTenancy;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs;

internal sealed class JobsExecutionTaskHandler
{
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IJobsInstrumentation _jobsInstrumentation;
    private readonly IInternalJobManager _internalJobsManager;
    private readonly JobFunctionRegistry _functionRegistry;
    private readonly JobsExecutionCancellationRegistry _cancellationRegistry;
    private readonly ILogger<JobsExecutionTaskHandler> _logger;

    // Masks the failure text a run stores, which outlives the process and the dashboard shows; null when the app
    // registers no text redaction.
    private readonly ILogTextMasker? _textMasker;

    // #316 sliding lease: cadence at which a running job renews its own lease (≈ LeaseDuration/3 by default).
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _leaseRenewalInterval;
    private readonly TimeSpan _cancellationObservationInterval;
    private readonly TimeSpan _progressReportInterval;
    private readonly TimeSpan _cancelledCleanupGrace;
    private readonly int _maxJobValueBytes;
    private readonly JobsRequestSerializationOptions _serializationOptions;
    private readonly IJobsExecutionLifecycleHook? _lifecycleHook;
    private readonly JobsRetryOptions _retryOptions;
    private readonly JobsRetryPipeline _retryPipeline;

    // #278: used to re-establish the job's tenant scope around consumer failure callbacks (exception observer,
    // exhausted callback, cancellation handler), which run after the handler's own tenant scope has unwound. Null in
    // the unit path and in standalone hosts without tenancy; AddHeadlessJobs registers the NullCurrentTenant fallback,
    // so DI injection is safe. A null tenant on the job (system scope) or a null accessor here is a no-op.
    private readonly ICurrentTenant? _currentTenant;
    private readonly bool _propagateTenant;
    private readonly JobsMetrics _metrics;
    private readonly JobsFunctionTagBound _functionTags;

    // The pool whose graceful drain this handler honors: a run that has not invoked its function yet hands its row
    // back instead of starting while the pool drains. Null where no pool drives the handler.
    private readonly JobsTaskScheduler? _taskScheduler;

    // The node's live identity. A run starts only while it is known, and its loss cancels the run as lease loss. Null
    // where no identity is registered, which behaves as an identity that is always known and never lost.
    private readonly IJobsOwnerIdentity? _ownerIdentity;

    private readonly JobsLeaseLossLogLimiter _leaseLossLog;
    private readonly JobsLeaseLossLogLimiter _renewalRetryLog;

#pragma warning disable IDE0290 // Fix makes the code worse: a primary constructor would capture fourteen dependencies and spread the derived lease and retry state across field initializers.
    public JobsExecutionTaskHandler(
#pragma warning restore IDE0290
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        IJobsInstrumentation jobsInstrumentation,
        IInternalJobManager internalJobsManager,
        JobFunctionRegistry functionRegistry,
        JobsExecutionCancellationRegistry cancellationRegistry,
        SchedulerOptionsBuilder schedulerOptions,
        ILogger<JobsExecutionTaskHandler> logger,
        JobsFunctionTagBound functionTags,
        JobsRetryOptions? retryOptions = null,
        ICurrentTenant? currentTenant = null,
        IOptions<JobsTenancyOptions>? tenancyOptions = null,
        JobsTaskScheduler? taskScheduler = null,
        IJobsOwnerIdentity? ownerIdentity = null,
        ILogTextMasker? textMasker = null
    )
    {
        _textMasker = textMasker;
        _propagateTenant = tenancyOptions?.Value.PropagateTenant ?? false;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _jobsInstrumentation = jobsInstrumentation;
        _internalJobsManager = internalJobsManager;
        _functionRegistry = functionRegistry;
        _cancellationRegistry = cancellationRegistry;
        _logger = logger;
        _currentTenant = currentTenant;
        _leaseDuration = schedulerOptions.LeaseDuration;
        _leaseRenewalInterval = schedulerOptions.ResolveLeaseRenewalInterval();
        _cancellationObservationInterval = schedulerOptions.ResolveCancellationObservationInterval();
        _progressReportInterval = schedulerOptions.ProgressReportInterval;
        _cancelledCleanupGrace =
            schedulerOptions.ShutdownTimeout > JobContract.MaxExecutionTimeout
                ? JobContract.MaxExecutionTimeout
                : schedulerOptions.ShutdownTimeout;
        _maxJobValueBytes = schedulerOptions.MaxJobValueBytes;
        _serializationOptions = serviceProvider.GetService<JobsRequestSerializationOptions>()
            ?? JobsRequestSerializationOptions.Default;
        _lifecycleHook = serviceProvider.GetService<IJobsExecutionLifecycleHook>();
        _retryOptions = retryOptions ?? new JobsRetryOptions();
        _retryPipeline = new JobsRetryPipeline(functionRegistry, timeProvider, logger, _lifecycleHook);
        _metrics = serviceProvider.GetService<JobsMetrics>() ?? JobsMetrics.Default;
        _functionTags = functionTags;
        _taskScheduler = taskScheduler;
        _ownerIdentity = ownerIdentity;
        _leaseLossLog = new JobsLeaseLossLogLimiter(timeProvider, JobsLeaseLossLogLimiter.DefaultWindow);
        _renewalRetryLog = new JobsLeaseLossLogLimiter(timeProvider, JobsLeaseLossLogLimiter.DefaultWindow);
    }

    private static TimeSpan _Lateness(DateTimeOffset scheduledFor, DateTimeOffset startedAt)
    {
        var lateness = startedAt - scheduledFor;

        return lateness < TimeSpan.Zero ? TimeSpan.Zero : lateness;
    }

    public Task ExecuteTaskAsync(JobExecutionState context, bool isDue, CancellationToken cancellationToken = default)
    {
        return _ExecuteTaskAsync(context, isDue, isChild: false, runNow: false, cancellationToken);
    }

    /// <summary>
    /// Runs a row dispatched the moment it was written (an immediate enqueue or a dashboard run-now), so its queue lag
    /// is reported apart from the lag of a row the scheduler picked up when it fell due.
    /// </summary>
    public Task ExecuteImmediateTaskAsync(JobExecutionState context, CancellationToken cancellationToken = default)
    {
        return _ExecuteTaskAsync(context, isDue: false, isChild: false, runNow: true, cancellationToken);
    }

    private async Task _ExecuteTaskAsync(
        JobExecutionState context,
        bool isDue,
        bool isChild,
        bool runNow,
        CancellationToken cancellationToken
    )
    {
        var trackingExecution = true;
        _lifecycleHook?.OnExecutionStarted(context.JobId);
        try
        {
            if (context.Type == JobType.CronJobOccurrence)
            {
                await _RunContextFunctionAsync(context, isDue, runNow, cancellationToken, isChild)
                    .ConfigureAwait(false);
                return;
            }

            if (JobContract.IsWorkflowCompletionFunction(context.FunctionName))
            {
                await _RunWorkflowCompletionAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (JobContract.IsWorkflowWaitFunction(context.FunctionName))
            {
                await _RunWorkflowWaitAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (context.TimeJobChildren.Count == 0)
            {
                // Childless jobs are the common case, so they buffer nothing: no sibling lists, no Task.WhenAll over a
                // single task, and no deferred-children pass — only the timed-child reconcile below still applies.
                await _RunContextFunctionAsync(context, isDue, runNow, cancellationToken, isChild)
                    .ConfigureAwait(false);
            }
            else
            {
                // A root the drain hands back never runs, so neither does any child: the next owner re-runs the tree.
                if (_IsDraining(isChild))
                {
                    await _ReleaseForDrainAsync(context).ConfigureAwait(false);
                    return;
                }

                // The children that run alongside the parent wait until the parent commits to invoking its handler: a root
                // can still be handed back before that (a drain, a lost lease, unknown membership, an unregistered function
                // or contract version), and a child that ran meanwhile would run again under the next owner. Only a root
                // can be handed back, so a child's own children need no such wait.
                var parentStart = isChild
                    ? null
                    : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var tasks = new List<Task>(context.TimeJobChildren.Count + 1);
                var parent = _RunContextFunctionAsync(context, isDue, runNow, cancellationToken, isChild, parentStart);
                tasks.Add(parent);
                try
                {
                    foreach (var child in context.TimeJobChildren)
                    {
                        if (child.RunCondition == RunCondition.InProgress)
                        {
                            tasks.Add(
                                _RunAlongsideParentAsync(child, parentStart?.Task, isDue, runNow, cancellationToken)
                            );
                        }
                    }

                    await parent.ConfigureAwait(false);

                    // A fenced or nonterminal parent leaves its children for recovery. Once the parent's terminal write
                    // lands, it no longer renews waiting children's leases. Evaluate them while alongside work continues.
                    if (!_ParentReachedTerminalStatus(context))
                    {
                        return;
                    }

                    var childrenToSkip = new List<JobExecutionState>(context.TimeJobChildren.Count);
                    var alongsideMayRun = parentStart is null || await parentStart.Task.ConfigureAwait(false);
                    foreach (var child in context.TimeJobChildren)
                    {
                        // A root that settled without invoking its handler never released its alongside children.
                        // Include them in the skip so their subtrees are settled under the current claim.
                        if (child.RunCondition == RunCondition.InProgress && alongsideMayRun)
                        {
                            continue;
                        }

                        if (_ShouldRunChild(child, context))
                        {
                            tasks.Add(_RunChildWithLifecycleAsync(child, isDue, runNow, cancellationToken));
                        }
                        else
                        {
                            _SkipChild(child, context, childrenToSkip);
                        }
                    }

                    // Bulk update skipped children under CancellationToken.None, matching the parent's terminal write:
                    // host stop cancelling the execution token after the parent committed must not abort the skip write.
                    if (childrenToSkip.Count > 0)
                    {
                        await _internalJobsManager
                            .UpdateSkipTimeJobsWithUnifiedContextAsync([.. childrenToSkip], CancellationToken.None)
                            .ConfigureAwait(false);

                        // A skipped child never invoked its handler: it counts as an outcome without a duration sample.
                        foreach (var skipped in childrenToSkip)
                        {
                            _metrics.ExecutionCompleted(
                                _functionTags,
                                skipped.FunctionName,
                                JobStatus.Skipped,
                                error: null,
                                duration: null
                            );
                        }
                    }
                }
                finally
                {
                    if (tasks.Count > 1)
                    {
                        // Parent's own work is done while awaiting child tasks (which track their own lifecycle IDs).
                        trackingExecution = false;
                        _lifecycleHook?.OnExecutionFinished(context.JobId);
                    }

                    try
                    {
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!trackingExecution)
                        {
                            _lifecycleHook?.OnExecutionStarted(context.JobId);
                            trackingExecution = true;
                        }
                    }
                }
            }

            // Once the parent's terminal write has COMMITTED and is unfenced (LeaseLost guards a reclaimed row),
            // reconcile its TIMED children — excluded from the in-tree hydration and claimed independently — so a matching
            // one is released (past-due re-stamped, scheduler woken) and a non-matching one is skipped with its subtree.
            // Runs AFTER the non-timed deferred children above and is best-effort: the reconcile is a recoverable
            // side-effect (the poll-time safety net and set-based sweep reconcile any miss), so a failure here must NEVER
            // strand the already-claimed non-timed children that were just processed. CancellationToken.None mirrors the
            // terminal-write discipline so this post-commit step still runs on host stop.
            if (_ParentReachedTerminalStatus(context))
            {
                try
                {
                    await _internalJobsManager
                        .ApplyParentTerminalRunConditionsAsync(context.JobId, CancellationToken.None)
                        .ConfigureAwait(false);

                    // A branch's terminal write may complete its group: releasing the join now spares it the wait for the
                    // next fallback claim. The release re-checks the group, so a branch that is not the last one releases
                    // nothing.
                    if (context is { JoinId: not null, ParentId: { } fanOutId })
                    {
                        await _internalJobsManager
                            .ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    // After a workflow member's terminal write and any join release, re-stamp a ready completion row so
                    // the workflow finalizes promptly instead of waiting for the overdue fallback interval.
                    if (context.WorkflowId is { } workflowId)
                    {
                        await _internalJobsManager
                            .ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogTimedChildReconcileFailed(exception, context.JobId, context.FunctionName);
                }
            }
        }
        finally
        {
            if (trackingExecution)
            {
                _lifecycleHook?.OnExecutionFinished(context.JobId);
            }
        }
    }

    // A terminal outcome counts once the store holds it. A write that matched no row lost the row to a reclaim, whose
    // status stands, so it counts as a rejected completion instead and the run's exit records the lease loss.
    private void _RecordTerminalWrite(
        JobExecutionState context,
        int affected,
        JobStatus status,
        Exception? error,
        TimeSpan? duration
    )
    {
        if (affected > 0)
        {
            _metrics.ExecutionCompleted(_functionTags, context.FunctionName, status, error, duration);
        }
        else
        {
            _metrics.CompletionRejected(_functionTags, context.FunctionName, status);
        }
    }

    // A parent may drive child processing only when it reached a real terminal status. A lease-lost / host-stop /
    // fenced-out parent returns with the row still non-terminal (InProgress) for the reclaim sweep; treating that as a
    // terminal state would wrongly Skip its whole subtree. LeaseLost is the transient runtime flag the renewal loop
    // raises on loss; a lease-lost row never carries a terminal status, but the flag is checked explicitly for clarity.
    private static bool _ParentReachedTerminalStatus(JobExecutionState context)
    {
        return !context.LeaseLost && !context.SettledWithWorkflow && ChainRunConditionRules.IsTerminal(context.Status);
    }

    private void _SkipChild(JobExecutionState child, JobExecutionState parent, List<JobExecutionState> childrenToSkip)
    {
        var isDecisionMismatch = child.RunCondition == RunCondition.OnDecision;
        var directReason = isDecisionMismatch
            ? ChainRunConditionRules.DecisionPathNotSelectedReason
            : ChainRunConditionRules.RunConditionMismatchReason;
        var cascadeReason = isDecisionMismatch
            ? ChainRunConditionRules.DecisionDescendantSkippedReason
            : ChainRunConditionRules.AncestorSkippedReason;

        _jobsInstrumentation.LogJobSkipped(
            child.JobId,
            child.FunctionName,
            $"Condition {child.RunCondition} not met (Parent status: {parent.Status})"
        );
        child.ParentId = parent.JobId;
        child.ExceptionDetails = directReason;
        childrenToSkip.Add(child);
        _GatherDescendantsToSkip(child, cascadeReason, childrenToSkip);
    }

    // A root that never commits to invoking its handler leaves its alongside children idle under the claim.
    private async Task _RunAlongsideParentAsync(
        JobExecutionState child,
        Task<bool>? parentStart,
        bool isDue,
        bool runNow,
        CancellationToken cancellationToken
    )
    {
        _lifecycleHook?.OnExecutionStarted(child.JobId);
        try
        {
            if (parentStart is null || await parentStart.ConfigureAwait(false))
            {
                await _SafeRecursiveExecution(child, isDue, runNow, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleHook?.OnExecutionFinished(child.JobId);
        }
    }

    private async Task _RunChildWithLifecycleAsync(
        JobExecutionState child,
        bool isDue,
        bool runNow,
        CancellationToken cancellationToken
    )
    {
        _lifecycleHook?.OnExecutionStarted(child.JobId);
        try
        {
            await _SafeRecursiveExecution(child, isDue, runNow, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleHook?.OnExecutionFinished(child.JobId);
        }
    }

    // parentStart, when given, learns whether the children running alongside this run may start: true once the run
    // passes its last drain check and commits to invoking the handler, false on every exit before that.
    private async Task _RunContextFunctionAsync(
        JobExecutionState context,
        bool isDue,
        bool runNow,
        CancellationToken cancellationToken,
        bool isChild = false,
        TaskCompletionSource<bool>? parentStart = null
    )
    {
        try
        {
            await _RunContextFunctionCoreAsync(context, isDue, runNow, isChild, parentStart, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            parentStart?.TrySetResult(false);

            // Several paths flag the loss (renewal, membership, a missing row, a refused write), and some flag it
            // twice, so the run records it once here, on its way out.
            if (context.LeaseLost)
            {
                _metrics.LeaseLost(_functionTags, context.FunctionName, context.LeaseLossReason);
            }
        }
    }

    private async Task _RunContextFunctionCoreAsync(
        JobExecutionState context,
        bool isDue,
        bool runNow,
        bool isChild,
        TaskCompletionSource<bool>? parentStart,
        CancellationToken cancellationToken
    )
    {
        // Each run is its own trace, linked to the span that scheduled it, so it must not inherit whatever is ambient
        // here: the poll loop's span, the dispatching request on an immediate run, or a chain parent's execution span.
        // This method is async, so clearing the ambient span here does not leak into the caller's context.
        Activity.Current = null;
        using var jobActivity = _jobsInstrumentation.StartJobActivity(_GetActivityName(context.Type), context);

        // Add additional tags to the activity
        jobActivity?.SetTag("headless.job.is_due", isDue);
        jobActivity?.SetTag("headless.job.is_child", isChild);

        // A run the pool dequeued after a graceful stop began never starts: its row goes back uncharged before any
        // lease renewal, which a draining node must not extend, and before its token, which the stop may already
        // have cancelled, is consulted.
        if (_IsDraining(isChild))
        {
            parentStart?.TrySetResult(false);
            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
            return;
        }

        _jobsInstrumentation.LogJobStarted(context.JobId, context.FunctionName, _GetJobTypeName(context.Type));

        context.SetProperty(x => x.Status, JobStatus.InProgress);

        // A chain child's start is its first write on its own row. A refused start means the row is no longer this
        // claim's to start (cancelled, released, reclaimed, or already running), so the child must not run on it.
        if (
            isChild
            && await _internalJobsManager.UpdateTickerAsync(context, cancellationToken).ConfigureAwait(false) == 0
        )
        {
            context.MarkLeaseLost(JobsLeaseLossReason.StartRejected);
            _logger.LogJobLeaseLostBeforeExecution(context.JobId, context.FunctionName);
            return;
        }

        // The start is written now: by the claim for a root run, above for a chain child. Left in the change set, it
        // would ride on the run's next write, and a write that sets InProgress is a start the store refuses on a row
        // already running, so an in-process retry would read as a lost lease.
        context.ResetUpdateProps();

        // Read before the call: the store starts the lease somewhere inside it, never earlier.
        var leaseConfirmedAt = _timeProvider.GetTimestamp();
        var leaseVerification = await _VerifyLeaseBeforeExecutionAsync(context, isChild, cancellationToken)
            .ConfigureAwait(false);
        if (!leaseVerification.Verified)
        {
            return;
        }

        if (
            leaseVerification.DeadlineExpired
            && context.WorkflowId is not null
            && !context.IsCompensationJob
            && !JobContract.IsReservedWorkflowFunction(context.FunctionName)
        )
        {
            parentStart?.TrySetResult(false);
            Guid[] settledIds;
            try
            {
                settledIds = await _internalJobsManager
                    .SettleDeadlineExpiredMemberAsync(context, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                context.MarkLeaseLost(JobsLeaseLossReason.RenewalFailed);
                _LogLeaseLost(context, JobsLeaseLossReason.RenewalFailed, exception);
                return;
            }

            if (Array.IndexOf(settledIds, context.JobId) >= 0)
            {
                context.SettledWithWorkflow = true;
                context.Status = JobStatus.Cancelled;
                jobActivity?.SetTag("headless.job.final_status", nameof(JobStatus.Cancelled));
                _jobsInstrumentation.LogJobCancelled(
                    context.JobId,
                    context.FunctionName,
                    "Workflow deadline elapsed before step execution started."
                );
                _metrics.ExecutionCompleted(
                    _functionTags,
                    context.FunctionName,
                    JobStatus.Cancelled,
                    error: null,
                    duration: null
                );
            }
            else
            {
                context.MarkLeaseLost(JobsLeaseLossReason.RenewalUnmatched);
            }

            return;
        }

        // A workflow deadline and a requested cancellation each end the run their own way, so lateness yields to both.
        if (leaseVerification.LatenessExpired && !leaseVerification.CancellationRequested)
        {
            parentStart?.TrySetResult(false);
            await _SettleLateJobAsync(context, jobActivity).ConfigureAwait(false);
            return;
        }

        var stopWatch = new Stopwatch();
#pragma warning disable CA2000 // Disposed on every exit path below, after StopRenewalAsync stops the renewal loop that uses it.
        var cancellationTokenSource = new CancellationTokenSource();
#pragma warning restore CA2000

        // IMPORTANT: Register the job FIRST, before creating the skip-if-already-running callback
        // This ensures the current occurrence is properly tracked when the callback checks for siblings
        var cancellationRegistration = _cancellationRegistry.Register(cancellationTokenSource, context);
        await using var runTokenRegistration = cancellationToken.Register(() =>
            _SignalRunTokenCancelled(context, cancellationRegistration)
        );
        await using var membershipLossRegistration = _ClaimLostToken(context)
            .Register(() => _SignalMembershipLoss(context, cancellationRegistration));

        // Observational: how late this run actually started. Clamped at zero because a run can be observed to
        // start fractionally BEFORE its scheduled instant when the store's clock and this node's differ by a few
        // milliseconds, and no consumer expects negative lateness. For a recovery run this measures from the
        // first unaccounted-for missed instant, so it spans the unresolved outage rather than the dispatch delay.
        var queueLateness = _Lateness(context.ScheduledAt, _timeProvider.GetUtcNow());

        // A recovery run's lateness spans the outage, so it is kept apart from ordinary scheduling lag.
        _metrics.QueueLag(
            queueLateness,
            context.RecoveredFrom is not null ? JobsMetrics.TriggerRecovery
                : runNow ? JobsMetrics.TriggerRunNow
                : JobsMetrics.TriggerScheduled
        );

        // One reporter per claim, so a report survives every in-process retry; beginCompletionAsync hands its unwritten
        // value to the terminal write, and releaseExecutionAsync stops it on every other exit.
        await using var progressReporter = new JobProgressReporter(
            context,
            _internalJobsManager,
            _timeProvider,
            _progressReportInterval,
            () => executionOwnsRegistration(),
            _logger,
            _lifecycleHook
        );
        JobAttemptState? lastAttemptState = null;

        // #316 sliding lease: renew this job's lease on a cadence for the whole execution (every retry attempt and
        // backoff wait). A renewal affecting 0 rows means the lease was lost (reclaimed / owner changed /
        // terminalized); the loop then cancels cancellationTokenSource, cancelling the running job.
        using var renewalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewalTask = _RenewLeaseLoopAsync(context, cancellationRegistration, leaseConfirmedAt, renewalCts.Token);
        var renewalStopped = false;

        async Task stopRenewalAsync()
        {
            if (renewalStopped)
            {
                return;
            }

            renewalStopped = true;
            // StopRenewalAsync is a local function invoked on each exit path before `using var renewalCts` disposes
            // at method end, so renewalCts is never disposed when this runs.
            // ReSharper disable once AccessToDisposedClosure
            await renewalCts.CancelAsync().ConfigureAwait(false);
#pragma warning disable ERP022 // Teardown faults must not fail the job; renewalTask was started here and is awaited to bound its lifetime.
            try
            {
                await renewalTask.ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
#pragma warning restore ERP022
        }

        CancellationTokenSource? observationCts = null;
        var observationTask = Task.CompletedTask;
        var observationStopped = false;

        async Task stopObservationAsync()
        {
            if (observationStopped)
            {
                return;
            }

            observationStopped = true;
            if (observationCts is null)
            {
                return;
            }

            await observationCts.CancelAsync().ConfigureAwait(false);
#pragma warning disable ERP022 // Teardown is bounded to the locally owned observer task.
            try
            {
                await observationTask.ConfigureAwait(false);
            }
            catch
            {
                // The observer logs store failures itself; teardown must not replace the execution outcome.
            }
#pragma warning restore ERP022
        }

        var executionReleased = false;

        async Task releaseExecutionAsync()
        {
            if (executionReleased)
            {
                return;
            }

            executionReleased = true;
            await stopObservationAsync().ConfigureAwait(false);
            await stopRenewalAsync().ConfigureAwait(false);
            // A non-terminal exit (lease loss, host shutdown) leaves the row to recovery; its unwritten report is dropped.
            await progressReporter.StopAsync().ConfigureAwait(false);
            _cancellationRegistry.TryRemove(cancellationRegistration);
            _lifecycleHook?.OnRetryDelayCompleted(context.JobId);
            lastAttemptState?.Dispose();
            lastAttemptState = null;
            cancellationTokenSource.Dispose();
            observationCts?.Dispose();
        }

        bool executionOwnsRegistration() =>
            !context.LeaseLost
            && cancellationRegistration.Cause != JobsExecutionCancellationCause.LeaseLost
            && _cancellationRegistry.IsCurrent(cancellationRegistration);

        async Task<bool> beginCompletionAsync()
        {
            await stopObservationAsync().ConfigureAwait(false);
            await stopRenewalAsync().ConfigureAwait(false);
            // The final report rides on the terminal write instead of costing a round-trip of its own.
            if (await progressReporter.StopAsync().ConfigureAwait(false) is { } unwrittenProgress)
            {
                context.SetProperty(x => x.Progress, unwrittenProgress);
            }

            return _cancellationRegistry.TryBeginCompletion(cancellationRegistration);
        }

        // Set while the run waits between attempts: the wait and the monotonic instant it began. A stop persists only
        // what the wait still owes, which the store adds to its own clock, so neither this node's wall-clock skew nor a
        // wall-clock step during the wait moves the next attempt.
        TimeSpan? plannedRetryDelay = null;
        long plannedRetryFrom = 0;

        // A graceful stop is not an attempt the job used up: these two exits hand the row back without charging its
        // retry budget, under CancellationToken.None so the write lands even after the stop token fired.
        async Task releaseForDrainAsync()
        {
            parentStart?.TrySetResult(false);
            if (!await beginCompletionAsync().ConfigureAwait(false))
            {
                return;
            }

            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
        }

        async Task settleInterruptedAsync()
        {
            if (!await beginCompletionAsync().ConfigureAwait(false))
            {
                return;
            }

            // Only a time job owns its due instant; an occurrence's scheduled time identifies it.
            TimeSpan? retryAfter = null;
            if (context.Type == JobType.TimeJob && plannedRetryDelay is { } delay)
            {
                var owed = delay - _timeProvider.GetElapsedTime(plannedRetryFrom);
                retryAfter = owed > TimeSpan.Zero ? owed : TimeSpan.Zero;
            }

            var settled = await _TryShutdownWriteAsync(context, () =>
                    _internalJobsManager.SettleInterruptedAsync(context, retryAfter, CancellationToken.None)
                )
                .ConfigureAwait(false);

            if (settled)
            {
                _logger.LogJobSettledOnShutdown(context.JobId, context.FunctionName);
            }
        }

        try
        {
            if (context.Type == JobType.TimeJob)
            {
                // Durable cancellation was already read atomically by the pre-execution lease renewal statement above,
                // avoiding a separate IsTimeJobCancellationRequestedAsync round-trip on every TimeJob start.
                if (leaseVerification.CancellationRequested)
                {
                    _cancellationRegistry.TrySignalDurableCancellation(cancellationRegistration);
                }
                // Durable cancellation is read in the lease renewal statement on every renewal tick, so a separate
                // observation loop is only needed when the configured observation interval is shorter than renewal.
                else if (_cancellationObservationInterval < _leaseRenewalInterval)
                {
#pragma warning disable CA2000 // Disposed by releaseExecutionAsync in the enclosing finally block.
                    observationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
#pragma warning restore CA2000
                    observationTask = _ObserveDurableCancellationLoopAsync(
                        context,
                        cancellationRegistration,
                        observationCts.Token
                    );
                }
            }

            if (!executionOwnsRegistration())
            {
                return;
            }

            // A claimed row whose function is absent from THIS node's registry (rolling deploy where the
            // enqueuing node runs a newer build, or a function removed while rows referencing it remain)
            // previously reached a null delegate and retried the NullReferenceException through the whole budget
            // while holding a worker slot. Release the row instead of failing it: a node that HAS the
            // registration can claim and run it — a local registry gap must not poison the job.
            if (
                _functionRegistry.Descriptors.TryGetValue(context.FunctionName, out var registeredContract)
                && !string.Equals(context.ContractVersion, registeredContract.ContractVersion, StringComparison.Ordinal)
            )
            {
                context.ContractVersionError =
                    $"Unsupported stored Jobs contract '{context.FunctionName}' version '{context.ContractVersion}'; this node registers '{registeredContract.ContractVersion}'. Request was not deserialized.";
                context.CachedDelegate = null!;
            }

            if (context.ContractVersionError is not null)
            {
                if (!await beginCompletionAsync().ConfigureAwait(false))
                {
                    return;
                }

                // Clear the completing registration before the Idle/backoff write makes the row claimable again.
                _cancellationRegistry.TryRemove(cancellationRegistration);

                // Registry versions can differ during a rolling deploy. Preserve the stored intent and retry budget
                // so a compatible node can execute; a version absent from every node requires operator action.
                _logger.LogJobContractVersionNotRegisteredOnNode(context.JobId, context.ContractVersionError);
                jobActivity?.SetTag("headless.job.contract_version_error", context.ContractVersionError);
                if (context.WorkflowId is not null && !JobContract.IsReservedWorkflowFunction(context.FunctionName))
                {
                    var backedOff = await _internalJobsManager
                        .BackoffIncompatibleWorkflowMemberAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!backedOff)
                    {
                        await _TrySettleRefusedWriteAsCancelledAsync(
                                context,
                                "Job was cancelled before a compatible node could execute it.",
                                jobActivity,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    await _ReleaseUnregisteredExecutionAsync(
                            context,
                            "Job was cancelled before a compatible node could execute it.",
                            jobActivity,
                            stopRenewalAsync
                        )
                        .ConfigureAwait(false);
                }

                context.ResetUpdateProps();
                return;
            }

            if (context.CachedDelegate is null)
            {
                if (!await beginCompletionAsync().ConfigureAwait(false))
                {
                    return;
                }

                // Clear the completing registration before the Idle/backoff write makes the row claimable again.
                _cancellationRegistry.TryRemove(cancellationRegistration);

                _logger.LogJobFunctionNotRegisteredOnNode(context.JobId, context.FunctionName);
                if (context.WorkflowId is not null && !JobContract.IsReservedWorkflowFunction(context.FunctionName))
                {
                    var backedOff = await _internalJobsManager
                        .BackoffIncompatibleWorkflowMemberAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!backedOff)
                    {
                        await _TrySettleRefusedWriteAsCancelledAsync(
                                context,
                                "Job was cancelled before a node with its handler could execute it.",
                                jobActivity,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    await _ReleaseUnregisteredExecutionAsync(
                            context,
                            "Job was cancelled before a node with its handler could execute it.",
                            jobActivity,
                            stopRenewalAsync
                        )
                        .ConfigureAwait(false);
                }

                context.ResetUpdateProps();
                return;
            }

            // A join may run only once every branch is terminal. The claim gate checks that, but a claim path that
            // cannot pin its plan, or a branch requeued after the claim, can still hand over a join too early, so the
            // run reads its branches before it decides anything. Reads first, then one write at most.
            if (context.Type == JobType.TimeJob && context.JoinPolicy is { } joinPolicy)
            {
                JobJoinBranch[] branches;
                bool? joinCancelRequested;
                try
                {
                    branches = await _internalJobsManager
                        .GetJoinBranchesAsync(context.JobId, cancellationToken)
                        .ConfigureAwait(false);
                    // Read after the branches, so a cancel requested while they were read still wins.
                    joinCancelRequested = await _internalJobsManager
                        .IsTimeJobCancellationRequestedAsync(context.JobId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (_IsDraining(isChild))
                    {
                        await releaseForDrainAsync().ConfigureAwait(false);
                    }

                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogJoinBranchReadFailed(exception, context.JobId, context.FunctionName);
                    return;
                }

                if (joinCancelRequested is null)
                {
                    context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                    _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                    _logger.LogJobLeaseLostBeforeExecution(context.JobId, context.FunctionName);
                    return;
                }

                if (joinCancelRequested.Value)
                {
                    if (!await beginCompletionAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    var joinCancelledAt = _timeProvider.GetUtcNow();
                    const string joinCancelledReason = "Durable cancellation requested before the join ran.";
                    context
                        .SetProperty(x => x.Status, JobStatus.Cancelled)
                        .SetProperty(x => x.ExecutedAt, joinCancelledAt)
                        .SetProperty(x => x.ElapsedMilliseconds, 0L)
                        .SetProperty(x => x.ExceptionDetails, joinCancelledReason)
                        .SetProperty(
                            x => x.AttemptEnd,
                            new JobAttemptEnd
                            {
                                Outcome = JobAttemptOutcome.Cancelled,
                                EndedAt = joinCancelledAt,
                                ExceptionMessage = joinCancelledReason,
                            }
                        );
                    jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                    _jobsInstrumentation.LogJobCancelled(context.JobId, context.FunctionName, joinCancelledReason);
                    var joinCancelAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    _RecordTerminalWrite(context, joinCancelAffected, JobStatus.Cancelled, error: null, duration: null);
                    if (joinCancelAffected == 0)
                    {
                        context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                    }

                    return;
                }

                if (Array.Exists(branches, branch => !ChainRunConditionRules.IsTerminal(branch.Status)))
                {
                    // Not an attempt: the join goes back to wait, its retry budget untouched, and the release that
                    // follows its last branch's terminal write (or the fallback claim) brings it back.
                    if (!await beginCompletionAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    // Clear the completing registration before the Idle release write makes the join claimable again.
                    _cancellationRegistry.TryRemove(cancellationRegistration);

                    context.RequireNotCancelRequested = _IsWorkflowOrGroupMember(context);
                    context.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
                    _logger.LogJoinWaitingForBranches(context.JobId, context.FunctionName);
                    var joinReleaseAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    var refusedByCancel = false;
                    if (joinReleaseAffected == 0 && context.RequireNotCancelRequested)
                    {
                        refusedByCancel = await _TrySettleRefusedWriteAsCancelledAsync(
                                context,
                                "Durable cancellation requested while releasing join to wait.",
                                jobActivity,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                    }

                    context.RequireNotCancelRequested = false;
                    if (joinReleaseAffected == 0 && !refusedByCancel)
                    {
                        context.MarkLeaseLost(JobsLeaseLossReason.ReleaseUnmatched);
                    }

                    context.ResetUpdateProps();
                    return;
                }

                var failedBranches =
                    joinPolicy == JoinPolicy.AllSucceeded
                        ? Array.FindAll(branches, branch =>
                            branch.Status is not (JobStatus.Succeeded or JobStatus.DueDone)
                        )
                        : [];
                if (failedBranches.Length != 0)
                {
                    if (!await beginCompletionAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    var unmetJoin = new InvalidOperationException(
                        "The join did not run because not every branch succeeded: "
                            + string.Join(
                                ", ",
                                failedBranches.Select(branch => $"{branch.Function} ({branch.Id:D}) {branch.Status}")
                            )
                            + "."
                    );
                    var joinFailedAt = _timeProvider.GetUtcNow();
                    var joinFailedDetails = ExceptionDetailClassForSerialization.Serialize(unmetJoin, _textMasker);
                    context
                        .SetProperty(x => x.Status, JobStatus.Failed)
                        .SetProperty(x => x.ExecutedAt, joinFailedAt)
                        .SetProperty(x => x.ElapsedMilliseconds, 0L)
                        .SetProperty(x => x.ExceptionDetails, joinFailedDetails)
                        .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.JoinBranchesNotSucceeded)
                        .SetProperty(
                            x => x.AttemptEnd,
                            new JobAttemptEnd
                            {
                                Outcome = JobAttemptOutcome.Failed,
                                EndedAt = joinFailedAt,
                                ExceptionMessage = joinFailedDetails,
                                FailureFingerprint = JobFailureFingerprints.JoinBranchesNotSucceeded,
                            }
                        );
                    jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                    _logger.LogJoinBranchesNotSucceeded(context.JobId, context.FunctionName, failedBranches.Length);
                    context.RequireNotCancelRequested = _IsWorkflowOrGroupMember(context);
                    var joinFailedAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (joinFailedAffected > 0)
                    {
                        context.RequireNotCancelRequested = false;
                        _RecordTerminalWrite(context, joinFailedAffected, JobStatus.Failed, unmetJoin, duration: null);
                        await stopRenewalAsync().ConfigureAwait(false);
                        return;
                    }

                    if (
                        context.RequireNotCancelRequested
                        && await _TrySettleRefusedWriteAsCancelledAsync(
                                context,
                                "Join was cancelled before failing.",
                                jobActivity,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return;
                    }

                    context.RequireNotCancelRequested = false;
                    _RecordTerminalWrite(context, joinFailedAffected, JobStatus.Failed, unmetJoin, duration: null);
                    context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                    return;
                }
            }

            // Crash-recovery exhaustion gate: every InProgress reclaim (stalled lease or node death, Retry
            // policy) consumed one budget unit for the interrupted attempt, so a row can resume with a persisted
            // RetryCount past its budget. Terminalize it here WITHOUT invoking the handler — otherwise a handler
            // that reliably kills or wedges its host runs one more full attempt per lease cycle, forever.
            var crashRecoveryBudget = context.Retries;
            if (context.RetryCount > crashRecoveryBudget)
            {
                if (!await beginCompletionAsync().ConfigureAwait(false))
                {
                    return;
                }

                var exhaustedByRecovery = new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Retry budget exhausted by crash recovery: the persisted attempt count ({context.RetryCount}) "
                    )
                        + string.Create(
                            CultureInfo.InvariantCulture,
                            $"exceeds the retry budget ({crashRecoveryBudget}); the "
                        )
                        + "interrupted attempts were consumed by lease-lapse/node-death reclaims and the handler "
                        + "was not invoked again."
                );
                var exhaustedAt = _timeProvider.GetUtcNow();
                var exhaustedDetails = ExceptionDetailClassForSerialization.Serialize(exhaustedByRecovery, _textMasker);
                context
                    .SetProperty(x => x.Status, JobStatus.Failed)
                    .SetProperty(x => x.ExecutedAt, exhaustedAt)
                    .SetProperty(x => x.ElapsedMilliseconds, 0L)
                    .SetProperty(x => x.ExceptionDetails, exhaustedDetails)
                    // The exception above is built here and never thrown, so it has no frames to fingerprint: the
                    // cause gets its fixed fingerprint instead.
                    .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.RetryBudgetExhaustedByRecovery)
                    // The handler never ran, so the attempt that records why the run failed has no start.
                    .SetProperty(
                        x => x.AttemptEnd,
                        new JobAttemptEnd
                        {
                            Outcome = JobAttemptOutcome.Failed,
                            EndedAt = exhaustedAt,
                            ExceptionMessage = exhaustedDetails,
                            FailureFingerprint = JobFailureFingerprints.RetryBudgetExhaustedByRecovery,
                        }
                    );
                jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                jobActivity?.SetTag("headless.job.final_retry.count", context.RetryCount);
                _jobsInstrumentation.LogJobFailed(
                    context.JobId,
                    context.FunctionName,
                    exhaustedByRecovery,
                    context.RetryCount
                );
                context.RequireNotCancelRequested = _IsWorkflowOrGroupMember(context);
                var exhaustedAffected = await _internalJobsManager
                    .UpdateTickerAsync(context, CancellationToken.None)
                    .ConfigureAwait(false);
                if (exhaustedAffected > 0)
                {
                    context.RequireNotCancelRequested = false;
                    _RecordTerminalWrite(
                        context,
                        exhaustedAffected,
                        JobStatus.Failed,
                        exhaustedByRecovery,
                        duration: null
                    );
                    await stopRenewalAsync().ConfigureAwait(false);
                    _cancellationRegistry.TryRemove(cancellationRegistration);

                    // #278: run the exhausted callback under the job's tenant and culture scope.
                    using (_EnterTenantScope(context))
                    using (_EnterCultureScope(context))
                    {
                        await _InvokeOnExhaustedAsync(context, exhaustedByRecovery, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    var settledCancelled =
                        context.RequireNotCancelRequested
                        && await _TrySettleRefusedWriteAsCancelledAsync(
                                context,
                                "Durable cancellation requested before retry-budget exhaustion write.",
                                jobActivity,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                    context.RequireNotCancelRequested = false;

                    if (!settledCancelled)
                    {
                        _RecordTerminalWrite(
                            context,
                            exhaustedAffected,
                            JobStatus.Failed,
                            exhaustedByRecovery,
                            duration: null
                        );
                        // Fenced terminal write — leave children for reclaim, not local processing.
                        context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                    }
                }

                // Early return (same shape as TerminateExecution): the durable parent-terminal gate hands
                // matching children to the fallback sweep instead of in-line continuation processing.
                return;
            }

            // A run the pool queued before a graceful stop began must not start once the drain has: the drain waits
            // only for work that was already running. A chain child keeps running with its parent, because a released
            // non-timed child has no due instant any claim would pick it up by.
            if (_IsDraining(isChild))
            {
                await releaseForDrainAsync().ConfigureAwait(false);
                return;
            }

            // Past its last drain check the run is committed: the drain now waits for it, and its children with it.
            parentStart?.TrySetResult(true);

            Exception? lastException = null;
            var success = false;
            var handlerInvoked = false;
            var lastAttemptAbandoned = false;
            JobAttemptState.FatalFailure? lastFatalVerdict = null;
            // When the handler was last invoked: the start of the attempt the next closing write ends.
            DateTimeOffset? attemptStartedAt = null;
            var effectiveTimeout = _ResolveAttemptTimeout(context);

            JobAttemptEnd attemptEnd(
                JobAttemptOutcome outcome,
                DateTimeOffset endedAt,
                string? exceptionMessage = null,
                string? failureFingerprint = null
            ) =>
                new()
                {
                    Outcome = outcome,
                    StartedAt = attemptStartedAt,
                    EndedAt = endedAt,
                    ExceptionMessage = exceptionMessage,
                    FailureFingerprint = failureFingerprint,
                };

            // A persisted attempt count above zero means a reclaim charged the previous, interrupted attempt to the
            // row: this run is the attempt that replaces it.
            if (context.RetryCount > 0)
            {
                _metrics.RetryStarted(JobsMetrics.RetryKindRecovery);
            }

            // Only a standalone time job owns its due instant outright, so only it waits out a long retry delay in the
            // store: an occurrence's scheduled time identifies it, and a chain node's due time and claim belong to its
            // tree, which the root's run holds together.
            var canDefer =
                context.Type == JobType.TimeJob
                && !isChild
                && context.ParentId is null
                && context.TimeJobChildren.Count == 0;
            JobsRetryDeferral? deferral;

            try
            {
                deferral = await _retryPipeline
                    .ExecuteAsync(
                        context,
                        canDefer,
                        async (retryCount, attemptToken) =>
                        {
                            if (retryCount > 0)
                            {
                                _lifecycleHook?.OnRetryDelayCompleted(context.JobId);

                                // Each in-process retry of a compensation undo starts a fresh attempt lifetime on the
                                // store clock so earlier failed retries do not consume the next retry's AttemptTimeout.
                                if (context.IsCompensationJob)
                                {
                                    context.ResetAttemptStartedAt = true;
                                    int resetAffected;
                                    try
                                    {
                                        resetAffected = await _internalJobsManager
                                            .UpdateTickerAsync(context, attemptToken)
                                            .ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        context.ResetAttemptStartedAt = false;
                                    }

                                    if (resetAffected == 0)
                                    {
                                        context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                                        _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }

                                    var renewal = await _internalJobsManager
                                        .RenewLeaseAsync(context, attemptToken)
                                        .ConfigureAwait(false);
                                    if (!renewal.Renewed)
                                    {
                                        context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                                        _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }
                                }
                                else if (
                                    leaseVerification.HasWorkflowDeadline
                                    && context.WorkflowId is not null
                                    && !context.IsCompensationJob
                                    && !JobContract.IsReservedWorkflowFunction(context.FunctionName)
                                )
                                {
                                    var retryRenewal = await _TryRenewLeaseAsync(context, attemptToken)
                                        .ConfigureAwait(false);
                                    if (retryRenewal.Loss is { } loss)
                                    {
                                        context.MarkLeaseLost(loss);
                                        _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                        _LogLeaseLost(context, loss, retryRenewal.Error);
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }

                                    if (retryRenewal.DeadlineExpired)
                                    {
                                        await _SettleDeadlineExpiredDuringAttemptAsync(
                                                context,
                                                cancellationRegistration,
                                                jobActivity,
                                                "Workflow deadline elapsed during retry backoff."
                                            )
                                            .ConfigureAwait(false);
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }

                                    if (retryRenewal.CancellationRequested)
                                    {
                                        _cancellationRegistry.TrySignalDurableCancellation(cancellationRegistration);
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }
                                }
                            }

                            // Each attempt gets its own JobContext and JobAttemptState so a stale captured context
                            // cannot write checkpoints or step results after the attempt ends.
                            success = false;
                            lastAttemptAbandoned = false;
                            lastFatalVerdict = null;
                            plannedRetryDelay = null;
                            lastAttemptState?.Dispose();
                            lastAttemptState = null;

                            // Dedicated timeout-only CTS: cancelling it on execution timeout cancels both the handler
                            // token (via attemptLinkedCts) and any in-flight attempt-scoped writes in JobAttemptState,
                            // while host shutdown or durable cancellation of attemptToken alone still lets a handler
                            // save its final checkpoint with CancellationToken.None (matching the non-timed path).
                            CancellationTokenSource? timeoutOnlyCts = effectiveTimeout is not null
                                ? new CancellationTokenSource()
                                : null;
                            CancellationTokenSource? attemptLinkedCts = effectiveTimeout is not null
                                ? CancellationTokenSource.CreateLinkedTokenSource(attemptToken, timeoutOnlyCts!.Token)
                                : null;
                            var handlerToken = attemptLinkedCts?.Token ?? attemptToken;

                            var attemptState = new JobAttemptState(
                                context.JobId,
                                context.Type,
                                context.WorkflowId,
                                context.ClaimGeneration,
                                context.ResultName,
                                context.ResultVersion,
                                _maxJobValueBytes,
                                (value, declaredType) =>
                                    JobsValueSerialization.Serialize(
                                        value,
                                        declaredType,
                                        _serializationOptions,
                                        _maxJobValueBytes
                                    ),
                                onLeaseLost: () =>
                                {
                                    context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                                    _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                },
                                declaredDecisionPaths: context.DeclaredDecisionPaths,
                                isCompensationJob: context.IsCompensationJob,
                                onDeadlineExpired: () =>
                                    _cancellationRegistry.TrySignalDurableCancellation(cancellationRegistration),
                                attemptToken: timeoutOnlyCts?.Token ?? CancellationToken.None
                            );
                            lastAttemptState = attemptState;

                            var attemptContext = new JobContext
                            {
                                FunctionName = context.FunctionName,
                                ContractVersion = context.ContractVersion,
                                CorrelationId = context.CorrelationId,
                                CausationId = context.CausationId,
                                TenantId = context.TenantId,
                                Culture = context.Culture,
                                UICulture = context.UICulture,
                                Id = context.JobId,
                                Type = context.Type,
                                RetryCount = retryCount,
                                IsDue = isDue,
                                ScheduledFor = context.ScheduledAt,
                                RecoveredFrom = context.RecoveredFrom,
                                JoinPolicy = context.JoinPolicy,
                                WorkflowId = context.WorkflowId,
                                StepName = context.StepName,
                                ResultName = context.ResultName,
                                ResultVersion = context.ResultVersion,
                                DecisionPath = context.DecisionPath,
                                CompensationForStepId = context.CompensationForStepId,
                                Lateness = queueLateness,
                                ProgressSink = effectiveTimeout is not null
                                    ? new AttemptProgressSink(progressReporter, attemptState)
                                    : progressReporter,
                                AttemptState = attemptState,
                            };

                            jobActivity?.SetTag("headless.job.current_attempt", retryCount + 1);
                            handlerInvoked = true;
                            attemptStartedAt = _timeProvider.GetUtcNow();
                            try
                            {
                                await _OpenAttemptAsync(context, attemptStartedAt.Value, attemptToken)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                                attemptLinkedCts?.Dispose();
                                timeoutOnlyCts?.Dispose();
                                throw;
                            }

                            stopWatch.Start();
                            var armingRefused = false;
                            async Task<bool> armBeforeInvokeAsync(CancellationToken token)
                            {
                                if (!context.HasStaticCompensation || context.IsCompensationJob)
                                {
                                    return true;
                                }

                                if (attemptState.IsInvalidated)
                                {
                                    return false;
                                }

                                _lifecycleHook?.OnBeforeStaticCompensationArm(attemptContext);
                                var armOutcome = await _internalJobsManager
                                    .ArmStaticCompensationAsync(context, token)
                                    .ConfigureAwait(false);
                                if (attemptState.IsInvalidated)
                                {
                                    return false;
                                }

                                if (
                                    armOutcome
                                    is not (JobCompensationArmOutcome.Armed or JobCompensationArmOutcome.AlreadyArmed)
                                )
                                {
                                    if (!attemptState.TryInvalidate())
                                    {
                                        return false;
                                    }

                                    armingRefused = true;
                                    if (armOutcome == JobCompensationArmOutcome.DeadlineExpired)
                                    {
                                        await _SettleDeadlineExpiredDuringAttemptAsync(
                                                context,
                                                cancellationRegistration,
                                                jobActivity,
                                                "Workflow deadline elapsed before compensation arming."
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        var cancelRequested = await _internalJobsManager
                                            .IsTimeJobCancellationRequestedAsync(context.JobId, CancellationToken.None)
                                            .ConfigureAwait(false);
                                        if (cancelRequested == true)
                                        {
                                            _cancellationRegistry.TrySignalDurableCancellation(
                                                cancellationRegistration
                                            );
                                        }
                                        else
                                        {
                                            context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                                            _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                        }
                                    }

                                    throw new OperationCanceledException(cancellationTokenSource.Token);
                                }

                                _lifecycleHook?.OnAfterStaticCompensationArm(attemptContext);
                                return true;
                            }

                            async Task invokeAttemptInScopeAsync(AsyncServiceScope scope, CancellationToken token)
                            {
                                attemptContext.SetServiceScope(scope);
                                Result result;
                                if (_functionRegistry.Descriptors.TryGetValue(context.FunctionName, out var descriptor))
                                {
                                    async ValueTask<Result> terminal(CancellationToken innerToken)
                                    {
                                        if (!await armBeforeInvokeAsync(innerToken).ConfigureAwait(false))
                                        {
                                            // The refusal is recorded, and the attempt reads it once it unwinds.
                                            return Result.Success;
                                        }

                                        // Re-check after middleware and compensation arming so an attempt that timed
                                        // out before reaching the handler never invokes user code after settlement.
                                        innerToken.ThrowIfCancellationRequested();
                                        if (attemptState.IsInvalidated)
                                        {
                                            throw new OperationCanceledException(innerToken);
                                        }

                                        if (
                                            _lifecycleHook?.TryResolveHandlerOverride(attemptContext) is
                                            { } handlerOverride
                                        )
                                        {
                                            return await handlerOverride(attemptContext, innerToken)
                                                .ConfigureAwait(false);
                                        }

                                        return await context
                                            .CachedDelegate(scope.ServiceProvider, attemptContext, innerToken)
                                            .ConfigureAwait(false);
                                    }

                                    result = await _functionRegistry
                                        .Middleware.DispatchExecuteAsync(
                                            new(descriptor, context, attemptContext, retryCount, scope.ServiceProvider),
                                            terminal,
                                            token
                                        )
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    // Older generated assemblies can still supply a cached registration without descriptor
                                    // metadata. Preserve tenant restoration and durable arming even though this
                                    // compatibility path cannot use execute middleware.
                                    using (_EnterTenantScope(context))
                                    using (_EnterCultureScope(context))
                                    {
                                        result = Result.Success;
                                        if (await armBeforeInvokeAsync(token).ConfigureAwait(false))
                                        {
                                            token.ThrowIfCancellationRequested();
                                            if (attemptState.IsInvalidated)
                                            {
                                                throw new OperationCanceledException(token);
                                            }

                                            result = await context
                                                .CachedDelegate(scope.ServiceProvider, attemptContext, token)
                                                .ConfigureAwait(false);
                                        }
                                    }
                                }

                                // Thrown inside the scope, so the attempt unwinds and is recorded the way a thrown
                                // failure is.
                                if (result.TryGetError(out var error))
                                {
                                    throw _FailureOf(error, attemptState);
                                }
                            }

                            if (effectiveTimeout is not { } attemptTimeout)
                            {
                                try
                                {
                                    // The scope is part of the attempt: a scoped service can still fail its work when the
                                    // scope disposes (a unit of work that flushes on dispose), so the attempt succeeds only once
                                    // the scope has disposed. A failed dispose fails the attempt like any other failure.
                                    // The causal scopes wrap the service scope, so work a scoped service does when it
                                    // disposes (a unit of work that flushes an aggregate or an audit row) still joins the job.
                                    // The shared scope lets Messaging, domain events, and audit rows written by the job join
                                    // its correlation. A run with no stored correlation is its own root, as it is for the jobs
                                    // it schedules. The scheduler's trace id rides along because the run's own span starts a
                                    // new trace, so its log entries can still be found by the request that scheduled it.
                                    using var causalScope = JobCausalContext.Enter(attemptContext);
                                    var runId = attemptContext.Id.ToString("D");
                                    using var sharedCausalScope = CausalScope.Begin(
                                        attemptContext.CorrelationId ?? runId,
                                        runId,
                                        JobTraceParent.GetTraceId(context.TraceParent)
                                    );

                                    await using (var scope = _serviceProvider.CreateAsyncScope())
                                    {
                                        await invokeAttemptInScopeAsync(scope, attemptToken).ConfigureAwait(false);
                                    }

                                    if (armingRefused)
                                    {
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }

                                    // A fatal verdict recorded via JobContext.Fail, invalid SetResult, or invalid Decide
                                    // survives even when middleware catches the thrown exception and returns normally.
                                    // A decider that returns normally without selecting a path also records a fatal verdict.
                                    if (attemptState.FatalVerdict is { } fatal)
                                    {
                                        throw fatal.Exception;
                                    }

                                    if (attemptState.RecordMissingDecisionIfNeeded() is { } missingDecision)
                                    {
                                        throw missingDecision.Exception;
                                    }

                                    success = true;
                                }
                                finally
                                {
                                    await attemptState.InvalidateAsync().ConfigureAwait(false);
                                }
                            }
                            else
                            {
                                var timeoutState = new AttemptTimeoutState(timeoutOnlyCts!, attemptState, attemptToken);

                                // Arm the monotonic timer AFTER _OpenAttemptAsync completed and BEFORE starting the
                                // attempt task so the timer is guaranteed armed before user code runs and never starts
                                // before the attempt row opens.
                                ITimer attemptTimer;
                                using (
                                    _lifecycleHook?.EnterTimerScope(
                                        context.JobId,
                                        JobsLifecycleTimerKind.AttemptTimeout
                                    )
                                )
                                {
                                    attemptTimer = _timeProvider.CreateTimer(
                                        static state => ((AttemptTimeoutState)state!).OnTimerFired(),
                                        timeoutState,
                                        attemptTimeout,
                                        Timeout.InfiniteTimeSpan
                                    );
                                }

                                using var attemptTimerScope = attemptTimer;
                                _lifecycleHook?.OnAttemptTimeoutArmed(context.JobId, attemptTimeout);

                                // Offload onto the ThreadPool (or a dedicated thread for LongRunning jobs, matching
                                // JobsTaskScheduler) so a synchronous thread-blocking handler cannot block timeout
                                // enforcement and AsyncLocal / tenant / culture mutations never flow back to the
                                // executor or the next attempt.
                                async Task runAttemptAsync()
                                {
                                    try
                                    {
                                        handlerToken.ThrowIfCancellationRequested();

                                        using var causalScope = JobCausalContext.Enter(attemptContext);
                                        var runId = attemptContext.Id.ToString("D");
                                        using var sharedCausalScope = CausalScope.Begin(
                                            attemptContext.CorrelationId ?? runId,
                                            runId,
                                            JobTraceParent.GetTraceId(context.TraceParent)
                                        );

                                        await using (var scope = _serviceProvider.CreateAsyncScope())
                                        {
                                            await invokeAttemptInScopeAsync(scope, handlerToken).ConfigureAwait(false);
                                        }

                                        timeoutState.TryComplete();
                                    }
                                    catch
                                    {
                                        timeoutState.TryComplete();
                                        throw;
                                    }
                                }

                                var attemptTask =
                                    context.CachedPriority == JobPriority.LongRunning
                                        ? Task
                                            .Factory.StartNew(
                                                runAttemptAsync,
                                                CancellationToken.None,
                                                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                                                TaskScheduler.Default
                                            )
                                            .Unwrap()
                                        : Task.Run(runAttemptAsync, CancellationToken.None);

                                try
                                {
                                    _ = await Task.WhenAny(attemptTask, timeoutState.WakeSignal.Task)
                                        .ConfigureAwait(false);
                                }
                                finally
                                {
                                    attemptTimerScope.Dispose();
                                    _lifecycleHook?.OnAttemptTimeoutCleared(context.JobId);
                                }

                                if (timeoutState.Outcome == AttemptTimeoutState.OutcomeRunning)
                                {
                                    // A run-level cancel (host shutdown, durable cancel, lease loss, membership loss,
                                    // or workflow deadline) fired before the timeout instant. Keep the attempt context
                                    // valid so cleanup (such as saving a final checkpoint with CancellationToken.None)
                                    // can finish, bounded by _cancelledCleanupGrace so an uncooperative handler cannot
                                    // hold worker or concurrency slots indefinitely.
                                    using var graceCts = new CancellationTokenSource();
                                    _ = await Task.WhenAny(
                                            attemptTask,
                                            Task.Delay(_cancelledCleanupGrace, _timeProvider, graceCts.Token)
                                        )
                                        .ConfigureAwait(false);
                                    await graceCts.CancelAsync().ConfigureAwait(false);
                                    timeoutState.TryAbandonCancelledRun();
                                }

                                if (timeoutState.Outcome == AttemptTimeoutState.OutcomeCompleted)
                                {
                                    try
                                    {
                                        await attemptTask.ConfigureAwait(false);

                                        if (armingRefused)
                                        {
                                            throw new OperationCanceledException(cancellationTokenSource.Token);
                                        }

                                        if (attemptState.FatalVerdict is { } fatal)
                                        {
                                            throw fatal.Exception;
                                        }

                                        if (attemptState.RecordMissingDecisionIfNeeded() is { } missingDecision)
                                        {
                                            throw missingDecision.Exception;
                                        }

                                        success = true;
                                    }
                                    finally
                                    {
                                        await attemptState.InvalidateAsync().ConfigureAwait(false);
                                        attemptLinkedCts!.Dispose();
                                        timeoutOnlyCts!.Dispose();
                                    }
                                }
                                else if (timeoutState.Outcome == AttemptTimeoutState.OutcomeRunCancelled)
                                {
                                    lastAttemptAbandoned = !attemptTask.IsCompleted;
                                    lastAttemptState = null;
                                    _ScheduleAbandonedAttemptCleanup(
                                        attemptTask,
                                        timeoutState.CancelTask,
                                        attemptLinkedCts!,
                                        timeoutOnlyCts!,
                                        attemptState,
                                        context.JobId,
                                        context.FunctionName
                                    );
                                    throw new OperationCanceledException(cancellationTokenSource.Token);
                                }
                                else
                                {
                                    // Timeout won the per-attempt race. Give a cooperative handler a brief real-time
                                    // window to observe cancellation and unwind before classifying the attempt as
                                    // abandoned or reading its inner exception, without blocking on an uncooperative
                                    // handler or waiting on a fakeable application clock.
                                    if (!attemptTask.IsCompleted)
                                    {
                                        _ = await Task.WhenAny(
                                                attemptTask,
                                                Task.Delay(
                                                    TimeSpan.FromMilliseconds(50),
                                                    TimeProvider.System,
                                                    CancellationToken.None
                                                )
                                            )
                                            .ConfigureAwait(false);
                                    }

                                    var abandoned = !attemptTask.IsCompleted;
                                    Exception? completedInner = null;
                                    if (attemptTask.IsFaulted)
                                    {
                                        completedInner = attemptTask.Exception?.InnerException;
                                    }
                                    else if (attemptTask.IsCanceled)
                                    {
                                        try
                                        {
                                            await attemptTask.ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException oce)
                                        {
                                            completedInner = oce;
                                        }
                                    }

                                    // Preserve any fatal verdict (JobContext.Fail / invalid output) already recorded
                                    // before the timeout fired so a non-retryable failure is not retried.
                                    var priorFatal = attemptState.FatalVerdict;

                                    void handOffAttemptResources()
                                    {
                                        lastAttemptAbandoned = abandoned;
                                        lastFatalVerdict = priorFatal;
                                        lastAttemptState = null;
                                        _ScheduleAbandonedAttemptCleanup(
                                            attemptTask,
                                            timeoutState.CancelTask,
                                            attemptLinkedCts!,
                                            timeoutOnlyCts!,
                                            attemptState,
                                            context.JobId,
                                            context.FunctionName
                                        );
                                    }

                                    if (
                                        !executionOwnsRegistration()
                                        || context.SettledWithWorkflow
                                        || cancellationRegistration.Cause
                                            is JobsExecutionCancellationCause.HostShutdown
                                                or JobsExecutionCancellationCause.DurableCancellation
                                    )
                                    {
                                        handOffAttemptResources();
                                        throw new OperationCanceledException(cancellationTokenSource.Token);
                                    }

                                    if (
                                        leaseVerification.HasWorkflowDeadline
                                        && context.WorkflowId is not null
                                        && !context.IsCompensationJob
                                        && !JobContract.IsReservedWorkflowFunction(context.FunctionName)
                                    )
                                    {
                                        var deadlineCheck = await _TryRenewLeaseAsync(context, CancellationToken.None)
                                            .ConfigureAwait(false);
                                        if (deadlineCheck.Loss is { } loss)
                                        {
                                            handOffAttemptResources();
                                            context.MarkLeaseLost(loss);
                                            _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                            _LogLeaseLost(context, loss, deadlineCheck.Error);
                                            throw new OperationCanceledException(cancellationTokenSource.Token);
                                        }

                                        if (deadlineCheck.DeadlineExpired)
                                        {
                                            handOffAttemptResources();
                                            await _SettleDeadlineExpiredDuringAttemptAsync(
                                                    context,
                                                    cancellationRegistration,
                                                    jobActivity,
                                                    "Workflow deadline elapsed before step execution timeout settled."
                                                )
                                                .ConfigureAwait(false);
                                            _internalJobsManager.WakeSchedulerForWorkflowDeadline();
                                            throw new OperationCanceledException(cancellationTokenSource.Token);
                                        }

                                        if (deadlineCheck.CancellationRequested)
                                        {
                                            handOffAttemptResources();
                                            _cancellationRegistry.TrySignalDurableCancellation(
                                                cancellationRegistration
                                            );
                                            throw new OperationCanceledException(cancellationTokenSource.Token);
                                        }
                                    }

                                    handOffAttemptResources();
                                    if (priorFatal is not null)
                                    {
                                        throw priorFatal.Exception;
                                    }

                                    _logger.LogJobExecutionTimedOut(
                                        context.JobId,
                                        context.FunctionName,
                                        retryCount + 1,
                                        attemptTimeout.TotalSeconds
                                    );

                                    throw new JobTimeoutException(context.FunctionName, attemptTimeout, completedInner);
                                }
                            }
                        },
                        async (retryCount, exception, retryDelay, retryToken) =>
                        {
                            if (!executionOwnsRegistration())
                            {
                                throw new OperationCanceledException(cancellationTokenSource.Token);
                            }

                            var retryFingerprint = _ComputeFailureFingerprint(exception);
                            context
                                .SetProperty(x => x.RetryCount, retryCount)
                                .SetProperty(x => x.FailureFingerprint, retryFingerprint)
                                .SetProperty(
                                    x => x.AttemptEnd,
                                    attemptEnd(
                                        JobAttemptOutcome.Failed,
                                        _timeProvider.GetUtcNow(),
                                        ExceptionDetailClassForSerialization.Serialize(exception, _textMasker),
                                        retryFingerprint
                                    )
                                );
                            int affected;
                            try
                            {
                                affected = await _internalJobsManager
                                    .UpdateTickerAsync(context, retryToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception writeException) when (writeException is not OperationCanceledException)
                            {
                                // A retry count the store never confirmed leaves this node unable to vouch for the row,
                                // so the run stops as lease loss: failing it here would record Failed for a run whose
                                // attempts are not spent, and reclaim settles the row by its node-death policy instead.
                                _logger.LogJobRetryCountWriteFailed(
                                    writeException,
                                    context.JobId,
                                    context.FunctionName
                                );
                                affected = 0;
                            }
                            finally
                            {
                                context.ResetUpdateProps();
                            }

                            if (affected == 0)
                            {
                                context.MarkLeaseLost(JobsLeaseLossReason.RetryWriteUnmatched);
                                _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
                                _LogLeaseLost(context, JobsLeaseLossReason.RetryWriteUnmatched, error: null);
                                throw new OperationCanceledException(cancellationTokenSource.Token);
                            }

                            plannedRetryFrom = _timeProvider.GetTimestamp();
                            plannedRetryDelay = retryDelay;
                            _metrics.RetryStarted(JobsMetrics.RetryKindInProcess);

                            // #278: observe under the job's tenant and culture so handlers see the job's context.
                            using (_EnterTenantScope(context))
                            using (_EnterCultureScope(context))
                            {
                                await _ObserveJobExceptionAsync(exception, context, retryToken).ConfigureAwait(false);
                            }

                            if (retryDelay > TimeSpan.Zero)
                            {
                                _lifecycleHook?.OnRetryDelayStarted(context.JobId, retryDelay);
                            }
                        },
                        cancellationTokenSource.Token,
                        isFatal: exception =>
                            (lastFatalVerdict ?? lastAttemptState?.FatalVerdict) is not null
                            || context.SettledWithWorkflow
                            || lastAttemptState?.IsUnreadableRequest(exception) == true,
                        forceDefer: () => lastAttemptAbandoned
                    )
                    .ConfigureAwait(false);
            }
            // Once this execution's token is cancelled, any cancellation that ends the run is the executor's, whatever
            // token it carries: a handler that links its own timeout to the execution token (or an HttpClient timeout
            // racing shutdown) surfaces a different token for the same stop. The registration always records a cause
            // before it cancels the token, so durable cancellation becomes Cancelled while host shutdown and lease loss
            // leave the row non-terminal for recovery. A cancellation that ends the run while the token is still live
            // is the handler's own and falls through to the failure path once the retry budget is spent.
            catch (OperationCanceledException ex) when (cancellationTokenSource.IsCancellationRequested)
            {
                if (context.SettledWithWorkflow)
                {
                    await _NotifyCommittedCancellationAsync(ex, context, cancellationRegistration, stopRenewalAsync)
                        .ConfigureAwait(false);
                    return;
                }

                if (!executionOwnsRegistration())
                {
                    // #1/#463: lease loss leaves the row InProgress for recovery and prevents stale writes.
                    _logger.LogJobLeaseLostCancellation(context.JobId, context.FunctionName);
                    return;
                }

                if (cancellationRegistration.Cause == JobsExecutionCancellationCause.HostShutdown)
                {
                    await settleInterruptedAsync().ConfigureAwait(false);
                    return;
                }

                if (cancellationRegistration.Cause == JobsExecutionCancellationCause.DurableCancellation)
                {
                    if (!await beginCompletionAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    var cancelledAt = _timeProvider.GetUtcNow();
                    var cancelledDetails = ExceptionDetailClassForSerialization.Serialize(ex, _textMasker);
                    context
                        .SetProperty(x => x.Status, JobStatus.Cancelled)
                        .SetProperty(x => x.ExecutedAt, cancelledAt)
                        .SetProperty(x => x.ElapsedMilliseconds, stopWatch.ElapsedMilliseconds)
                        .SetProperty(x => x.ExceptionDetails, cancelledDetails)
                        .SetProperty(
                            x => x.AttemptEnd,
                            attemptEnd(JobAttemptOutcome.Cancelled, cancelledAt, cancelledDetails)
                        );

                    jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                    jobActivity?.SetTag("headless.job.cancellation.reason", "Durable cancellation requested");

                    _jobsInstrumentation.LogJobCancelled(
                        context.JobId,
                        context.FunctionName,
                        "Durable cancellation requested"
                    );
                    var cancelledDuration = handlerInvoked ? stopWatch.Elapsed : (TimeSpan?)null;
                    var cancelAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    _RecordTerminalWrite(context, cancelAffected, JobStatus.Cancelled, error: null, cancelledDuration);
                    if (cancelAffected == 0)
                    {
                        // Fenced terminal write — this Cancelled status was not persisted (the row was
                        // reclaimed). Flag lease loss so the child-processing guard leaves children for reclaim.
                        context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                        return;
                    }

                    // The consumer hears about the cancellation only once it is the stored outcome, so a slow or
                    // throwing handler can neither delay nor replace it. #278: under the job's tenant and culture scope.
                    await _NotifyCommittedCancellationAsync(ex, context, cancellationRegistration, stopRenewalAsync)
                        .ConfigureAwait(false);

                    return;
                }

                lastException = ex;
                deferral = null;
            }
            catch (TerminateExecutionException ex)
            {
                // A fatal verdict recorded on this attempt overrides a TerminateExecutionException thrown by
                // middleware after catching the fatal failure. A decider succeeding via TerminateExecutionException
                // without selecting a declared path is also rejected as a fatal InvalidDecision failure.
                var fatalOnTerminate = lastAttemptState?.FatalVerdict
                    ?? (
                        ex.Status is JobStatus.Succeeded or JobStatus.DueDone
                            ? lastAttemptState?.RecordMissingDecisionIfNeeded()
                            : null
                    );
                if (fatalOnTerminate is { } fatal)
                {
                    lastException = fatal.Exception;
                    deferral = null;
                }
                else
                {
                    if (!executionOwnsRegistration() || !await beginCompletionAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    var terminatedAt = _timeProvider.GetUtcNow();
                    var terminateText = ex.InnerException?.Message ?? ex.Message;
                    var terminateReason = JobExceptionText.ForStore(_textMasker?.Mask(terminateText) ?? terminateText);
                    context
                        .SetProperty(x => x.Status, ex.Status)
                        .SetProperty(x => x.ExecutedAt, terminatedAt)
                        .SetProperty(x => x.ElapsedMilliseconds, stopWatch.ElapsedMilliseconds)
                        .SetProperty(
                            x => x.AttemptEnd,
                            attemptEnd(_AttemptOutcomeOf(ex.Status), terminatedAt, terminateReason)
                        );

                    if (ex.Status is JobStatus.Succeeded or JobStatus.DueDone)
                    {
                        if (lastAttemptState?.BufferedResult is { } bufferedOnTerminate)
                        {
                            context.SetProperty(x => x.PendingStepResult, bufferedOnTerminate);
                        }

                        if (lastAttemptState?.SelectedDecisionPath is { } selectedOnTerminate)
                        {
                            context.SetProperty(x => x.SelectedDecisionPath, selectedOnTerminate);
                        }
                    }

                    context.SetProperty(x => x.ExceptionDetails, terminateReason);
                    jobActivity?.SetTag("headless.job.skip.reason", JobExceptionText.ForTag(terminateReason));

                    // Add skip tags to activity
                    jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());

                    // Log job skipped
                    _jobsInstrumentation.LogJobSkipped(context.JobId, context.FunctionName, ex.Message);
                    var terminatedDuration = handlerInvoked ? stopWatch.Elapsed : (TimeSpan?)null;

                    // Terminal-status write must persist even on graceful host-stop (cancellationToken already cancelled)
                    // or lease-loss; the WhereOwnedBy completion fence already prevents clobbering a sweep's result.
                    var terminateAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    _RecordTerminalWrite(
                        context,
                        terminateAffected,
                        context.Status,
                        ex.InnerException ?? ex,
                        terminatedDuration
                    );
                    if (terminateAffected == 0)
                    {
                        // Fenced terminal write — this terminal status was not persisted (the row was reclaimed).
                        // Flag lease loss so the child-processing guard leaves children for reclaim.
                        context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                    }

                    // Clean up and exit early on termination
                    return;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
                deferral = null;
            }

            if (context.SettledWithWorkflow)
            {
                await stopRenewalAsync().ConfigureAwait(false);
                return;
            }

            if (deferral is not null)
            {
                var deferredFingerprint = _ComputeFailureFingerprint(deferral.Exception);

                await _RescheduleRetryAsync(
                        context,
                        deferral,
                        attemptEnd(
                            JobAttemptOutcome.Failed,
                            _timeProvider.GetUtcNow(),
                            ExceptionDetailClassForSerialization.Serialize(deferral.Exception, _textMasker),
                            deferredFingerprint
                        ),
                        cancellationRegistration,
                        executionOwnsRegistration,
                        beginCompletionAsync,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (!executionOwnsRegistration())
            {
                // User delegates are cooperative by contract but can ignore cancellation. The
                // ownership fence remains authoritative even when such a delegate returns or throws
                // after renewal detected lease loss: do not attempt terminal writes or callbacks.
                _logger.LogJobLeaseLostCancellation(context.JobId, context.FunctionName);
                return;
            }

            if (!await beginCompletionAsync().ConfigureAwait(false))
            {
                return;
            }

            stopWatch.Stop();

            var completedAt = _timeProvider.GetUtcNow();
            context
                .SetProperty(x => x.ElapsedMilliseconds, stopWatch.ElapsedMilliseconds)
                .SetProperty(x => x.ExecutedAt, completedAt);

            if (success)
            {
                context
                    .SetProperty(x => x.Status, isDue ? JobStatus.DueDone : JobStatus.Succeeded)
                    .SetProperty(x => x.AttemptEnd, attemptEnd(JobAttemptOutcome.Succeeded, completedAt));

                if (lastAttemptState?.BufferedResult is { } pendingStepResult)
                {
                    context.SetProperty(x => x.PendingStepResult, pendingStepResult);
                }

                if (lastAttemptState?.SelectedDecisionPath is { } selectedDecisionPath)
                {
                    context.SetProperty(x => x.SelectedDecisionPath, selectedDecisionPath);
                }

                // Add success tags to activity
                jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                jobActivity?.SetTag("headless.job.final_retry.count", context.RetryCount);

                // Log job completed successfully
                _jobsInstrumentation.LogJobCompleted(
                    context.JobId,
                    context.FunctionName,
                    stopWatch.ElapsedMilliseconds,
                    success: true
                );
                // Terminal-status write must persist regardless of host-stop/lease-loss (completion fence guards it).
                var affected = await _internalJobsManager
                    .UpdateTickerAsync(context, CancellationToken.None)
                    .ConfigureAwait(false);
                _RecordTerminalWrite(context, affected, context.Status, error: null, stopWatch.Elapsed);
                if (affected == 0)
                {
                    // #462: the success write matched 0 rows — the row was reclaimed/terminalized by a sweep (e.g. a
                    // GC/thread-pool stall outlasted the lease before this write committed). The job actually succeeded,
                    // but the durable record now shows the sweep's terminal status (Failed/Skipped). Log so operators can
                    // reconcile instead of treating the recorded failure as real and manually re-triggering — the very
                    // double-run that MarkFailed/Skip exist to prevent.
                    _logger.LogJobCompletionFencedAfterSuccess(context.JobId, context.FunctionName);

                    // This Succeeded status was never persisted (the durable row is the sweep's, possibly
                    // contradictory, terminal). Flag lease loss so the child-processing guard leaves children for
                    // reclaim instead of running them from state that never reached the store.
                    context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                }
            }
            else if (lastException != null)
            {
                var fatalVerdict = lastFatalVerdict ?? lastAttemptState?.FatalVerdict;

                // Accepted durable cancellation takes precedence over JobContext.Fail / fatal verdicts even when the
                // handler threw JobFailedException instead of OperationCanceledException. Ordinary handler failures
                // still keep their natural Failed status under the cooperative cancellation contract.
                if (
                    fatalVerdict is not null
                    && cancellationRegistration.Cause == JobsExecutionCancellationCause.DurableCancellation
                )
                {
                    var cancelledDetails = ExceptionDetailClassForSerialization.Serialize(
                        fatalVerdict.Exception,
                        _textMasker
                    );
                    context
                        .SetProperty(x => x.Status, JobStatus.Cancelled)
                        .SetProperty(x => x.ExceptionDetails, cancelledDetails)
                        .SetProperty(
                            x => x.AttemptEnd,
                            attemptEnd(JobAttemptOutcome.Cancelled, completedAt, cancelledDetails)
                        );
                    jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                    _jobsInstrumentation.LogJobCancelled(
                        context.JobId,
                        context.FunctionName,
                        "Durable cancellation requested"
                    );
                    var cancelAffected = await _internalJobsManager
                        .UpdateTickerAsync(context, CancellationToken.None)
                        .ConfigureAwait(false);
                    _RecordTerminalWrite(
                        context,
                        cancelAffected,
                        JobStatus.Cancelled,
                        error: null,
                        handlerInvoked ? stopWatch.Elapsed : null
                    );
                    if (cancelAffected == 0)
                    {
                        context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                    }
                    else
                    {
                        await _NotifyCommittedCancellationAsync(
                                new OperationCanceledException(
                                    "Durable cancellation requested.",
                                    fatalVerdict.Exception
                                ),
                                context,
                                cancellationRegistration,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                    }

                    return;
                }

                var failureException = fatalVerdict?.Exception ?? lastException;
                var failedDetails = ExceptionDetailClassForSerialization.Serialize(failureException, _textMasker);
                var failedFingerprint = fatalVerdict?.FailureFingerprint
                    ?? _ComputeFailureFingerprint(failureException);
                context
                    .SetProperty(x => x.Status, JobStatus.Failed)
                    .SetProperty(x => x.ExceptionDetails, failedDetails)
                    .SetProperty(x => x.FailureFingerprint, failedFingerprint)
                    .SetProperty(
                        x => x.AttemptEnd,
                        attemptEnd(JobAttemptOutcome.Failed, completedAt, failedDetails, failedFingerprint)
                    );

                // Add failure tags to activity
                jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
                jobActivity?.SetTag("headless.job.final_retry.count", context.RetryCount);
                jobActivity?.SetTag("exception.type", failureException.GetType().Name);

                // Log job failed
                _jobsInstrumentation.LogJobFailed(
                    context.JobId,
                    context.FunctionName,
                    failureException,
                    context.RetryCount
                );
                _jobsInstrumentation.LogJobCompleted(
                    context.JobId,
                    context.FunctionName,
                    stopWatch.ElapsedMilliseconds,
                    success: false
                );
                // Terminal-status write must persist regardless of host-stop/lease-loss (completion fence guards it).
                // For fatal verdicts (JobContext.Fail / invalid step output) and execution timeouts, any time job
                // yields to accepted durable cancellation rather than overwriting a cancel request with Failed.
                if (fatalVerdict is not null || failureException is JobTimeoutException)
                {
                    context.RequireNotCancelRequested = context.Type == JobType.TimeJob;
                }

                var affected = await _TryWriteTerminalFailureAsync(context).ConfigureAwait(false);
                if (affected == 0 && context.RequireNotCancelRequested)
                {
                    var refusedReason = fatalVerdict is not null
                        ? "Durable cancellation requested before fatal failure write."
                        : "Durable cancellation requested before execution timeout settled.";
                    var settledCancelled = await _TrySettleRefusedWriteAsCancelledAsync(
                            context,
                            refusedReason,
                            jobActivity,
                            stopRenewalAsync
                        )
                        .ConfigureAwait(false);
                    if (settledCancelled)
                    {
                        await _NotifyCommittedCancellationAsync(
                                new OperationCanceledException(refusedReason, failureException),
                                context,
                                cancellationRegistration,
                                stopRenewalAsync
                            )
                            .ConfigureAwait(false);
                        return;
                    }
                }

                context.RequireNotCancelRequested = false;
                _RecordTerminalWrite(
                    context,
                    affected,
                    JobStatus.Failed,
                    failureException,
                    handlerInvoked ? stopWatch.Elapsed : null
                );
                if (affected > 0)
                {
                    // The terminal row no longer owns a renewable lease. Stop renewal and release the registration
                    // before invoking user code so a fast requeue does not collide with IsCompleting.
                    await stopRenewalAsync().ConfigureAwait(false);
                    _cancellationRegistry.TryRemove(cancellationRegistration);

                    // Consumer callbacks follow the stored Failed, so a slow or throwing one can neither delay nor
                    // replace it. #278: each runs under the job's tenant scope, so tenant-aware alerting or
                    // compensation is not system-scoped.
                    using (_EnterTenantScope(context))
                    using (_EnterCultureScope(context))
                    {
                        await _ObserveJobExceptionAsync(failureException, context, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Every Failed transition this execution owns is reported here, whether the budget ran out, a fail
                    // rule matched, the stored argument could not be read, or cancellation the executor does not own
                    // ended the run. The write above already committed and nothing replays this call, so a process that
                    // dies in between loses it: the stored Failed run is the record.
                    using (_EnterTenantScope(context))
                    using (_EnterCultureScope(context))
                    {
                        await _InvokeOnExhaustedAsync(context, failureException, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    // Fenced terminal write — this Failed status was not persisted (the row was reclaimed).
                    // Flag lease loss so the child-processing guard leaves children for reclaim.
                    context.MarkLeaseLost(JobsLeaseLossReason.CompletionRejected);
                }
            }
        }
        finally
        {
            await releaseExecutionAsync().ConfigureAwait(false);
        }
    }

    // The retry's wait moves to the store: the row goes back to Idle with the failed attempt charged and comes due after
    // the delay, and this worker is free at once. The row is not terminal, so the caller processes no children.
    private async Task _RescheduleRetryAsync(
        JobExecutionState context,
        JobsRetryDeferral deferral,
        JobAttemptEnd failedAttempt,
        JobsExecutionCancellationRegistration cancellationRegistration,
        Func<bool> executionOwnsRegistration,
        Func<Task<bool>> beginCompletionAsync,
        CancellationToken cancellationToken
    )
    {
        if (!executionOwnsRegistration())
        {
            _logger.LogJobLeaseLostCancellation(context.JobId, context.FunctionName);
            return;
        }

        if (!await beginCompletionAsync().ConfigureAwait(false))
        {
            return;
        }

        // Leave the registry before the row can come due again. A completing registration makes this node refuse a new
        // claim of the same job as lease loss, and the write below makes the retry claimable after the delay less the
        // claim slack, while this run still wakes the scheduler, pushes to the dashboard and awaits the consumer's
        // exception handler. The row stays InProgress under this run's lease until the write, so nothing can claim it
        // in between; the identity-checked removal on exit then finds nothing to remove.
        _cancellationRegistry.TryRemove(cancellationRegistration);

        // A deferred retry skips the in-process retry write, so the failed attempt rides on the reschedule.
        context
            .SetProperty(x => x.FailureFingerprint, failedAttempt.FailureFingerprint)
            .SetProperty(x => x.AttemptEnd, failedAttempt);

        JobStatus? writtenStatus = null;
        try
        {
            // CancellationToken.None, as the terminal writes: a stop that lands now must not strand a failed attempt
            // the store never charged. Retry bounded transient store faults so a brief blip after renewal stopped
            // does not leave the row InProgress for a full lease duration.
            writtenStatus = await _TryRescheduleRetryWriteAsync(context, deferral).ConfigureAwait(false);
        }
        finally
        {
            context.ResetUpdateProps();
        }

        if (writtenStatus is null)
        {
            context.MarkLeaseLost(JobsLeaseLossReason.RetryWriteUnmatched);
            return;
        }

        if (writtenStatus == JobStatus.Cancelled)
        {
            context.Status = JobStatus.Cancelled;
            await _NotifyCommittedCancellationAsync(
                    new OperationCanceledException("Durable cancellation requested.", deferral.Exception),
                    context,
                    cancellationRegistration,
                    stopRenewalAsync: null
                )
                .ConfigureAwait(false);
            return;
        }

        context.RetryCount = deferral.RetryCount;
        _logger.LogJobRetryRescheduled(context.JobId, context.FunctionName, deferral.RetryCount, deferral.Delay);

        // #278: observe under the job's tenant and culture so handlers see the job's context.
        using (_EnterTenantScope(context))
        using (_EnterCultureScope(context))
        {
            await _ObserveJobExceptionAsync(deferral.Exception, context, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string _GetActivityName(JobType type)
    {
        return type switch
        {
            JobType.CronJobOccurrence => "job.execute.cronjoboccurrence",
            JobType.TimeJob => "job.execute.timejob",
            _ => $"job.execute.{type.ToString().ToLowerInvariant()}",
        };
    }

    private static string _GetJobTypeName(JobType type)
    {
        return type switch
        {
            JobType.CronJobOccurrence => nameof(JobType.CronJobOccurrence),
            JobType.TimeJob => nameof(JobType.TimeJob),
            _ => type.ToString(),
        };
    }

    private bool _IsDraining(bool isChild) => !isChild && _taskScheduler?.IsDraining == true;

    // The loss signal of the incarnation that claimed this run. The node can lose that one and rejoin as another between
    // the claim and the read, and the run must not follow the new incarnation: a peer may already hold its row.
    private CancellationToken _ClaimLostToken(JobExecutionState context) =>
        _ownerIdentity?.GetMembershipLostToken(context.ClaimOwner) ?? CancellationToken.None;

    // The scheduler's run token is linked to the membership-loss token, so its cancel is lease loss whenever the node
    // lost membership outside a drain: settling it as a graceful stop would hand back, uncharged, a row a peer may
    // already be reclaiming.
    private void _SignalRunTokenCancelled(JobExecutionState context, JobsExecutionCancellationRegistration registration)
    {
        if (_ClaimLostToken(context).IsCancellationRequested && _taskScheduler?.IsDraining != true)
        {
            _SignalMembershipLoss(context, registration);
            return;
        }

        _cancellationRegistry.TrySignalHostShutdown(registration);
    }

    // Losing membership is losing the lease: a peer reclaims the row, so the run stops without writing. Once the drain
    // has begun it is already settling the run and owns the outcome, so the loss is ignored for the whole tree.
    private void _SignalMembershipLoss(JobExecutionState context, JobsExecutionCancellationRegistration registration)
    {
        if (_taskScheduler?.IsDraining == true)
        {
            return;
        }

        if (_cancellationRegistry.TrySignalLeaseLoss(registration))
        {
            context.MarkLeaseLost(JobsLeaseLossReason.MembershipLost);
            _LogLeaseLost(context, JobsLeaseLossReason.MembershipLost, error: null);
        }
    }

    private async Task _ReleaseForDrainAsync(JobExecutionState context)
    {
        if (await _TryShutdownWriteAsync(context, () => _ReleaseInProgressAsync(context)).ConfigureAwait(false))
        {
            _logger.LogJobReleasedForDrain(context.JobId, context.FunctionName);
        }
    }

    private static bool _IsWorkflowOrGroupMember(JobExecutionState context) =>
        context.WorkflowId is not null || context.JoinId is not null || context.JoinPolicy is not null;

    // Releases a row a rolling-deploy node cannot run (missing handler or incompatible contract version) back to Idle,
    // or settles a cancelled workflow/fan-out member to Cancelled so a rolling node never loops on it indefinitely.
    private async Task _ReleaseUnregisteredExecutionAsync(
        JobExecutionState context,
        string cancelledReason,
        Activity? jobActivity,
        Func<Task> stopRenewalAsync
    )
    {
        if (_IsWorkflowOrGroupMember(context) && context.ClaimedRow is not null)
        {
            var settledStatus = await _internalJobsManager
                .ReleaseInProgressAsync(context, CancellationToken.None)
                .ConfigureAwait(false);
            if (settledStatus is null)
            {
                context.MarkLeaseLost(JobsLeaseLossReason.ReleaseUnmatched);
                return;
            }

            if (settledStatus == JobStatus.Cancelled)
            {
                context.Status = JobStatus.Cancelled;
                jobActivity?.SetTag("headless.job.final_status", nameof(JobStatus.Cancelled));
                await stopRenewalAsync().ConfigureAwait(false);
                return;
            }

            context.Status = JobStatus.Idle;
            context.ReleaseLock = true;
            return;
        }

        context.SetProperty(x => x.Status, JobStatus.Idle).SetProperty(x => x.ReleaseLock, value: true);
        context.RequireNotCancelRequested = _IsWorkflowOrGroupMember(context);
        var releaseAffected = await _internalJobsManager
            .UpdateTickerAsync(context, CancellationToken.None)
            .ConfigureAwait(false);
        if (releaseAffected > 0)
        {
            context.RequireNotCancelRequested = false;
            return;
        }

        if (
            context.RequireNotCancelRequested
            && await _TrySettleRefusedWriteAsCancelledAsync(context, cancelledReason, jobActivity, stopRenewalAsync)
                .ConfigureAwait(false)
        )
        {
            return;
        }

        context.RequireNotCancelRequested = false;
        context.MarkLeaseLost(JobsLeaseLossReason.ReleaseUnmatched);
    }

    private async Task<bool> _TrySettleRefusedWriteAsCancelledAsync(
        JobExecutionState context,
        string reason,
        Activity? jobActivity,
        Func<Task> stopRenewalAsync
    )
    {
        bool? cancelRequested;
        try
        {
            cancelRequested = await _internalJobsManager
                .IsTimeJobCancellationRequestedAsync(context.JobId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogTimedChildReconcileFailed(exception, context.JobId, context.FunctionName);
            return false;
        }

        if (cancelRequested != true)
        {
            return false;
        }

        var cancelledAt = _timeProvider.GetUtcNow();
        context.RequireNotCancelRequested = false;
        context.ResetUpdateProps();
        context
            .SetProperty(x => x.Status, JobStatus.Cancelled)
            .SetProperty(x => x.ExecutedAt, cancelledAt)
            .SetProperty(x => x.ElapsedMilliseconds, 0L)
            .SetProperty(x => x.ExceptionDetails, reason)
            .SetProperty(x => x.FailureFingerprint, value: null)
            .SetProperty(
                x => x.AttemptEnd,
                new JobAttemptEnd
                {
                    Outcome = JobAttemptOutcome.Cancelled,
                    EndedAt = cancelledAt,
                    ExceptionMessage = reason,
                }
            );
        jobActivity?.SetTag("headless.job.final_status", context.Status.ToString());
        _jobsInstrumentation.LogJobCancelled(context.JobId, context.FunctionName, reason);
        var cancelledAffected = await _internalJobsManager
            .UpdateTickerAsync(context, CancellationToken.None)
            .ConfigureAwait(false);
        _RecordTerminalWrite(context, cancelledAffected, JobStatus.Cancelled, error: null, duration: null);
        if (cancelledAffected > 0)
        {
            await stopRenewalAsync().ConfigureAwait(false);
            return true;
        }

        return false;
    }

    // Internal workflow completion arm: runs before queue-lag, cancel poll, delegate lookup, middleware, and the
    // crash-recovery exhaustion gate, emits no per-function telemetry, and never ends the completion row Failed.
    private async Task _RunWorkflowCompletionAsync(JobExecutionState context, CancellationToken cancellationToken)
    {
        if (_IsDraining(isChild: false))
        {
            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
            return;
        }

        if (
            !(
                await _VerifyLeaseBeforeExecutionAsync(context, isChild: false, cancellationToken).ConfigureAwait(false)
            ).Verified
        )
        {
            return;
        }

        try
        {
            var result = await _internalJobsManager
                .CompleteWorkflowAsync(context, cancellationToken)
                .ConfigureAwait(false);

            if (
                result.InstanceTransitioned
                && result.FinalStatus is { } finalStatus
                && result.RootFunction is { } rootFunction
            )
            {
                _metrics.WorkflowCompleted(_functionTags, rootFunction, finalStatus);
            }
        }
        catch (OperationCanceledException)
            when (_IsDraining(isChild: false) || cancellationToken.IsCancellationRequested)
        {
            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Never end Failed: hand the completion row back to Idle with a capped exponential backoff so a store
            // error or crash always retries without consuming a retry budget.
            var backoffSeconds = Math.Min(30, 1 << Math.Min(context.RetryCount, 5));
            var backoff = TimeSpan.FromSeconds(backoffSeconds);
            _logger.LogJobRetryCountWriteFailed(exception, context.JobId, context.FunctionName);

            try
            {
                await _internalJobsManager
                    .RescheduleRetryAsync(context, context.RetryCount + 1, backoff, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception releaseException)
            {
                // Leave the row to stalled-lease reclaim (OnNodeDeath = Retry).
                _logger.LogJobShutdownWriteFailed(releaseException, context.JobId, context.FunctionName);
            }
        }
    }

    // Internal workflow wait timeout arm: runs on every host regardless of RunOnly without invoking user handlers or
    // middleware, rechecks Armed state and due time on the store clock under lock, and never acts on a Reserved key.
    private async Task _RunWorkflowWaitAsync(JobExecutionState context, CancellationToken cancellationToken)
    {
        if (_IsDraining(isChild: false))
        {
            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
            return;
        }

        if (
            !(
                await _VerifyLeaseBeforeExecutionAsync(context, isChild: false, cancellationToken).ConfigureAwait(false)
            ).Verified
        )
        {
            return;
        }

        try
        {
            var result = await _internalJobsManager
                .TimeoutWorkflowWaitAsync(context, cancellationToken)
                .ConfigureAwait(false);

            if (result.Outcome == WorkflowWaitTimeoutOutcome.TimedOut)
            {
                _metrics.ExecutionCompleted(
                    _functionTags,
                    context.FunctionName,
                    JobStatus.Failed,
                    error: null,
                    duration: null
                );
            }
            else if (result.Outcome == WorkflowWaitTimeoutOutcome.Cancelled)
            {
                _metrics.ExecutionCompleted(
                    _functionTags,
                    context.FunctionName,
                    JobStatus.Cancelled,
                    error: null,
                    duration: null
                );
            }
        }
        catch (OperationCanceledException)
            when (_IsDraining(isChild: false) || cancellationToken.IsCancellationRequested)
        {
            await _ReleaseForDrainAsync(context).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var backoffSeconds = Math.Min(30, 1 << Math.Min(context.RetryCount, 5));
            var backoff = TimeSpan.FromSeconds(backoffSeconds);
            _logger.LogJobRetryCountWriteFailed(exception, context.JobId, context.FunctionName);

            try
            {
                await _internalJobsManager
                    .RescheduleRetryAsync(context, context.RetryCount + 1, backoff, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception releaseException)
            {
                _logger.LogJobShutdownWriteFailed(releaseException, context.JobId, context.FunctionName);
            }
        }
    }

    private Task<JobStatus?> _ReleaseInProgressAsync(JobExecutionState context) =>
        _internalJobsManager.ReleaseInProgressAsync(context, CancellationToken.None);

    // A stop-time hand-back is the run's last write, so a store fault must not escape to the pool, which swallows it
    // unlogged. Nor is it retried: a fault raised at commit may already have committed, so a retry cannot tell a write
    // that landed from one that did not. The node can no longer vouch for the row, so the run ends as lease loss and
    // reclaim settles the row by its node-death policy.
    private async Task<bool> _TryShutdownWriteAsync(JobExecutionState context, Func<Task<JobStatus?>> write)
    {
        JobStatus? writtenStatus;
        try
        {
            writtenStatus = await write().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            context.MarkLeaseLost(JobsLeaseLossReason.ReleaseFailed);
            _logger.LogJobShutdownWriteFailed(exception, context.JobId, context.FunctionName);
            return false;
        }

        return _ShutdownWriteLanded(context, writtenStatus);
    }

    // The row stays non-terminal in this context unless cancellation settled it, so the parent keeps its children for
    // the next owner instead of running them during the stop.
    private bool _ShutdownWriteLanded(JobExecutionState context, JobStatus? writtenStatus)
    {
        if (writtenStatus is not null)
        {
            return true;
        }

        // A peer reclaimed the row first; it owns the outcome now.
        context.MarkLeaseLost(JobsLeaseLossReason.ReleaseUnmatched);
        _logger.LogJobShutdownReleaseFenced(context.JobId, context.FunctionName);
        return false;
    }

    // #278: re-establish the job's tenant around consumer code that runs outside execute middleware. Failure callbacks
    // run after the middleware's tenant scope has unwound, and older generated assemblies can execute without a
    // descriptor. Returns null — a no-op scope — without a tenant source, or for a tenant-free job when propagation is
    // disabled.
    private IDisposable? _EnterTenantScope(JobExecutionState context)
    {
        // Scope symmetry with TenantRestoreExecuteMiddleware: a persisted tenant is always restored, and a
        // system-scope job (null TenantId) gets an explicit null scope when propagation is enabled so a leaked
        // ambient tenant never reaches its failure callbacks either. Only a tenant-free job on a propagation-off
        // host is a pure pass-through.
        if (_currentTenant is null || (context.TenantId is null && !_propagateTenant))
        {
            return null;
        }

        return _currentTenant.Change(context.TenantId);
    }

    private IDisposable? _EnterCultureScope(JobExecutionState context) =>
        JobCultureValidation.EnterCultureScope(context.Culture, context.UICulture, _logger);

    private ValueTask _ObserveJobExceptionAsync(
        Exception exception,
        JobExecutionState context,
        CancellationToken cancellationToken
    )
    {
        return _InvokeExceptionHandlerAsync(
            context,
            (handler, token) => handler.HandleExceptionAsync(exception, context.JobId, context.Type, token),
            cancellationToken
        );
    }

    // Releases renewal and the completing registration before invoking user cancellation callbacks so a fast same-node
    // requeue never collides with IsCompleting, and scopes the callback to the job's tenant and culture.
    private async Task _NotifyCommittedCancellationAsync(
        Exception exception,
        JobExecutionState context,
        JobsExecutionCancellationRegistration cancellationRegistration,
        Func<Task>? stopRenewalAsync
    )
    {
        if (stopRenewalAsync is not null)
        {
            await stopRenewalAsync().ConfigureAwait(false);
        }

        _cancellationRegistry.TryRemove(cancellationRegistration);

        using (_EnterTenantScope(context))
        using (_EnterCultureScope(context))
        {
            await _ObserveJobCancellationAsync(exception, context).ConfigureAwait(false);
        }
    }

    // The stop token is not passed: the Cancelled outcome is already stored, so only the timeout bounds the handler.
    private ValueTask _ObserveJobCancellationAsync(Exception exception, JobExecutionState context)
    {
        return _InvokeExceptionHandlerAsync(
            context,
            (handler, token) => handler.HandleCanceledExceptionAsync(exception, context.JobId, context.Type, token),
            CancellationToken.None
        );
    }

    private async ValueTask _InvokeExceptionHandlerAsync(
        JobExecutionState context,
        Func<IJobExceptionHandler, CancellationToken, Task> invoke,
        CancellationToken cancellationToken
    )
    {
        if (_serviceProvider.GetService(typeof(IJobExceptionHandler)) is not IJobExceptionHandler handler)
        {
            return;
        }

        // Bound the handler with the same hard-timeout + orphan-handling mechanics as _InvokeOnExhaustedAsync: on the
        // per-retry path this call runs inline before the pipeline computes the next delay, so a slow / hanging
        // IJobExceptionHandler would otherwise stall every retry of a failing job until lease loss, and after a
        // terminal write it would hold the worker slot. The linked token is passed to the handler and cancelled on
        // timeout so a cooperative handler can short-circuit; the CTS is disposed only once an orphaned handler can no
        // longer observe it (deferred continuation), never underneath it. The bound runs on the system clock: it rides
        // out a hung handler, and a registered clock that never advances must not turn that hang into a stalled retry.
        var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? handlerTask = null;
        try
        {
            handlerTask = invoke(handler, handlerCts.Token);
            await handlerTask
                .WaitAsync(_retryOptions.OnExhaustedTimeout, TimeProvider.System, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await handlerCts.CancelAsync().ConfigureAwait(false);
            _logger.LogJobExceptionObserverTimedOut(
                context.JobId,
                context.FunctionName,
                _retryOptions.OnExhaustedTimeout.TotalSeconds
            );
        }
        catch (Exception observerException)
        {
            _logger.LogJobExceptionObserverFailed(observerException, context.JobId, context.FunctionName);
        }
        finally
        {
            if (handlerTask is { IsCompleted: false })
            {
                // A handler that ignores cancellation may still observe handlerCts.Token. Transfer ownership until it
                // completes instead of disposing the linked CTS underneath it (mirrors _InvokeOnExhaustedAsync).
#pragma warning disable CA2025 // The continuation owns and disposes the captured CTS after handler completion.
                _ = _DisposeObserverResourcesAfterCompletionAsync(handlerTask, handlerCts);
#pragma warning restore CA2025
            }
            else
            {
                handlerCts.Dispose();
            }
        }
    }

    private static async Task _DisposeObserverResourcesAfterCompletionAsync(
        Task handlerTask,
        CancellationTokenSource handlerCts
    )
    {
#pragma warning disable ERP022 // The bounded caller already logged handler failure; this continuation only releases the CTS.
        try
        {
            await handlerTask.ConfigureAwait(false);
        }
        catch
        {
            // Failure was already logged by the bounded caller.
        }
        finally
        {
            handlerCts.Dispose();
        }
#pragma warning restore ERP022
    }

    private async Task _InvokeOnExhaustedAsync(
        JobExecutionState context,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        if (_retryOptions.OnExhausted is null)
        {
            return;
        }

        var scope = _serviceProvider.CreateAsyncScope();
        // The callback bound waits on the system clock, like the exception-handler bound: a registered clock that
        // never advances must not keep a hung callback holding the worker slot.
        var callbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? callbackTask = null;
        try
        {
            callbackTask = _retryOptions.OnExhausted(
                new JobExhaustedContext(
                    context.JobId,
                    context.FunctionName,
                    context.Type,
                    exception,
                    context.RetryCount,
                    scope.ServiceProvider
                ),
                callbackCts.Token
            );
            await callbackTask
                .WaitAsync(_retryOptions.OnExhaustedTimeout, TimeProvider.System, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException timeoutException)
        {
            await callbackCts.CancelAsync().ConfigureAwait(false);
            _logger.LogJobExhaustedCallbackFailed(timeoutException, context.JobId, context.FunctionName);
        }
        catch (Exception callbackException)
        {
            _logger.LogJobExhaustedCallbackFailed(callbackException, context.JobId, context.FunctionName);
        }
        finally
        {
            if (callbackTask is { IsCompleted: false })
            {
                // A callback that ignores cancellation may still be using scoped services. Transfer
                // ownership until it completes instead of disposing resources underneath user code.
#pragma warning disable CA2025 // The continuation owns and disposes all captured resources after callback completion.
                _ = _DisposeCallbackResourcesAfterCompletionAsync(callbackTask, scope, callbackCts);
#pragma warning restore CA2025
            }
            else
            {
                callbackCts.Dispose();
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task _DisposeCallbackResourcesAfterCompletionAsync(
        Task callbackTask,
        AsyncServiceScope scope,
        CancellationTokenSource callbackCts
    )
    {
#pragma warning disable ERP022 // The bounded caller already logged callback failure; this continuation only releases resources.
        try
        {
            await callbackTask.ConfigureAwait(false);
        }
        catch
        {
            // Failure was already logged by the bounded caller.
        }
        finally
        {
            callbackCts.Dispose();
            await scope.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning restore ERP022
    }

    private async Task _ObserveDurableCancellationLoopAsync(
        JobExecutionState context,
        JobsExecutionCancellationRegistration registration,
        CancellationToken observationToken
    )
    {
        while (!observationToken.IsCancellationRequested)
        {
            try
            {
                await _timeProvider.Delay(_cancellationObservationInterval, observationToken).ConfigureAwait(false);
                var cancellationRequested = await _internalJobsManager
                    .IsTimeJobCancellationRequestedAsync(context.JobId, observationToken)
                    .ConfigureAwait(false);

                if (cancellationRequested is null)
                {
                    context.MarkLeaseLost(JobsLeaseLossReason.RowNotOwned);
                    _cancellationRegistry.TrySignalLeaseLoss(registration);
                    _LogLeaseLost(context, JobsLeaseLossReason.RowNotOwned, error: null);
                    return;
                }

                if (cancellationRequested.Value)
                {
                    _cancellationRegistry.TrySignalDurableCancellation(registration);
                    return;
                }
            }
            catch (OperationCanceledException) when (observationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogJobCancellationObservationFailed(exception, context.JobId, context.FunctionName);
            }
        }
    }

    private async Task _RenewLeaseLoopAsync(
        JobExecutionState context,
        JobsExecutionCancellationRegistration registration,
        long leaseConfirmedAt,
        CancellationToken renewalLoopToken
    )
    {
        // #316 sliding-lease renewal loop (renews the lease and cancels on loss). Runs concurrently with the job for its
        // whole execution and stops when renewalLoopToken is cancelled by StopRenewalAsync on completion.
        var answerTimeout = _leaseRenewalInterval;

        try
        {
            while (!renewalLoopToken.IsCancellationRequested)
            {
                // Delay BEFORE the first renew: a job finishing within one cadence writes no renewal.
                _lifecycleHook?.OnLeaseRenewalWaiting(context.JobId, _leaseRenewalInterval);
                Task renewalDelay;
                using (_lifecycleHook?.EnterTimerScope(context.JobId, JobsLifecycleTimerKind.LeaseRenewal))
                {
                    renewalDelay = _timeProvider.Delay(_leaseRenewalInterval, renewalLoopToken);
                }

                await renewalDelay.ConfigureAwait(false);

                var attemptedAt = _timeProvider.GetTimestamp();
                var renewal = await _TryRenewLeaseAsync(context, answerTimeout, renewalLoopToken).ConfigureAwait(false);
                if (renewal.Loss is not { } loss)
                {
                    leaseConfirmedAt = attemptedAt;
                    answerTimeout = _leaseRenewalInterval;

                    if (renewal.CancellationRequested)
                    {
                        _cancellationRegistry.TrySignalDurableCancellation(registration);
                    }
                    else if (renewal.DeadlineExpired && !context.IsCompensationJob)
                    {
                        _cancellationRegistry.TrySignalDurableCancellation(registration);
                        _internalJobsManager.WakeSchedulerForWorkflowDeadline();
                    }

                    continue;
                }

                // An error says nothing about the row, so the last confirmed lease still protects this run. Keep it
                // running while that lease outlives the next cadence, and stop once it would not, because another node
                // may claim the row as soon as it lapses. A refused renewal and one without an answer still stop here.
                var remainingLease = _leaseDuration - _timeProvider.GetElapsedTime(leaseConfirmedAt);
                if (loss is JobsLeaseLossReason.RenewalFailed && remainingLease > _leaseRenewalInterval)
                {
                    // The next attempt starts one cadence from now. Half of what the lease has left by then bounds its
                    // answer, so a store that stops answering still leaves the job time to stop.
                    var remainingAtNextAttempt = remainingLease - _leaseRenewalInterval;
                    answerTimeout = TimeSpan.FromTicks(
                        Math.Min(_leaseRenewalInterval.Ticks, remainingAtNextAttempt.Ticks / 2)
                    );
                    _LogLeaseRenewalRetried(context, remainingLease, renewal.Error);

                    continue;
                }

                // Lease lost (reclaimed / owner changed / terminalized, no live identity, the store could not confirm
                // within the cadence — #463, or its errors used up the confirmed lease). Flag lease-loss so the
                // cancellation handler leaves the row InProgress for the stalled-reclaim/OnNodeDeath sweep (#1) rather
                // than writing a terminal Cancelled, then best-effort cancel the running job (a job ignoring its token
                // still relies on OnNodeDeath for correctness).
                context.MarkLeaseLost(loss);
                _cancellationRegistry.TrySignalLeaseLoss(registration);
                _LogLeaseLost(context, loss, renewal.Error);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected stop signal when renewalLoopToken fires on normal completion — not a failure.
        }
        finally
        {
            _lifecycleHook?.OnLeaseRenewalStopped(context.JobId);
        }
    }

    /// <summary>
    /// Attempts one renewal, reporting lease loss if the store refuses it or cannot confirm it within the cadence.
    /// </summary>
    private Task<LeaseRenewal> _TryRenewLeaseAsync(JobExecutionState context, CancellationToken renewalLoopToken) =>
        _TryRenewLeaseAsync(context, _leaseRenewalInterval, renewalLoopToken);

    private async Task<LeaseRenewal> _TryRenewLeaseAsync(
        JobExecutionState context,
        TimeSpan answerTimeout,
        CancellationToken renewalLoopToken
    )
    {
        // CancelAfter uses the system clock. Only the cadence follows the application clock. Keep the wait token
        // separate so a store that ignores cancellation or blocks in a cancellation callback cannot hold up the loop.
        renewalLoopToken.ThrowIfCancellationRequested();
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(renewalLoopToken);
        waitCts.CancelAfter(answerTimeout);
        CancellationTokenSource? renewalCts = null;
        Task<JobLeaseRenewalResult>? renewalTask = null;
        var waitCancelled = false;

        try
        {
#pragma warning disable CA2000 // The finally block disposes this source or transfers it to the detached cleanup.
            renewalCts = new CancellationTokenSource();
#pragma warning restore CA2000
            renewalTask = _internalJobsManager.RenewLeaseAsync(context, renewalCts.Token);
            var result = await renewalTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
            return result.Renewed
                ? new(
                    Loss: null,
                    Error: null,
                    CancellationRequested: result.CancellationRequested,
                    DeadlineExpired: result.DeadlineExpired,
                    HasWorkflowDeadline: result.HasWorkflowDeadline,
                    LatenessExpired: result.LatenessExpired
                )
                : new(JobsLeaseLossReason.RenewalUnmatched, Error: null);
        }
        catch (OperationCanceledException)
        {
            waitCancelled = waitCts.IsCancellationRequested;
            if (renewalLoopToken.IsCancellationRequested)
            {
                throw;
            }

            return new(JobsLeaseLossReason.RenewalTimedOut, Error: null);
        }
        catch (Exception exception)
        {
            return new(JobsLeaseLossReason.RenewalFailed, exception);
        }
        finally
        {
            if (waitCancelled && renewalTask is not null && renewalCts is not null)
            {
#pragma warning disable CA2025 // The detached cleanup owns the CTS until the provider and cancellation complete.
                _ = _CancelAndObserveRenewalAsync(renewalTask, renewalCts, context.JobId, context.FunctionName);
#pragma warning restore CA2025
                renewalCts = null;
            }

            renewalCts?.Dispose();
        }
    }

    private async Task _CancelAndObserveRenewalAsync(
        Task renewalTask,
        CancellationTokenSource renewalCts,
        Guid jobId,
        string functionName
    )
    {
        try
        {
            await Task.WhenAll(renewalTask, renewalCts.CancelAsync()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The store honored cancellation after the caller stopped waiting.
        }
        catch (Exception exception)
        {
            _logger.LogAbandonedLeaseRenewalFailed(exception, jobId, functionName);
        }
        finally
        {
            renewalCts.Dispose();
        }
    }

    // One Warning per lost run, held to one per function per window so a partition that takes a whole function's runs
    // logs a line with a count rather than one line per job. The held-back runs still log at Debug.
    private void _LogLeaseLost(JobExecutionState context, JobsLeaseLossReason reason, Exception? error)
    {
        if (_leaseLossLog.TryEnter(_functionTags.Tag(context.FunctionName), out var suppressed))
        {
            _logger.LogJobLeaseLost(error, context.JobId, context.FunctionName, reason, suppressed);
        }
        else
        {
            _logger.LogJobLeaseLostSuppressed(error, context.JobId, context.FunctionName, reason);
        }
    }

    // Held to one Warning per function per window like a lease loss: a store outage fails the renewals of every running
    // job at once.
    private void _LogLeaseRenewalRetried(JobExecutionState context, TimeSpan remainingLease, Exception? error)
    {
        if (_renewalRetryLog.TryEnter(_functionTags.Tag(context.FunctionName), out var suppressed))
        {
            _logger.LogJobLeaseRenewalRetried(
                error,
                context.JobId,
                context.FunctionName,
                remainingLease,
                _leaseRenewalInterval,
                suppressed
            );
        }
        else
        {
            _logger.LogJobLeaseRenewalRetriedSuppressed(error, context.JobId, context.FunctionName, remainingLease);
        }
    }

    private async Task _SettleDeadlineExpiredDuringAttemptAsync(
        JobExecutionState context,
        JobsExecutionCancellationRegistration cancellationRegistration,
        Activity? jobActivity,
        string reason
    )
    {
        Guid[] settledIds;
        try
        {
            settledIds = await _internalJobsManager
                .SettleDeadlineExpiredMemberAsync(context, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            context.MarkLeaseLost(JobsLeaseLossReason.RenewalFailed);
            _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
            _LogLeaseLost(context, JobsLeaseLossReason.RenewalFailed, exception);
            return;
        }

        if (Array.IndexOf(settledIds, context.JobId) >= 0)
        {
            context.SettledWithWorkflow = true;
            context.Status = JobStatus.Cancelled;
            jobActivity?.SetTag("headless.job.final_status", nameof(JobStatus.Cancelled));
            _jobsInstrumentation.LogJobCancelled(context.JobId, context.FunctionName, reason);
            _metrics.ExecutionCompleted(
                _functionTags,
                context.FunctionName,
                JobStatus.Cancelled,
                error: null,
                duration: null
            );
            _cancellationRegistry.TrySignalDurableCancellation(cancellationRegistration);
        }
        else
        {
            context.MarkLeaseLost(JobsLeaseLossReason.RenewalUnmatched);
            _cancellationRegistry.TrySignalLeaseLoss(cancellationRegistration);
            _LogLeaseLost(context, JobsLeaseLossReason.RenewalUnmatched, error: null);
        }
    }

    // One renewal's result: no loss while the lease is held, otherwise why it was lost and the error behind it.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LeaseRenewal(
        JobsLeaseLossReason? Loss,
        Exception? Error,
        bool CancellationRequested = false,
        bool DeadlineExpired = false,
        bool HasWorkflowDeadline = false,
        bool LatenessExpired = false
    );

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LeaseVerification(
        bool Verified,
        bool CancellationRequested = false,
        bool DeadlineExpired = false,
        bool HasWorkflowDeadline = false,
        bool LatenessExpired = false
    );

    // Skips a run that may not start any more. A standalone job's children then follow their run conditions, as after
    // any skipped parent; a workflow root takes its whole workflow with it.
    private async Task _SettleLateJobAsync(JobExecutionState context, Activity? jobActivity)
    {
        bool settled;
        try
        {
            settled = await _internalJobsManager
                .SettleMaxLatenessExpiredJobAsync(context, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Hand the unstarted row back uncharged so the next claim judges it again. A lapsed lease would instead
            // charge a retry, and a charged row is no longer a first attempt, so the late job would run.
#pragma warning disable ERP022 // The release is best effort; a failed one leaves the lease to lapse, which is logged below.
            try
            {
                await _internalJobsManager
                    .ReleaseInProgressAsync(context, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception releaseException) when (releaseException is not OperationCanceledException)
            {
                _logger.LogJobLatenessReleaseFailed(releaseException, context.JobId, context.FunctionName);
            }
#pragma warning restore ERP022

            context.MarkLeaseLost(JobsLeaseLossReason.RenewalFailed);
            _LogLeaseLost(context, JobsLeaseLossReason.RenewalFailed, exception);
            return;
        }

        if (!settled)
        {
            context.MarkLeaseLost(JobsLeaseLossReason.RenewalUnmatched);
            return;
        }

        jobActivity?.SetTag("headless.job.final_status", nameof(JobStatus.Skipped));
        _metrics.ExecutionCompleted(
            _functionTags,
            context.FunctionName,
            JobStatus.Skipped,
            error: null,
            duration: null
        );

        if (context.WorkflowId == context.JobId)
        {
            context.SettledWithWorkflow = true;
            _metrics.WorkflowCompleted(_functionTags, context.FunctionName, JobWorkflowStatus.Skipped);
        }
    }

    private async Task<LeaseVerification> _VerifyLeaseBeforeExecutionAsync(
        JobExecutionState context,
        bool isChild,
        CancellationToken cancellationToken
    )
    {
        // Without the identity that claimed it, live, no node can vouch for this claim, so the run must not start; after a
        // rejoin the node is alive again as another incarnation, which holds no claim here. A root hands its row back
        // uncharged under the claim owner, since starting nothing used no attempt. A chain child stays with its root,
        // which reclaim re-runs as a whole, because a released non-timed child has no due instant to be claimed by.
        if (_ownerIdentity is not null && !_IsClaimOwnerLive(_ownerIdentity, context))
        {
            if (!isChild)
            {
                await _ReleaseUnstartedOnUnknownMembershipAsync(context).ConfigureAwait(false);
            }
            else
            {
                context.MarkLeaseLost(JobsLeaseLossReason.MembershipLost);
                _logger.LogJobLeaseLostBeforeExecution(context.JobId, context.FunctionName);
            }

            return new(Verified: false);
        }

        var renewal = await _TryRenewLeaseAsync(context, cancellationToken).ConfigureAwait(false);
        if (renewal.Loss is not { } loss)
        {
            return new(
                Verified: true,
                CancellationRequested: renewal.CancellationRequested,
                DeadlineExpired: renewal.DeadlineExpired,
                HasWorkflowDeadline: renewal.HasWorkflowDeadline,
                LatenessExpired: renewal.LatenessExpired
            );
        }

        if (renewal.Error is not null)
        {
            _logger.LogJobLeaseRenewalFailed(renewal.Error, context.JobId, context.FunctionName);
        }

        context.MarkLeaseLost(loss);
        _logger.LogJobLeaseLostBeforeExecution(context.JobId, context.FunctionName);

        return new(Verified: false);
    }

    private static bool _IsClaimOwnerLive(IJobsOwnerIdentity ownerIdentity, JobExecutionState context)
    {
        return ownerIdentity.TryGetStampOwner(out var liveOwner)
            && (context.ClaimOwner is null || string.Equals(liveOwner, context.ClaimOwner, StringComparison.Ordinal));
    }

    private async Task _ReleaseUnstartedOnUnknownMembershipAsync(JobExecutionState context)
    {
        JobStatus? writtenStatus;
        try
        {
            // The node may be stopping, so the hand-back must not depend on its token.
            writtenStatus = await _internalJobsManager
                .ReleaseInProgressAsync(context, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // With no identity there is nothing to retry under: the lease lapses and reclaim recovers the row.
            context.MarkLeaseLost(JobsLeaseLossReason.MembershipLost);
            _logger.LogJobStartReleaseFailedMembershipUnknown(exception, context.JobId, context.FunctionName);
            return;
        }

        if (writtenStatus is null)
        {
            context.MarkLeaseLost(JobsLeaseLossReason.ReleaseUnmatched);
            _logger.LogJobLeaseLostBeforeExecution(context.JobId, context.FunctionName);
            return;
        }

        _logger.LogJobReleasedMembershipUnknown(context.JobId, context.FunctionName);
    }

    // Best effort by contract: attempt history must never fail or delay a run. The write that ends the attempt inserts
    // it closed when this open is lost. Cancellation still propagates, as it would from the handler itself.
    private async Task _OpenAttemptAsync(
        JobExecutionState context,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await _internalJobsManager.OpenAttemptAsync(context, startedAt, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogJobAttemptOpenFailed(exception, context.JobId, context.FunctionName);
        }
    }

    private const int _MaxSettleWriteAttempts = 3;

    private TimeSpan? _ResolveAttemptTimeout(JobExecutionState context)
    {
        var configured = _functionRegistry.GetExecutionTimeout(context.FunctionName);
        if (configured is not { } timeout)
        {
            return null;
        }

        // Compensation undo jobs keep store-clock AttemptTimeout as their authoritative ceiling. A job timeout
        // strictly shorter than AttemptTimeout tightens it locally; an equal or longer one never lengthens it or
        // replaces CompensationAttemptTimedOut.
        if (context.IsCompensationJob && context.CompensationAttemptTimeoutTicks is > 0)
        {
            var undoLimit = TimeSpan.FromTicks(context.CompensationAttemptTimeoutTicks.Value);
            if (timeout >= undoLimit)
            {
                return null;
            }
        }

        return timeout;
    }

    private static ErrorException _FailureOf(Error error, JobAttemptState attemptState)
    {
        var exception = error.ToException();

        // A dependency that is unavailable and a rate limit pass with time, so the job's failure policy decides. Any
        // other error is an answer, which every attempt would repeat.
        if (error is not (UnavailableError or RateLimitedError))
        {
            // Computed before the throw: the only frames it would add are the executor's own.
            attemptState.RecordReturnedError(exception, FailureFingerprint.Compute(exception));
        }

        return exception;
    }

    private static string _ComputeFailureFingerprint(Exception exception) =>
        exception is JobTimeoutException
            ? JobFailureFingerprints.ExecutionTimedOut
            : FailureFingerprint.Compute(exception);

    // Terminal failure writes are fenced on ClaimGeneration and idempotent via ClaimedWriteOutcome.Replayed, so
    // bounded real-time retries absorb a transient store blip after renewal has already stopped.
    private async Task<int> _TryWriteTerminalFailureAsync(JobExecutionState context)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _internalJobsManager
                    .UpdateTickerAsync(context, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception writeException) when (writeException is not OperationCanceledException)
            {
                if (attempt >= _MaxSettleWriteAttempts)
                {
                    _logger.LogJobTerminalFailureWriteFailed(writeException, context.JobId, context.FunctionName);
                    return 0;
                }

                // Backoff waits real time (TimeProvider.System, never the fakeable app clock) so a frozen test clock
                // never stalls store recovery.
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), TimeProvider.System).ConfigureAwait(false);
            }
        }
    }

    private async Task<JobStatus?> _TryRescheduleRetryWriteAsync(JobExecutionState context, JobsRetryDeferral deferral)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _internalJobsManager
                    .RescheduleRetryAsync(context, deferral.RetryCount, deferral.Delay, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception writeException) when (writeException is not OperationCanceledException)
            {
                if (attempt >= _MaxSettleWriteAttempts)
                {
                    // As with the in-process retry-count write: a reschedule the store never confirmed leaves this
                    // node unable to vouch for the row, so the run stops as lease loss and reclaim settles it by its
                    // node-death policy.
                    _logger.LogJobRetryCountWriteFailed(writeException, context.JobId, context.FunctionName);
                    return null;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), TimeProvider.System).ConfigureAwait(false);
            }
        }
    }

    private void _ScheduleAbandonedAttemptCleanup(
        Task attemptTask,
        Task? cancelTask,
        CancellationTokenSource attemptLinkedCts,
        CancellationTokenSource timeoutOnlyCts,
        JobAttemptState attemptState,
        Guid jobId,
        string functionName
    )
    {
        if (attemptTask.IsCompleted && (cancelTask is null || cancelTask.IsCompleted))
        {
            // Observe any fault synchronously so no unobserved task exception can surface on GC.
            _ = attemptTask.Exception;
            attemptLinkedCts.Dispose();
            timeoutOnlyCts.Dispose();
            attemptState.Dispose();
            return;
        }

#pragma warning disable CA2025 // The detached cleanup owns and disposes the CTS instances and attempt state after the abandoned handler completes.
        _ = _ObserveAbandonedAttemptAsync(
            attemptTask,
            cancelTask,
            attemptLinkedCts,
            timeoutOnlyCts,
            attemptState,
            jobId,
            functionName
        );
#pragma warning restore CA2025
    }

    private async Task _ObserveAbandonedAttemptAsync(
        Task attemptTask,
        Task? cancelTask,
        CancellationTokenSource attemptLinkedCts,
        CancellationTokenSource timeoutOnlyCts,
        JobAttemptState attemptState,
        Guid jobId,
        string functionName
    )
    {
        try
        {
            await attemptTask.ConfigureAwait(false);
            _logger.LogAbandonedAttemptCompletedLate(jobId, functionName);
        }
        catch (OperationCanceledException)
        {
            // Cooperative handler observed cancellation after the executor moved on.
        }
        catch (Exception lateException)
        {
            _logger.LogAbandonedAttemptFaultedLate(lateException, jobId, functionName);
        }
        finally
        {
            if (cancelTask is not null)
            {
#pragma warning disable ERP022 // CancelSafely already contains cancellation callback faults; awaiting only orders CTS disposal.
                try
                {
                    await cancelTask.ConfigureAwait(false);
                }
                catch
                {
                    // Contained in _CancelSafely.
                }
#pragma warning restore ERP022
            }

            attemptLinkedCts.Dispose();
            timeoutOnlyCts.Dispose();
            attemptState.Dispose();
        }
    }

    private static void _CancelSafely(CancellationTokenSource cts)
    {
#pragma warning disable ERP022 // User cancellation callbacks must not crash the ThreadPool or block timeout settlement.
        try
        {
            cts.Cancel();
        }
        catch
        {
            // AggregateException from user callbacks or ObjectDisposedException if already torn down.
        }
#pragma warning restore ERP022
    }

    /// <summary>
    /// Single-winner latch arbitrating between attempt completion, per-attempt execution timeout, and run-level
    /// cancellation so an attempt settles under exactly one cause.
    /// </summary>
    private sealed class AttemptTimeoutState(
        CancellationTokenSource timeoutOnlyCts,
        JobAttemptState attemptState,
        CancellationToken runToken
    )
    {
        internal const int OutcomeRunning = 0;
        internal const int OutcomeCompleted = 1;
        internal const int OutcomeTimedOut = 2;
        internal const int OutcomeRunCancelled = 3;

        private int _outcome;
        private Task? _cancelTask;

        public TaskCompletionSource WakeSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Outcome => Volatile.Read(ref _outcome);

        public Task? CancelTask => Volatile.Read(ref _cancelTask);

        public void TryComplete()
        {
            Interlocked.CompareExchange(ref _outcome, OutcomeCompleted, OutcomeRunning);
        }

        public void TryAbandonCancelledRun()
        {
            if (Interlocked.CompareExchange(ref _outcome, OutcomeRunCancelled, OutcomeRunning) == OutcomeRunning)
            {
                attemptState.TryInvalidate();
            }
        }

        public void OnTimerFired()
        {
            // If the run token (HostShutdown, DurableCancellation, LeaseLost, WorkflowDeadline) already fired,
            // do not report a timeout and do not invalidate the attempt context yet: wake the executor so it can
            // grant a bounded cleanup grace before abandoning an uncooperative handler.
            if (runToken.IsCancellationRequested)
            {
                WakeSignal.TrySetResult();
                return;
            }

            if (Interlocked.CompareExchange(ref _outcome, OutcomeTimedOut, OutcomeRunning) != OutcomeRunning)
            {
                return;
            }

            // Invalidate the attempt context synchronously before waking the executor so no late SetResult, Decide,
            // Fail, ReportProgress, SaveCheckpointAsync, or RegisterCompensationAsync can start after timeout.
            attemptState.TryInvalidate();

            // Cancel on the ThreadPool so a blocking user callback registered on the token cannot stall settlement,
            // and store the cancel task so disposal always waits for it to finish.
            Volatile.Write(ref _cancelTask, Task.Run(() => _CancelSafely(timeoutOnlyCts)));
            WakeSignal.TrySetResult();
        }
    }

    // A handler that ends its run through TerminateExecutionException names the run's terminal status.
    private static JobAttemptOutcome _AttemptOutcomeOf(JobStatus status) =>
        status switch
        {
            JobStatus.Succeeded or JobStatus.DueDone => JobAttemptOutcome.Succeeded,
            JobStatus.Failed => JobAttemptOutcome.Failed,
            JobStatus.Cancelled => JobAttemptOutcome.Cancelled,
            _ => JobAttemptOutcome.Skipped,
        };

    private static bool _ShouldRunChild(JobExecutionState childContext, JobExecutionState parentContext)
    {
        if (childContext.RunCondition == RunCondition.InProgress)
        {
            return parentContext.Status == JobStatus.InProgress;
        }

        return ChainRunConditionRules.ParentTerminalMatches(
            childContext.RunCondition,
            parentContext.Status,
            parentContext.SelectedDecisionPath,
            childContext.DecisionPath
        );
    }

    private static void _GatherDescendantsToSkip(
        JobExecutionState parent,
        string cascadeReason,
        List<JobExecutionState> skipList
    )
    {
        if (parent.TimeJobChildren.Count == 0)
        {
            return;
        }

        foreach (var child in parent.TimeJobChildren)
        {
            child.ExceptionDetails = cascadeReason;
            skipList.Add(child);

            // Recursively gather grandchildren
            _GatherDescendantsToSkip(child, cascadeReason, skipList);
        }
    }

    private async Task _SafeRecursiveExecution(
        JobExecutionState context,
        bool isDue,
        bool runNow,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            // Descendants are pre-leased with the root claim; transition each child to InProgress before its lease
            // fence and preserve that child identity recursively for grandchildren.
            await _ExecuteTaskAsync(context, isDue, isChild: true, runNow, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A throw outside ExecuteTaskAsync's normal status handling leaves the child InProgress until the
            // stalled-reclaim sweep recovers it per OnNodeDeath. Swallow so the parent scheduler loop survives, but
            // log at Warning so the otherwise-silent failure is observable (#465).
            _logger.LogJobChildExecutionThrewSynchronously(exception, context.JobId, context.FunctionName);
        }
    }
}

internal static partial class JobsExecutionTaskHandlerLog
{
    [LoggerMessage(
        EventId = 3130,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) lost its lease ({Reason}); the run is cancelled, and the reclaim sweep "
            + "settles the row by its OnNodeDeath policy. {SuppressedLosses} more lease losses of this function since "
            + "its last warning were logged at Debug."
    )]
    internal static partial void LogJobLeaseLost(
        this ILogger logger,
        Exception? exception,
        Guid jobId,
        string function,
        JobsLeaseLossReason reason,
        int suppressedLosses
    );

    [LoggerMessage(
        EventId = 3131,
        Level = LogLevel.Debug,
        Message = "Job {JobId} ({Function}) lost its lease ({Reason}); this function already logged a lease-loss "
            + "warning within the window."
    )]
    internal static partial void LogJobLeaseLostSuppressed(
        this ILogger logger,
        Exception? exception,
        Guid jobId,
        string function,
        JobsLeaseLossReason reason
    );

    [LoggerMessage(
        EventId = 3141,
        Level = LogLevel.Warning,
        Message = "A lease renewal for job {JobId} ({Function}) failed; the job keeps running on its last confirmed "
            + "lease, which has {RemainingLease} left, and the renewal is tried again in {RetryDelay}. "
            + "{SuppressedFailures} more failed renewals of this function since its last warning were logged at Debug."
    )]
    internal static partial void LogJobLeaseRenewalRetried(
        this ILogger logger,
        Exception? exception,
        Guid jobId,
        string function,
        TimeSpan remainingLease,
        TimeSpan retryDelay,
        int suppressedFailures
    );

    [LoggerMessage(
        EventId = 3142,
        Level = LogLevel.Debug,
        Message = "A lease renewal for job {JobId} ({Function}) failed with {RemainingLease} left on its last confirmed "
            + "lease; this function already logged a failed-renewal warning within the window."
    )]
    internal static partial void LogJobLeaseRenewalRetriedSuppressed(
        this ILogger logger,
        Exception? exception,
        Guid jobId,
        string function,
        TimeSpan remainingLease
    );

    [LoggerMessage(
        EventId = 3100,
        Level = LogLevel.Warning,
        Message = "Lease renewal for job {JobId} ({Function}) failed; treating the lease as lost and cancelling the "
            + "running job. The row is left InProgress for the stalled-reclaim sweep to recover per OnNodeDeath."
    )]
    internal static partial void LogJobLeaseRenewalFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3132,
        Level = LogLevel.Debug,
        Message = "An abandoned lease renewal for job {JobId} ({Function}) failed after the caller stopped waiting."
    )]
    internal static partial void LogAbandonedLeaseRenewalFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3101,
        Level = LogLevel.Information,
        Message = "Job {JobId} ({Function}) was cancelled on lease loss; row left InProgress for the stalled-reclaim "
            + "sweep to recover per OnNodeDeath (no terminal status written)."
    )]
    internal static partial void LogJobLeaseLostCancellation(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3102,
        Level = LogLevel.Warning,
        Message = "Child job {JobId} ({Function}) threw synchronously before execution started; it stays InProgress "
            + "until the stalled-reclaim sweep recovers it per OnNodeDeath. The parent scheduler loop continues."
    )]
    internal static partial void LogJobChildExecutionThrewSynchronously(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3104,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) completed successfully but its completion write matched 0 rows — the row "
            + "was reclaimed/terminalized by a sweep (likely a stall outlasting the lease). The durable record may "
            + "show a terminal failure that did not actually occur; reconcile before re-triggering (#462)."
    )]
    internal static partial void LogJobCompletionFencedAfterSuccess(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3105,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) lost ownership before execution started; user code was not invoked and "
            + "the row is left InProgress for the stalled-reclaim sweep to recover per OnNodeDeath."
    )]
    internal static partial void LogJobLeaseLostBeforeExecution(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3107,
        Level = LogLevel.Warning,
        Message = "Job exception handler failed for job {JobId} ({Function}); the stored job state is unaffected."
    )]
    internal static partial void LogJobExceptionObserverFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3108,
        Level = LogLevel.Warning,
        Message = "A FailWhen rule of the failure policy for job {JobId} ({Function}) threw; the failure is treated "
            + "as matched, so the job fails without its remaining retries. Fix the rule."
    )]
    internal static partial void LogJobFailRuleThrew(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3109,
        Level = LogLevel.Warning,
        Message = "Jobs exhausted callback failed or timed out for job {JobId} ({Function})."
    )]
    internal static partial void LogJobExhaustedCallbackFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3110,
        Level = LogLevel.Warning,
        Message = "Job exception observer for job {JobId} ({Function}) exceeded its {TimeoutSeconds}s bound and was "
            + "cancelled; the stored job state is unaffected."
    )]
    internal static partial void LogJobExceptionObserverTimedOut(
        this ILogger logger,
        Guid jobId,
        string function,
        double timeoutSeconds
    );

    [LoggerMessage(
        EventId = 3112,
        Level = LogLevel.Warning,
        Message = "Durable-cancellation observation failed for job {JobId} ({Function}); the bounded observer will "
            + "retry on its next interval."
    )]
    internal static partial void LogJobCancellationObservationFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3113,
        Level = LogLevel.Warning,
        Message = "Post-completion timed-descendant reconcile failed for job {JobId} ({Function}); its timed children "
            + "will be reconciled by the poll-time safety net / set-based sweep instead. Deferred children already ran."
    )]
    internal static partial void LogTimedChildReconcileFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3114,
        EventName = "JobFunctionNotRegisteredOnNode",
        Level = LogLevel.Error,
        Message = "Job {JobId} references function '{Function}' which is not registered on this node; the row was "
            + "released for another node to claim. Ensure every scheduler node adds the generated module of the "
            + "assembly that declares the function (AddModule), or expect claim churn until one does."
    )]
    internal static partial void LogJobFunctionNotRegisteredOnNode(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3115,
        EventName = "JobContractVersionNotRegisteredOnNode",
        Level = LogLevel.Error,
        Message = "Job {JobId} cannot execute on this node; releasing it for a compatible node. {ContractVersionError}"
    )]
    internal static partial void LogJobContractVersionNotRegisteredOnNode(
        this ILogger logger,
        Guid jobId,
        string contractVersionError
    );

    [LoggerMessage(
        EventId = 3118,
        Level = LogLevel.Information,
        Message = "Job {JobId} ({Function}) was queued when the host began a graceful stop; it was handed back "
            + "unstarted for another node to run, with its retry budget unchanged."
    )]
    internal static partial void LogJobReleasedForDrain(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3119,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) was not started because this node's coordination membership is not "
            + "established; it was handed back for another node to run, with its retry budget unchanged."
    )]
    internal static partial void LogJobReleasedMembershipUnknown(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3120,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) was not started because this node's coordination membership is not "
            + "established, and handing it back failed; the row stays InProgress until its lease lapses and the "
            + "stalled-reclaim sweep recovers it per OnNodeDeath."
    )]
    internal static partial void LogJobStartReleaseFailedMembershipUnknown(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3143,
        Level = LogLevel.Warning,
        Message = "Handing back job {JobId} ({Function}), which missed its maximum lateness, failed; its lease lapses "
            + "and reclaim recovers it."
    )]
    internal static partial void LogJobLatenessReleaseFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3121,
        Level = LogLevel.Warning,
        Message = "Persisting the retry count of job {JobId} ({Function}) failed; the run stops as lease loss and the "
            + "row is left InProgress for the stalled-reclaim sweep to recover per OnNodeDeath."
    )]
    internal static partial void LogJobRetryCountWriteFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3123,
        Level = LogLevel.Information,
        Message = "Job {JobId} ({Function}) was interrupted by a graceful host stop and settled by its node-death "
            + "policy, with its retry budget unchanged."
    )]
    internal static partial void LogJobSettledOnShutdown(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3128,
        Level = LogLevel.Information,
        Message = "Job {JobId} ({Function}) failed attempt {RetryCount} and was rescheduled to retry after {Delay}; "
            + "its worker is free while the store holds the wait."
    )]
    internal static partial void LogJobRetryRescheduled(
        this ILogger logger,
        Guid jobId,
        string function,
        int retryCount,
        TimeSpan delay
    );

    [LoggerMessage(
        EventId = 3124,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) could not be handed back during a graceful host stop because another "
            + "node had already reclaimed it; that node now owns the outcome."
    )]
    internal static partial void LogJobShutdownReleaseFenced(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3127,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) could not be handed back during a graceful host stop because the store "
            + "write failed; the row stays InProgress until its lease lapses and the stalled-reclaim sweep recovers it "
            + "per OnNodeDeath."
    )]
    internal static partial void LogJobShutdownWriteFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3134,
        Level = LogLevel.Warning,
        Message = "Reading the branches of join {JobId} ({Function}) failed; the join did not run and stays claimed "
            + "until its lease lapses and the stalled-reclaim sweep recovers it."
    )]
    internal static partial void LogJoinBranchReadFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3135,
        Level = LogLevel.Information,
        Message = "Join {JobId} ({Function}) was claimed while a branch was still running; it was handed back to wait, "
            + "with its retry budget unchanged."
    )]
    internal static partial void LogJoinWaitingForBranches(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3136,
        Level = LogLevel.Information,
        Message = "Join {JobId} ({Function}) failed without running because {Count} branch(es) did not succeed and its "
            + "policy is AllSucceeded."
    )]
    internal static partial void LogJoinBranchesNotSucceeded(
        this ILogger logger,
        Guid jobId,
        string function,
        int count
    );

    [LoggerMessage(
        EventId = 3129,
        Level = LogLevel.Warning,
        Message = "Opening an attempt of job {JobId} ({Function}) failed; the run continues, and the write that ends "
            + "the attempt records it closed."
    )]
    internal static partial void LogJobAttemptOpenFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3137,
        Level = LogLevel.Warning,
        Message = "Job {JobId} ({Function}) attempt {Attempt} exceeded its execution timeout of {TimeoutSeconds:F3}s; "
            + "cancellation was requested and the attempt is settling as failed."
    )]
    internal static partial void LogJobExecutionTimedOut(
        this ILogger logger,
        Guid jobId,
        string function,
        int attempt,
        double timeoutSeconds
    );

    [LoggerMessage(
        EventId = 3138,
        Level = LogLevel.Warning,
        Message = "An abandoned attempt of job {JobId} ({Function}) faulted after its execution timeout elapsed; "
            + "the late fault was discarded."
    )]
    internal static partial void LogAbandonedAttemptFaultedLate(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );

    [LoggerMessage(
        EventId = 3139,
        Level = LogLevel.Debug,
        Message = "An abandoned attempt of job {JobId} ({Function}) finished after its execution timeout elapsed; "
            + "its result was discarded."
    )]
    internal static partial void LogAbandonedAttemptCompletedLate(this ILogger logger, Guid jobId, string function);

    [LoggerMessage(
        EventId = 3140,
        Level = LogLevel.Warning,
        Message = "Persisting the terminal failure of job {JobId} ({Function}) failed after retries; lease renewal "
            + "has stopped and the stalled-reclaim sweep will recover the row per OnNodeDeath."
    )]
    internal static partial void LogJobTerminalFailureWriteFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId,
        string function
    );
}
