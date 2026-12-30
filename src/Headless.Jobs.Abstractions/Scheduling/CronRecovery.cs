// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Applies a recovery policy to a cron definition whose watermark fell behind: resolves whatever occurrences already
/// sit in the missed window, materializes the policy's run (or none), and carries the watermark to the recovery
/// instant — as one step, so no interleaving can leave the backlog half-resolved.
/// </summary>
public sealed record CronRecoveryRequest
{
    /// <summary>The cron definition entering recovery.</summary>
    public required Guid CronJobId { get; init; }

    /// <summary>The exact durable watermark (UTC) the caller observed. Also the exclusive lower bound of the missed window.</summary>
    public required DateTimeOffset ObservedReconciledThrough { get; init; }

    /// <summary>
    /// The exact durable projection (<see cref="CronJobEntity.NextDueAt"/>, UTC) the caller observed. Recovery is rejected
    /// if it no longer matches, so a backlog evaluated under rules a concurrent rebase already replaced is never
    /// resolved.
    /// </summary>
    public required DateTimeOffset ObservedNextDueAt { get; init; }

    /// <summary>The exact durable schedule revision the caller observed.</summary>
    public required long ExpectedScheduleRevision { get; init; }

    /// <summary>
    /// The recovery instant — the store's UTC instant recovery ran at. Becomes the new watermark and the inclusive upper
    /// bound of the missed window, so the backlog it resolved is never reconsidered.
    /// </summary>
    public required DateTimeOffset RecoveredThrough { get; init; }

    /// <summary>The projection (UTC) to persist: the first occurrence after <see cref="RecoveredThrough"/>.</summary>
    public required DateTimeOffset NextDueAt { get; init; }

    /// <summary>
    /// Fingerprint of the rules the backlog and the new projection were evaluated under, persisted with the position
    /// so the definition's fingerprint always names the rules behind its projection.
    /// </summary>
    public required string EvaluationFingerprint { get; init; }

    /// <summary>
    /// Last schedule instant (UTC) actually examined by a saturated bounded evaluation. Used only when coalesce found every
    /// examined instant already accounted for, so recovery can persist prefix progress without skipping unseen work.
    /// </summary>
    public required DateTimeOffset BoundedProgressThrough { get; init; }

    /// <summary>Projection (UTC) immediately after <see cref="BoundedProgressThrough"/>.</summary>
    public required DateTimeOffset NextDueAfterBoundedProgress { get; init; }

    /// <summary>Whether more elapsed schedule instants existed beyond the bounded evaluation page.</summary>
    public required bool EvaluationSaturated { get; init; }

    /// <summary>Which policy resolves the backlog.</summary>
    public required MissedRunPolicy Policy { get; init; }

    /// <summary>
    /// First occurrence (UTC) after the observed watermark. The coalesced run's preferred scheduled instant and durable
    /// recovery stamp, and exact even when the backlog count saturated, because it is the first instant the walk
    /// visits.
    /// </summary>
    public required DateTimeOffset EarliestMissedAt { get; init; }

    /// <summary>
    /// Every missed UTC instant the evaluation walk visited, in schedule order — the first element is
    /// <see cref="EarliestMissedAt"/>, and the list is bounded by the evaluation ceiling. Coalesce materializes its
    /// run at the FIRST of these not already accounted for by an executing or terminal occurrence — stepping past an
    /// already-occupied instant while still owing the backlog a run when later instants were genuinely missed.
    /// Transient input only — never persisted.
    /// </summary>
    public required IReadOnlyList<DateTimeOffset> MissedInstants { get; init; }

    /// <summary>Identifier to use when the coalesced run has to be created rather than repurposed.</summary>
    public required Guid CoalescedOccurrenceId { get; init; }

    /// <summary>Node-death policy stamped onto a materialized or repurposed run.</summary>
    public NodeDeathPolicy OnNodeDeath { get; init; } = NodeDeathPolicy.Retry;

    /// <summary>Observational timestamp for audit fields on rows this recovery touches.</summary>
    public required DateTimeOffset AuditAt { get; init; }

    /// <summary>
    /// The workflow a coalesced run starts; required exactly when the definition stores a
    /// <see cref="CronJobEntity.WorkflowTemplate"/>. Its root is due at <see cref="RecoveredThrough"/>, so maximum
    /// lateness measures the wait after recovery, not the length of the outage.
    /// </summary>
    public RecurringWorkflowRun? Workflow { get; init; }
}

/// <summary>What a recovery actually did, read back from the store.</summary>
public sealed record CronRecoveryResult
{
    /// <summary>
    /// The single run standing in for the backlog, or <see langword="null"/> under skip — and under coalesce only
    /// when EVERY missed instant is already accounted for by an executing or terminal occurrence. Its
    /// <c>ScheduledAt</c> is the earliest unaccounted-for instant, which is later than the earliest missed
    /// instant when recovery stepped past occupied ones.
    /// </summary>
    public CronJobOccurrenceEntity? CoalescedRun { get; init; }

    /// <summary>Not-yet-executing occurrences in the missed window transitioned to skipped.</summary>
    public required int SkippedOccurrenceCount { get; init; }

    /// <summary>
    /// The run recovery established and then recorded as <see cref="JobStatus.Skipped"/> because the definition's
    /// <see cref="CronJobEntity.OnOverlap"/> is <see cref="CronOverlapPolicy.Skip"/> and an earlier occurrence was
    /// still unfinished, or <see langword="null"/> when no run was skipped for overlap. <see cref="CoalescedRun"/> is
    /// <see langword="null"/> whenever this is set.
    /// </summary>
    public CronJobOccurrenceEntity? OverlapSkippedRun { get; init; }

    /// <summary>The persisted watermark (UTC) after recovery.</summary>
    public required DateTimeOffset ReconciledThrough { get; init; }

    /// <summary>The persisted projection (UTC) after recovery.</summary>
    public required DateTimeOffset NextDueAt { get; init; }
}
