// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;

namespace Headless.Jobs;

/// <summary>
/// Materialized execution row for a single occurrence of a recurring cron job. One row is created per
/// scheduled tick of the parent <see cref="CronJobEntity"/> and progresses through the
/// <c>JobStatus</c> lifecycle.
/// </summary>
public class CronJobOccurrenceEntity
{
    /// <summary>Unique identifier for this occurrence row.</summary>
    public virtual Guid Id { get; set; }

    /// <summary>Logical function name snapshotted at materialization; never read through the mutable definition.</summary>
    public virtual string Function { get; set; } = null!;

    /// <summary>Payload schema version snapshotted at materialization.</summary>
    public virtual string ContractVersion { get; set; } = JobContract.InitialVersion;

    /// <summary>Exact serialized payload bytes owned by this occurrence.</summary>
    public virtual byte[]? Request { get; set; }

    /// <summary>Root business correlation, independent of tracing.</summary>
    public virtual string? CorrelationId { get; set; }

    /// <summary>Immediate business cause captured at materialization.</summary>
    public virtual string? CausationId { get; set; }

    /// <summary>Cron occurrences are system scoped; this value must remain null.</summary>
    public virtual string? TenantId { get; set; }

    /// <summary>Formatting culture tag snapshotted from the parent cron definition at materialization.</summary>
    public virtual string? Culture { get; set; }

    /// <summary>UI culture tag snapshotted from the parent cron definition at materialization.</summary>
    public virtual string? UICulture { get; set; }

    /// <summary>
    /// W3C <c>traceparent</c> of the span that created this occurrence on demand (a dashboard run-now) or requeued it,
    /// so its execution links to that request. Occurrences the scheduler generates from the definition carry none:
    /// no request caused them.
    /// </summary>
    public virtual string? TraceParent { get; internal set; }

    // Leaves TraceParent untouched: a scheduler-generated occurrence has no scheduling request to link to, and an
    // on-demand occurrence keeps the context its creator stamped.
    internal void SnapshotContract(CronJobEntity definition)
    {
        Function = JobContract.ValidateName(definition.Function);
        ContractVersion = JobContract.ValidateVersion(definition.ContractVersion);
        Request = definition.Request?.ToArray();
        CorrelationId = definition.CorrelationId ?? Id.ToString("D");
        CausationId = definition.CausationId;
        if (definition.TenantId is not null)
        {
            throw new InvalidOperationException("Cron occurrences must remain system scoped.");
        }

        TenantId = null;
        Culture = definition.Culture;
        UICulture = definition.UICulture;
    }

    /// <summary>Current lifecycle state of this occurrence.</summary>
    public virtual JobStatus Status { get; internal set; }

    /// <summary>
    /// The row's pickup lease: the generation of the current claim, its state, the database-clock deadline, and the
    /// <c>cluster/node@incarnation</c> holder that claimed it. Each claim draws a new generation, and every write the
    /// claim makes (start, renewal, progress, completion, release) is fenced on that generation, so a write from an
    /// attempt that lost the row is refused even when the same node claims the row again. An ended lease keeps its
    /// holder and deadline as the record of the last attempt.
    /// </summary>
    public virtual RowLeaseSnapshot Lease { get; internal set; }

    /// <summary>
    /// The workflow this occurrence started, or <see langword="null"/> when it ran no workflow: an ordinary
    /// occurrence, or a recurring-workflow occurrence skipped for overlap.
    /// </summary>
    public virtual Guid? WorkflowInstanceId { get; internal set; }

    /// <summary>
    /// Whether the occurrence belongs to a recurring workflow definition. Such a row is a record of one firing, never
    /// a unit of work: no node claims it and it cannot be requeued.
    /// </summary>
    public virtual bool IsWorkflowOccurrence { get; internal set; }

    /// <summary>UTC timestamp when this occurrence was scheduled to run.</summary>
    public virtual DateTimeOffset ScheduledAt { get; set; }

    /// <summary>Foreign key to the parent <see cref="CronJobEntity"/> definition row.</summary>
    public virtual Guid CronJobId { get; set; }

    /// <summary>UTC timestamp when execution completed, or <see langword="null"/> if not yet completed.</summary>
    public virtual DateTimeOffset? ExecutedAt { get; internal set; }

    /// <summary>
    /// Policy applied to a started run whose owning node dies or stops renewing its lease: it drives the dead-node
    /// and stalled-lease sweeps' transitions. It does not affect reclaiming a row that never started. Defaults to
    /// <see cref="NodeDeathPolicy.Retry"/>.
    /// </summary>
    public virtual NodeDeathPolicy OnNodeDeath { get; set; } = NodeDeathPolicy.Retry;

    /// <summary>Navigation property to the parent cron job definition.</summary>
    public virtual CronJobEntity CronJob { get; set; } = null!;

    /// <summary>Serialized exception message when the occurrence ended in <c>Failed</c> status.</summary>
    public virtual string? ExceptionMessage { get; internal set; }

    /// <summary>
    /// Fingerprint of the cause of the run's most recent failed attempt, which groups failures by cause; see
    /// <see cref="JobFailureFingerprints"/>. <see langword="null"/> until an attempt fails, and cleared by a requeue.
    /// </summary>
    /// <remarks>
    /// The executor writes it with each retry and with the terminal <c>Failed</c> write; a failure the store writes
    /// itself stores a fixed value per cause in the same conditional update. The setter is public so a third-party
    /// persistence provider can write it.
    /// </remarks>
    public virtual string? FailureFingerprint { get; set; }

    /// <summary>Human-readable reason when the occurrence was skipped. Display text only — never read to decide
    /// whether the row accounts for its instant; that is <see cref="Disposition" />'s job.</summary>
    public virtual string? SkippedReason { get; internal set; }

    /// <summary>
    /// Typed record of why this row left the live lifecycle, and the sole input to the occupied-instant accounting
    /// rule (see <c>CronOccurrenceAccounting</c>). Defaults to <see cref="CronOccurrenceDisposition.Accounted" />,
    /// so a row created or retired by any producer that does not stamp it keeps today's suppressing behaviour.
    /// </summary>
    public virtual CronOccurrenceDisposition Disposition { get; internal set; } = CronOccurrenceDisposition.Accounted;

    /// <summary>Wall-clock execution duration in milliseconds, set after the function completes.</summary>
    public virtual long ElapsedMilliseconds { get; internal set; }

    /// <summary>
    /// Completion percentage (<c>0</c>–<c>100</c>) the run last reported, or <see langword="null"/> when it never
    /// reported. Kept through in-process retries, crash-recovery re-runs, and terminal states; cleared by a requeue.
    /// </summary>
    public virtual double? ProgressPercent { get; internal set; }

    /// <summary>Message the run last reported with <see cref="ProgressPercent"/>, or <see langword="null"/>.</summary>
    public virtual string? ProgressMessage { get; internal set; }

    /// <summary>
    /// UTC time the stored progress was written, stamped by the store's clock; <see langword="null"/> when the run
    /// never reported.
    /// </summary>
    public virtual DateTimeOffset? ProgressUpdatedAt { get; internal set; }

    /// <summary>Number of retry attempts consumed so far for this occurrence.</summary>
    public virtual int RetryCount { get; internal set; }

    /// <summary>
    /// First unaccounted-for missed UTC instant this run stands in for, or <see langword="null"/> when the occurrence was
    /// dispatched normally. The instant is the first unresolved occurrence after the definition's watermark, so it
    /// is exact however large the backlog was. Earlier missed instants already represented by terminal or occupied
    /// rows are not reported again.
    /// </summary>
    /// <remarks>
    /// Persisted on the occurrence rather than derived at execution time: the definition's watermark has already
    /// advanced past the backlog by then, so a run reclaimed after a restart could not otherwise reconstruct it.
    /// The missed count and the latest missed instant are emitted as telemetry at recovery time and deliberately
    /// not persisted.
    /// </remarks>
    public virtual DateTimeOffset? RecoveredFrom { get; internal set; }

    /// <summary>
    /// Whether this occurrence was materialized by misfire recovery rather than normal dispatch. Derived from
    /// <see cref="RecoveredFrom"/> so the two can never disagree; not mapped to a column.
    /// </summary>
    public bool IsRecoveryRun => RecoveredFrom is not null;

    /// <summary>UTC timestamp when this occurrence row was first created.</summary>
    public virtual DateTimeOffset CreatedAt { get; internal set; }

    /// <summary>UTC timestamp of the most recent update to this occurrence row.</summary>
    public virtual DateTimeOffset UpdatedAt { get; internal set; }

    /// <summary>
    /// The occurrence's change marker, stamped by the store on every write and only ever moving forward. It has the
    /// same meaning as <see cref="BaseJobEntity.ChangedAt"/>.
    /// </summary>
    public virtual DateTimeOffset ChangedAt { get; set; }
}
