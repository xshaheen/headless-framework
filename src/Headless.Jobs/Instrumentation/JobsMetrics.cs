// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.Jobs;

/// <summary>
/// Metric instruments for the Jobs subsystem, on the host meter named <see cref="JobsDiagnostics.SourceName" />. There is no
/// OpenTelemetry semantic convention for job scheduling, so instrument and attribute names use the bespoke
/// <c>headless.jobs.*</c> namespace, as every Headless subsystem does for names no semantic convention defines.
/// </summary>
internal sealed class JobsMetrics
{
    /// <summary>Coordinated post-commit signals dropped before the worker could run them.</summary>
    internal const string PostCommitSignalsDroppedName = "headless.jobs.post_commit_signals.dropped";

    /// <summary>Why a signal was dropped: <c>full</c> (channel at capacity) or <c>stopping</c> (host shutting down).</summary>
    internal const string TagDropReason = "headless.jobs.drop_reason";

    /// <summary>Cron fingerprint sweep passes that rebased nothing because fleet agreement could not be shown.</summary>
    internal const string FingerprintSweepDeferredName = "headless.jobs.cron.fingerprint_sweep.deferred";

    /// <summary>
    /// Why a sweep pass deferred: <c>fleet_disagreement</c> or <c>membership_unavailable</c>. Carries no node identity,
    /// which would make the series unbounded; the holdout warning names the nodes instead.
    /// </summary>
    internal const string TagSweepDeferralReason = "headless.jobs.deferral_reason";

    /// <summary>Due cron occurrences recorded as skipped instead of running.</summary>
    internal const string CronOccurrencesSkippedName = "headless.jobs.cron.occurrences.skipped";

    /// <summary>
    /// Why the occurrences were skipped: <c>overlap</c> (an earlier occurrence was still unfinished) or
    /// <c>missed_run</c> (a missed-run recovery retired them).
    /// </summary>
    internal const string TagSkipReason = "headless.jobs.skip_reason";

    /// <summary>
    /// The job function a measurement is about, bounded by the host's registered functions (see
    /// <see cref="JobsFunctionTagBound" />).
    /// </summary>
    internal const string TagFunction = "headless.jobs.function";

    internal const string SkipReasonOverlap = "overlap";

    internal const string SkipReasonMissedRun = "missed_run";

    /// <summary>How long a run took, from its first attempt to its outcome, in seconds.</summary>
    internal const string ExecutionDurationName = "headless.jobs.execution.duration";

    /// <summary>
    /// Runs that stored a terminal outcome, whether or not the handler was invoked, and runs that ended because they lost
    /// their lease.
    /// </summary>
    internal const string ExecutionOutcomesName = "headless.jobs.execution.outcomes";

    /// <summary>
    /// Why a <c>lease_lost</c> run stopped owning its row; absent on every other outcome. One of
    /// <c>renewal_unmatched</c>, <c>renewal_timed_out</c>, <c>renewal_failed</c>, <c>membership_lost</c>,
    /// <c>row_not_owned</c>, <c>retry_write_unmatched</c>, <c>completion_rejected</c>, <c>release_unmatched</c>, or
    /// <c>release_failed</c>.
    /// </summary>
    internal const string TagLeaseLossReason = "headless.jobs.lease_loss.reason";

    /// <summary>Terminal writes the store refused because the run no longer owned its row.</summary>
    internal const string CompletionRejectedName = "headless.jobs.completion.rejected";

    /// <summary>Rows a reclaim sweep moved out of a lease their owner no longer held.</summary>
    internal const string ReclaimsName = "headless.jobs.reclaims";

    /// <summary>
    /// What made the sweep reclaim the row: <c>lease_expired</c> (the lease lapsed on any node), <c>dead_node</c> (the
    /// membership declared the owner dead), or <c>orphaned_owner</c> (the owner is absent from the membership).
    /// </summary>
    internal const string TagReclaimReason = "headless.jobs.reclaim.reason";

    /// <summary>
    /// What the row's node-death policy did with it: <c>released</c> (back to <c>Idle</c>), <c>marked_failed</c>, or
    /// <c>skipped</c>.
    /// </summary>
    internal const string TagReclaimAction = "headless.jobs.reclaim.action";

    /// <summary>Attempts a run made beyond its first.</summary>
    internal const string ExecutionRetriesName = "headless.jobs.execution.retries";

    /// <summary>How late a run started after the instant it was due, in seconds.</summary>
    internal const string QueueLagName = "headless.jobs.queue.lag";

    /// <summary>Rows a claim selected and lost to another node.</summary>
    internal const string ClaimConflictsName = "headless.jobs.claim.conflicts";

    /// <summary>
    /// The run's outcome: <c>succeeded</c>, <c>failed</c>, <c>cancelled</c>, or <c>skipped</c> when the store holds that
    /// terminal status, or <c>lease_lost</c> when the run ended without owning its row. On
    /// <c>headless.jobs.completion.rejected</c> it is the outcome the refused write tried to store.
    /// </summary>
    internal const string TagOutcome = "headless.jobs.outcome";

    /// <summary>The fully qualified type of the exception behind a failed run, per the OpenTelemetry convention.</summary>
    internal const string TagErrorType = "error.type";

    /// <summary>
    /// What started the extra attempt: <c>in_process</c> (the failure policy retried it inside the run) or
    /// <c>recovery</c> (a reclaimed run resumed on a node after the previous attempt was lost).
    /// </summary>
    internal const string TagRetryKind = "headless.jobs.retry.kind";

    /// <summary>
    /// What made the run due: <c>scheduled</c>, <c>recovery</c> (a missed-run recovery, whose lag spans the outage), or
    /// <c>run_now</c> (dispatched the moment it was written).
    /// </summary>
    internal const string TagTrigger = "headless.jobs.trigger";

    /// <summary>The claim strategy that lost the row: <c>postgresql</c>, <c>sqlserver</c>, <c>sqlite</c>, or <c>cas</c>.</summary>
    internal const string TagClaimStrategy = "headless.jobs.claim.strategy";

    /// <summary>Persisted workflow instances that reached a terminal status.</summary>
    internal const string WorkflowCompletionsName = "headless.jobs.workflow.completions";

    /// <summary>Failed workflow instances reopened for forward retry by an operator.</summary>
    internal const string WorkflowRetriesName = "headless.jobs.workflow.retries";

    /// <summary>Unmatched early workflow signal replies that expired before any wait claimed them.</summary>
    internal const string UnmatchedSignalRepliesExpiredName = "headless.jobs.signals.early_replies.expired";

    /// <summary>Finished job, cron occurrence, and workflow rows deleted by retention sweeps.</summary>
    internal const string RetentionDeletedName = "headless.jobs.retention.deleted";

    /// <summary>Kind of job row deleted by retention: <c>time_job</c>, <c>cron_occurrence</c>, or <c>workflow</c>.</summary>
    internal const string TagRetentionKind = "headless.jobs.retention.kind";

    internal const string RetentionKindTimeJob = "time_job";

    internal const string RetentionKindCronOccurrence = "cron_occurrence";

    internal const string RetentionKindWorkflow = "workflow";

    /// <summary>
    /// The workflow's terminal outcome: <c>succeeded</c>, <c>failed</c>, <c>cancelled</c>, <c>compensated</c>, or
    /// <c>resolved</c>.
    /// </summary>
    internal const string TagWorkflowOutcome = "headless.jobs.workflow.outcome";

    internal const string OutcomeCompensated = "compensated";

    internal const string OutcomeResolved = "resolved";

    internal const string OutcomeSucceeded = "succeeded";

    internal const string OutcomeFailed = "failed";

    internal const string OutcomeCancelled = "cancelled";

    internal const string OutcomeSkipped = "skipped";

    /// <summary>
    /// Not a terminal status: the run stopped because it lost its lease, and the row's node-death policy settles it on
    /// reclaim.
    /// </summary>
    internal const string OutcomeLeaseLost = "lease_lost";

    internal const string ReclaimReasonLeaseExpired = "lease_expired";

    internal const string ReclaimReasonDeadNode = "dead_node";

    internal const string ReclaimReasonOrphanedOwner = "orphaned_owner";

    internal const string ReclaimActionReleased = "released";

    internal const string ReclaimActionMarkedFailed = "marked_failed";

    internal const string ReclaimActionSkipped = "skipped";

    internal const string ReclaimActionCancelled = "cancelled";

    internal const string RetryKindInProcess = "in_process";

    internal const string RetryKindRecovery = "recovery";

    internal const string TriggerScheduled = "scheduled";

    internal const string TriggerRecovery = "recovery";

    internal const string TriggerRunNow = "run_now";

    internal const string ClaimStrategyPostgreSql = "postgresql";

    internal const string ClaimStrategySqlServer = "sqlserver";

    internal const string ClaimStrategySqlite = "sqlite";

    internal const string ClaimStrategyCas = "cas";

    // A job can finish in milliseconds or run for an hour, and a run can start late by an outage's length, so the
    // boundaries span both ends rather than stopping at the ten seconds the messaging conventions advise.
    internal static readonly IReadOnlyList<double> DurationBucketBoundaries =
    [
        0.005,
        0.01,
        0.025,
        0.05,
        0.1,
        0.25,
        0.5,
        1,
        2.5,
        5,
        10,
        30,
        60,
        120,
        300,
        600,
        1800,
        3600,
    ];

    // Standalone callers have no host to own the instruments. Keep their fallback off the DI path.
    private static readonly Lazy<JobsMetrics> _Default = new(() => new(HeadlessDiagnostics.CreateMeter("Jobs")));
    internal static JobsMetrics Default => _Default.Value;

    internal static JobsMetrics Create(IMeterFactory? factory)
    {
#pragma warning disable CA2000 // The factory owns and disposes the meter with its host.
        return factory is null
            ? Default
            : new JobsMetrics(factory.Create(JobsDiagnostics.SourceName, JobsDiagnostics.ActivitySource.Version));
#pragma warning restore CA2000
    }

    private readonly Counter<long> _cronOccurrencesSkipped;
    private readonly Histogram<double> _executionDuration;
    private readonly Counter<long> _executionOutcomes;
    private readonly Counter<long> _completionRejected;
    private readonly Counter<long> _reclaims;
    private readonly Counter<long> _executionRetries;
    private readonly Histogram<double> _queueLag;
    private readonly Counter<long> _claimConflicts;
    private readonly Counter<long> _postCommitSignalsDropped;
    private readonly Counter<long> _fingerprintSweepDeferred;
    private readonly Counter<long> _workflowCompletions;
    private readonly Counter<long> _workflowRetries;
    private readonly Counter<long> _unmatchedSignalRepliesExpired;
    private readonly Counter<long> _retentionDeleted;

    private JobsMetrics(Meter meter)
    {
        _cronOccurrencesSkipped = meter.CreateCounter<long>(
            CronOccurrencesSkippedName,
            unit: "{occurrence}",
            description: "Due cron occurrences the scheduler recorded as skipped instead of running, by reason."
        );
        _executionDuration = _CreateSecondsHistogram(
            meter,
            ExecutionDurationName,
            "Duration of job runs whose handler was invoked, from the first attempt to the outcome, by outcome."
        );
        _executionOutcomes = meter.CreateCounter<long>(
            ExecutionOutcomesName,
            unit: "{run}",
            description: "Job runs that stored a terminal outcome, including runs whose handler was never invoked, and runs "
                + "that ended on lease loss (outcome lease_lost, which is not a terminal status)."
        );
        _completionRejected = meter.CreateCounter<long>(
            CompletionRejectedName,
            unit: "{run}",
            description: "Terminal writes the store refused because the run no longer owned its row, by the outcome the "
                + "write tried to store."
        );
        _reclaims = meter.CreateCounter<long>(
            ReclaimsName,
            unit: "{row}",
            description: "Rows reclaim sweeps moved out of a lease their owner no longer held, by reason and by what the "
                + "node-death policy did."
        );
        _executionRetries = meter.CreateCounter<long>(
            ExecutionRetriesName,
            unit: "{attempt}",
            description: "Attempts job runs made beyond their first, in process or after a reclaim."
        );
        _queueLag = _CreateSecondsHistogram(
            meter,
            QueueLagName,
            "How late job runs started after the instant they were due, by what made them due."
        );
        _claimConflicts = meter.CreateCounter<long>(
            ClaimConflictsName,
            unit: "{row}",
            description: "Rows a claim selected and lost to another node, by claim strategy."
        );
        _postCommitSignalsDropped = meter.CreateCounter<long>(
            PostCommitSignalsDroppedName,
            unit: "{signal}",
            description: "Coordinated post-commit signals dropped before the worker ran them; the poll sweep recovers the row."
        );
        _workflowCompletions = meter.CreateCounter<long>(
            WorkflowCompletionsName,
            unit: "{workflow}",
            description: "Workflow instances that reached a terminal outcome, tagged by root function and outcome."
        );
        _workflowRetries = meter.CreateCounter<long>(
            WorkflowRetriesName,
            unit: "{retry}",
            description: "Failed workflow instances reopened for forward retry by an operator, tagged by root function."
        );
        _unmatchedSignalRepliesExpired = meter.CreateCounter<long>(
            UnmatchedSignalRepliesExpiredName,
            unit: "{reply}",
            description: "Unmatched early workflow signal replies that expired before any wait claimed them."
        );
        _retentionDeleted = meter.CreateCounter<long>(
            RetentionDeletedName,
            unit: "{row}",
            description: "Finished time jobs, cron occurrences, and workflows deleted by retention sweeps, by kind."
        );
        _fingerprintSweepDeferred = meter.CreateCounter<long>(
            FingerprintSweepDeferredName,
            unit: "{pass}",
            description: "Cron fingerprint sweep passes that rebased nothing because fleet agreement could not be shown, "
                + "by reason."
        );
    }

    internal void FingerprintSweepDeferred(CronFingerprintSweepDeferralReason reason)
    {
        if (!_fingerprintSweepDeferred.Enabled)
        {
            return;
        }

        var tag = reason switch
        {
            CronFingerprintSweepDeferralReason.FleetDisagreement => "fleet_disagreement",
            CronFingerprintSweepDeferralReason.MembershipUnavailable => "membership_unavailable",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Only a deferred pass is counted."),
        };

        _fingerprintSweepDeferred.Add(1, new TagList { { TagSweepDeferralReason, tag } });
    }

    internal void PostCommitSignalDropped(string reason)
    {
        if (!_postCommitSignalsDropped.Enabled)
        {
            return;
        }

        _postCommitSignalsDropped.Add(1, new TagList { { TagDropReason, reason } });
    }

    internal void CronOccurrencesSkipped(JobsFunctionTagBound functions, string reason, string function, int count)
    {
        if (count <= 0 || !_cronOccurrencesSkipped.Enabled)
        {
            return;
        }

        _cronOccurrencesSkipped.Add(
            count,
            new TagList { { TagSkipReason, reason }, { TagFunction, functions.Tag(function) } }
        );
    }

    /// <summary>
    /// Records a run that ended because it lost its lease: the outcome is <c>lease_lost</c>, with no duration sample,
    /// because the row's node-death policy decides how the run ends. A run flagged without a reason carries no reason
    /// tag.
    /// </summary>
    internal void LeaseLost(JobsFunctionTagBound functions, string function, JobsLeaseLossReason? reason)
    {
        if (!_executionOutcomes.Enabled)
        {
            return;
        }

        var tags = new TagList { { TagFunction, functions.Tag(function) }, { TagOutcome, OutcomeLeaseLost } };
        if (reason is { } known)
        {
            tags.Add(TagLeaseLossReason, LeaseLossReasonOf(known));
        }

        _executionOutcomes.Add(1, tags);
    }

    /// <summary>The one mapping from a lease-loss reason to its tag value.</summary>
    internal static string LeaseLossReasonOf(JobsLeaseLossReason reason)
    {
        return reason switch
        {
            JobsLeaseLossReason.RenewalUnmatched => "renewal_unmatched",
            JobsLeaseLossReason.RenewalTimedOut => "renewal_timed_out",
            JobsLeaseLossReason.RenewalFailed => "renewal_failed",
            JobsLeaseLossReason.MembershipLost => "membership_lost",
            JobsLeaseLossReason.RowNotOwned => "row_not_owned",
            JobsLeaseLossReason.RetryWriteUnmatched => "retry_write_unmatched",
            JobsLeaseLossReason.CompletionRejected => "completion_rejected",
            JobsLeaseLossReason.ReleaseUnmatched => "release_unmatched",
            JobsLeaseLossReason.ReleaseFailed => "release_failed",
            JobsLeaseLossReason.StartRejected => "start_rejected",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown lease-loss reason."),
        };
    }

    /// <summary>
    /// Records a terminal write of <paramref name="status" /> that matched no row: the run lost its row before the write
    /// committed, so the store keeps the reclaim's status. A non-terminal status records nothing.
    /// </summary>
    internal void CompletionRejected(JobsFunctionTagBound functions, string function, JobStatus status)
    {
        if (!_completionRejected.Enabled || OutcomeOf(status) is not { } outcome)
        {
            return;
        }

        _completionRejected.Add(1, new TagList { { TagFunction, functions.Tag(function) }, { TagOutcome, outcome } });
    }

    /// <summary>Records one sweep's moved rows, one measurement per action that moved any.</summary>
    internal void Reclaims(string reason, JobReclaimCounts counts)
    {
        if (counts.Total <= 0 || !_reclaims.Enabled)
        {
            return;
        }

        _AddReclaims(reason, ReclaimActionReleased, counts.Released);
        _AddReclaims(reason, ReclaimActionMarkedFailed, counts.MarkedFailed);
        _AddReclaims(reason, ReclaimActionSkipped, counts.Skipped);
        _AddReclaims(reason, ReclaimActionCancelled, counts.Cancelled);
    }

    private void _AddReclaims(string reason, string action, int count)
    {
        if (count > 0)
        {
            _reclaims.Add(count, new TagList { { TagReclaimReason, reason }, { TagReclaimAction, action } });
        }
    }

    /// <summary>
    /// Records a run that stored <paramref name="status" />. Call it only once the terminal write matched its row. A
    /// non-terminal status records nothing: the row is left
    /// for recovery, and the run that finishes it records the outcome. <paramref name="duration" /> is
    /// <see langword="null" /> when the handler was never invoked, so such a run counts as an outcome but adds no
    /// duration sample.
    /// </summary>
    internal void ExecutionCompleted(
        JobsFunctionTagBound functions,
        string function,
        JobStatus status,
        Exception? error,
        TimeSpan? duration
    )
    {
        if (!_executionOutcomes.Enabled && !_executionDuration.Enabled)
        {
            return;
        }

        if (OutcomeOf(status) is not { } outcome)
        {
            return;
        }

        var tags = new TagList { { TagFunction, functions.Tag(function) }, { TagOutcome, outcome } };
        if (error is not null && string.Equals(outcome, OutcomeFailed, StringComparison.Ordinal))
        {
            tags.Add(TagErrorType, ErrorTypeOf(error));
        }

        _executionOutcomes.Add(1, tags);
        if (duration is { } elapsed)
        {
            _executionDuration.Record(elapsed.TotalSeconds, tags);
        }
    }

    internal void RetryStarted(string kind)
    {
        if (!_executionRetries.Enabled)
        {
            return;
        }

        _executionRetries.Add(1, new TagList { { TagRetryKind, kind } });
    }

    internal void QueueLag(TimeSpan lag, string trigger)
    {
        if (!_queueLag.Enabled)
        {
            return;
        }

        _queueLag.Record(lag.TotalSeconds, new TagList { { TagTrigger, trigger } });
    }

    /// <summary>
    /// Whether anything listens to the claim-conflict counter, so a claim skips counting its lost rows when nothing does.
    /// </summary>
    internal bool ClaimConflictsEnabled => _claimConflicts.Enabled;

    internal void ClaimConflicts(string strategy, int count)
    {
        if (count <= 0 || !_claimConflicts.Enabled)
        {
            return;
        }

        _claimConflicts.Add(count, new TagList { { TagClaimStrategy, strategy } });
    }

    internal void UnmatchedSignalRepliesExpired(int count)
    {
        if (count <= 0 || !_unmatchedSignalRepliesExpired.Enabled)
        {
            return;
        }

        _unmatchedSignalRepliesExpired.Add(count);
    }

    internal void RetentionDeleted(string kind, int count)
    {
        if (count <= 0 || !_retentionDeleted.Enabled)
        {
            return;
        }

        _retentionDeleted.Add(count, new TagList { { TagRetentionKind, kind } });
    }

    internal void WorkflowCompleted(JobsFunctionTagBound functions, string rootFunction, JobWorkflowStatus status)
    {
        if (!_workflowCompletions.Enabled)
        {
            return;
        }

        var outcome = status switch
        {
            JobWorkflowStatus.Succeeded => OutcomeSucceeded,
            JobWorkflowStatus.Failed => OutcomeFailed,
            JobWorkflowStatus.Cancelled => OutcomeCancelled,
            JobWorkflowStatus.Compensated => OutcomeCompensated,
            JobWorkflowStatus.Resolved => OutcomeResolved,
            JobWorkflowStatus.Skipped => OutcomeSkipped,
            _ => null,
        };

        if (outcome is null)
        {
            return;
        }

        _workflowCompletions.Add(
            1,
            new TagList { { TagFunction, functions.Tag(rootFunction) }, { TagWorkflowOutcome, outcome } }
        );
    }

    internal void WorkflowRetried(JobsFunctionTagBound functions, string rootFunction)
    {
        if (!_workflowRetries.Enabled)
        {
            return;
        }

        _workflowRetries.Add(1, new TagList { { TagFunction, functions.Tag(rootFunction) } });
    }

    /// <summary>
    /// The one mapping from a job status to the outcome tag; <see langword="null" /> for a status that is not terminal.
    /// <see cref="JobStatus.DueDone" /> is a success the fallback sweep recorded, so it shares the success outcome.
    /// </summary>
    internal static string? OutcomeOf(JobStatus status)
    {
        return status switch
        {
            JobStatus.Succeeded or JobStatus.DueDone => OutcomeSucceeded,
            JobStatus.Failed => OutcomeFailed,
            JobStatus.Cancelled => OutcomeCancelled,
            JobStatus.Skipped => OutcomeSkipped,
            _ => null,
        };
    }

    // The fully qualified exception type, as the OpenTelemetry error.type convention asks for exceptions.
    internal static string ErrorTypeOf(Exception exception)
    {
        var type = exception.GetType();

        return type.FullName ?? type.Name;
    }

    private static Histogram<double> _CreateSecondsHistogram(Meter meter, string name, string description)
    {
        return meter.CreateHistogram(
            name,
            unit: "s",
            description: description,
            tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBucketBoundaries }
        );
    }
}
