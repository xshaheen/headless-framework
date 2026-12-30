// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;
using Headless.Fencing;

namespace Headless.Jobs;

/// <summary>
/// Persistent row for a one-shot scheduled (time) job. A time job runs once at its
/// <see cref="ScheduledAt"/> and may carry a chain of child jobs that execute based on
/// the parent's terminal <c>RunCondition</c>.
/// </summary>
public class TimeJobEntity : BaseJobEntity
{
    internal TimeJobEntity Clone() => _CloneSubtree(parentClone: null, visited: null);

    private TimeJobEntity _CloneSubtree(TimeJobEntity? parentClone, HashSet<TimeJobEntity>? visited)
    {
        var clone = (TimeJobEntity)MemberwiseClone();
        clone.Request = Request?.ToArray();
        clone.RetryDelays = RetryDelays?.ToArray();
        clone.DeclaredDecisionPaths = DeclaredDecisionPaths?.ToArray();
        if (parentClone is not null)
        {
            clone.Parent = parentClone;
        }

        if (Children.Count == 0)
        {
            clone.Children = [];
            return clone;
        }

        visited ??= [with(ReferenceEqualityComparer.Instance), this];
        List<TimeJobEntity> clonedChildren = [with(Children.Count)];
        foreach (var child in Children)
        {
            if (visited.Add(child))
            {
                clonedChildren.Add(child._CloneSubtree(clone, visited));
            }
        }

        clone.Children = clonedChildren;
        return clone;
    }

    internal void CopyPersistedChildrenFrom(TimeJobEntity persisted)
    {
        if (Children.Count == 0 || persisted.Children.Count == 0)
        {
            return;
        }

        HashSet<TimeJobEntity> visited = [with(ReferenceEqualityComparer.Instance), this];
        _CopyPersistedChildrenCore(this, persisted, visited);
    }

    private static void _CopyPersistedChildrenCore(
        TimeJobEntity target,
        TimeJobEntity source,
        HashSet<TimeJobEntity> visited
    )
    {
        using var targetEnum = target.Children.GetEnumerator();
        using var sourceEnum = source.Children.GetEnumerator();

        while (targetEnum.MoveNext() && sourceEnum.MoveNext())
        {
            var targetChild = targetEnum.Current;
            var sourceChild = sourceEnum.Current;
            if (!visited.Add(targetChild))
            {
                continue;
            }

            targetChild.Id = sourceChild.Id;
            targetChild.ParentId = sourceChild.ParentId;
            targetChild.ScheduledAt = sourceChild.ScheduledAt;
            _CopyPersistedChildrenCore(targetChild, sourceChild, visited);
        }
    }

    /// <summary>Reserved business identity. All keyed metadata is null on ordinary jobs.</summary>
    public virtual string? BusinessKey { get; internal set; }

    /// <summary>SHA-256 of the canonical, final persisted scheduling intent.</summary>
    public virtual string? IntentFingerprint { get; internal set; }

    /// <summary>Algorithm interpreting this generation's fingerprint; the current format is <c>v1</c>.</summary>
    public virtual string? FingerprintAlgorithm { get; internal set; }

    /// <summary>Positive, monotonically increasing generation within the scoped business key.</summary>
    public virtual long? Generation { get; internal set; }

    /// <summary>Current identity remains true after execution ends; historical rows remain retained.</summary>
    public virtual bool? IsCurrentGeneration { get; internal set; }

    /// <summary>
    /// W3C <c>traceparent</c> of the span that scheduled this row, or <see langword="null"/> when no trace context
    /// was active. The execution span starts its own trace and links to this context. Captured on insert, kept by
    /// ordinary updates, and replaced by a requeue or a keyed supersede, because that action is the new cause.
    /// </summary>
    public virtual string? TraceParent { get; internal set; }

    /// <summary>Current lifecycle state of this job row.</summary>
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
    /// Optional serialized request payload (JSON, optionally GZip-compressed) for this job execution.
    /// </summary>
    public virtual byte[]? Request { get; set; }

    /// <summary>
    /// UTC time at which the job becomes eligible for dispatch. <see langword="null"/> on a new root means run now:
    /// the store sets it to its own instant when it writes the row, so the enqueuing node's clock skew does not move
    /// it.
    /// </summary>
    public virtual DateTimeOffset? ScheduledAt { get; set; }

    /// <summary>
    /// Frozen UTC scheduled instant explicitly authored on a workflow step via a timed builder overload, or
    /// <see langword="null"/> when authored without an explicit instant. Never mutated after enqueue so forward
    /// workflow retry can restore future timed boundaries and distinguish originally timed steps from untimed
    /// descendants even after releases, backoffs, or deferred retries rewrite <see cref="ScheduledAt"/>.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual DateTimeOffset? AuthoredScheduledAt { get; set; }

    /// <summary>Gets or sets the schedule policy the job was admitted against.</summary>
    public virtual string? SchedulePolicyName { get; set; }

    /// <summary>
    /// Gets the instant the caller asked for when a schedule policy was applied; <see cref="ScheduledAt"/> is the
    /// instant the policy settled on.
    /// </summary>
    public virtual DateTimeOffset? RequestedScheduledAt { get; internal set; }

    // Only travels from the scheduling call to admission in the manager, so no store persists it.
    [JsonIgnore]
    internal SchedulePolicyViolationAction SchedulePolicyViolationAction { get; set; }

    /// <summary>UTC timestamp when execution completed, or <see langword="null"/> if not yet completed.</summary>
    public virtual DateTimeOffset? ExecutedAt { get; internal set; }

    /// <summary>
    /// Whether cooperative cancellation was durably requested for this job. The flag is retained as audit data even
    /// when an executing handler ignores its cancellation token and records its natural terminal result.
    /// </summary>
    public virtual bool CancelRequested { get; internal set; }

    /// <summary>
    /// Store-clock UTC instant when <see cref="CancelRequested"/> flipped from <see langword="false"/> to
    /// <see langword="true"/>, used by the store to enforce workflow cancellation grace on lease renewal and reclaim.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can stamp and copy the column.</remarks>
    public virtual DateTimeOffset? CancelRequestedAt { get; set; }

    /// <summary>
    /// Store-clock UTC instant when a workflow member (forward or undo; never waits, completion rows, standalone jobs,
    /// or cron occurrences) became runnable, counted from by the workflow dispatch-grace sweep. <see langword="null"/>
    /// while gated behind an unfinished parent, join, or wait.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can stamp and copy the column.</remarks>
    public virtual DateTimeOffset? EligibleAt { get; set; }

    /// <summary>
    /// Separate store-clock UTC instant until which a workflow member is backed off after an incompatible host
    /// encountered it, kept apart from retry backoff and without modifying <see cref="EligibleAt"/>.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can stamp and copy the column.</remarks>
    public virtual DateTimeOffset? IncompatibleBackoffUntil { get; set; }

    /// <summary>
    /// Store-clock UTC instant when the current execution attempt was claimed/started, used by the store to enforce
    /// bounded undo attempt lifetimes on lease renewal and reclaim.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can stamp and copy the column.</remarks>
    public virtual DateTimeOffset? AttemptStartedAt { get; set; }

    /// <summary>
    /// Policy applied to a started run whose owning node dies or stops renewing its lease: it drives the dead-node
    /// and stalled-lease sweeps' transitions. It does not affect reclaiming a row that never started. Defaults to
    /// <see cref="NodeDeathPolicy.Retry"/>.
    /// </summary>
    public virtual NodeDeathPolicy OnNodeDeath { get; set; } = NodeDeathPolicy.Retry;

    /// <summary>Serialized exception message when the job ended in <c>Failed</c> status.</summary>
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

    /// <summary>Human-readable reason when the job was skipped.</summary>
    public virtual string? SkippedReason { get; internal set; }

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

    /// <summary>Maximum number of retry attempts when the job fails. <c>0</c> means no retries.</summary>
    public virtual int Retries { get; set; }

    /// <summary>Number of retry attempts consumed so far for this job.</summary>
    public virtual int RetryCount { get; internal set; }

    /// <summary>
    /// Optional delay before each retry. When there are fewer delays than retries, the last one repeats for the
    /// remaining retries.
    /// </summary>
    public virtual TimeSpan[]? RetryDelays { get; set; }

    /// <summary>
    /// Identifier of the parent job in a chained tree, or <see langword="null"/> for root jobs.
    /// </summary>
    public virtual Guid? ParentId { get; internal set; }

    /// <summary>Navigation property to the parent job in the chain. Excluded from serialization.</summary>
    [JsonIgnore]
    public virtual TimeJobEntity? Parent { get; internal set; }

    /// <summary>Child jobs in this chain that run after this job reaches a terminal state.</summary>
    public virtual ICollection<TimeJobEntity> Children { get; set; } = [];

    /// <summary>
    /// Condition under which this child job is eligible to run relative to the parent's terminal status.
    /// <see langword="null"/> on root jobs; required on child jobs.
    /// </summary>
    public virtual RunCondition? RunCondition { get; set; }

    /// <summary>
    /// Identifier of the workflow instance this job belongs to (equal to the root job's identifier), or
    /// <see langword="null"/> for standalone jobs and trees written directly through <see cref="ITimeJobManager"/>.
    /// Stamped at enqueue and never changed afterward.
    /// </summary>
    public virtual Guid? WorkflowId { get; internal set; }

    /// <summary>
    /// Identifier of the join row this job is a fan-out branch of, or <see langword="null"/> when it is not a branch.
    /// Derived at enqueue from the sibling that carries <see cref="JoinPolicy"/>, and never changed afterward.
    /// </summary>
    public virtual Guid? JoinId { get; internal set; }

    /// <summary>
    /// The join policy when this job is the join step of a fan-out, or <see langword="null"/> otherwise. Its
    /// <see cref="RunCondition.OnSuccess"/> siblings are the branches it waits for.
    /// </summary>
    public virtual JoinPolicy? JoinPolicy { get; set; }

    /// <summary>
    /// Optional display label assigned to this workflow step (via <c>Named(string)</c>, or defaulted from
    /// <see cref="ResultName"/>), or <see langword="null"/> for unlabeled or standalone jobs.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? StepName { get; set; }

    /// <summary>
    /// Bound step output name when this workflow step (or its typed fan-out group) may persist a durable result, or
    /// <see langword="null"/> otherwise. Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? ResultName { get; set; }

    /// <summary>
    /// Bound step output schema version when <see cref="ResultName"/> is set, or <see langword="null"/> otherwise.
    /// Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? ResultVersion { get; set; }

    /// <summary>
    /// Declared decision path name when this row is the root of a decision path (gated by
    /// <see cref="RunCondition.OnDecision"/>), or <see langword="null"/> otherwise. Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? DecisionPath { get; set; }

    /// <summary>
    /// Frozen declared decision path names (empty paths included) when this row is a decider step, or
    /// <see langword="null"/> otherwise. Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string[]? DeclaredDecisionPaths { get; set; }

    /// <summary>
    /// Decision path name recorded when this decider step reached <see cref="JobStatus.Succeeded"/> or
    /// <see cref="JobStatus.DueDone"/>, or <see langword="null"/> otherwise. Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can write and copy the column.</remarks>
    public virtual string? SelectedDecisionPath { get; set; }

    /// <summary>
    /// Signal name declared on a durable workflow wait node, or <see langword="null"/> for ordinary jobs. Compared
    /// ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? SignalName { get; set; }

    /// <summary>
    /// Signal schema version declared on a durable workflow wait node, or <see langword="null"/> for ordinary jobs.
    /// Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? SignalVersion { get; set; }

    /// <summary>
    /// Unique occurrence identity declared on a durable workflow wait node, or <see langword="null"/> for ordinary
    /// jobs. Compared ordinally across stores.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual string? SignalOccurrence { get; set; }

    /// <summary>
    /// Wait timeout duration in <see cref="TimeSpan.Ticks"/> for a durable workflow wait node, or
    /// <see langword="null"/> for ordinary jobs. Counted from the parent's stored terminal timestamp when armed.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual long? WaitTimeoutTicks { get; set; }

    /// <summary>
    /// How long past <see cref="ScheduledAt"/> the first attempt may still start, in ticks; <see langword="null"/> for
    /// no limit. Set on a standalone job or a workflow root.
    /// </summary>
    public virtual long? MaxLatenessTicks { get; set; }

    /// <summary>
    /// Store-clock UTC instant when a durable workflow wait node was armed (matching its parent's stored terminal
    /// stamp), or <see langword="null"/> before arming or for ordinary jobs.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can write and copy the column.</remarks>
    public virtual DateTimeOffset? WaitArmedAt { get; set; }

    /// <summary>
    /// <see langword="true"/> when this workflow step has at least one direct durable wait child in the frozen
    /// workflow graph, allowing wait-free steps to settle without probing the signal-key store.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual bool HasDirectWaitChild { get; set; }

    /// <summary>
    /// <see langword="true"/> when this forward workflow step has a static <c>CompensateWith</c> descriptor that must
    /// be armed durably immediately before handler invocation.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual bool HasStaticCompensation { get; set; }

    /// <summary>
    /// Identifier of the forward workflow step this row compensates when this row is a materialized undo job, or
    /// <see langword="null"/> for forward steps and ordinary jobs.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual Guid? CompensationForStepId { get; set; }

    /// <summary>
    /// Per-step descriptor ordinal when this row is a materialized undo job, or <see langword="null"/> otherwise.
    /// Unique together with <see cref="CompensationForStepId"/>.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual int? CompensationOrdinal { get; set; }

    /// <summary>
    /// Rollback round number in which this undo job was published, or <see langword="null"/> for non-undo rows.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual int? CompensationRound { get; set; }

    /// <summary>
    /// Frozen per-attempt lifetime in <see cref="TimeSpan.Ticks"/> for a materialized undo job, enforced on the store
    /// clock during claim, lease renewal, and reclaim.
    /// </summary>
    /// <remarks>The setter is public so third-party persistence providers can hydrate and copy the column.</remarks>
    public virtual long? CompensationAttemptTimeoutTicks { get; set; }

    /// <summary><see langword="true"/> when this row is a materialized workflow compensation undo job.</summary>
    public bool IsCompensationJob => CompensationForStepId is not null;
}
