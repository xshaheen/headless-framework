// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent definition row for a recurring cron job. One <c>CronJobEntity</c> exists per registered
/// cron function; the scheduler materializes <c>CronJobOccurrenceEntity</c> rows from it on each tick.
/// </summary>
public class CronJobEntity : BaseJobEntity
{
    internal CronJobEntity Clone()
    {
        var clone = (CronJobEntity)MemberwiseClone();
        clone.Request = Request?.ToArray();
        clone.RetryDelays = RetryDelays?.ToArray();
        clone.WorkflowTemplate = WorkflowTemplate?.ToArray();
        return clone;
    }

    /// <summary>
    /// Six-field (seconds-inclusive) NCrontab expression that drives occurrence generation.
    /// </summary>
    public virtual string Expression { get; set; } = null!;

    /// <summary>
    /// Optional IANA timezone identifier used to evaluate <see cref="Expression"/>. A <see langword="null"/>
    /// value uses the scheduler-global timezone.
    /// </summary>
    public virtual string? TimeZoneId { get; set; }

    /// <summary>Whether this definition is paused and must not materialize or start pending occurrences.</summary>
    public virtual bool IsPaused { get; set; }

    /// <summary>
    /// Monotonic definition version used to fence scheduler work calculated before a pause, resume, or schedule edit.
    /// </summary>
    public virtual long ScheduleRevision { get; set; }

    /// <summary>
    /// UTC instant through which this definition's schedule has been reconciled. Records what was <i>accounted
    /// for</i> rather than what was promised, so a skip advances it without anything firing and it stays true when
    /// a rule change invalidates any derived prediction. Written and compared using the store's clock.
    /// </summary>
    public virtual DateTimeOffset ReconciledThrough { get; set; }

    /// <summary>
    /// UTC instant of the first occurrence after <see cref="ReconciledThrough"/>. This is the indexed dispatch
    /// key the scheduler selects on; it is always derivable from the watermark and the definition, so it can be
    /// rebuilt whenever schedule interpretation changes.
    /// </summary>
    /// <remarks>
    /// Two values are reserved sentinels rather than real occurrence instants. <see langword="default"/> means the
    /// position has not been initialized yet — a definition created by a path
    /// that did not set it; the scheduler initializes it from the store's instant on the next wake rather than from
    /// occurrence history, so no backlog is replayed. <see cref="DateTimeOffset.MaxValue"/> means the schedule has no
    /// further occurrence (an exhausted or unparseable expression) and parks the definition beyond any wake instead
    /// of leaving it permanently due.
    /// </remarks>
    public virtual DateTimeOffset NextDueAt { get; set; }

    /// <summary>
    /// Opaque fingerprint of the rules used to derive <see cref="NextDueAt"/> — cron-library semantics, timezone
    /// rule version, and DST interpretation. Only equality is meaningful. A mismatch means an identical expression
    /// and timezone now resolve to a different instant: the definition is rebased, keeping
    /// <see cref="ReconciledThrough"/> and re-projecting <see cref="NextDueAt"/> from it, so every instant the
    /// current rules place after the watermark is still owed and reaches the missed-run policy.
    /// </summary>
    /// <remarks>
    /// Dispatch, missed-run recovery, and the fingerprint rebase stamp this with the rules they evaluated under, in the
    /// same write that moves <see cref="NextDueAt"/>. An edit repositions the definition without stamping it, so the
    /// next sweep rebases it once more to the same position.
    /// </remarks>
    public virtual string? EvaluationFingerprint { get; set; }

    /// <summary>Consecutive deterministic fingerprint-evaluation failures.</summary>
    public virtual int FingerprintFailureCount { get; set; }

    /// <summary>UTC instant, on the provider's clock, before which the fingerprint sweep must not retry this definition.</summary>
    public virtual DateTimeOffset? FingerprintRetryAfter { get; set; }

    /// <summary>
    /// Seconds of lateness tolerated before a single pending occurrence counts as a misfire. Resolved once at
    /// creation from the scheduler-wide setting and persisted here, so every node evaluates the same threshold and
    /// no node's local configuration can decide whether an instant misfired.
    /// </summary>
    /// <remarks>
    /// New values must be greater than zero. A persisted zero is the default-value sentinel and resolves to the framework
    /// default; negative durable values are invalid and fail evaluation instead of being silently normalized.
    /// </remarks>
    public virtual int MissedRunGraceSeconds { get; set; } = JobsRecoveryDefaults.MissedRunGraceSeconds;

    /// <summary>
    /// Policy applied when this definition enters recovery. Seeded from the job function attribute at creation and
    /// never reapplied afterwards, so any later value is an operator override.
    /// </summary>
    /// <remarks>Applied atomically with the durable schedule position whenever a definition is detected as missed.</remarks>
    public virtual MissedRunPolicy OnMissedRun { get; set; } = MissedRunPolicy.Coalesce;

    /// <summary>
    /// Policy applied when an occurrence becomes due while an earlier occurrence of this definition is unfinished.
    /// Seeded from the job function attribute at creation and never reapplied afterwards, so any later value is an
    /// operator override.
    /// </summary>
    /// <remarks>
    /// Read by the provider inside the same transaction that materializes the occurrence, so every node applies the
    /// value that is persisted at that moment rather than one it cached.
    /// </remarks>
    public virtual CronOverlapPolicy OnOverlap { get; set; } = CronOverlapPolicy.Allow;

    /// <summary>
    /// Optional serialized request payload (JSON, optionally GZip-compressed) propagated to every
    /// generated occurrence.
    /// </summary>
    public virtual byte[]? Request { get; set; }

    /// <summary>Maximum number of retry attempts when an occurrence fails. <c>0</c> means no retries.</summary>
    public virtual int Retries { get; set; }

    /// <summary>
    /// Optional delay before each retry. When there are fewer delays than retries, the last one repeats for the
    /// remaining retries.
    /// </summary>
    public virtual TimeSpan[]? RetryDelays { get; set; }

    /// <summary>
    /// Policy applied to this cron job's occurrences when their owning node dies. Propagated to each
    /// generated <see cref="CronJobOccurrenceEntity"/> at materialization. Defaults to <see cref="NodeDeathPolicy.Retry"/>.
    /// </summary>
    public virtual NodeDeathPolicy OnNodeDeath { get; set; } = NodeDeathPolicy.Retry;

    /// <summary>
    /// The compiled workflow this definition materializes on each firing, or <see langword="null"/> for a definition
    /// that runs one job. <c>Function</c>, <c>ContractVersion</c>, and <c>Request</c> then describe the workflow's root
    /// step. Only <c>ScheduleRecurringAsync</c> and <c>SeedRecurringWorkflow</c> write it.
    /// </summary>
    public virtual byte[]? WorkflowTemplate { get; internal set; }

    /// <summary>
    /// Canonical hash of <see cref="WorkflowTemplate"/>, the value the seed compares to detect a changed workflow.
    /// <see langword="null"/> when the definition runs one job.
    /// </summary>
    public virtual string? WorkflowTemplateHash { get; internal set; }

    /// <summary>Gets or sets the schedule policy that filters the definition's fire instants.</summary>
    public virtual string? SchedulePolicyName { get; set; }

    /// <summary>Gets the policy version <see cref="NextDueAt"/> was projected with.</summary>
    public virtual long SchedulePolicyVersion { get; internal set; }
}
