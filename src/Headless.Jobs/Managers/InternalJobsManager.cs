// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Coordination;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Jobs.Managers;

internal sealed partial class InternalJobsManager(
    IJobPersistenceProvider persistenceProvider,
    TimeProvider timeProvider,
    IJobsNotificationHubSender notificationHubSender,
    CronScheduleCache cronScheduleCache,
    ILogger<InternalJobsManager> logger,
    JobsRequestSerializationOptions serializationOptions,
    IGuidGenerator guidGenerator,
    IServiceProvider serviceProvider,
    SchedulerOptionsBuilder schedulerOptions
) : IInternalJobManager
{
    // Monotonic timestamp of the last stranded-child sweep. long.MinValue means "never run", so the first poll after
    // startup always sweeps and a host that starts with an already-stranded child does not wait out an interval.
    private long _lastStrandedSweepTimestamp = long.MinValue;

    // Matches the one-second reach of the stores' time-job peek: a child released by one wake is claimable by the
    // scheduler for that long.
    private static readonly TimeSpan _PeriodicWakeInterval = TimeSpan.FromSeconds(1);

    // One reference, so a pass never sees the due time of one wake with the timestamp of another.
    private volatile PeriodicWake? _lastPeriodicWake;

    // Resolved from the container rather than taken as a constructor parameter: the recovery and rebase paths are the
    // only consumers, and threading a new required dependency through every construction site (including tests that
    // legitimately do not care about telemetry) would be churn for one optional signal. Null in hosts that register no
    // instrumentation, which is a supported configuration.
    private IJobsInstrumentation? _instrumentation;

    // A multi-page activation or periodic pass evaluates one fixed high-water snapshot. Cache the complete set of
    // fingerprints for that snapshot so bounded paging does not reload every cron definition once per page.
    private readonly ConcurrentDictionary<Guid, HashSet<string>> _fingerprintsBySnapshot = new();

    // #830: definitions THIS host cannot evaluate. Owned by the manager, which is a singleton, so its lifetime is
    // exactly one process — the property that keeps a node-local timezone failure from becoming fleet-wide state.
    private readonly NodeLocalCronSuppressions _nodeLocalSuppressions = new();

    // How long a definition with an unreadable policy stays out of selection before this node reads it again.
    private static readonly TimeSpan _UnusablePolicyRetryDelay = TimeSpan.FromSeconds(30);

    private IJobsInstrumentation? _ResolveInstrumentation()
    {
        return _instrumentation ??= serviceProvider.GetService<IJobsInstrumentation>();
    }

    private IJobStateObserver[]? _stateObservers;

    private IJobStateObserver[] _ResolveStateObservers()
    {
        return _stateObservers ??= serviceProvider.GetService(typeof(IEnumerable<IJobStateObserver>))
            is IEnumerable<IJobStateObserver> observers
            ? [.. observers]
            : [];
    }

    private void _NotifyStateChanged(
        Guid jobId,
        JobType type,
        JobStatus status,
        Guid? parentId = null,
        string? functionName = null,
        int retryCount = 0,
        string? exceptionDetails = null
    )
    {
        var observers = _ResolveStateObservers();
        if (observers.Length == 0)
        {
            return;
        }

        var transition = new JobStateTransition
        {
            JobId = jobId,
            Type = type,
            ParentId = parentId,
            FunctionName = string.IsNullOrEmpty(functionName) ? null : functionName,
            Status = status,
            RetryCount = retryCount,
            ExceptionDetails = exceptionDetails,
            ObservedAt = timeProvider.GetUtcNow(),
        };

        foreach (var observer in observers)
        {
            try
            {
                observer.OnStateChanged(transition);
            }
            catch (Exception exception)
            {
                logger.LogJobStateObserverFailed(exception, observer.GetType().Name, jobId, status);
            }
        }
    }

    // Resolved lazily, like the instrumentation above, so only the recovery and rebase paths that record a metric need
    // it; AddHeadlessJobs always registers the host's bound.
    private readonly JobsMetrics _metrics = serviceProvider.GetService<JobsMetrics>() ?? JobsMetrics.Default;
    private JobsFunctionTagBound? _functionTags;

    private JobsFunctionTagBound _ResolveFunctionTags()
    {
        return _functionTags ??= serviceProvider.GetRequiredService<JobsFunctionTagBound>();
    }

    // Resolved lazily, like the instrumentation above; AddHeadlessJobs always registers an owner identity.
    private IJobsOwnerIdentity? _ownerIdentity;

    private IJobsOwnerIdentity _ResolveOwnerIdentity()
    {
        return _ownerIdentity ??= serviceProvider.GetRequiredService<IJobsOwnerIdentity>();
    }

    // Registered only with the durable store. Its absence is how the in-memory store, a single process with no fleet to
    // agree with, rebases on its own rule change; Messaging may register an INodeMembership on that host, so the
    // presence of membership cannot decide it.
    private readonly Lazy<CronFleetAgreement?> _fleetAgreement = new(serviceProvider.GetService<CronFleetAgreement>);

    // Resolved once rather than per payload read. Optional, like the fleet agreement above: a manager built without
    // the registry skips the contract check.
    private readonly Lazy<JobFunctionRegistry?> _functionRegistry = new(
        serviceProvider.GetService<JobFunctionRegistry>
    );

    private async Task<CronFingerprintSweepDeferralReason> _CheckFleetAgreementAsync(
        CancellationToken cancellationToken
    )
    {
        if (_fleetAgreement.Value is not { } fleetAgreement)
        {
            return CronFingerprintSweepDeferralReason.None;
        }

        var agreement = await fleetAgreement.CheckAsync(cancellationToken).ConfigureAwait(false);

        return agreement.Outcome switch
        {
            CronFleetAgreementOutcome.Agreed => CronFingerprintSweepDeferralReason.None,
            CronFleetAgreementOutcome.Disagreed => CronFingerprintSweepDeferralReason.FleetDisagreement,
            _ => CronFingerprintSweepDeferralReason.MembershipUnavailable,
        };
    }

    private readonly TimeSpan _strandedSweepInterval = schedulerOptions.FallbackIntervalChecker;

    // Claim the sweep slot at most once per FallbackIntervalChecker. GetNextJobs is the scheduler's hot path
    // — JobsSchedulerBackgroundService sleeps 1ms whenever work is due — and on the relational providers this backstop
    // runs a candidate scan, so sweeping per poll cost an unbounded scan at up to ~1kHz per node in EVERY deployment,
    // including ones that never enqueue a chain. The stamp is taken BEFORE the sweep (start-to-start spacing), so a
    // sweep that throws also waits out an interval instead of retrying against a struggling database every tick.
    private bool _TryEnterStrandedSweep()
    {
        var nowTimestamp = timeProvider.GetTimestamp();
        var last = Volatile.Read(ref _lastStrandedSweepTimestamp);

        // The long.MinValue arm must be tested first so GetElapsedTime never sees the sentinel.
        if (last != long.MinValue && timeProvider.GetElapsedTime(last, nowTimestamp) < _strandedSweepInterval)
        {
            return false;
        }

        // Only one caller wins the slot; a concurrent poller skips rather than double-scanning.
        return Interlocked.CompareExchange(ref _lastStrandedSweepTimestamp, nowTimestamp, last) == last;
    }

    public async Task<(JobsWakeSchedule Wake, JobExecutionState[] Functions)> GetNextJobs(
        CancellationToken cancellationToken = default
    )
    {
        // Safety net: skip (never release) idle timed children whose parent terminalized through a path that
        // missed the per-parent / set-based reconcile, so a missed terminalization can never permanently strand a
        // timed child. The skip side never makes a child eligible early, so running it before the peek is safe — it
        // can only remove candidates that must never run. Best-effort: a failure here must NOT block normal
        // scheduling; the fallback loop's set-based reconcile guarantees liveness regardless. Rate-limited to the
        // fallback cadence — this is a missed-terminalization backstop, so eventual is sufficient.
        try
        {
            if (_TryEnterStrandedSweep())
            {
                await persistenceProvider.SkipStrandedTimedChildrenAsync(cancellationToken).ConfigureAwait(false);
                await persistenceProvider
                    .FinishInterruptedSkipCascadesAsync(_InterruptedCascadeBatchSize, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
            when (cancellationToken.IsCancellationRequested && JobsStoreCancellation.Explains(exception))
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogTimedChildSafetyNetFailed(exception);
        }

        var minCronGroupTask = _GetEarliestCronJobGroupAsync(cancellationToken);
        var minTimeJobsTask = persistenceProvider.GetEarliestTimeJobsAsync(cancellationToken);
        var deadlinePeekTask = persistenceProvider.GetNextWorkflowDeadlineAsync(cancellationToken);

        await Task.WhenAll(minCronGroupTask, minTimeJobsTask, deadlinePeekTask).ConfigureAwait(false);

        var minCronGroup = await minCronGroupTask.ConfigureAwait(false);
        var minTimeJobs = await minTimeJobsTask.ConfigureAwait(false);
        var deadlinePeek = await deadlinePeekTask.ConfigureAwait(false);

        // ONE CLOCK DOMAIN (JobsWakeSchedule). Both due instants below are the store's, so the instant they are
        // measured against must be the store's too. Either read can supply it — they hit the same store on the same
        // poll — and the remaining null case (no coordination membership, or a wake driven only by an already-stored
        // occurrence, whose read reports no anchor) leaves the offset the scheduler last observed in place instead of
        // asserting the clocks agree.
        var storeNow = minCronGroup?.StoreNow ?? minTimeJobs.StoreNow ?? deadlinePeek.StoreNow;
        var cronTime = minCronGroup?.Key;
        var timeJobTime = minTimeJobs.Jobs.Length > 0 ? minTimeJobs.Jobs[0].ScheduledAt : null;
        var deadlineTime = deadlinePeek.NextWakeAt;

        if (cronTime is null && timeJobTime is null && deadlineTime is null && !deadlinePeek.HasDueExpired)
        {
            return (new JobsWakeSchedule(storeNow, WakeAtStore: null), []);
        }

        DateTimeOffset? wakeAtStore = null;
        var includeTimeJobs = false;

        if (cronTime is null && timeJobTime is not null)
        {
            includeTimeJobs = true;
            wakeAtStore = _NotBefore(timeJobTime.Value, storeNow);
        }
        else if (timeJobTime is null && cronTime is not null)
        {
            wakeAtStore = _NotBefore(cronTime.Value, storeNow);
        }
        else if (cronTime is not null && timeJobTime is not null)
        {
            // Both are clamped to the anchor first, so two already-overdue instants tie instead of ordering by how
            // far each fell behind — the same arbitration the previous clamped-duration comparison made, now with one
            // anchor under both sides rather than the store's under cron and this node's under time jobs.
            var cronWake = _NotBefore(cronTime.Value, storeNow);
            var timeJobWake = _NotBefore(timeJobTime.Value, storeNow);
            if (cronTime.Value.TruncateToSeconds() == timeJobTime.Value.TruncateToSeconds())
            {
                includeTimeJobs = true;
                wakeAtStore = cronWake < timeJobWake ? cronWake : timeJobWake;
            }
            else if (cronWake < timeJobWake)
            {
                wakeAtStore = cronWake;
            }
            else
            {
                includeTimeJobs = true;
                wakeAtStore = timeJobWake;
            }
        }

        if (deadlinePeek.HasDueExpired)
        {
            var dueNow = storeNow ?? deadlineTime ?? timeProvider.GetUtcNow();
            wakeAtStore = wakeAtStore is { } current && current < dueNow ? current : dueNow;
        }
        else if (deadlineTime is { } nextDeadlineAt)
        {
            var deadlineWake = _NotBefore(nextDeadlineAt, storeNow);
            wakeAtStore = wakeAtStore is { } current && current < deadlineWake ? current : deadlineWake;
        }

        // The group's watermarks were already advanced and committed inside _GetEarliestCronJobGroupAsync, so the
        // arbitration above may only pick the wake instant — it must never drop an advanced group. A discarded
        // group's occurrences are never materialized, and nothing re-derives an instant the watermark has passed.
        // Time jobs carry no such commitment: excluding them merely defers them to the next wake's read.
        // An advanced group is always due, but a group can also carry an occurrence stored ahead of its instant (a
        // resume or a schedule edit writes one). Claiming that on sight would dispatch the run early, so until the store
        // clock reaches it the group only supplies the wake. With no anchor there is nothing to measure against, and
        // refusing would re-poll without a delay, so the group is claimed.
        var cronItemsDue =
            minCronGroup is { Items.Length: > 0 } cronGroup
            && (storeNow is not { } cronAnchor || cronGroup.Key <= cronAnchor);

        if (cronItemsDue)
        {
            // Materialization is the authoritative store-time due decision. A lagging node clock must not make the
            // scheduler sleep after the store has committed and claimed a due occurrence; its lease is already live.
            // Waking at the anchor itself is a zero remaining; with no anchor the schedule reports zero anyway.
            wakeAtStore = storeNow ?? wakeAtStore;
        }

        var deadlinesDue =
            deadlinePeek.HasDueExpired || (deadlineTime is { } dt && (storeNow is not { } dlAnchor || dt <= dlAnchor));

        if (!includeTimeJobs && wakeAtStore is null && !deadlinesDue)
        {
            return (new JobsWakeSchedule(storeNow, WakeAtStore: null), []);
        }

        var wake = new JobsWakeSchedule(storeNow, wakeAtStore);

        JobExecutionState[] cronFunctions = [];
        JobExecutionState[] timeFunctions = [];
        JobExecutionState[] deadlineFunctions = [];

        try
        {
            // A group that is not due, or has no items (this node lost every advance race), still carries the wake
            // instant, but there is nothing to claim, so skip the provider round trip.
            if (cronItemsDue)
            {
                cronFunctions = await _QueueNextCronJobsAsync(
                        (minCronGroup!.Value.Key, minCronGroup.Value.Items),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Time jobs are claimed when the scheduler wakes for them, not when it first sees them: a claim made
            // earlier would hold a lease and a cluster-concurrency slot for work that is not running. Gating on the
            // earliest row of the peeked second is enough, because the claim's own slack covers the rest of that
            // second, so the store is never asked for a row it would refuse and the claim-conflict count stays
            // truthful. With no store anchor there is nothing to measure due-ness against, so the provider's own due
            // filter decides.
            var timeJobsDue = storeNow is not { } anchor || timeJobTime <= anchor;

            if (includeTimeJobs && minTimeJobs.Jobs.Length > 0 && timeJobsDue)
            {
                timeFunctions = await _QueueNextTimeJobsAsync(minTimeJobs.Jobs, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (deadlinesDue)
            {
                deadlineFunctions = await _ClaimExpiredWorkflowCompletionsAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Each step hands back only the rows it claimed itself. The rows of the steps before it reach the scheduler
            // through this method's return value, so once a later step throws nothing else can name them, and they would
            // stay queued under this node until their lease lapses.
            await _ReleaseAbandonedClaimsAsync([.. cronFunctions, .. timeFunctions]).ConfigureAwait(false);
            throw;
        }

        if (cronFunctions.Length == 0 && timeFunctions.Length == 0 && deadlineFunctions.Length == 0)
        {
            return (wake, []);
        }

        if (cronFunctions.Length == 0 && deadlineFunctions.Length == 0)
        {
            return (wake, timeFunctions);
        }

        if (timeFunctions.Length == 0 && deadlineFunctions.Length == 0)
        {
            return (wake, cronFunctions);
        }

        if (cronFunctions.Length == 0 && timeFunctions.Length == 0)
        {
            return (wake, deadlineFunctions);
        }

        var merged = new List<JobExecutionState>(
            cronFunctions.Length + timeFunctions.Length + deadlineFunctions.Length
        );
        HashSet<Guid>? seenTimeJobIds = null;
        merged.AddRange(cronFunctions);
        foreach (var item in timeFunctions)
        {
            seenTimeJobIds ??= [with(timeFunctions.Length + deadlineFunctions.Length)];
            if (seenTimeJobIds.Add(item.JobId))
            {
                merged.Add(item);
            }
        }

        foreach (var item in deadlineFunctions)
        {
            seenTimeJobIds ??= [with(deadlineFunctions.Length)];
            if (seenTimeJobIds.Add(item.JobId))
            {
                merged.Add(item);
            }
        }

        return (wake, [.. merged]);
    }

    // Clamps a due instant forward to the store anchor, so an overdue instant becomes "wake now" rather than a
    // negative remaining. With no anchor the instant stands as read.
    private static DateTimeOffset _NotBefore(DateTimeOffset target, DateTimeOffset? storeNow)
    {
        return storeNow is { } anchor && target < anchor ? anchor : target;
    }

    private JobExecutionState _BuildQueuedTimeJobContext(TimeJobEntity timeJob)
    {
        var context = new JobExecutionState
        {
            FunctionName = timeJob.Function,
            ContractVersion = timeJob.ContractVersion,
            CorrelationId = timeJob.CorrelationId,
            CausationId = timeJob.CausationId,
            TraceParent = timeJob.TraceParent,
            JobId = timeJob.Id,
            Type = JobType.TimeJob,
            Retries = timeJob.Retries,
            RetryCount = timeJob.RetryCount,
            RetryDelays = timeJob.RetryDelays,
            TenantId = timeJob.TenantId,
            Culture = timeJob.Culture,
            UICulture = timeJob.UICulture,
            ParentId = timeJob.ParentId,
            WorkflowId = timeJob.WorkflowId,
            JoinId = timeJob.JoinId,
            JoinPolicy = timeJob.JoinPolicy,
            StepName = timeJob.StepName,
            ResultName = timeJob.ResultName,
            ResultVersion = timeJob.ResultVersion,
            DecisionPath = timeJob.DecisionPath,
            DeclaredDecisionPaths = timeJob.DeclaredDecisionPaths,
            SelectedDecisionPath = timeJob.SelectedDecisionPath,
            HasDirectWaitChild = timeJob.HasDirectWaitChild,
            HasStaticCompensation = timeJob.HasStaticCompensation,
            CompensationForStepId = timeJob.CompensationForStepId,
            CompensationOrdinal = timeJob.CompensationOrdinal,
            CompensationAttemptTimeoutTicks = timeJob.CompensationAttemptTimeoutTicks,
            ScheduledAt = timeJob.ScheduledAt ?? timeProvider.GetUtcNow(),
            ClaimOwner = timeJob.Lease.Holder,
            ClaimGeneration = timeJob.Lease.Generation,
        };

        // The provider already hydrated the tree bounded to MaxChainDepth; recurse the whole thing so a chain
        // deeper than the grandchild level is executed with each descendant's own RunCondition/RetryCount intact
        // (omitting RetryCount here would reset the retry budget after restart, a regression that shipped once).
        foreach (var child in timeJob.Children)
        {
            context.TimeJobChildren.Add(_BuildQueuedTimeJobChildContext(child, context.ClaimOwner));
        }

        return context;
    }

    // Descendants run under the root's claim: the claim stamps every descendant with the root's holder and deadline,
    // and gives each one its own generation, so each descendant fences its own writes on its own generation.
    private static JobExecutionState _BuildQueuedTimeJobChildContext(TimeJobEntity child, string? claimOwner)
    {
        var childContext = new JobExecutionState
        {
            FunctionName = child.Function,
            ContractVersion = child.ContractVersion,
            CorrelationId = child.CorrelationId,
            CausationId = child.CausationId,
            TraceParent = child.TraceParent,
            JobId = child.Id,
            Type = JobType.TimeJob,
            Retries = child.Retries,
            RetryCount = child.RetryCount,
            TenantId = child.TenantId,
            Culture = child.Culture,
            UICulture = child.UICulture,
            RetryDelays = child.RetryDelays,
            ParentId = child.ParentId,
            WorkflowId = child.WorkflowId,
            StepName = child.StepName,
            ResultName = child.ResultName,
            ResultVersion = child.ResultVersion,
            DecisionPath = child.DecisionPath,
            DeclaredDecisionPaths = child.DeclaredDecisionPaths,
            SelectedDecisionPath = child.SelectedDecisionPath,
            HasDirectWaitChild = child.HasDirectWaitChild,
            HasStaticCompensation = child.HasStaticCompensation,
            CompensationForStepId = child.CompensationForStepId,
            CompensationOrdinal = child.CompensationOrdinal,
            CompensationAttemptTimeoutTicks = child.CompensationAttemptTimeoutTicks,
            RunCondition = child.RunCondition ?? RunCondition.OnAnyCompletedStatus,
            ClaimOwner = claimOwner,
            ClaimGeneration = child.Lease.Generation,
        };

        foreach (var grandChild in child.Children)
        {
            childContext.TimeJobChildren.Add(_BuildQueuedTimeJobChildContext(grandChild, claimOwner));
        }

        return childContext;
    }

    // Bounds the projection read. The scheduler wants the earliest instant and whatever ties it, not a page of work;
    // anything beyond this lands on the following wake. Sized well above any realistic same-instant tie count.
    private const int _MaxCronDispatchCandidates = 64;

    // Concurrent advances per wave. Sized so one wave covers a single advance's round-trip latency without letting a
    // cluster open (nodes x tie-group) connections at once; the pool, not the CPU, is the scarce resource here.
    private const int _MaxAdvanceConcurrency = 8;

    private const string _HostShutdownReason = "interrupted by host shutdown";

    private async Task<(
        DateTimeOffset Key,
        DateTimeOffset? StoreNow,
        JobManagerDispatchContext[] Items
    )?> _GetEarliestCronJobGroupAsync(CancellationToken cancellationToken = default)
    {
        // The occurrence read no longer derives its filter from the definition read (an empty id set searches every
        // definition per the provider contract), so the two are independent and overlap instead of serializing —
        // matching how GetNextJobs already overlaps its cron and time-job reads. Both are uncached by construction,
        // so serializing them would cost a guaranteed extra round trip on every wake on every node.
        var pollStartedAt = timeProvider.GetUtcNow();
        var candidatesTask = _ReadSelectableCandidatesAsync(cancellationToken);
        var earliestOccurrenceTask = persistenceProvider.GetEarliestAvailableCronOccurrenceAsync([], cancellationToken);

        await Task.WhenAll(candidatesTask, earliestOccurrenceTask).ConfigureAwait(false);

        var candidates = await candidatesTask.ConfigureAwait(false);
        var earliestAvailableCronOccurrence = await earliestOccurrenceTask.ConfigureAwait(false);

        var group = await _EarliestCronJobGroupAsync(candidates, earliestAvailableCronOccurrence, cancellationToken)
            .ConfigureAwait(false);

        if (
            candidates?.StoreNow is not { } storeNow
            || _nodeLocalSuppressions.NextHoldExpiry(pollStartedAt) is not { } until
        )
        {
            return group;
        }

        // A held definition leaves the candidate read, so its retry has to bound the sleep or nothing wakes for it.
        var remaining = until - timeProvider.GetUtcNow();
        var retryAt = storeNow + (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);

        // A due group with items was already advanced and must still be claimed.
        return group is { } found && (found.Next <= retryAt || (found.Items.Length > 0 && found.Next <= storeNow))
            ? found
            : (retryAt, storeNow, []);
    }

    /// <summary>
    /// Reads the earliest candidates THIS NODE can actually evaluate, resuming past whole pages it cannot rather than
    /// filtering an already-truncated one.
    /// </summary>
    /// <remarks>
    /// The containment half of #830. Dropping the durable defer for a node-local timezone failure means the query
    /// keeps returning that definition here, where resolution fails again on every wake — so without a per-candidate
    /// guard one unresolvable definition would abort the whole cycle and stall this node's scheduling of every
    /// unrelated cron and time job.
    /// <para>
    /// The guard cannot be a post-read filter. The read is bounded, so a page whose candidates are all suppressed
    /// would empty on every poll and a healthy definition ordered behind it would never enter the window — trading a
    /// stalled node for a starved definition. Resuming from the page's last ordering key pushes the exclusion into the
    /// next query instead, and because the cursor strictly advances the loop terminates at the last definition.
    /// </para>
    /// </remarks>
    private async Task<CronDispatchCandidates?> _ReadSelectableCandidatesAsync(CancellationToken cancellationToken)
    {
        CronDispatchCandidateCursor? after = null;
        DateTimeOffset? storeNow = null;

        // Still anchored when every definition is set aside, so a held one's retry can be measured on the store clock.
        CronDispatchCandidates? _NoneSelectable() =>
            storeNow is { } anchor ? new CronDispatchCandidates { Candidates = [], StoreNow = anchor } : null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await persistenceProvider
                .GetEarliestCronDispatchCandidatesAsync(_MaxCronDispatchCandidates, after, cancellationToken)
                .ConfigureAwait(false);

            if (page is not { Candidates.Count: > 0 })
            {
                return _NoneSelectable();
            }

            storeNow = page.StoreNow;
            var selectable = _SelectableOnThisNode(page.Candidates);

            if (selectable is null)
            {
                // Nothing was suppressed, which is the only outcome a healthy node ever takes. The page is returned
                // exactly as read, so the common path costs no allocation and no extra round trip.
                return page;
            }

            if (selectable.Count > 0)
            {
                return new CronDispatchCandidates { Candidates = selectable, StoreNow = page.StoreNow };
            }

            // A short page means the store had nothing beyond it, so there is no healthy definition hiding behind this
            // one and this node genuinely has no cron work to wake for.
            if (page.Candidates.Count < _MaxCronDispatchCandidates)
            {
                return _NoneSelectable();
            }

            var last = page.Candidates[^1];
            after = new CronDispatchCandidateCursor(last.NextDueAt, last.CronJobId);
        }
    }

    /// <summary>
    /// Drops the candidates this host cannot evaluate, returning <see langword="null"/> when it dropped none so the
    /// caller can keep the page it already has.
    /// </summary>
    private List<CronDispatchCandidate>? _SelectableOnThisNode(IReadOnlyList<CronDispatchCandidate> candidates)
    {
        List<CronDispatchCandidate>? retained = null;

        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];

            if (_IsSelectableHere(candidate))
            {
                retained?.Add(candidate);

                continue;
            }

            // First suppressed candidate on this page: materialize whatever preceded it. Pages with nothing suppressed
            // — every page on every healthy node — never reach this line and never allocate.
            retained ??= [.. candidates.Take(index)];
        }

        return retained;
    }

    private bool _IsSelectableHere(CronDispatchCandidate candidate)
    {
        if (
            _nodeLocalSuppressions.IsSuppressed(candidate.CronJobId, candidate.ScheduleRevision)
            || _nodeLocalSuppressions.IsHeld(candidate.CronJobId, candidate.ScheduleRevision, timeProvider.GetUtcNow())
        )
        {
            return false;
        }

        if (cronScheduleCache.CanResolveTimeZone(candidate.TimeZoneId))
        {
            return true;
        }

        // Node-local, so nothing durable is written: a peer whose timezone database resolves this zone must keep
        // dispatching the definition. Logged once per revision rather than once per poll — the scheduler wakes at up
        // to ~1 kHz whenever work is due, and a per-poll warning would bury the signal it is meant to raise.
        if (_nodeLocalSuppressions.Suppress(candidate.CronJobId, candidate.ScheduleRevision))
        {
            logger.LogUnresolvableCronTimeZone(
                candidate.CronJobId,
                candidate.FunctionName,
                candidate.TimeZoneId ?? "<default>"
            );
        }

        return false;
    }

    /// <summary>
    /// Turns the indexed projection read into the group to dispatch. Only definitions the STORE considers due are
    /// advanced, and only an advanced definition has its expression evaluated — a definition that is not due costs an
    /// index entry and nothing more.
    /// </summary>
    private async Task<(
        DateTimeOffset Next,
        DateTimeOffset? StoreNow,
        JobManagerDispatchContext[] Items
    )?> _EarliestCronJobGroupAsync(
        CronDispatchCandidates? candidates,
        CronJobOccurrenceEntity earliestStored,
        CancellationToken cancellationToken
    )
    {
        DateTimeOffset? wakeInstant = null;
        DateTimeOffset? dispatchInstant = null;
        List<JobManagerDispatchContext>? dispatched = null;
        var storedConsumed = false;

        if (candidates is { Candidates.Count: > 0 })
        {
            // The projection IS the wake instant. Nothing is recomputed here, which is the point: the store already
            // decided when this definition next comes up.
            var earliestProjection = candidates.Candidates[0].NextDueAt;
            wakeInstant = earliestProjection;

            // Decide which group wins BEFORE advancing anything. The advance commits durable state: a watermark moved
            // past an instant this method then declines to return is an occurrence nothing will ever materialize, and
            // slice 1 has no recovery path to re-derive it. An already-materialized occurrence that sorts strictly
            // earlier wins outright, so in that case nothing advances and the projection waits for the next wake.
            var storedWinsOutright = earliestStored is not null && earliestStored.ScheduledAt < earliestProjection;

            // Due-ness compares two values from one server snapshot, so it is the store's decision, not this node's.
            // The advance re-asserts it atomically, so this comparison selects work rather than authorizing it.
            if (!storedWinsOutright && earliestProjection <= candidates.StoreNow)
            {
                // Ordered by projection, so the tie group is a prefix.
                var tieGroup = candidates.Candidates.TakeWhile(x => x.NextDueAt == earliestProjection).ToArray();

                // Decide whether the peeked row sits at this tie group's instant BEFORE any I/O starts. This is a pure
                // comparison, and resolving it up front is what lets the advances run concurrently without racing on
                // `storedConsumed`.
                //
                // A row already sitting at this instant is REUSED, not duplicated — the atomic advance recognizes
                // it and hands it back on the dispatch context, while the watermark still moves past the instant
                // (skipping the advance instead would leave the definition due forever). Marking it consumed here
                // rather than only after a successful advance is what keeps the fallback append below from emitting
                // the same row a second time.
                for (var index = 0; index < tieGroup.Length; index++)
                {
                    if (
                        earliestStored is not null
                        && earliestStored.CronJobId == tieGroup[index].CronJobId
                        && earliestStored.ScheduledAt == tieGroup[index].NextDueAt
                    )
                    {
                        storedConsumed = true;
                    }
                }

                // Each candidate targets a disjoint row fenced by its own watermark/revision CAS, so concurrent
                // materializations across definitions never contend and the exactly-one-winner guarantee is
                // unchanged. The bound keeps an N-node cluster from opening N x group-size connections at once.
                var calendars = new ScheduleCalendars(persistenceProvider);

                for (var offset = 0; offset < tieGroup.Length; offset += _MaxAdvanceConcurrency)
                {
                    var waveLength = Math.Min(_MaxAdvanceConcurrency, tieGroup.Length - offset);
                    var wave = new Task<JobManagerDispatchContext?>[waveLength];

                    for (var index = 0; index < waveLength; index++)
                    {
                        var candidate = tieGroup[offset + index];

                        // A definition with no position yet — seeded before this field existed, or created by a
                        // path that did not set it — is initialized from the CREATION rule (watermark at the store's
                        // instant) and never from its occurrence history. That is what makes an upgrade unable to
                        // replay a backlog: an unset watermark sorts first and would otherwise look infinitely behind.
                        wave[index] =
                            candidate.NextDueAt == default
                                ? _InitializeAndSkipDispatchAsync(
                                    candidate,
                                    candidates.StoreNow,
                                    calendars,
                                    cancellationToken
                                )
                                : _TryAdvanceForDispatchAsync(
                                    candidate,
                                    candidates.StoreNow,
                                    calendars,
                                    cancellationToken
                                );
                    }

                    var waveResults = await Task.WhenAll(wave).ConfigureAwait(false);

                    // Appended in candidate order: the claim path preserves the order it is given, and a wave-ordered
                    // result set would make dispatch order depend on completion timing.
                    foreach (var context in waveResults)
                    {
                        if (context is not null)
                        {
                            (dispatched ??= []).Add(context);

                            // Atomic materialization recognizes an existing occurrence inside the same transition as
                            // the schedule position. If it returned the peeked row, do not append that row again below.
                            if (earliestStored is not null && context.NextCronOccurrence?.Id == earliestStored.Id)
                            {
                                storedConsumed = true;
                            }
                        }
                    }
                }

                if (dispatched is { Count: > 0 })
                {
                    dispatchInstant = earliestProjection;
                }
            }
        }

        if (earliestStored is not null && !storedConsumed)
        {
            var storedTime = earliestStored.ScheduledAt;
            var storedItem = new JobManagerDispatchContext(earliestStored.CronJobId)
            {
                FunctionName = earliestStored.CronJob.Function,
                Expression = earliestStored.CronJob.Expression,
                TimeZoneId = earliestStored.CronJob.TimeZoneId,
                IsPaused = earliestStored.CronJob.IsPaused,
                ScheduleRevision = earliestStored.CronJob.ScheduleRevision,
                Retries = earliestStored.CronJob.Retries,
                RetryDelays = earliestStored.CronJob.RetryDelays,
                OnNodeDeath = earliestStored.CronJob.OnNodeDeath,
                NextCronOccurrence = new NextCronOccurrence(earliestStored.Id, earliestStored.CreatedAt)
                {
                    RecoveredFrom = earliestStored.RecoveredFrom,
                },
            };

            if (dispatchInstant is not null)
            {
                // storedTime < dispatchInstant is unreachable by construction: storedWinsOutright above suppresses the
                // advance entirely in that case, so reaching here means the stored occurrence is at or after the
                // dispatched instant. Same instant merges into the group; later waits for the next wake, keeping its
                // durable row untouched.
                if (storedTime == dispatchInstant.Value)
                {
                    dispatched!.Add(storedItem);
                }

                return (dispatchInstant.Value, candidates?.StoreNow, dispatched!.ToArray());
            }

            // Nothing advanced this wake, so the stored occurrence is the only thing to claim. The wake instant is
            // still whichever comes first: sleeping all the way to a stored occurrence while a projection falls due
            // sooner would dispatch that projection late by the difference.
            if (wakeInstant is not null && wakeInstant.Value < storedTime)
            {
                return (wakeInstant.Value, candidates?.StoreNow, []);
            }

            return (storedTime, candidates?.StoreNow, [storedItem]);
        }

        if (dispatchInstant is not null)
        {
            return (dispatchInstant.Value, candidates?.StoreNow, dispatched!.ToArray());
        }

        // Nothing to claim, but still report the earliest projection so the loop sleeps to it rather than to a
        // recomputed instant. A lost advance race lands here too: the winner moved the projection, so the next wake
        // reads the new one.
        return wakeInstant is null ? null : (wakeInstant.Value, candidates?.StoreNow, []);
    }

    /// <summary>
    /// Initializes a positionless definition from the store's instant and dispatches nothing this wake, so it can
    /// share the advance wave's result shape. The definition becomes selectable at its real projection on the next
    /// wake without treating history as missed work.
    /// </summary>
    /// <remarks>
    /// Uses the same compare-and-advance as ordinary dispatch — the unset watermark is the observed value — so two
    /// nodes initializing the same definition converge on one position instead of racing.
    /// </remarks>
    private async Task<JobManagerDispatchContext?> _InitializeAndSkipDispatchAsync(
        CronDispatchCandidate candidate,
        DateTimeOffset storeNow,
        ScheduleCalendars calendars,
        CancellationToken cancellationToken
    )
    {
        await _InitializeSchedulePositionAsync(candidate, storeNow, calendars, cancellationToken).ConfigureAwait(false);

        return null;
    }

    /// <summary>
    /// Gives a definition its first schedule position, anchored at the store's instant rather than at anything in its
    /// history, so nothing before this moment is ever treated as missed.
    /// </summary>
    /// <remarks>
    /// Uses the same compare-and-advance as ordinary dispatch — the unset watermark IS the observed value — so two
    /// nodes initializing the same definition converge on one position instead of racing.
    /// </remarks>
    private async Task _InitializeSchedulePositionAsync(
        CronDispatchCandidate candidate,
        DateTimeOffset storeNow,
        ScheduleCalendars calendars,
        CancellationToken cancellationToken
    )
    {
        var (usable, calendar) = await _TryGetCalendarAsync(candidate, calendars, cancellationToken)
            .ConfigureAwait(false);

        if (!usable)
        {
            return;
        }

        var firstOccurrence = cronScheduleCache.GetNextOccurrenceOrDefault(
            candidate.Expression,
            storeNow,
            candidate.TimeZoneId,
            calendar
        );

        await persistenceProvider
            .AdvanceCronScheduleAsync(
                new CronScheduleAdvance
                {
                    CronJobId = candidate.CronJobId,
                    ObservedReconciledThrough = candidate.ReconciledThrough,
                    ObservedNextDueAt = candidate.NextDueAt,
                    ExpectedScheduleRevision = candidate.ScheduleRevision,
                    ReconciledThrough = storeNow,
                    NextDueAt = firstOccurrence ?? DateTimeOffset.MaxValue,
                    // Stamped with the position it describes, so the sweep can tell a definition positioned under
                    // current rules from one carrying no record of how it was positioned at all.
                    EvaluationFingerprint = cronScheduleCache.ComputeEvaluationFingerprint(
                        candidate.TimeZoneId,
                        calendar
                    ),
                    SchedulePolicyVersion = calendar?.Version,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // A definition whose policy cannot be read does not fire: running outside an unknown calendar is the one outcome
    // a policy exists to prevent. It is also set aside for a while, because left in place it would stay the earliest
    // due definition and keep every later one from being selected.
    private async ValueTask<(bool Usable, ScheduleCalendar? Calendar)> _TryGetCalendarAsync(
        CronDispatchCandidate candidate,
        ScheduleCalendars calendars,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var calendar = await calendars
                .GetAsync(candidate.SchedulePolicyName, cancellationToken)
                .ConfigureAwait(false);
            _nodeLocalSuppressions.Release(candidate.CronJobId);

            return (true, calendar);
        }
        catch (Exception exception) when (exception is JobSchedulePolicyNotFoundException or ArgumentException)
        {
            _HoldForUnusablePolicy(candidate, exception);

            return (false, null);
        }
    }

    private void _HoldForUnusablePolicy(CronDispatchCandidate candidate, Exception exception)
    {
        var until = timeProvider.GetUtcNow() + _UnusablePolicyRetryDelay;

        if (_nodeLocalSuppressions.Hold(candidate.CronJobId, candidate.ScheduleRevision, until))
        {
            logger.LogUnusableSchedulePolicy(exception, candidate.CronJobId, candidate.FunctionName);
        }
    }

    /// <summary>
    /// Resolves a backlog under the definition's recovery policy and, when a run was produced, returns the dispatch
    /// context that will claim it.
    /// </summary>
    /// <remarks>
    /// The watermark lands on the recovery instant under both policies, so the backlog they resolved is never
    /// reconsidered. A schedule whose interval is shorter than the wake latency will legitimately re-enter recovery on
    /// the following wake — that is the correct outcome, not a fault.
    /// </remarks>
    private async Task<JobManagerDispatchContext?> _ApplyRecoveryForDispatchAsync(
        CronDispatchCandidate candidate,
        CronPendingEvaluation pending,
        DateTimeOffset earliestMissedAt,
        DateTimeOffset storeNow,
        DateTimeOffset dueAt,
        ScheduleCalendar? calendar,
        CancellationToken cancellationToken
    )
    {
        // The projection restarts from the recovery instant, not from the backlog, so nothing already resolved can be
        // selected again.
        var nextAfterRecovery = cronScheduleCache.GetNextOccurrenceOrDefault(
            candidate.Expression,
            storeNow,
            candidate.TimeZoneId,
            calendar
        );
        var boundedProgressThrough = pending.LatestPendingAt ?? storeNow;
        var nextAfterBoundedProgress = cronScheduleCache.GetNextOccurrenceOrDefault(
            candidate.Expression,
            boundedProgressThrough,
            candidate.TimeZoneId,
            calendar
        );

        RecurringWorkflowRun? workflow = null;

        if (candidate.IsWorkflow && candidate.OnMissedRun == MissedRunPolicy.Coalesce)
        {
            // Due at the recovery instant, or at the window opening a blackout deferred it to, so maximum lateness
            // measures the wait from then and not the outage.
            workflow = await _BuildRecurringWorkflowAsync(candidate, dueAt, cancellationToken).ConfigureAwait(false);

            if (workflow is null)
            {
                return null;
            }
        }

        var recovery = await persistenceProvider
            .ApplyCronRecoveryAsync(
                new CronRecoveryRequest
                {
                    CronJobId = candidate.CronJobId,
                    ObservedReconciledThrough = candidate.ReconciledThrough,
                    ObservedNextDueAt = candidate.NextDueAt,
                    ExpectedScheduleRevision = candidate.ScheduleRevision,
                    RecoveredThrough = storeNow,
                    NextDueAt = nextAfterRecovery ?? DateTimeOffset.MaxValue,
                    EvaluationFingerprint = cronScheduleCache.ComputeEvaluationFingerprint(
                        candidate.TimeZoneId,
                        calendar
                    ),
                    BoundedProgressThrough = boundedProgressThrough,
                    NextDueAfterBoundedProgress = nextAfterBoundedProgress ?? DateTimeOffset.MaxValue,
                    EvaluationSaturated = pending.CountSaturated,
                    Policy = candidate.OnMissedRun,
                    EarliestMissedAt = earliestMissedAt,
                    MissedInstants = pending.PendingInstants,
                    CoalescedOccurrenceId = guidGenerator.Create(),
                    OnNodeDeath = candidate.OnNodeDeath,
                    AuditAt = storeNow,
                    Workflow = workflow,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (recovery is null)
        {
            // Another node recovered this backlog first. Ordinary on a cluster; nothing was written by this node.
            return null;
        }

        _ResolveInstrumentation()
            ?.LogCronRecoveryApplied(
                candidate.CronJobId,
                candidate.FunctionName,
                candidate.OnMissedRun,
                pending.PendingCount,
                pending.CountSaturated,
                earliestMissedAt,
                pending.LatestPendingAt ?? earliestMissedAt,
                recovery.SkippedOccurrenceCount
            );

        _metrics.CronOccurrencesSkipped(
            _ResolveFunctionTags(),
            JobsMetrics.SkipReasonMissedRun,
            candidate.FunctionName,
            recovery.SkippedOccurrenceCount
        );

        if (recovery.OverlapSkippedRun is { } overlapSkippedRun)
        {
            // The coalesced run was established and then recorded as skipped: an earlier occurrence is still
            // unfinished and the definition forbids overlap. Nothing is left to claim.
            _metrics.CronOccurrencesSkipped(
                _ResolveFunctionTags(),
                JobsMetrics.SkipReasonOverlap,
                candidate.FunctionName,
                1
            );
            _ResolveInstrumentation()
                ?.LogCronOccurrenceSkippedForOverlap(
                    candidate.CronJobId,
                    candidate.FunctionName,
                    overlapSkippedRun.Id,
                    overlapSkippedRun.ScheduledAt,
                    isRecoveryRun: true
                );

            return null;
        }

        if (recovery.CoalescedRun is null)
        {
            // Skip materialized nothing, or coalesce found every missed instant already accounted for by executing or
            // terminal rows. Either way there is nothing for this wake to claim.
            return null;
        }

        if (recovery.CoalescedRun.WorkflowInstanceId is { } recoveredWorkflowId)
        {
            // The occurrence only records the firing; the workflow's time jobs carry the work.
            await _SignalRecurringWorkflowStartedAsync(recoveredWorkflowId, storeNow).ConfigureAwait(false);
            return null;
        }

        if (recovery.CoalescedRun.ScheduledAt != earliestMissedAt)
        {
            // Coalesce stepped past the occupied earliest instant, so the run's instant no longer matches this
            // wake's dispatch key and the keyed claim would find zero rows. The run is durably Idle at a past
            // instant — exactly the shape the timed-out sweep claims (~1s), the same path that already recovers a
            // coalesced run whose caller crashed after commit. Deliberately deferred rather than re-keyed.
            return null;
        }

        return new JobManagerDispatchContext(candidate.CronJobId)
        {
            FunctionName = candidate.FunctionName,
            Expression = candidate.Expression,
            TimeZoneId = candidate.TimeZoneId,
            IsPaused = false,
            ScheduleRevision = candidate.ScheduleRevision,
            Retries = candidate.Retries,
            RetryDelays = candidate.RetryDelays,
            OnNodeDeath = candidate.OnNodeDeath,
            NextCronOccurrence = new NextCronOccurrence(recovery.CoalescedRun.Id, recovery.CoalescedRun.CreatedAt)
            {
                RecoveredFrom = recovery.CoalescedRun.RecoveredFrom,
            },
        };
    }

    // The coalesced catch-up run never fires inside a blackout. Only the projection moves, to the next admitted
    // instant: the watermark keeps the backlog owed, so a restart or a policy change in between loses nothing.
    private async Task _DeferRecoveryAsync(
        CronDispatchCandidate candidate,
        ScheduleCalendar calendar,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken
    )
    {
        var opening = calendar.NextAdmitted(storeNow) ?? DateTimeOffset.MaxValue;

        if (candidate.NextDueAt == opening)
        {
            return;
        }

        var committed = await persistenceProvider
            .AdvanceCronScheduleAsync(
                new CronScheduleAdvance
                {
                    CronJobId = candidate.CronJobId,
                    ObservedReconciledThrough = candidate.ReconciledThrough,
                    ObservedNextDueAt = candidate.NextDueAt,
                    ExpectedScheduleRevision = candidate.ScheduleRevision,
                    ReconciledThrough = candidate.ReconciledThrough,
                    NextDueAt = opening,
                    EvaluationFingerprint = cronScheduleCache.ComputeEvaluationFingerprint(
                        candidate.TimeZoneId,
                        calendar
                    ),
                    SchedulePolicyVersion = calendar.Version,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _WakeSchedulerFor(committed?.NextDueAt);
    }

    /// <summary>
    /// Atomically materializes one due definition's occurrence with its new schedule position and, when the result is
    /// non-terminal, returns the context that a later provider operation may claim.
    /// </summary>
    private async Task<JobManagerDispatchContext?> _TryAdvanceForDispatchAsync(
        CronDispatchCandidate candidate,
        DateTimeOffset storeNow,
        ScheduleCalendars calendars,
        CancellationToken cancellationToken
    )
    {
        var (usable, calendar) = await _TryGetCalendarAsync(candidate, calendars, cancellationToken)
            .ConfigureAwait(false);

        if (!usable)
        {
            return null;
        }

        // A projection made under another revision of the calendar, or one the calendar now excludes, is re-derived
        // before anything fires. The watermark stays, so what the current rules still owe is not lost.
        if (
            calendar is not null
            && (
                candidate.SchedulePolicyVersion != calendar.Version
                || (candidate.NextDueAt != DateTimeOffset.MaxValue && !calendar.IsAdmitted(candidate.NextDueAt))
            )
        )
        {
            var rebased = cronScheduleCache.GetNextOccurrenceOrDefault(
                candidate.Expression,
                candidate.ReconciledThrough,
                candidate.TimeZoneId,
                calendar
            );
            var fingerprint = cronScheduleCache.ComputeEvaluationFingerprint(candidate.TimeZoneId, calendar);
            _WakeSchedulerFor(
                await _RebaseAsync(candidate, fingerprint, rebased, calendar, cancellationToken).ConfigureAwait(false)
            );

            return null;
        }

        // Misfire check before ordinary dispatch. A definition whose watermark fell behind must not be dispatched one
        // tick at a time — that would replay the whole backlog occurrence by occurrence, which is the behavior the
        // recovery policies exist to replace.
        var pending = cronScheduleCache.EvaluatePending(
            candidate.Expression,
            candidate.TimeZoneId,
            candidate.ReconciledThrough,
            storeNow,
            candidate.MissedRunGraceSeconds,
            calendar: calendar
        );

        if (pending.IsRecovery && pending.EarliestPendingAt is { } earliestMissed)
        {
            var dueAt = storeNow;

            if (calendar is not null && candidate.OnMissedRun == MissedRunPolicy.Coalesce)
            {
                if (!calendar.IsAdmitted(storeNow))
                {
                    await _DeferRecoveryAsync(candidate, calendar, storeNow, cancellationToken).ConfigureAwait(false);

                    return null;
                }

                // A projection later than the first owed instant is a window opening an earlier pass deferred to; the
                // one catch-up run belongs to that instant.
                if (candidate.NextDueAt > earliestMissed && candidate.NextDueAt <= storeNow)
                {
                    dueAt = candidate.NextDueAt;
                    earliestMissed = dueAt;
                    // The backlog is now this one instant. Left saturated, the store would confine its inspection to
                    // the walked prefix and miss a row already standing at the opening.
                    pending = pending with
                    {
                        PendingInstants = [dueAt],
                        CountSaturated = false,
                        LatestPendingAt = dueAt,
                    };
                }
            }

            return await _ApplyRecoveryForDispatchAsync(
                    candidate,
                    pending,
                    earliestMissed,
                    storeNow,
                    dueAt,
                    calendar,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Deriving a fire time from an expression is tz-database authority and stays here; the store owns
        // due-ness and the fence, never the derivation.
        //
        // The pending walk above already evaluated this. It stops at the first instant past storeNow, and when its
        // last pending instant IS the due one, that stopping value is by definition
        // GetNextOccurrenceOrDefault(expression, candidate.NextDueAt, timeZoneId) — same function, same input. Reusing
        // it removes the third evaluation from the ordinary tick, which is the hottest path in the scheduler. The
        // equality check is what keeps that sound: if the walk ended somewhere else (a backlog, or a projection that
        // disagrees with the watermark-derived instant), the value is not interchangeable and we derive it properly.
        var nextAfterDue =
            pending.LatestPendingAt == candidate.NextDueAt
                ? pending.NextAfterPendingAt
                : cronScheduleCache.GetNextOccurrenceOrDefault(
                    candidate.Expression,
                    candidate.NextDueAt,
                    candidate.TimeZoneId,
                    calendar
                );

        RecurringWorkflowRun? dueWorkflow = null;

        if (candidate.IsWorkflow)
        {
            dueWorkflow = await _BuildRecurringWorkflowAsync(candidate, candidate.NextDueAt, cancellationToken)
                .ConfigureAwait(false);

            if (dueWorkflow is null)
            {
                return null;
            }
        }

        var materialized = await persistenceProvider
            .MaterializeCronScheduleOccurrenceAsync(
                new CronScheduleMaterialization
                {
                    Advance = new CronScheduleAdvance
                    {
                        CronJobId = candidate.CronJobId,
                        ObservedReconciledThrough = candidate.ReconciledThrough,
                        ObservedNextDueAt = candidate.NextDueAt,
                        ExpectedScheduleRevision = candidate.ScheduleRevision,
                        ReconciledThrough = candidate.NextDueAt,
                        // A schedule with no further occurrence (an exhausted or unparseable expression) parks its
                        // projection beyond any wake. Leaving the old projection in place would keep the definition
                        // permanently due and spin the scheduler at its minimum sleep forever.
                        NextDueAt = nextAfterDue ?? DateTimeOffset.MaxValue,
                        // The new projection was derived under this node's rules, so the row names them. Another
                        // node's fingerprint left in place would claim a projection its rules never produced.
                        EvaluationFingerprint = cronScheduleCache.ComputeEvaluationFingerprint(
                            candidate.TimeZoneId,
                            calendar
                        ),
                        SchedulePolicyVersion = calendar?.Version,
                        RequireProjectionDue = true,
                    },
                    ScheduledAt = candidate.NextDueAt,
                    Workflow = dueWorkflow,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (materialized.Outcome is CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap)
        {
            // The skipped row already accounts for the instant and the position moved past it; the claim path must
            // never see it.
            _metrics.CronOccurrencesSkipped(
                _ResolveFunctionTags(),
                JobsMetrics.SkipReasonOverlap,
                candidate.FunctionName,
                1
            );

            if (materialized.OccurrenceId is { } skippedId)
            {
                _ResolveInstrumentation()
                    ?.LogCronOccurrenceSkippedForOverlap(
                        candidate.CronJobId,
                        candidate.FunctionName,
                        skippedId,
                        candidate.NextDueAt,
                        isRecoveryRun: false
                    );
            }

            return null;
        }

        if (
            materialized.Outcome
            is CronScheduleMaterializationOutcome.LostFence
                or CronScheduleMaterializationOutcome.NotDue
                or CronScheduleMaterializationOutcome.OccurrenceAlreadyTerminal
        )
        {
            // A losing/future definition changes nothing; a terminal occurrence already accounts for the instant.
            // All are ordinary scheduler outcomes and none should reach the claim path.
            return null;
        }

        if (dueWorkflow is not null)
        {
            if (materialized.WorkflowInstanceId is { } startedWorkflowId)
            {
                await _SignalRecurringWorkflowStartedAsync(startedWorkflowId, candidate.NextDueAt)
                    .ConfigureAwait(false);
            }

            return null;
        }

        if (materialized.OccurrenceId is not { } occurrenceId || materialized.OccurrenceCreatedAt is not { } createdAt)
        {
            throw new InvalidOperationException("A committed cron materialization returned no occurrence identity.");
        }

        return new JobManagerDispatchContext(candidate.CronJobId)
        {
            FunctionName = candidate.FunctionName,
            Expression = candidate.Expression,
            TimeZoneId = candidate.TimeZoneId,
            IsPaused = false,
            ScheduleRevision = candidate.ScheduleRevision,
            Retries = candidate.Retries,
            RetryDelays = candidate.RetryDelays,
            OnNodeDeath = materialized.OnNodeDeath ?? candidate.OnNodeDeath,
            NextCronOccurrence = new NextCronOccurrence(occurrenceId, createdAt),
        };
    }

    public async Task<JobExecutionState[]> SetTickersInProgress(
        JobExecutionState[] resources,
        CancellationToken cancellationToken = default
    )
    {
        var stampedResources = await _ApplyUnifiedContextAsync(
                resources,
                static claimOwner =>
                    new JobExecutionState { FunctionName = string.Empty, ClaimOwner = claimOwner }.SetProperty(
                        x => x.Status,
                        JobStatus.InProgress
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var resource in stampedResources)
        {
            resource.Status = JobStatus.InProgress;

            if (JobContract.IsWorkflowCompletionFunction(resource.FunctionName))
            {
                continue;
            }

            _NotifyStateChanged(
                resource.JobId,
                resource.Type,
                JobStatus.InProgress,
                resource.ParentId,
                resource.FunctionName,
                resource.RetryCount
            );

            if (resource.Type == JobType.TimeJob)
            {
                await notificationHubSender.UpdateTimeJobFromExecutionState(resource).ConfigureAwait(false);
            }
            else
            {
                await notificationHubSender.UpdateCronOccurrenceFromExecutionState(resource).ConfigureAwait(false);
            }
        }

        return stampedResources;
    }

    public async Task ReleaseAcquiredResources(
        JobExecutionState[]? resources,
        CancellationToken cancellationToken = default
    )
    {
        if (resources is null || resources.Length == 0)
        {
            return;
        }

        // Each row is released under the owner that claimed it, so a draining node can hand claims back after it left
        // membership. A context without a claim owner names no row it could release.
        foreach (
            var group in resources
                .Where(static x => x.ClaimOwner is { Length: > 0 })
                .GroupBy(static x => x.ClaimOwner!, StringComparer.Ordinal)
        )
        {
            var claimOwner = group.Key;
            var cronJobIds = group
                .Where(x => x.Type == JobType.CronJobOccurrence)
                .Select(x => x.ClaimedRow)
                .OfType<FencedRow<Guid>>()
                .ToArray();
            var timeJobIds = group
                .Where(x => x.Type == JobType.TimeJob)
                .Select(x => x.ClaimedRow)
                .OfType<FencedRow<Guid>>()
                .ToArray();

            var cronTask =
                cronJobIds.Length != 0
                    ? persistenceProvider.ReleaseAcquiredCronJobOccurrencesAsync(
                        cronJobIds,
                        claimOwner,
                        cancellationToken
                    )
                    : Task.CompletedTask;
            var timeTask =
                timeJobIds.Length != 0
                    ? persistenceProvider.ReleaseAcquiredTimeJobsAsync(timeJobIds, claimOwner, cancellationToken)
                    : Task.FromResult(Array.Empty<CancelledReleasedTimeJob>());

            await Task.WhenAll(cronTask, timeTask).ConfigureAwait(false);
            await _HandleCancelledReleasedTimeJobsAsync(await timeTask.ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    private async Task _HandleCancelledReleasedTimeJobsAsync(CancelledReleasedTimeJob[] cancelled)
    {
        if (cancelled is not { Length: > 0 })
        {
            return;
        }

        foreach (var item in cancelled)
        {
            if (JobContract.IsWorkflowCompletionFunction(item.Function))
            {
                continue;
            }

            _NotifyStateChanged(
                item.Id,
                JobType.TimeJob,
                JobStatus.Cancelled,
                item.ParentId,
                item.Function,
                item.RetryCount
            );

            await _NotifyBestEffortAsync(() => notificationHubSender.CanceledJobNotifyAsync(item.Id), item.Id)
                .ConfigureAwait(false);

            await _ReconcileAfterTerminalSettlementAsync(item.Id, item.ParentId, item.JoinId, item.WorkflowId)
                .ConfigureAwait(false);
        }
    }

    public async Task<int> UpdateTickerAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        // #462: propagate the affected-row count so a caller completing a job successfully can detect a fenced-out
        // write (0 rows — the row was reclaimed/terminalized by a sweep after a stall) and flag the divergence.
        int affected;
        if (functionContext.Type == JobType.CronJobOccurrence)
        {
            affected = await persistenceProvider
                .UpdateCronJobOccurrenceAsync(functionContext, cancellationToken)
                .ConfigureAwait(false);
            await _NotifyBestEffortAsync(
                    () => notificationHubSender.UpdateCronOccurrenceFromExecutionState(functionContext),
                    functionContext.JobId
                )
                .ConfigureAwait(false);
        }
        else
        {
            affected = await persistenceProvider
                .UpdateTimeJobAsync(functionContext, cancellationToken)
                .ConfigureAwait(false);
            if (!JobContract.IsWorkflowCompletionFunction(functionContext.FunctionName))
            {
                await _NotifyBestEffortAsync(
                        () => notificationHubSender.UpdateTimeJobFromExecutionState(functionContext),
                        functionContext.JobId
                    )
                    .ConfigureAwait(false);
            }
        }

        if (
            affected > 0
            && functionContext.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && !JobContract.IsWorkflowCompletionFunction(functionContext.FunctionName)
        )
        {
            _NotifyStateChanged(
                functionContext.JobId,
                functionContext.Type,
                functionContext.Status,
                functionContext.ParentId,
                functionContext.FunctionName,
                functionContext.RetryCount,
                functionContext.ExceptionDetails
            );
        }

        return affected;
    }

    public async Task<bool> OpenAttemptAsync(
        JobExecutionState context,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row || context.ClaimOwner is not { Length: > 0 } claimOwner)
        {
            return false;
        }

        return context.Type == JobType.CronJobOccurrence
            ? await persistenceProvider
                .OpenCronJobOccurrenceAttemptAsync(row, claimOwner, startedAt, cancellationToken)
                .ConfigureAwait(false)
            : await persistenceProvider
                .OpenTimeJobAttemptAsync(row, claimOwner, startedAt, cancellationToken)
                .ConfigureAwait(false);
    }

    public async Task<JobStatus?> ReleaseInProgressAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return null;
        }

        JobStatus? writtenStatus;
        if (context.Type == JobType.CronJobOccurrence)
        {
            var affected = await persistenceProvider
                .ReleaseInProgressCronJobOccurrenceAsync(row, cancellationToken)
                .ConfigureAwait(false);
            writtenStatus = affected > 0 ? JobStatus.Idle : null;
        }
        else
        {
            writtenStatus = await persistenceProvider
                .ReleaseInProgressTimeJobAsync(row, cancellationToken)
                .ConfigureAwait(false);
        }

        if (writtenStatus is { } status && !JobContract.IsWorkflowCompletionFunction(context.FunctionName))
        {
            _NotifyStateChanged(
                context.JobId,
                context.Type,
                status,
                context.ParentId,
                context.FunctionName,
                context.RetryCount
            );

            if (ChainRunConditionRules.IsTerminal(status))
            {
                await _ReconcileAfterTerminalSettlementAsync(
                        context.JobId,
                        context.ParentId,
                        context.JoinId,
                        context.WorkflowId
                    )
                    .ConfigureAwait(false);
            }
        }

        return writtenStatus;
    }

    public async Task<JobStatus?> SettleInterruptedAsync(
        JobExecutionState context,
        TimeSpan? retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return null;
        }

        JobStatus? writtenStatus;
        if (context.Type == JobType.CronJobOccurrence)
        {
            var affected = await persistenceProvider
                .SettleInterruptedCronJobOccurrenceAsync(row, _HostShutdownReason, cancellationToken)
                .ConfigureAwait(false);
            writtenStatus = affected > 0 ? JobStatus.Idle : null;
        }
        else
        {
            writtenStatus = await persistenceProvider
                .SettleInterruptedTimeJobAsync(row, _HostShutdownReason, retryAfter, cancellationToken)
                .ConfigureAwait(false);
        }

        if (
            writtenStatus is { } status
            && context.Type == JobType.TimeJob
            && !JobContract.IsWorkflowCompletionFunction(context.FunctionName)
        )
        {
            _NotifyStateChanged(
                context.JobId,
                context.Type,
                status,
                context.ParentId,
                context.FunctionName,
                context.RetryCount
            );

            if (ChainRunConditionRules.IsTerminal(status))
            {
                await _ReconcileAfterTerminalSettlementAsync(
                        context.JobId,
                        context.ParentId,
                        context.JoinId,
                        context.WorkflowId
                    )
                    .ConfigureAwait(false);
            }
        }

        return writtenStatus;
    }

    // The failed attempt the executor recorded on the state for a deferred retry, or null when it recorded none.
    private static JobAttemptEnd? _FailedAttempt(JobExecutionState context)
    {
        return context.PropertiesToUpdate.Contains(nameof(JobExecutionState.AttemptEnd)) ? context.AttemptEnd : null;
    }

    public async Task<JobStatus?> RescheduleRetryAsync(
        JobExecutionState context,
        int retryCount,
        TimeSpan retryAfter,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return null;
        }

        var writtenStatus = await persistenceProvider
            .RescheduleTimeJobRetryAsync(row, retryCount, retryAfter, _FailedAttempt(context), cancellationToken)
            .ConfigureAwait(false);

        if (writtenStatus is { } status)
        {
            var isCompletion = JobContract.IsWorkflowCompletionFunction(context.FunctionName);
            if (!isCompletion)
            {
                _NotifyStateChanged(
                    context.JobId,
                    context.Type,
                    status,
                    context.ParentId,
                    context.FunctionName,
                    retryCount,
                    status == JobStatus.Cancelled ? null : context.ExceptionDetails
                );
            }

            if (ChainRunConditionRules.IsTerminal(status))
            {
                if (!isCompletion)
                {
                    await _NotifyBestEffortAsync(
                            () => notificationHubSender.CanceledJobNotifyAsync(context.JobId),
                            context.JobId
                        )
                        .ConfigureAwait(false);

                    await _ReconcileAfterTerminalSettlementAsync(
                            context.JobId,
                            context.ParentId,
                            context.JoinId,
                            context.WorkflowId
                        )
                        .ConfigureAwait(false);
                }
            }
            else
            {
                // The store stamped the due time on its own clock, so this node has no store-domain instant to hand
                // RestartIfNeeded. One unconditional re-poll peeks the row on the store clock and plans the wake from it.
                serviceProvider.GetService<IJobsHostScheduler>()?.Restart();

                if (!isCompletion)
                {
                    // The row left InProgress and the node stays up, so an open dashboard must refresh now, not after the wait.
                    await _NotifyBestEffortAsync(
                            () => notificationHubSender.UpdateTimeJobFromExecutionState(context),
                            context.JobId
                        )
                        .ConfigureAwait(false);
                }
            }
        }

        return writtenStatus;
    }

    private async Task _ReconcileAfterTerminalSettlementAsync(
        Guid jobId,
        Guid? parentId,
        Guid? joinId,
        Guid? workflowId
    )
    {
        try
        {
            await ApplyParentTerminalRunConditionsAsync(jobId, CancellationToken.None).ConfigureAwait(false);

            if (joinId is not null && parentId is { } fanOutId)
            {
                await ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None).ConfigureAwait(false);
            }

            if (workflowId is { } wfId)
            {
                await ReleaseWorkflowCompletionAsync(wfId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogTimedChildReconcileAfterCancellationFailed(exception, jobId);
        }
    }

    public async Task<JobLeaseRenewalResult> RenewLeaseAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        if (functionContext.ClaimOwner is not { Length: > 0 } claimOwner || functionContext.ClaimedRow is not { } row)
        {
            return JobLeaseRenewalResult.Lost;
        }

        return functionContext.Type == JobType.CronJobOccurrence
            ? await persistenceProvider
                .RenewCronJobOccurrenceLeaseAsync(row, claimOwner, cancellationToken)
                .ConfigureAwait(false)
            : await persistenceProvider
                .RenewTimeJobLeaseAsync(
                    row,
                    claimOwner,
                    slideDescendants: functionContext.TimeJobChildren.Count > 0,
                    cancellationToken
                )
                .ConfigureAwait(false);
    }

    public async Task<bool> UpdateProgressAsync(
        JobExecutionState context,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return false;
        }

        var written =
            context.Type == JobType.CronJobOccurrence
                ? await persistenceProvider
                    .UpdateCronJobOccurrenceProgressAsync(row, progress, cancellationToken)
                    .ConfigureAwait(false)
                : await persistenceProvider
                    .UpdateTimeJobProgressAsync(row, progress, cancellationToken)
                    .ConfigureAwait(false);

        if (written)
        {
            notificationHubSender.UpdateJobProgress(context, progress);
        }

        return written;
    }

    public async Task<bool> RequestTimeJobCancellationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var accepted = await persistenceProvider
            .RequestTimeJobCancellationAsync(jobId, cancellationToken)
            .ConfigureAwait(false);
        if (!accepted)
        {
            // A refused single-row cancel may target a fan-out row that already succeeded while its branches and join
            // still wait or run: cancelling it then cancels that group.
            return await _RequestJoinGroupCancellationAsync(jobId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await notificationHubSender.CanceledJobNotifyAsync(jobId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogDurableCancellationNotificationFailed(exception, jobId);
        }

        // Reconcile the cancelled parent's TIMED children through the same reconcile+wake path as the executor,
        // so a released matching child (OnCancelled/OnFailureOrCancelled/OnAnyCompletedStatus) is claimed promptly via
        // RestartIfNeeded instead of waiting for the fallback tick, and non-matching timed children are skipped with
        // their subtree. A running (not-yet-terminal) parent makes this a no-op — the executor reconciles it when it
        // later reaches Cancelled.
        //
        // The cancellation is already committed, so this post-commit reconcile is a recoverable side-effect (the
        // poll-time safety net / set-based sweep reconcile any miss): a failure here must NOT fail the accepted
        // cancellation. CancellationToken.None mirrors the executor's post-commit reconcile — the committed
        // cancellation's follow-up must not be torn down by the caller's token.
        try
        {
            await ApplyParentTerminalRunConditionsAsync(jobId, CancellationToken.None).ConfigureAwait(false);

            var cancelledJob = await persistenceProvider
                .GetTimeJobByIdAsync(jobId, CancellationToken.None)
                .ConfigureAwait(false);
            if (cancelledJob?.JoinId is not null && cancelledJob.ParentId is { } fanOutId)
            {
                await ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None).ConfigureAwait(false);
            }

            if (cancelledJob?.WorkflowId is { } workflowId)
            {
                await ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogTimedChildReconcileAfterCancellationFailed(exception, jobId);
        }

        return true;
    }

    private async Task<bool> _RequestJoinGroupCancellationAsync(Guid fanOutId, CancellationToken cancellationToken)
    {
        var group = await persistenceProvider
            .RequestJoinGroupCancellationAsync(fanOutId, cancellationToken)
            .ConfigureAwait(false);
        if (!group.Accepted)
        {
            return false;
        }

        foreach (var cancelledId in group.CancelledIds)
        {
            try
            {
                await notificationHubSender.CanceledJobNotifyAsync(cancelledId).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogDurableCancellationNotificationFailed(exception, cancelledId);
            }

            // Committed already, so a failed follow-up is left to the poll-time and sweep reconcile, as it is after a
            // single-row cancel.
            try
            {
                await ApplyParentTerminalRunConditionsAsync(cancelledId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogTimedChildReconcileAfterCancellationFailed(exception, cancelledId);
            }
        }

        try
        {
            var fanOutJob = await persistenceProvider
                .GetTimeJobByIdAsync(fanOutId, CancellationToken.None)
                .ConfigureAwait(false);
            if (fanOutJob?.WorkflowId is { } workflowId)
            {
                await ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogTimedChildReconcileAfterCancellationFailed(exception, fanOutId);
        }

        return true;
    }

    public Task<bool?> IsTimeJobCancellationRequestedAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        persistenceProvider.IsTimeJobCancellationRequestedAsync(jobId, cancellationToken);

    public Task<JobJoinBranch[]> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken = default) =>
        persistenceProvider.GetJoinBranchesAsync(joinId, cancellationToken);

    // A requeue is an operator decision to run the row again, so it is the new cause: the rerun links to the requeue
    // request rather than to whatever originally scheduled the row.
    public async Task<JobRequeueOutcome> RequeueTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        using var scheduleActivity = JobsDiagnostics.StartSchedule(JobType.TimeJob, function: null);
        scheduleActivity?.SetTag("headless.job.id", jobId.ToString());

        var outcome = await persistenceProvider
            .RequeueTimeJobAsync(jobId, JobTraceParent.Capture(scheduleActivity), cancellationToken)
            .ConfigureAwait(false);

        if (outcome == JobRequeueOutcome.Requeued)
        {
            _NotifyStateChanged(jobId, JobType.TimeJob, JobStatus.Idle);
        }

        return outcome;
    }

    public async Task<JobRequeueOutcome> RequeueCronJobOccurrenceAsync(
        Guid occurrenceId,
        CancellationToken cancellationToken = default
    )
    {
        using var scheduleActivity = JobsDiagnostics.StartSchedule(JobType.CronJobOccurrence, function: null);
        scheduleActivity?.SetTag("headless.job.id", occurrenceId.ToString());

        var outcome = await persistenceProvider
            .RequeueCronJobOccurrenceAsync(occurrenceId, JobTraceParent.Capture(scheduleActivity), cancellationToken)
            .ConfigureAwait(false);

        if (outcome == JobRequeueOutcome.Requeued)
        {
            _NotifyStateChanged(occurrenceId, JobType.CronJobOccurrence, JobStatus.Idle);
        }

        return outcome;
    }

    public async Task<bool> PauseCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var updated = await persistenceProvider
            .PauseCronJobAsync(cronJobId, now, cancellationToken)
            .ConfigureAwait(false);

        return await _PublishAcceptedCronControlAsync(updated, "pause").ConfigureAwait(false);
    }

    public async Task<bool> ResumeCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var definition = await persistenceProvider
            .GetCronJobByIdAsync(cronJobId, cancellationToken)
            .ConfigureAwait(false);
        if (definition?.IsPaused != true)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var calendar = await new ScheduleCalendars(persistenceProvider)
            .GetAsync(definition.SchedulePolicyName, cancellationToken)
            .ConfigureAwait(false);
        var next = cronScheduleCache.GetNextOccurrenceOrDefault(
            definition.Expression,
            now,
            definition.TimeZoneId,
            calendar
        );
        if (next is null)
        {
            return false;
        }

        definition.EvaluationFingerprint = cronScheduleCache.ComputeEvaluationFingerprint(
            definition.TimeZoneId,
            calendar
        );
        definition.SchedulePolicyVersion = calendar?.Version ?? 0;
        definition.FingerprintFailureCount = 0;
        definition.FingerprintRetryAfter = null;
        var updated = await persistenceProvider
            .ResumeCronJobAsync(
                definition.Id,
                definition.ScheduleRevision,
                CronJobOccurrenceFactory.CreateStoreAnchored(
                    definition,
                    cronScheduleCache,
                    now,
                    guidGenerator,
                    calendar
                ),
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        return await _PublishAcceptedCronControlAsync(updated, "resume").ConfigureAwait(false);
    }

    private async Task<bool> _PublishAcceptedCronControlAsync(CronJobEntity? updated, string operation)
    {
        if (updated is null)
        {
            return false;
        }

        try
        {
            await notificationHubSender.UpdateCronJobNotifyAsync(updated).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogCronControlNotificationFailed(exception, updated.Id, operation);
        }

        return true;
    }

    private const int _InterruptedCascadeBatchSize = 100;

    public async Task UpdateSkipTimeJobsWithUnifiedContextAsync(
        JobExecutionState[] resources,
        CancellationToken cancellationToken = default
    )
    {
        var now = timeProvider.GetUtcNow();
        List<JobExecutionState> skippedResources = [];

        try
        {
            foreach (
                var reasonGroup in resources.GroupBy(
                    static r =>
                        string.IsNullOrEmpty(r.ExceptionDetails)
                            ? ChainRunConditionRules.RunConditionMismatchReason
                            : r.ExceptionDetails,
                    StringComparer.Ordinal
                )
            )
            {
                var reason = reasonGroup.Key;
                var groupSkipped = await _ApplyUnifiedContextAsync(
                        [.. reasonGroup],
                        claimOwner =>
                            new JobExecutionState { FunctionName = string.Empty, ClaimOwner = claimOwner }
                                .SetProperty(x => x.Status, JobStatus.Skipped)
                                .SetProperty(x => x.ExecutedAt, now)
                                .SetProperty(x => x.ExceptionDetails, reason),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                foreach (var resource in groupSkipped)
                {
                    resource.ExecutedAt = now;
                    resource.Status = JobStatus.Skipped;
                    resource.ExceptionDetails = reason;
                    skippedResources.Add(resource);
                }
            }

            // Durably prune any unhydrated descendants (for example timed steps, fan-out branches, joins, or nested
            // deciders beneath an untimed rejected path root) right after skipping the in-tree roots. Failures here are
            // non-fatal: FinishInterruptedSkipCascadesAsync recovers any unhydrated descendants on the safety-net sweep,
            // and already-committed skip notifications and selected-path release must still proceed.
            if (skippedResources.Count > 0)
            {
                foreach (
                    var cascadeGroup in skippedResources.GroupBy(
                        static r =>
                            string.Equals(
                                r.ExceptionDetails,
                                ChainRunConditionRules.DecisionPathNotSelectedReason,
                                StringComparison.Ordinal
                            )
                            || string.Equals(
                                r.ExceptionDetails,
                                ChainRunConditionRules.DecisionDescendantSkippedReason,
                                StringComparison.Ordinal
                            )
                                ? ChainRunConditionRules.DecisionDescendantSkippedReason
                                : ChainRunConditionRules.AncestorSkippedReason,
                        StringComparer.Ordinal
                    )
                )
                {
                    var skippedParentIds = cascadeGroup
                        .Where(static r => r.Type == JobType.TimeJob)
                        .Select(static r => r.JobId)
                        .ToArray();
                    if (skippedParentIds.Length > 0)
                    {
                        try
                        {
                            await persistenceProvider
                                .CascadeSkipDescendantsAsync(skippedParentIds, cascadeGroup.Key, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            logger.LogInterruptedSkipCascadeFailed(ex, skippedParentIds.Length);
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var resource in skippedResources)
            {
                _NotifyStateChanged(
                    resource.JobId,
                    resource.Type,
                    JobStatus.Skipped,
                    resource.ParentId,
                    resource.FunctionName,
                    resource.RetryCount,
                    resource.ExceptionDetails
                );
                if (resource.Type == JobType.TimeJob)
                {
                    await notificationHubSender.UpdateTimeJobFromExecutionState(resource).ConfigureAwait(false);
                }
                else
                {
                    await notificationHubSender.UpdateCronOccurrenceFromExecutionState(resource).ConfigureAwait(false);
                }
            }
        }
    }

    public Task<int> FinishInterruptedSkipCascadesAsync(CancellationToken cancellationToken = default) =>
        persistenceProvider.FinishInterruptedSkipCascadesAsync(_InterruptedCascadeBatchSize, cancellationToken);

    // Applies one shared state to many rows and returns the resources whose rows took it, in input order. The
    // providers fence each row's write on the generation its claim holds, and the state carries the claim owner, so
    // rows are written one claim owner at a time; a batch claimed in one pass normally has exactly one. A context with
    // no claimed generation names no row a fenced write could reach, so it is never stamped.
    private async Task<JobExecutionState[]> _ApplyUnifiedContextAsync(
        JobExecutionState[] resources,
        Func<string?, JobExecutionState> createUnifiedContext,
        CancellationToken cancellationToken
    )
    {
        var stampedIds = new HashSet<(JobType Type, Guid JobId)>();

        foreach (var group in resources.GroupBy(static x => x.ClaimOwner, StringComparer.Ordinal))
        {
            var unifiedFunctionContext = createUnifiedContext(group.Key);

            var cronJobIds = group
                .Where(x => x.Type == JobType.CronJobOccurrence)
                .Select(x => x.ClaimedRow)
                .OfType<FencedRow<Guid>>()
                .ToArray();
            var timeJobIds = group
                .Where(x => x.Type == JobType.TimeJob)
                .Select(x => x.ClaimedRow)
                .OfType<FencedRow<Guid>>()
                .ToArray();

            var cronTask =
                cronJobIds.Length != 0
                    ? persistenceProvider.UpdateCronJobOccurrencesWithUnifiedContextAsync(
                        cronJobIds,
                        unifiedFunctionContext,
                        cancellationToken
                    )
                    : Task.FromResult<Guid[]>([]);
            var timeTask =
                timeJobIds.Length != 0
                    ? persistenceProvider.UpdateTimeJobsWithUnifiedContextAsync(
                        timeJobIds,
                        unifiedFunctionContext,
                        cancellationToken
                    )
                    : Task.FromResult<Guid[]>([]);

            await Task.WhenAll(cronTask, timeTask).ConfigureAwait(false);

            foreach (var id in await cronTask.ConfigureAwait(false))
            {
                stampedIds.Add((JobType.CronJobOccurrence, id));
            }

            foreach (var id in await timeTask.ConfigureAwait(false))
            {
                stampedIds.Add((JobType.TimeJob, id));
            }
        }

        return [.. resources.Where(resource => stampedIds.Contains((resource.Type, resource.JobId)))];
    }

    public async Task<T?> GetRequestAsync<T>(JobContext context, CancellationToken cancellationToken = default)
    {
        // The executing context carries the claimed row's function and contract version. Edits are refused once a
        // row is claimed for execution, so they still describe the stored payload, and the check needs no row read.
        var function = context.FunctionName;
        var jobId = context.Id;
        var type = context.Type;

        if (_functionRegistry.Value is { } registry)
        {
            if (!registry.Descriptors.TryGetValue(function, out var descriptor))
            {
                throw new InvalidOperationException(
                    $"Jobs function '{function}' is not registered on this node. Request was not deserialized."
                );
            }

            if (!string.Equals(context.ContractVersion, descriptor.ContractVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Unsupported stored Jobs contract '{function}' version '{context.ContractVersion}'; this node registers '{descriptor.ContractVersion}'. Request was not deserialized."
                );
            }
        }

        var request =
            type == JobType.CronJobOccurrence
                ? await persistenceProvider
                    .GetCronJobOccurrenceRequestAsync(jobId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
                : await persistenceProvider
                    .GetTimeJobRequestAsync(jobId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

        if (request == null)
        {
            return default;
        }

        try
        {
            return JobsHelper.ReadJobRequest<T>(request, serializationOptions);
        }
        catch (Exception exception)
        {
            // Only the decode is covered: the stored bytes read the same on every attempt, while a store fault passes.
            context.AttemptState?.RecordUnreadableRequest(exception);
            throw;
        }
    }

    public async Task<CronFingerprintSweepResult> RebaseStaleFingerprintsAsync(
        int limit,
        Guid? afterId = null,
        Guid? throughId = null,
        bool allowWrap = false,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        // Checked on every call, not once per pass, so an "agreed" verdict cannot outlive a peer that changed rules
        // between pages.
        var deferral = await _CheckFleetAgreementAsync(cancellationToken).ConfigureAwait(false);

        if (deferral != CronFingerprintSweepDeferralReason.None)
        {
            // The next pass starts a fresh snapshot, so this one's cached known set would never be read again.
            if (throughId is { } abandonedSnapshot)
            {
                _fingerprintsBySnapshot.TryRemove(abandonedSnapshot, out _);
            }

            return new CronFingerprintSweepResult
            {
                Scanned = 0,
                Rebased = 0,
                Deferred = 0,
                LostFence = 0,
                HasMore = false,
                NextCursorId = afterId,
                DeferralReason = deferral,
            };
        }

        var knownFingerprints =
            throughId is { } requestedSnapshot
            && _fingerprintsBySnapshot.TryGetValue(requestedSnapshot, out var cachedFingerprints)
                ? cachedFingerprints
                : await _CurrentFingerprintsAsync(cancellationToken).ConfigureAwait(false);

        var page = await persistenceProvider
            .GetStaleFingerprintDefinitionsAsync(
                new CronFingerprintSweepRequest
                {
                    CurrentFingerprints = knownFingerprints,
                    Limit = limit,
                    AfterId = afterId,
                    ThroughId = throughId,
                    AllowWrap = allowWrap,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (page.SnapshotHighWatermarkId is { } snapshot && (page.HasMore || throughId is not null))
        {
            _fingerprintsBySnapshot.TryAdd(snapshot, knownFingerprints);
        }

        var rebased = 0;
        DateTimeOffset? earliestRebased = null;
        var deferred = 0;
        var lostFence = 0;
        var skippedNodeLocal = 0;
        var calendars = new ScheduleCalendars(persistenceProvider);

        foreach (var candidate in page.Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (candidate.NextDueAt == default)
            {
                // No position yet (just created or just edited). Rebasing from its unset watermark would replay its
                // whole history; dispatch's creation rule positions it at the store instant and stamps the current
                // fingerprint instead.
                continue;
            }

            Exception? deterministicFailure = null;
            string? current = null;
            DateTimeOffset? rebasedNext = null;
            ScheduleCalendar? candidateCalendar = null;
            var nodeLocalFailure = false;

            if (candidate.OnMissedRun is not MissedRunPolicy.Coalesce and not MissedRunPolicy.Skip)
            {
                deterministicFailure = new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Missed-run policy value '{(int)candidate.OnMissedRun}' is not defined."
                    )
                );
            }
            else if (candidate.MissedRunGraceSeconds < 0)
            {
                deterministicFailure = new InvalidOperationException("Missed-run grace cannot be negative.");
            }
            else if (cronScheduleCache.Get(candidate.Expression) is null)
            {
                deterministicFailure = new InvalidOperationException(
                    $"Cron expression '{candidate.Expression}' is invalid."
                );
            }
            else if (candidate.TimeZoneId is { } declared && string.IsNullOrWhiteSpace(declared))
            {
                // Blank is malformed data rather than a missing tzdata entry — every host in the fleet reads it the
                // same way — so it stays in the durable bucket below, unlike an identifier this host merely lacks.
                deterministicFailure = new InvalidOperationException(
                    "Time zone identifier is blank. A definition either names an IANA zone or leaves it unset."
                );
            }
            else
            {
                try
                {
                    // Probed rather than caught (#830). Both branches previously surfaced as ArgumentException, which
                    // made an unresolvable zone indistinguishable from a genuinely invalid definition and got it
                    // written to durable, FLEET-VISIBLE defer state on the evidence of one host's timezone database.
                    // Whether a zone resolves is a property of this node, so it is classified before it can throw.
                    ScheduleCalendar? calendar;

                    try
                    {
                        calendar = await calendars
                            .GetAsync(candidate.SchedulePolicyName, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception)
                        when (exception is JobSchedulePolicyNotFoundException or ArgumentException)
                    {
                        // A missing policy has no position to derive, and a policy zone this host cannot resolve is
                        // this node's own condition: neither may become durable defer state.
                        _HoldForUnusablePolicy(candidate, exception);

                        continue;
                    }

                    candidateCalendar = calendar;
                    nodeLocalFailure = !cronScheduleCache.TryComputeEvaluationFingerprint(
                        candidate.TimeZoneId,
                        out current,
                        calendar
                    );

                    if (!nodeLocalFailure)
                    {
                        rebasedNext = cronScheduleCache.GetNextOccurrenceOrDefault(
                            candidate.Expression,
                            candidate.ReconciledThrough,
                            candidate.TimeZoneId,
                            calendar
                        );
                    }
                }
                catch (ArgumentException exception)
                {
                    deterministicFailure = exception;
                }
            }

            if (nodeLocalFailure)
            {
                // Skipped, never deferred: _CurrentFingerprintsAsync already swallows this exact failure per zone
                // without writing anything, and the two paths disagreeing is what let one node with stale tzdata
                // quarantine a definition for every node. The suppression also keeps dispatch on THIS node from
                // re-selecting it every wake, which is what makes dropping the defer safe.
                if (_nodeLocalSuppressions.Suppress(candidate.CronJobId, candidate.ScheduleRevision))
                {
                    logger.LogUnresolvableCronTimeZone(
                        candidate.CronJobId,
                        candidate.FunctionName,
                        candidate.TimeZoneId ?? "<default>"
                    );
                }

                skippedNodeLocal++;

                continue;
            }

            if (deterministicFailure is not null)
            {
                logger.LogDeferredInvalidCronDefinition(
                    deterministicFailure,
                    candidate.CronJobId,
                    candidate.FunctionName
                );

                var accepted = await persistenceProvider
                    .DeferStaleFingerprintDefinitionAsync(
                        new CronFingerprintDeferRequest
                        {
                            CronJobId = candidate.CronJobId,
                            ExpectedScheduleRevision = candidate.ScheduleRevision,
                            ObservedReconciledThrough = candidate.ReconciledThrough,
                            ObservedEvaluationFingerprint = candidate.EvaluationFingerprint,
                            // Setup validation guarantees FingerprintSweepInterval <= the ceiling, so the provider's
                            // MaximumDelay >= InitialDelay precondition holds and this defer can never throw the
                            // quarantine path open.
                            InitialDelay = schedulerOptions.FingerprintSweepInterval,
                            MaximumDelay = JobsRecoveryDefaults.MaximumStaleFingerprintDeferDelay,
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (accepted)
                {
                    deferred++;
                }
                else
                {
                    lostFence++;
                }

                continue;
            }

            if (string.Equals(candidate.EvaluationFingerprint, current, StringComparison.Ordinal))
            {
                continue;
            }

            // Provider/database failures are deliberately outside the deterministic-definition catch above. They are
            // infrastructure failures, not evidence that this row is malformed, so activation must fail closed rather
            // than durably deferring the row and allowing the scheduler to start.
            if (
                await _RebaseAsync(candidate, current!, rebasedNext, candidateCalendar, cancellationToken)
                    .ConfigureAwait(false) is
                { } committedNextDue
            )
            {
                rebased++;

                if (
                    committedNextDue != DateTimeOffset.MaxValue
                    && (earliestRebased is null || committedNextDue < earliestRebased)
                )
                {
                    earliestRebased = committedNextDue;
                }
            }
            else
            {
                lostFence++;
            }
        }

        // The scheduler sleeps toward a wake armed from the old projection; a rebase can move a definition earlier
        // than that, so it would otherwise fire late, past its grace, and reach the missed-run policy as a misfire.
        _WakeSchedulerFor(earliestRebased);

        if ((!page.HasMore || page.Wrapped) && page.SnapshotHighWatermarkId is { } completedSnapshot)
        {
            _fingerprintsBySnapshot.TryRemove(completedSnapshot, out _);
        }

        return new CronFingerprintSweepResult
        {
            Scanned = page.Candidates.Count,
            Rebased = rebased,
            Deferred = deferred,
            LostFence = lostFence,
            SkippedNodeLocal = skippedNodeLocal,
            HasMore = page.HasMore,
            Wrapped = page.Wrapped,
            NextCursorId = page.Candidates.Count == 0 ? afterId : page.Candidates[^1].CronJobId,
            SnapshotHighWatermarkId = page.SnapshotHighWatermarkId,
        };
    }

    /// <summary>
    /// Every fingerprint this evaluator currently produces: one per timezone actually in use, plus the scheduler-wide
    /// fallback.
    /// </summary>
    /// <remarks>
    /// Completeness is what makes the store-side predicate precise, and it is load-bearing rather than an
    /// optimization. A zone missing from this set makes every definition using it match "fingerprint not known" on
    /// every sweep, forever — and because the store applies the batch limit BEFORE the per-candidate confirmation
    /// above, those permanent false positives crowd genuinely stale definitions out of the batch and starve them
    /// indefinitely. The zones in use come from the store rather than from the declared functions because a runtime
    /// definition may name a zone no <c>[Job]</c> mentions.
    /// </remarks>
    private async Task<HashSet<string>> _CurrentFingerprintsAsync(CancellationToken cancellationToken)
    {
        var fingerprints = new HashSet<string>(StringComparer.Ordinal)
        {
            cronScheduleCache.ComputeEvaluationFingerprint(timeZoneId: null),
        };

        // The one read whose result may legitimately be served from a cache (see IJobPersistenceProvider): a zone that
        // entered use since it was cached only costs one wasted candidate, which the confirmation above absorbs.
        var definitions = await persistenceProvider
            .GetAllCronJobExpressionsAsync(cancellationToken)
            .ConfigureAwait(false);

        var seen = new HashSet<(string? Zone, string? Policy)> { (null, null) };
        var calendars = new ScheduleCalendars(persistenceProvider);

        foreach (var definition in definitions)
        {
            if (!seen.Add((definition.TimeZoneId, definition.SchedulePolicyName)))
            {
                continue;
            }

            try
            {
                var calendar = await calendars
                    .GetAsync(definition.SchedulePolicyName, cancellationToken)
                    .ConfigureAwait(false);
                fingerprints.Add(cronScheduleCache.ComputeEvaluationFingerprint(definition.TimeZoneId, calendar));
            }
            catch (Exception exception) when (exception is ArgumentException or JobSchedulePolicyNotFoundException)
            {
                // Unresolvable on this host. Contributing nothing is correct — there is no fingerprint that would make
                // definitions in this zone look current — and the per-candidate guard reports it once per sweep with
                // the definition it belongs to, rather than once per zone with no owner.
            }
        }

        return fingerprints;
    }

    /// <summary>
    /// Re-derives one definition's projection under current rules and refreshes its fingerprint, in a single
    /// compare-and-advance so a pause, resume, edit, or dispatch racing the sweep wins instead of being clobbered.
    /// </summary>
    /// <remarks>
    /// The watermark is kept, so every instant the current rules place between it and now stays owed: the next
    /// dispatch finds those instants pending and hands them to the definition's missed-run policy. Moving the
    /// watermark to the store instant instead would silently discard runs the schedule still owes.
    /// </remarks>
    /// <returns>The committed projection, or <see langword="null"/> when a newer transition won the fence.</returns>
    private async Task<DateTimeOffset?> _RebaseAsync(
        CronDispatchCandidate candidate,
        string currentFingerprint,
        DateTimeOffset? rebasedNext,
        ScheduleCalendar? calendar,
        CancellationToken cancellationToken
    )
    {
        var advanced = await persistenceProvider
            .AdvanceCronScheduleAsync(
                new CronScheduleAdvance
                {
                    CronJobId = candidate.CronJobId,
                    ObservedReconciledThrough = candidate.ReconciledThrough,
                    ObservedNextDueAt = candidate.NextDueAt,
                    ExpectedScheduleRevision = candidate.ScheduleRevision,
                    ReconciledThrough = candidate.ReconciledThrough,
                    NextDueAt = rebasedNext ?? DateTimeOffset.MaxValue,
                    EvaluationFingerprint = currentFingerprint,
                    SchedulePolicyVersion = calendar?.Version,
                    // Never gated on due-ness: a rule change that moves an occurrence earlier is invisible behind the
                    // stale later projection, which is exactly the case this sweep exists for.
                    RequireProjectionDue = false,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (advanced is null)
        {
            // A pause, resume, edit, or dispatch committed first. Its transition is newer and already carries a
            // correct position, so losing here is the right outcome — the next sweep re-reads whatever it left.
            return null;
        }

        _ResolveInstrumentation()
            ?.LogCronFingerprintRebased(
                candidate.CronJobId,
                candidate.FunctionName,
                candidate.EvaluationFingerprint,
                currentFingerprint,
                candidate.ReconciledThrough,
                candidate.NextDueAt,
                advanced.NextDueAt
            );

        return advanced.NextDueAt;
    }

    public async Task MigrateDefinedCronJobs(
        string seedOwner,
        CronSeedDefinition[] cronExpressions,
        CancellationToken cancellationToken = default
    )
    {
        // Validated here, before the store, so a custom persistence provider receives a checked set and does not
        // reimplement the owner and id rules.
        JobsSeedId.ValidateEntries(seedOwner, cronExpressions);

        await persistenceProvider
            .MigrateDefinedCronJobsAsync(seedOwner, cronExpressions, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<JobReclaimCounts> ReleaseDeadNodeResources(
        string instanceIdentifier,
        CancellationToken cancellationToken = default
    )
    {
        List<Exception> failures = [];
        var counts = await _ReleaseDeadNodeResourcesAsync(instanceIdentifier, failures, cancellationToken)
            .ConfigureAwait(false);

        // The dead-node sweep terminalizes parents in bulk (MarkFailed/Skip) and reports only counts, so a
        // per-parent reconcile cannot reach them — reconcile every terminal parent's timed children set-based here.
        await _ReconcileAfterReclaimAsync(failures, shouldWake: null, cancellationToken).ConfigureAwait(false);

        return _CountsOrThrow(counts, failures);
    }

    public async Task<JobReclaimCounts> ReleaseDeadNodeResources(
        IReadOnlyCollection<string> instanceIdentifiers,
        CancellationToken cancellationToken = default
    )
    {
        List<Exception> failures = [];
        var counts = default(JobReclaimCounts);

        // Every owner is attempted even when an earlier one fails, and each keeps the rows it moved.
        foreach (var instanceIdentifier in instanceIdentifiers)
        {
            counts += await _ReleaseDeadNodeResourcesAsync(instanceIdentifier, failures, cancellationToken)
                .ConfigureAwait(false);

            if (_WasCancelled(failures))
            {
                break;
            }
        }

        // All owners share one set-based terminal-child reconciliation. Running it after every owner multiplies
        // an unbounded global scan during the exact fleet disruption this batch path is meant to recover from.
        await _ReconcileAfterReclaimAsync(failures, shouldWake: null, cancellationToken).ConfigureAwait(false);

        return _CountsOrThrow(counts, failures);
    }

    private Task<JobReclaimCounts> _ReleaseDeadNodeResourcesAsync(
        string instanceIdentifier,
        List<Exception> failures,
        CancellationToken cancellationToken
    )
    {
        return _SumSweepsAsync(
            failures,
            _Sweep(() =>
                persistenceProvider.ReleaseDeadNodeOccurrenceResourcesAsync(instanceIdentifier, cancellationToken)
            ),
            _Sweep(() =>
                persistenceProvider.ReleaseDeadNodeTimeJobResourcesAsync(instanceIdentifier, cancellationToken)
            )
        );
    }

    public Task<string[]> GetActiveOwnerIdsAsync(CancellationToken cancellationToken = default)
    {
        return persistenceProvider.GetActiveOwnerIdsAsync(cancellationToken);
    }

    public Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default)
    {
        return persistenceProvider.DeleteExpiredIdempotencyReservationsAsync(cancellationToken);
    }

    public async Task<JobReclaimCounts> ReclaimStalledResources(CancellationToken cancellationToken = default)
    {
        List<Exception> failures = [];
        var counts = await _SumSweepsAsync(
                failures,
                _Sweep(() => persistenceProvider.ReclaimStalledTimeJobsAsync(cancellationToken)),
                _Sweep(() => persistenceProvider.ReclaimStalledCronJobOccurrencesAsync(cancellationToken))
            )
            .ConfigureAwait(false);

        // The stalled-lease sweep terminalizes parents in bulk (reporting only counts), so reconcile every
        // terminal parent's timed children set-based right after — release matching (re-stamp past-due) / skip
        // non-matching + subtree — mirroring the dead-node path. A due child stays a candidate until it is claimed, so
        // this periodic pass finds it again each time, and each wake cancels the scheduler's poll in progress. Waking
        // for the same due time at most once per second leaves the poll time to claim the child when the period is
        // shorter than that. Another due time means another child, so it wakes at once.
        await _ReconcileAfterReclaimAsync(failures, _IsNewPeriodicWake, cancellationToken).ConfigureAwait(false);

        return _CountsOrThrow(counts, failures);
    }

    private bool _IsNewPeriodicWake(DateTimeOffset due)
    {
        if (
            _lastPeriodicWake is { } last
            && last.Due == due
            && timeProvider.GetElapsedTime(last.Timestamp) < _PeriodicWakeInterval
        )
        {
            return false;
        }

        _lastPeriodicWake = new PeriodicWake(due, timeProvider.GetTimestamp());

        return true;
    }

    private sealed record PeriodicWake(DateTimeOffset Due, long Timestamp);

    // Starts one store sweep, turning a synchronous throw into a faulted task, so both sweeps start and are awaited.
    private static Task<JobReclaimCounts> _Sweep(Func<Task<JobReclaimCounts>> sweep)
    {
        try
        {
            return sweep();
        }
        catch (Exception exception)
        {
            return Task.FromException<JobReclaimCounts>(exception);
        }
    }

    // Both stores sweep at once. A sweep that faults or is cancelled adds its error and moved nothing that its
    // transaction kept, so the other sweep's rows still count.
    private static async Task<JobReclaimCounts> _SumSweepsAsync(
        List<Exception> failures,
        Task<JobReclaimCounts> first,
        Task<JobReclaimCounts> second
    )
    {
        var counts = default(JobReclaimCounts);
        foreach (var sweep in (Task<JobReclaimCounts>[])[first, second])
        {
            try
            {
                counts += await sweep.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        return counts;
    }

    // The reconcile follows rows that already moved, so its failure joins the others instead of hiding their counts.
    // A caller that repeats passes shouldWake to leave out a due time it already woke the scheduler for.
    private async Task _ReconcileAfterReclaimAsync(
        List<Exception> failures,
        Func<DateTimeOffset, bool>? shouldWake,
        CancellationToken cancellationToken
    )
    {
        // A cancelled sweep ends the pass, so its reconcile waits for the next one.
        if (_WasCancelled(failures))
        {
            return;
        }

        try
        {
            var earliest = await persistenceProvider
                .ApplyParentTerminalRunConditionsAsync(parentId: null, cancellationToken)
                .ConfigureAwait(false);
            if (earliest is { } due && shouldWake?.Invoke(due) != false)
            {
                _WakeSchedulerFor(earliest);
            }

            await FinishInterruptedSkipCascadesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
    }

    private static JobReclaimCounts _CountsOrThrow(JobReclaimCounts counts, List<Exception> failures)
    {
        if (failures.Count == 0)
        {
            return counts;
        }

        // A cancel that found nothing moved and nothing broken stays a plain cancellation.
        if (counts == default && failures.TrueForAll(static x => x is OperationCanceledException))
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        throw new JobReclaimException(counts, failures);
    }

    private static bool _WasCancelled(List<Exception> failures)
    {
        return failures.Exists(static x => x is OperationCanceledException);
    }

    public async Task ApplyParentTerminalRunConditionsAsync(
        Guid parentId,
        CancellationToken cancellationToken = default
    )
    {
        // Per-parent reconcile, invoked after a parent's terminal write committed (executor / cancellation).
        await _ApplyTerminalRunConditionsAndWakeAsync(parentId, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseCompletedJoinAsync(Guid fanOutId, CancellationToken cancellationToken = default)
    {
        var earliest = await persistenceProvider
            .ReleaseCompletedJoinAsync(fanOutId, cancellationToken)
            .ConfigureAwait(false);

        _WakeSchedulerFor(earliest);
    }

    public async Task<WorkflowCompletionResult> CompleteWorkflowAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row || context.WorkflowId is not { } workflowId)
        {
            return WorkflowCompletionResult.Lost;
        }

        var result = await persistenceProvider
            .CompleteWorkflowAsync(row, workflowId, cancellationToken)
            .ConfigureAwait(false);

        if (
            result.WorkflowChanged
            || result.Settled
            || result.InstanceTransitioned
            || result.PublishedCompensationRound is > 0
        )
        {
            try
            {
                await notificationHubSender.WorkflowChangedNotifyAsync(workflowId).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Notification failure must never abort workflow completion; change readers recover.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                // Swallowed intentionally: the workflow transition already committed and change readers deliver it.
                _ = exception;
            }
        }

        foreach (var cancelledId in result.CancelledMemberIds)
        {
            await _NotifyBestEffortAsync(() => notificationHubSender.CanceledJobNotifyAsync(cancelledId), cancelledId)
                .ConfigureAwait(false);
        }

        if (result.WakeScheduler)
        {
            // Wake unconditionally rather than passing this node's clock to RestartIfNeeded, which compares in the
            // store's clock domain and would drop the wake on a node ahead of the store.
            serviceProvider.GetService<IJobsHostScheduler>()?.Restart();
        }

        return result;
    }

    public async Task<Guid[]> SettleDeadlineExpiredMemberAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row || context.WorkflowId is not { } workflowId)
        {
            return [];
        }

        var descendants = new List<FencedRow<Guid>>();
        _CollectLeasedDescendantRows(context, descendants);

        var settledIds = await persistenceProvider
            .SettleDeadlineExpiredMemberAsync(row, [.. descendants], workflowId, cancellationToken)
            .ConfigureAwait(false);

        foreach (var settledId in settledIds)
        {
            await _NotifyBestEffortAsync(() => notificationHubSender.CanceledJobNotifyAsync(settledId), settledId)
                .ConfigureAwait(false);
        }

        WakeSchedulerForWorkflowDeadline();
        return settledIds;
    }

    public async Task<bool> SettleMaxLatenessExpiredJobAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return false;
        }

        var descendants = new List<FencedRow<Guid>>();
        _CollectLeasedDescendantRows(context, descendants);

        if (
            !await persistenceProvider
                .SettleMaxLatenessExpiredJobAsync(row, [.. descendants], cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        context.Status = JobStatus.Skipped;
        context.ExecutedAt = timeProvider.GetUtcNow();
        context.ExceptionDetails = ChainRunConditionRules.MaxLatenessExceededReason;
        _NotifyStateChanged(
            context.JobId,
            context.Type,
            JobStatus.Skipped,
            context.ParentId,
            context.FunctionName,
            context.RetryCount,
            context.ExceptionDetails
        );
        await _NotifyBestEffortAsync(
                () => notificationHubSender.UpdateTimeJobFromExecutionState(context),
                context.JobId
            )
            .ConfigureAwait(false);

        return true;
    }

    public void WakeSchedulerForWorkflowDeadline()
    {
        serviceProvider.GetService<IJobsHostScheduler>()?.Restart();
    }

    private static void _CollectLeasedDescendantRows(JobExecutionState parent, List<FencedRow<Guid>> rows)
    {
        for (var i = 0; i < parent.TimeJobChildren.Count; i++)
        {
            var child = parent.TimeJobChildren[i];
            if (child.ClaimedRow is { } childRow)
            {
                rows.Add(childRow);
            }

            _CollectLeasedDescendantRows(child, rows);
        }
    }

    public async Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        var result = await persistenceProvider.TimeoutWorkflowWaitAsync(row, cancellationToken).ConfigureAwait(false);

        if (result.Outcome == WorkflowWaitTimeoutOutcome.TimedOut)
        {
            _NotifyStateChanged(
                context.JobId,
                JobType.TimeJob,
                JobStatus.Failed,
                context.ParentId,
                context.FunctionName,
                context.RetryCount
            );
            _WakeSchedulerFor(result.EarliestWakeAt);
        }
        else if (result.Outcome == WorkflowWaitTimeoutOutcome.Cancelled)
        {
            _NotifyStateChanged(
                context.JobId,
                JobType.TimeJob,
                JobStatus.Cancelled,
                context.ParentId,
                context.FunctionName,
                context.RetryCount
            );
            _WakeSchedulerFor(result.EarliestWakeAt);
        }
        else if (result.Outcome == WorkflowWaitTimeoutOutcome.Waiting)
        {
            _WakeSchedulerFor(result.NextDueAt);
        }

        return result;
    }

    public async Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(CancellationToken cancellationToken = default)
    {
        var result = await persistenceProvider
            .SweepExpiredSignalKeysAsync(JobValueLimits.DefaultSignalSweepBatchSize, cancellationToken)
            .ConfigureAwait(false);

        if (result.ExpiredUnmatchedReplies.Count > 0)
        {
            var metrics = serviceProvider.GetService<JobsMetrics>() ?? JobsMetrics.Default;
            metrics.UnmatchedSignalRepliesExpired(result.ExpiredUnmatchedReplies.Count);

            foreach (var expired in result.ExpiredUnmatchedReplies)
            {
                JobsSignalLog.UnmatchedEarlyReplyExpired(
                    logger,
                    expired.SignalName,
                    expired.Version ?? string.Empty,
                    expired.TenantId is null ? "system" : "tenant"
                );
            }
        }

        return result;
    }

    public async Task ReleaseWorkflowCompletionAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        var earliest = await persistenceProvider
            .ReleaseWorkflowCompletionAsync(workflowId, cancellationToken)
            .ConfigureAwait(false);

        _WakeSchedulerFor(earliest);
    }

    private bool _RejectCrossTenant() =>
        serviceProvider.GetService<IOptions<JobsTenancyOptions>>()?.Value.RejectCrossTenantEnqueue ?? false;

    public async Task<JobStepResult<T>> ReadStepResultAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);

        var stored = await persistenceProvider
            .ReadWorkflowStepResultAsync(
                workflowId,
                readerJobId,
                readerTenantId,
                _RejectCrossTenant(),
                key.Name,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!stored.Authorized)
        {
            return JobStepResult<T>.Missing(status: null);
        }

        if (stored.Payload is null)
        {
            return JobStepResult<T>.Missing(stored.ProducerStatus);
        }

        if (!string.Equals(stored.Version, key.Version, StringComparison.Ordinal))
        {
            return JobStepResult<T>.Incompatible(stored.ProducerStatus);
        }

        var value = JobsValueSerialization.Deserialize<T>(
            stored.Payload,
            serializationOptions,
            schedulerOptions.MaxJobValueBytes
        );

        return JobStepResult<T>.Available(value, stored.ProducerStatus, stored.SavedAt);
    }

    public async Task<JobValue<T>> ReadSignalAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobSignalKey<T> key,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(key);

        var stored = await persistenceProvider
            .ReadWorkflowSignalAsync(
                workflowId,
                readerJobId,
                readerTenantId,
                _RejectCrossTenant(),
                key.Name,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!stored.Authorized || stored.Payload is null)
        {
            return JobValue<T>.Missing();
        }

        if (!string.Equals(stored.Version, key.Version, StringComparison.Ordinal))
        {
            return JobValue<T>.Incompatible();
        }

        var value = JobsValueSerialization.Deserialize<T>(
            stored.Payload,
            serializationOptions,
            schedulerOptions.MaxJobValueBytes
        );

        return JobValue<T>.Available(value, stored.SavedAt);
    }

    public async Task<IReadOnlyList<JobJoinBranchResult<T>>> ReadJoinBranchResultsAsync<T>(
        Guid workflowId,
        Guid readerJobId,
        string? readerTenantId,
        JobStepKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);

        var maxTotalBytes = JobValueLimits.ResolveMaxGroupReadBytes(
            schedulerOptions.MaxFanOutWidth,
            schedulerOptions.MaxJobValueBytes
        );

        var storedRows = await persistenceProvider
            .ReadWorkflowJoinBranchResultsAsync(
                workflowId,
                readerJobId,
                readerTenantId,
                _RejectCrossTenant(),
                key.Name,
                maxTotalBytes,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (storedRows.Count == 0)
        {
            return [];
        }

        var results = new JobJoinBranchResult<T>[storedRows.Count];
        for (var i = 0; i < storedRows.Count; i++)
        {
            var row = storedRows[i];
            if (row.Payload is null)
            {
                results[i] = new JobJoinBranchResult<T>
                {
                    Id = row.Id,
                    Function = row.Function,
                    Label = row.Label,
                    Status = row.Status,
                    Availability = JobValueAvailability.Missing,
                };
            }
            else if (!string.Equals(row.Version, key.Version, StringComparison.Ordinal))
            {
                results[i] = new JobJoinBranchResult<T>
                {
                    Id = row.Id,
                    Function = row.Function,
                    Label = row.Label,
                    Status = row.Status,
                    Availability = JobValueAvailability.Incompatible,
                };
            }
            else
            {
                var value = JobsValueSerialization.Deserialize<T>(
                    row.Payload,
                    serializationOptions,
                    schedulerOptions.MaxJobValueBytes
                );

                results[i] = new JobJoinBranchResult<T>
                {
                    Id = row.Id,
                    Function = row.Function,
                    Label = row.Label,
                    Status = row.Status,
                    Availability = JobValueAvailability.Available,
                    Value = value,
                };
            }
        }

        return results;
    }

    public async Task<JobValue<T>> GetCheckpointAsync<T>(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobCheckpointKey<T> key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(key);

        var stored = await persistenceProvider
            .GetJobCheckpointAsync(ownerKind, ownerId, key.Name, cancellationToken)
            .ConfigureAwait(false);

        if (stored is null)
        {
            return JobValue<T>.Missing();
        }

        if (!string.Equals(stored.Version, key.Version, StringComparison.Ordinal))
        {
            return JobValue<T>.Incompatible();
        }

        var value = JobsValueSerialization.Deserialize<T>(
            stored.Payload,
            serializationOptions,
            schedulerOptions.MaxJobValueBytes
        );

        return JobValue<T>.Available(value, stored.SavedAt);
    }

    public Task<bool> SaveCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        CancellationToken cancellationToken = default
    )
    {
        return persistenceProvider.SaveJobCheckpointAsync(
            ownerKind,
            ownerId,
            claimGeneration,
            name,
            version,
            payload,
            JobValueLimits.MaxCheckpointsPerRow,
            cancellationToken
        );
    }

    public async Task<JobCompensationRegistrationOutcome> RegisterCompensationAsync(
        Guid workflowId,
        Guid stepId,
        long claimGeneration,
        Type? payloadType,
        object? payload,
        Type? jobType,
        JobCompensationOptions? options,
        string? stepCulture,
        string? stepUICulture,
        CancellationToken cancellationToken = default
    )
    {
        var functionRegistry = serviceProvider.GetRequiredService<JobFunctionRegistry>();
        var policies = serviceProvider.GetService<JobSchedulingPolicies>() ?? JobSchedulingPolicies.Empty;

        JobFunctionDescriptor undoDescriptor;
        if (jobType is not null)
        {
            if (!functionRegistry.DescriptorsByJobType.TryGetValue(jobType, out undoDescriptor!))
            {
                throw new JobFunctionNotFoundException(
                    $"No registered job matches compensation job type '{jobType.FullName ?? jobType.Name}'."
                );
            }
        }
        else if (payloadType is not null)
        {
            if (!functionRegistry.DescriptorsByRequestType.TryGetValue(payloadType, out undoDescriptor!))
            {
                throw new JobFunctionNotFoundException(
                    $"No registered job handles compensation request type '{payloadType.FullName ?? payloadType.Name}'."
                );
            }
        }
        else
        {
            throw new InvalidOperationException("Compensation registration requires either a job type or a payload.");
        }

        var resolvedOptions = policies.ResolveCompensation(undoDescriptor, options);
        byte[]? undoPayload = null;
        string undoDigest = JobValueLimits.EmptyCompensationRequestDigest;
        var undoBytes = 0;

        if (undoDescriptor.RequestType is not null)
        {
            (undoPayload, undoDigest, undoBytes) = JobsValueSerialization.SerializeWithDigestAndLength(
                payload!,
                undoDescriptor.RequestType,
                serializationOptions,
                schedulerOptions.MaxCompensationPayloadBytes
            );
        }

        var explicitKey = options?.OperationKey;
        var attemptTimeout = options?.AttemptTimeout ?? schedulerOptions.DefaultCompensationAttemptTimeout;
        var culture = resolvedOptions.Culture ?? stepCulture;
        var uiCulture = resolvedOptions.UICulture ?? stepUICulture;

        var request = new JobCompensationRegistrationRequest
        {
            WorkflowId = workflowId,
            StepId = stepId,
            ClaimGeneration = claimGeneration,
            ClaimOwner = null,
            Function = undoDescriptor.FunctionName,
            ContractVersion = undoDescriptor.ContractVersion,
            HasExplicitOperationKey = explicitKey is not null,
            OperationKey = explicitKey ?? undoDigest,
            Request = undoPayload,
            RequestDigest = undoDigest,
            RequestPayloadBytes = undoBytes,
            Description = resolvedOptions.Description,
            Retries = resolvedOptions.Retries ?? 0,
            RetryDelays = resolvedOptions.RetryDelays,
            Culture = culture,
            UICulture = uiCulture,
            AttemptTimeoutTicks = attemptTimeout.Ticks,
            MaxCompensationsPerStep = schedulerOptions.MaxCompensationsPerStep,
            MaxCompensationsPerWorkflow = schedulerOptions.MaxCompensationsPerWorkflow,
            MaxWorkflowCompensationBytes = schedulerOptions.MaxWorkflowCompensationBytes,
        };

        var result = await persistenceProvider
            .RegisterWorkflowCompensationAsync(request, cancellationToken)
            .ConfigureAwait(false);

        return result.Outcome switch
        {
            JobCompensationRegistrationOutcome.Registered
            or JobCompensationRegistrationOutcome.Replayed
            or JobCompensationRegistrationOutcome.FenceLost
            or JobCompensationRegistrationOutcome.DeadlineExpired => result.Outcome,
            JobCompensationRegistrationOutcome.Conflict => throw new InvalidOperationException(
                result.Message
                    ?? $"Conflicting compensation registration for function '{undoDescriptor.FunctionName}': payload or frozen policy differs from the existing registration."
            ),
            JobCompensationRegistrationOutcome.LimitExceeded => throw new InvalidOperationException(
                result.Message ?? "Workflow compensation descriptor limit exceeded."
            ),
            _ => JobCompensationRegistrationOutcome.FenceLost,
        };
    }

    public async Task<JobCompensationArmOutcome> ArmStaticCompensationAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row || context.WorkflowId is not { } workflowId)
        {
            return JobCompensationArmOutcome.FenceLost;
        }

        return await persistenceProvider
            .ArmStaticCompensationAsync(row, workflowId, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<bool> BackoffIncompatibleWorkflowMemberAsync(
        JobExecutionState context,
        CancellationToken cancellationToken = default
    )
    {
        if (context.ClaimedRow is not { } row)
        {
            return Task.FromResult(false);
        }

        return persistenceProvider.BackoffIncompatibleWorkflowMemberAsync(
            row,
            JobValueLimits.DefaultIncompatibleHostBackoff,
            cancellationToken
        );
    }

    public Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);

        return persistenceProvider.PurgeFinishedJobsAsync(request, cancellationToken);
    }

    public Task<WorkflowPurgeResult> PurgeExpiredWorkflowsAsync(CancellationToken cancellationToken = default)
    {
        return persistenceProvider.PurgeExpiredWorkflowsAsync(
            JobValueLimits.DefaultWorkflowPurgeBatchSize,
            cancellationToken
        );
    }

    public async Task<int> SweepExpiredDispatchGraceAsync(CancellationToken cancellationToken = default)
    {
        var result = await persistenceProvider
            .SweepExpiredWorkflowDispatchGraceAsync(
                schedulerOptions.WorkflowDispatchGrace,
                JobValueLimits.DefaultDispatchGraceSweepBatchSize,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.FailedCount == 0)
        {
            return 0;
        }

        // The sweep has already committed failing these members and will not return their ids again, so isolate each
        // post-commit follow-up with CancellationToken.None so one fault or caller cancellation does not strand the
        // remaining members, joins, or workflows.
        List<Exception>? failures = null;

        foreach (var memberId in result.FailedMemberIds)
        {
            try
            {
                await _ApplyTerminalRunConditionsAndWakeAsync(memberId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        foreach (var fanOutId in result.AffectedJoinFanOutIds)
        {
            try
            {
                await ReleaseCompletedJoinAsync(fanOutId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        foreach (var workflowId in result.AffectedWorkflowIds)
        {
            try
            {
                await ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is { Count: 1 })
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures is { Count: > 1 })
        {
            throw new AggregateException(failures);
        }

        return result.FailedCount;
    }

    // Runs the provider's per-parent reconcile and wakes the scheduler for the earliest released child, if any.
    private async Task _ApplyTerminalRunConditionsAndWakeAsync(Guid parentId, CancellationToken cancellationToken)
    {
        var earliest = await persistenceProvider
            .ApplyParentTerminalRunConditionsAsync(parentId, cancellationToken)
            .ConfigureAwait(false);

        _WakeSchedulerFor(earliest);
    }

    private void _WakeSchedulerFor(DateTimeOffset? earliestDueAt)
    {
        if (earliestDueAt is null)
        {
            return;
        }

        // Resolve the host scheduler lazily to break the JobsSchedulerBackgroundService (IJobsHostScheduler) ⇄
        // IInternalJobManager constructor cycle. Callers wake it only AFTER the write that moved the due time committed
        // (a pre-commit nudge would wake the scheduler into pre-commit state and it would sleep again).
        serviceProvider.GetService<IJobsHostScheduler>()?.RestartIfNeeded(earliestDueAt);
    }
}

internal static partial class InternalJobsManagerLog
{
    [LoggerMessage(
        EventId = 3251,
        Level = LogLevel.Warning,
        Message = "Cron definition {CronJobId} ({Function}) did not fire because its schedule policy cannot be read."
    )]
    internal static partial void LogUnusableSchedulePolicy(
        this ILogger logger,
        Exception exception,
        Guid cronJobId,
        string function
    );

    [LoggerMessage(
        EventId = 3212,
        Level = LogLevel.Warning,
        Message = "Durable cancellation for time job {JobId} was committed, but the dashboard notification failed."
    )]
    internal static partial void LogDurableCancellationNotificationFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId
    );

    [LoggerMessage(
        EventId = 3213,
        Level = LogLevel.Warning,
        Message = "Cron definition {CronJobId} {Operation} was committed, but the dashboard notification failed."
    )]
    internal static partial void LogCronControlNotificationFailed(
        this ILogger logger,
        Exception exception,
        Guid cronJobId,
        string operation
    );

    [LoggerMessage(
        EventId = 3214,
        Level = LogLevel.Debug,
        Message = "Poll-time timed-descendant safety net failed; any stranded timed children will be reconciled by the "
            + "fallback sweep's set-based reconcile instead. Scheduling continues."
    )]
    internal static partial void LogTimedChildSafetyNetFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3215,
        Level = LogLevel.Warning,
        Message = "Durable cancellation for time job {JobId} was committed, but the post-commit timed-descendant "
            + "reconcile failed; its timed children will be reconciled by the poll-time safety net / set-based sweep "
            + "instead."
    )]
    internal static partial void LogTimedChildReconcileAfterCancellationFailed(
        this ILogger logger,
        Exception exception,
        Guid jobId
    );

    [LoggerMessage(
        EventId = 3216,
        Level = LogLevel.Warning,
        Message = "Job {JobId} was claimed, but its dashboard notification failed. The claim is unaffected and the "
            + "job still runs; only the dashboard view is stale."
    )]
    internal static partial void LogClaimNotificationFailed(this ILogger logger, Exception exception, Guid jobId);

    [LoggerMessage(
        EventId = 3217,
        Level = LogLevel.Warning,
        Message = "Releasing {ClaimedCount} job(s) claimed before the claim enumeration aborted failed; they stay "
            + "leased until the lease lapses and the fallback sweep reclaims them."
    )]
    internal static partial void LogAbandonedClaimReleaseFailed(
        this ILogger logger,
        Exception exception,
        int claimedCount
    );

    [LoggerMessage(
        EventId = 3218,
        Level = LogLevel.Warning,
        Message = "Cron definition {CronJobId} ({FunctionName}) names time zone '{TimeZoneId}', which THIS HOST "
            + "cannot resolve. It is skipped by this node's fingerprint sweep and excluded from this node's dispatch "
            + "selection; nothing durable is written, so peers with a current timezone database keep scheduling it "
            + "normally. Update this host's timezone data, or correct the definition if no host can resolve it."
    )]
    internal static partial void LogUnresolvableCronTimeZone(
        this ILogger logger,
        Guid cronJobId,
        string functionName,
        string timeZoneId
    );

    [LoggerMessage(
        EventId = 3219,
        Level = LogLevel.Warning,
        Message = "Cron definition {CronJobId} ({FunctionName}) is invalid on every host, so it was durably deferred "
            + "with exponential backoff and will not be dispatched by any node until it is corrected."
    )]
    internal static partial void LogDeferredInvalidCronDefinition(
        this ILogger logger,
        Exception exception,
        Guid cronJobId,
        string functionName
    );

    [LoggerMessage(
        EventId = 3243,
        Level = LogLevel.Warning,
        Message = "Job state observer {ObserverType} failed while handling status {Status} for job {JobId}. Execution continues."
    )]
    internal static partial void LogJobStateObserverFailed(
        this ILogger logger,
        Exception exception,
        string observerType,
        Guid jobId,
        JobStatus status
    );

    [LoggerMessage(
        EventId = 3244,
        Level = LogLevel.Warning,
        Message = "Failed to cascade-skip descendants for {ParentCount} skipped time job(s); the interrupted-cascade safety-net sweep will finish pruning."
    )]
    internal static partial void LogInterruptedSkipCascadeFailed(
        this ILogger logger,
        Exception exception,
        int parentCount
    );
}
