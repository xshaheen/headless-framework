// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent descriptor for a static (<c>CompensateWith</c>) or dynamic (<c>RegisterCompensationAsync</c>) workflow
/// compensation. Kept apart from runnable <see cref="TimeJobEntity{TTicker}"/> rows until rollback publishes a round.
/// </summary>
/// <remarks>
/// Setters are public so third-party <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}"/> implementations can
/// hydrate and update descriptors without internal access.
/// </remarks>
[PublicAPI]
public class JobCompensationDescriptorEntity
{
    /// <summary>Surrogate primary key (UUIDv7).</summary>
    public virtual Guid Id { get; set; }

    /// <summary>Owning workflow instance identifier.</summary>
    public virtual Guid WorkflowId { get; set; }

    /// <summary>Forward workflow step (<see cref="BaseJobEntity.Id"/>) this compensation belongs to.</summary>
    public virtual Guid StepId { get; set; }

    /// <summary>
    /// Per-step monotonic ordinal. Static compensations always take ordinal <c>0</c>; dynamic compensations take
    /// strictly ascending ordinals <c>1, 2, ...</c> allocated under the step lock.
    /// </summary>
    public virtual int Ordinal { get; set; }

    /// <summary><see langword="true"/> for a static <c>CompensateWith</c> descriptor; <see langword="false"/> for dynamic.</summary>
    public virtual bool IsStatic { get; set; }

    /// <summary>
    /// Durable entry marker: static descriptors start <see langword="false"/> and flip to <see langword="true"/>
    /// immediately before handler invocation; dynamic descriptors commit already armed.
    /// </summary>
    public virtual bool IsArmed { get; set; }

    /// <summary>Store-clock UTC instant when <see cref="IsArmed"/> became <see langword="true"/>, or <see langword="null"/> while unarmed.</summary>
    public virtual DateTimeOffset? ArmedAt { get; set; }

    /// <summary>Registered undo job function name (compared ordinally).</summary>
    public virtual string Function { get; set; } = null!;

    /// <summary>Frozen undo contract version captured at registration (compared ordinally).</summary>
    public virtual string ContractVersion { get; set; } = JobContract.InitialVersion;

    /// <summary>
    /// <see langword="true"/> when <see cref="OperationKey"/> was explicitly supplied via
    /// <see cref="JobCompensationOptions.OperationKey"/>; <see langword="false"/> when derived from the canonical
    /// request digest.
    /// </summary>
    public virtual bool HasExplicitOperationKey { get; set; }

    /// <summary>
    /// Stable identity key combined with <see cref="StepId"/>, <see cref="Function"/>, and
    /// <see cref="HasExplicitOperationKey"/> for idempotent replay and conflict detection (compared ordinally).
    /// </summary>
    public virtual string OperationKey { get; set; } = null!;

    /// <summary>Serialized undo request payload bytes (same format as <see cref="TimeJobEntity{TTicker}.Request"/>).</summary>
    public virtual byte[]? Request { get; set; }

    /// <summary>
    /// SHA-256 hex digest of the uncompressed canonical UTF-8 request JSON (or empty-payload sentinel for no-arg
    /// jobs), used to detect conflicting replays regardless of compression settings.
    /// </summary>
    public virtual string RequestDigest { get; set; } = null!;

    /// <summary>Uncompressed UTF-8 request byte count used to enforce per-step and per-workflow descriptor byte bounds.</summary>
    public virtual int RequestPayloadBytes { get; set; }

    /// <summary>Optional human-readable description frozen at registration.</summary>
    public virtual string? Description { get; set; }

    /// <summary>Frozen retry budget captured at registration.</summary>
    public virtual int Retries { get; set; }

    /// <summary>Frozen per-retry delay intervals in seconds captured at registration.</summary>
    public virtual int[]? RetryIntervals { get; set; }

    /// <summary>Frozen formatting culture tag captured at registration.</summary>
    public virtual string? Culture { get; set; }

    /// <summary>Frozen UI culture tag captured at registration.</summary>
    public virtual string? UICulture { get; set; }

    /// <summary>Frozen per-attempt timeout duration in <see cref="TimeSpan.Ticks"/>.</summary>
    public virtual long AttemptTimeoutTicks { get; set; }

    /// <summary>Current lifecycle state of this descriptor.</summary>
    public virtual JobCompensationDescriptorState State { get; set; }

    /// <summary>Identifier of the materialized undo <see cref="TimeJobEntity{TTicker}"/> row once scheduled, or <see langword="null"/>.</summary>
    public virtual Guid? UndoJobId { get; set; }

    /// <summary>Operator principal when <see cref="State"/> is <see cref="JobCompensationDescriptorState.Skipped"/>.</summary>
    public virtual string? WaivedBy { get; set; }

    /// <summary>Operational reason when <see cref="State"/> is <see cref="JobCompensationDescriptorState.Skipped"/>.</summary>
    public virtual string? WaivedReason { get; set; }

    /// <summary>Store-clock UTC timestamp when the descriptor was waived.</summary>
    public virtual DateTimeOffset? WaivedAt { get; set; }

    /// <summary>Store-clock UTC timestamp when the descriptor was created.</summary>
    public virtual DateTimeOffset CreatedAt { get; set; }

    internal JobCompensationDescriptorEntity Clone()
    {
        var clone = (JobCompensationDescriptorEntity)MemberwiseClone();
        clone.Request = Request?.ToArray();
        clone.RetryIntervals = RetryIntervals?.ToArray();
        return clone;
    }
}

/// <summary>
/// Lifecycle state of a persisted <see cref="JobCompensationDescriptorEntity"/>.
/// </summary>
[PublicAPI]
public enum JobCompensationDescriptorState
{
    /// <summary>Descriptor has not yet been materialized into an undo job row.</summary>
    Pending = 0,

    /// <summary>Descriptor has been materialized into an undo job row in a rollback round.</summary>
    Scheduled = 1,

    /// <summary>The materialized undo job finished with <see cref="JobStatus.Succeeded"/> or <see cref="JobStatus.DueDone"/>.</summary>
    Completed = 2,

    /// <summary>An operator waived the failed undo job via <see cref="IJobScheduler.SkipCompensationAsync"/>.</summary>
    Skipped = 3,

    /// <summary>An operator accepted the outstanding rollback risk via <see cref="IJobScheduler.ResolveWorkflowAsync"/>.</summary>
    Resolved = 4,
}
