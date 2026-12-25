// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using Headless.Fencing;

namespace Headless.Jobs;

/// <summary>
/// Mutable per-execution state carrier for a single job row (a time job or a cron occurrence). This is the SPI
/// value threaded from the scheduler through <c>IJobsDispatcher</c> into <c>IJobPersistenceProvider</c>: it
/// accumulates the outcome of an execution (status, elapsed time, exception, retry bookkeeping) and tracks
/// exactly which of its members changed via <see cref="PropertiesToUpdate"/> so a provider can issue a partial
/// update instead of rewriting the whole row. A provider implementation reads the mutated members named in
/// <see cref="PropertiesToUpdate"/> and persists only those.
/// </summary>
[PublicAPI]
public sealed class JobExecutionState
{
    /// <summary>
    /// Cached execution delegate for this function, resolved once from the function registry and reused for the
    /// duration of the execution to avoid a per-call dictionary lookup.
    /// </summary>
    public JobFunctionDelegate CachedDelegate { get; set; } = null!;

    /// <summary>Cached scheduling priority for this function, mirrored from the function registry.</summary>
    public JobPriority CachedPriority { get; set; }

    /// <summary>Cached per-function maximum concurrency for this function, mirrored from the function registry.</summary>
    public int CachedMaxConcurrency { get; set; }

    /// <summary>Registered function name that identifies the job handler this state belongs to.</summary>
    public required string FunctionName { get; set; }

    /// <summary>Persisted payload schema version, checked before cached delegate dispatch.</summary>
    public string ContractVersion { get; set; } = JobContract.InitialVersion;

    /// <summary>Root business correlation, independent of tracing.</summary>
    public string? CorrelationId { get; set; }

    /// <summary>Immediate business cause.</summary>
    public string? CausationId { get; set; }

    /// <summary>
    /// Persisted W3C <c>traceparent</c> of the span that scheduled the row; the execution span links to it. Must be
    /// carried by every entity-to-state projection, or the execution loses its link to the scheduling request.
    /// </summary>
    public string? TraceParent { get; set; }

    /// <summary>Local registration version mismatch detected before deserialization.</summary>
    public string? ContractVersionError { get; internal set; }

    /// <summary>Identifier of the job row (time job or cron occurrence) this state describes.</summary>
    public Guid JobId { get; set; }

    /// <summary>
    /// Identifier of the parent job when this row was produced as a child (e.g., a chained time job); otherwise
    /// <see langword="null"/>.
    /// </summary>
    public Guid? ParentId { get; set; }

    /// <summary>
    /// Identifier of the workflow instance this row belongs to, or <see langword="null"/> when the row is not part of a
    /// workflow. Carried into execution so terminal writes release the workflow's completion row and cancellation
    /// settlement covers workflow members.
    /// </summary>
    public Guid? WorkflowId { get; set; }

    /// <summary>
    /// When <see langword="true"/>, the store write refuses to commit if <c>CancelRequested</c> is set on the row,
    /// leaving the lease active so the caller can settle the row <c>Cancelled</c> under the same generation fence.
    /// Used by exhaustion and non-terminal release writes on workflow/fan-out members and by fatal failure writes on
    /// any time job.
    /// </summary>
    public bool RequireNotCancelRequested { get; set; }

    /// <summary>
    /// When <see langword="true"/>, the store refreshes <see cref="TimeJobEntity{TTicker}.AttemptStartedAt"/> to the
    /// store clock on an already-<see cref="JobStatus.InProgress"/> row so an in-process retry starts a fresh undo
    /// attempt timeout window without re-entering the initial start guard.
    /// </summary>
    public bool ResetAttemptStartedAt { get; set; }

    /// <summary>
    /// Identifier of the join this row is a fan-out branch of, or <see langword="null"/> when it is not a branch. A
    /// branch's terminal write is followed by a release of its join.
    /// </summary>
    public Guid? JoinId { get; set; }

    /// <summary>
    /// The join policy when this row is the join of a fan-out, or <see langword="null"/> otherwise. The executor reads
    /// the branch outcomes before it invokes a join.
    /// </summary>
    public JoinPolicy? JoinPolicy { get; set; }

    /// <summary>Optional display label of this workflow step, carried from <see cref="TimeJobEntity{TTicker}.StepName"/>.</summary>
    public string? StepName { get; set; }

    /// <summary>Bound output key name of this workflow step, carried from <see cref="TimeJobEntity{TTicker}.ResultName"/>.</summary>
    public string? ResultName { get; set; }

    /// <summary>Bound output key version of this workflow step, carried from <see cref="TimeJobEntity{TTicker}.ResultVersion"/>.</summary>
    public string? ResultVersion { get; set; }

    /// <summary>
    /// Declared decision path name when this row is the root of a decision path, carried from
    /// <see cref="TimeJobEntity{TTicker}.DecisionPath"/>.
    /// </summary>
    public string? DecisionPath { get; set; }

    /// <summary>
    /// Frozen declared decision path names when this row is a decider step, carried from
    /// <see cref="TimeJobEntity{TTicker}.DeclaredDecisionPaths"/>.
    /// </summary>
    public string[]? DeclaredDecisionPaths { get; set; }

    /// <summary>
    /// Selected decision path recorded by this decider attempt and persisted atomically only on a fresh fenced
    /// <see cref="JobStatus.Succeeded"/> or <see cref="JobStatus.DueDone"/> transition.
    /// </summary>
    public string? SelectedDecisionPath { get; set; }

    /// <summary>
    /// Hint carried from the frozen workflow graph indicating whether this step has a direct durable wait child.
    /// <see langword="false"/> lets wait-free steps skip the relational wait-arming probe; <see langword="null"/>
    /// preserves the fallback probe when a caller constructs state without hydrating the hint.
    /// </summary>
    public bool? HasDirectWaitChild { get; set; }

    /// <summary>
    /// <see langword="true"/> when this forward workflow step has a static <c>CompensateWith</c> descriptor that must
    /// be durably armed immediately before handler invocation.
    /// </summary>
    public bool HasStaticCompensation { get; set; }

    /// <summary>
    /// Identifier of the forward workflow step this row compensates when executing a materialized undo job, or
    /// <see langword="null"/> for forward steps and ordinary jobs.
    /// </summary>
    public Guid? CompensationForStepId { get; set; }

    /// <summary>
    /// Per-step descriptor ordinal when executing a materialized undo job, or <see langword="null"/> otherwise.
    /// </summary>
    public int? CompensationOrdinal { get; set; }

    /// <summary>
    /// Frozen per-attempt timeout in <see cref="TimeSpan.Ticks"/> when executing a materialized undo job, or
    /// <see langword="null"/> otherwise.
    /// </summary>
    public long? CompensationAttemptTimeoutTicks { get; set; }

    /// <summary><see langword="true"/> when this execution state represents a materialized workflow undo job.</summary>
    public bool IsCompensationJob => CompensationForStepId is not null;

    /// <summary>
    /// Buffered step output produced by this attempt and persisted atomically only on a fresh fenced
    /// <see cref="JobStatus.Succeeded"/> or <see cref="JobStatus.DueDone"/> transition. Never persisted on any other
    /// status or on a replayed settlement.
    /// </summary>
    public JobPendingStepResult? PendingStepResult { get; set; }

    /// <summary>Whether this row is a time job or a cron occurrence.</summary>
    public JobType Type { get; set; }

    /// <summary>Maximum number of retry attempts configured for this job.</summary>
    public int Retries { get; set; }

    /// <summary>Number of retry attempts already consumed for this job.</summary>
    public int RetryCount { get; set; }

    /// <summary>
    /// Tenant that owns the job row, restored around every execution attempt. <see langword="null"/> means the
    /// attempt runs system scope. Must be carried by every entity-to-state projection or pickup after restart
    /// silently drops the tenant.
    /// </summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// Formatting culture tag restored around every execution attempt; <see langword="null"/> leaves host default
    /// unchanged. Must be carried by every entity-to-state projection.
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// UI culture tag restored around every execution attempt; <see langword="null"/> leaves host default unchanged.
    /// Must be carried by every entity-to-state projection.
    /// </summary>
    public string? UICulture { get; set; }

    /// <summary>Current lifecycle status of the job row.</summary>
    public JobStatus Status { get; set; }

    /// <summary>Wall-clock duration of the execution, in milliseconds.</summary>
    public long ElapsedMilliseconds { get; set; }

    /// <summary>Captured exception text when the execution faulted; otherwise <see langword="null"/>.</summary>
    public string? ExceptionDetails { get; set; }

    /// <summary>
    /// Fingerprint of the failed attempt's cause, computed from the live exception where the executor records the
    /// failure, both on a retry write and on the terminal <c>Failed</c> write; see <see cref="JobFailureFingerprints"/>.
    /// A provider stores it in the row's <c>FailureFingerprint</c> when it is named in <see cref="PropertiesToUpdate"/>.
    /// </summary>
    public string? FailureFingerprint { get; set; }

    /// <summary>
    /// The end of the attempt this write closes: set by the executor on a retry write and on every write that ends an
    /// execution. When it is named in <see cref="PropertiesToUpdate"/>, a provider closes the run's open attempt with
    /// it in the same atomic write, or inserts a closed attempt when no open one exists, and only when the write
    /// applied; see <see cref="JobAttemptEntity"/>.
    /// </summary>
    public JobAttemptEnd? AttemptEnd { get; set; }

    /// <summary>
    /// Progress reported since the last progress write, persisted with this update and stamped with the store's
    /// clock; <see langword="null"/> when there is none to write.
    /// </summary>
    public JobProgress? Progress { get; set; }

    /// <summary>UTC timestamp at which the execution ran.</summary>
    public DateTimeOffset ExecutedAt { get; set; }

    /// <summary>
    /// The delay before each retry; <see langword="null"/> falls back to the scheduler default
    /// backoff.
    /// </summary>
    public TimeSpan[]? RetryDelays { get; set; }

    /// <summary>Whether the job's distributed lock should be released as part of persisting this state.</summary>
    public bool ReleaseLock { get; set; }

    // #1/#463 transient runtime flag (not persisted, not part of PropertiesToUpdate): set by the renewal loop when
    // it cancels the job on lease loss, so the cancellation handler leaves the row InProgress for the
    // stalled-reclaim / OnNodeDeath sweep instead of writing a terminal Cancelled (which would drop a still-valid
    // Retry job).

    /// <summary>
    /// Transient, non-persisted flag set by the lease-renewal loop when it cancels the job because the lease was
    /// lost. It signals the cancellation handler to leave the row <c>InProgress</c> for the stalled-reclaim /
    /// node-death sweep rather than writing a terminal <c>Cancelled</c> status. It is never part of
    /// <see cref="PropertiesToUpdate"/>.
    /// </summary>
    public bool LeaseLost { get; set; }

    /// <summary>
    /// Why the run first lost its row, set with <see cref="LeaseLost" /> by <see cref="MarkLeaseLost" />;
    /// <see langword="null" /> while the run owns it.
    /// </summary>
    internal JobsLeaseLossReason? LeaseLossReason { get; private set; }

    /// <summary>
    /// Transient runtime flag indicating this run and its leased untimed descendants were settled
    /// <see cref="JobStatus.Cancelled"/> because the owning workflow's deadline elapsed before execution started.
    /// Prevents parent-terminal child dispatch and timed-child release from running past the deadline.
    /// </summary>
    internal bool SettledByWorkflowDeadline { get; set; }

    /// <summary>
    /// Flags the run as lease-lost and keeps the first reason. The renewal loop and the membership callback can race to
    /// mark one run; either reason is true, so the unsynchronized first-write-wins is enough.
    /// </summary>
    internal void MarkLeaseLost(JobsLeaseLossReason reason)
    {
        LeaseLossReason ??= reason;
        LeaseLost = true;
    }

    /// <summary>
    /// Transient, non-persisted <c>cluster/node@incarnation</c> owner that claimed this row, captured from the claimed root
    /// and shared by every chain descendant that runs under the root's claim. It is never part of
    /// <see cref="PropertiesToUpdate"/>.
    /// </summary>
    /// <remarks>
    /// Writes that settle the run (completion, failure, retry count, progress, release) fence on
    /// <see cref="ClaimGeneration"/>, not on the node's live identity: the live identity disappears once the node
    /// leaves membership or passes its self-fence deadline, and a correct run that finishes in that window must still
    /// record its outcome while its lease is live. Writes that extend or start ownership (lease renewal, admission to
    /// <c>InProgress</c>) additionally require the live identity to equal this owner, so a fenced node cannot keep
    /// its rows alive. A release of everything a node holds also scopes by this owner.
    /// </remarks>
    public string? ClaimOwner { get; set; }

    /// <summary>
    /// Transient, non-persisted lease generation the claim drew for this row (its <c>Lease.Generation</c> when it was
    /// claimed). Every chain descendant carries its own generation, because each row's claim draws its own. It is
    /// never part of <see cref="PropertiesToUpdate"/>.
    /// </summary>
    /// <remarks>
    /// Every write that settles, renews, or reports on the run is fenced on this generation and on the lease still
    /// being live by the database clock, so an attempt that lost the row cannot write it, even after the same owner
    /// claims the row again. <see langword="null"/> means no claim is known, and every fenced write then matches no
    /// row.
    /// </remarks>
    public long? ClaimGeneration { get; set; }

    /// <summary>
    /// The fenced row this state's claim holds, or <see langword="null"/> when <see cref="ClaimGeneration"/> is not
    /// set. Its table is the logical <see cref="JobsLeaseTables"/> name for <see cref="Type"/>; a provider maps it to
    /// its own table.
    /// </summary>
    public FencedRow<Guid>? ClaimedRow =>
        ClaimGeneration is { } generation ? new(JobsLeaseTables.For(Type), JobId, generation) : null;

    /// <summary>The time the job was scheduled to run (UTC).</summary>
    public DateTimeOffset ScheduledAt { get; set; }

    /// <summary>
    /// For a cron occurrence materialized by misfire recovery, the first unaccounted-for missed UTC instant it stands
    /// in for; <see langword="null"/> otherwise. Carried from the occurrence row to <c>JobContext</c>.
    /// </summary>
    /// <remarks>
    /// This is a pass-through of durable state, not something execution derives. Every path that carries an occurrence
    /// to execution must populate it — a path that drops it silently demotes a recovery run to an ordinary one, the
    /// same way a dropped <see cref="RetryCount"/> once restored a fresh retry budget after restart.
    /// </remarks>
    public DateTimeOffset? RecoveredFrom { get; set; }

    /// <summary>The run condition that governs whether a queued occurrence is eligible to execute.</summary>
    public RunCondition RunCondition { get; set; }

    /// <summary>Execution state for child jobs produced by this job (e.g., chained time jobs).</summary>
    public List<JobExecutionState> TimeJobChildren { get; } = [];

    /// <summary>
    /// Names of the members mutated via <see cref="SetProperty{T}"/> since the last <see cref="ResetUpdateProps"/>.
    /// A persistence provider uses this set to issue a partial update touching only the changed columns.
    /// </summary>
    public HashSet<string> PropertiesToUpdate { get; } = [];

    /// <summary>
    /// Assigns <paramref name="value"/> to the property selected by <paramref name="property"/> and records the
    /// property name in <see cref="PropertiesToUpdate"/> so a provider persists only that change.
    /// </summary>
    /// <typeparam name="T">The property's value type.</typeparam>
    /// <param name="property">A member-access expression selecting the property to update (e.g., <c>x => x.Status</c>).</param>
    /// <param name="value">The value to assign.</param>
    /// <returns>This same instance, to allow fluent chaining of updates.</returns>
    /// <exception cref="ArgumentException">The expression does not select a property.</exception>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(JobExecutionState))]
    public JobExecutionState SetProperty<T>(Expression<Func<JobExecutionState, T>> property, T value)
    {
        if (property.Body is MemberExpression { Member: PropertyInfo prop })
        {
            prop.SetValue(this, value);
            PropertiesToUpdate.Add(prop.Name);
        }
        else
        {
            throw new ArgumentException("Expression must point to a property", nameof(property));
        }

        return this;
    }

    /// <summary>
    /// Clears the tracked <see cref="PropertiesToUpdate"/> set, resetting partial-update tracking for reuse.
    /// </summary>
    /// <returns>This same instance, to allow fluent chaining.</returns>
    public JobExecutionState ResetUpdateProps()
    {
        PropertiesToUpdate.Clear();
        PendingStepResult = null;
        return this;
    }
}
