// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Outcome of registering a dynamic workflow compensation via
/// <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.RegisterWorkflowCompensationAsync"/>.
/// </summary>
[PublicAPI]
public enum JobCompensationRegistrationOutcome
{
    /// <summary>A new armed descriptor was persisted.</summary>
    Registered = 0,

    /// <summary>An identical descriptor with the same identity, payload digest, and frozen policy already existed.</summary>
    Replayed = 1,

    /// <summary>A descriptor with the same identity exists with a different contract version, payload digest, or policy.</summary>
    Conflict = 2,

    /// <summary>The executing attempt lost its lease fence, left <c>InProgress</c>, or cancellation was requested.</summary>
    FenceLost = 3,

    /// <summary>Registering the descriptor would exceed configured per-step or per-workflow descriptor count or byte limits.</summary>
    LimitExceeded = 4,

    /// <summary>The owning workflow's deadline elapsed on the store clock before the registration committed.</summary>
    DeadlineExpired = 5,
}

/// <summary>
/// Validated request passed to <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.RegisterWorkflowCompensationAsync"/>.
/// </summary>
[PublicAPI]
public sealed record JobCompensationRegistrationRequest
{
    /// <summary>Owning workflow identifier.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>Executing forward step identifier.</summary>
    public required Guid StepId { get; init; }

    /// <summary>Active lease generation fencing the executing attempt.</summary>
    public required long ClaimGeneration { get; init; }

    /// <summary>Lease holder identity fencing the executing attempt.</summary>
    public string? ClaimOwner { get; init; }

    /// <summary>Registered undo job function name.</summary>
    public required string Function { get; init; }

    /// <summary>Frozen undo contract version.</summary>
    public required string ContractVersion { get; init; }

    /// <summary><see langword="true"/> when <see cref="OperationKey"/> was explicitly supplied by the caller.</summary>
    public required bool HasExplicitOperationKey { get; init; }

    /// <summary>Ordinal identity key combined with <see cref="StepId"/> and <see cref="Function"/>.</summary>
    public required string OperationKey { get; init; }

    /// <summary>Serialized undo request bytes, or <see langword="null"/> for a no-arg undo.</summary>
    public byte[]? Request { get; init; }

    /// <summary>SHA-256 hex digest of canonical uncompressed UTF-8 request JSON (or empty sentinel for no-arg).</summary>
    public required string RequestDigest { get; init; }

    /// <summary>Uncompressed UTF-8 request byte count.</summary>
    public required int RequestPayloadBytes { get; init; }

    /// <summary>Optional description frozen at registration.</summary>
    public string? Description { get; init; }

    /// <summary>Frozen retry budget.</summary>
    public required int Retries { get; init; }

    /// <summary>Frozen retry delay intervals in seconds.</summary>
    public int[]? RetryIntervals { get; init; }

    /// <summary>Frozen formatting culture tag.</summary>
    public string? Culture { get; init; }

    /// <summary>Frozen UI culture tag.</summary>
    public string? UICulture { get; init; }

    /// <summary>Frozen per-attempt timeout in <see cref="TimeSpan.Ticks"/>.</summary>
    public required long AttemptTimeoutTicks { get; init; }

    /// <summary>Maximum descriptors allowed per step.</summary>
    public required int MaxCompensationsPerStep { get; init; }

    /// <summary>Maximum descriptors allowed per workflow.</summary>
    public required int MaxCompensationsPerWorkflow { get; init; }

    /// <summary>Maximum total uncompressed payload bytes allowed across all descriptors in one workflow.</summary>
    public required int MaxWorkflowCompensationBytes { get; init; }
}

/// <summary>Result of <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.RegisterWorkflowCompensationAsync"/>.</summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct JobCompensationRegistrationResult
{
    /// <summary>Outcome of the registration write.</summary>
    public required JobCompensationRegistrationOutcome Outcome { get; init; }

    /// <summary>Diagnostic message when <see cref="Outcome"/> is <see cref="JobCompensationRegistrationOutcome.Conflict"/> or <see cref="JobCompensationRegistrationOutcome.LimitExceeded"/>.</summary>
    public string? Message { get; init; }
}

/// <summary>Outcome of arming a static compensation descriptor immediately before handler invocation.</summary>
[PublicAPI]
public enum JobCompensationArmOutcome
{
    /// <summary>The static descriptor was newly armed under the attempt's fence.</summary>
    Armed = 0,

    /// <summary>The static descriptor was already armed from an earlier attempt and the fence still holds.</summary>
    AlreadyArmed = 1,

    /// <summary>The attempt lost its lease fence, left <c>InProgress</c>, or cancellation was requested; handler must not run.</summary>
    FenceLost = 2,

    /// <summary>The owning workflow's deadline elapsed on the store clock; handler must not run and the step should settle cancelled.</summary>
    DeadlineExpired = 3,
}

/// <summary>Result of an operator workflow repair command (<c>Resume</c>, <c>Skip</c>, or <c>Resolve</c>).</summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowRepairResult
{
    /// <summary>Result indicating the command was refused (missing, unauthorized, stale revision, wrong state, or active leases).</summary>
    public static WorkflowRepairResult Refused => default;

    /// <summary><see langword="true"/> when the repair transition committed.</summary>
    public bool Accepted { get; init; }

    /// <summary>Final workflow status when the command ended the workflow (e.g. <see cref="JobWorkflowStatus.Resolved"/>).</summary>
    public JobWorkflowStatus? FinalStatus { get; init; }

    /// <summary>Workflow root function name when <see cref="FinalStatus"/> is set, for completion metrics.</summary>
    public string? RootFunction { get; init; }

    /// <summary><see langword="true"/> when undo jobs or workflow completion were re-armed and the scheduler should wake.</summary>
    public bool WakeScheduler { get; init; }
}

/// <summary>Result of one bounded workflow dispatch-grace expiry sweep pass.</summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowDispatchGraceSweepResult
{
    /// <summary>Number of unclaimed workflow member rows transitioned to <see cref="JobStatus.Failed"/>.</summary>
    public int FailedCount { get; init; }

    /// <summary>Failed member IDs whose parent/child run conditions should be reconciled after commit.</summary>
    public IReadOnlyList<Guid> FailedMemberIds
    {
        get => field ?? [];
        init;
    }

    /// <summary>Fan-out parent IDs whose join may now be ready after a branch failed dispatch grace.</summary>
    public IReadOnlyList<Guid> AffectedJoinFanOutIds
    {
        get => field ?? [];
        init;
    }

    /// <summary>Workflow IDs whose completion row should be released after commit.</summary>
    public IReadOnlyList<Guid> AffectedWorkflowIds
    {
        get => field ?? [];
        init;
    }
}

/// <summary>Result of one bounded expired-workflow retention purge pass.</summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowPurgeResult
{
    /// <summary>Number of expired finished workflows purged.</summary>
    public int PurgedCount { get; init; }

    /// <summary>Identifiers of the workflows purged in this pass.</summary>
    public IReadOnlyList<Guid> PurgedWorkflowIds
    {
        get => field ?? [];
        init;
    }
}

/// <summary>
/// Dashboard read projection of a persisted workflow instance for list views. Never carries payload bytes.
/// </summary>
[PublicAPI]
public sealed record JobWorkflowListItem
{
    /// <summary>Workflow identifier (equal to root job identifier).</summary>
    public required Guid Id { get; init; }

    /// <summary>Workflow display name.</summary>
    public required string Name { get; init; }

    /// <summary>Registered root function name.</summary>
    public required string RootFunction { get; init; }

    /// <summary>Current workflow lifecycle status.</summary>
    public required JobWorkflowStatus Status { get; init; }

    /// <summary>Stored abnormal end reason, if any.</summary>
    public JobWorkflowEndReason? EndReason { get; init; }

    /// <summary>Optional UTC deadline instant for this workflow, or <see langword="null"/>.</summary>
    public DateTimeOffset? DeadlineAt { get; init; }

    /// <summary>Current monotonic workflow revision.</summary>
    public required long Revision { get; init; }

    /// <summary>Owning tenant identifier, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Root correlation identifier, if any.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>UTC timestamp when created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>UTC timestamp when finished, or <see langword="null"/>.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>Store-owned monotonic change marker.</summary>
    public required DateTime ChangedAt { get; init; }

    /// <summary>Current compensation round number, or <c>0</c> if rollback has not started.</summary>
    public int CurrentCompensationRound { get; init; }

    /// <summary>Count of failed undo jobs currently awaiting operator repair.</summary>
    public int FailedCompensationCount { get; init; }

    /// <summary>Count of operator-waived undo descriptors.</summary>
    public int WaivedCompensationCount { get; init; }
}

/// <summary>
/// Dashboard read projection of one workflow compensation descriptor and its materialized undo job, if any.
/// Never carries payload bytes.
/// </summary>
[PublicAPI]
public sealed record JobWorkflowCompensationItem
{
    /// <summary>Descriptor primary key.</summary>
    public required Guid DescriptorId { get; init; }

    /// <summary>Owning workflow identifier.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>Compensated forward step identifier.</summary>
    public required Guid StepId { get; init; }

    /// <summary>Optional display label of the compensated forward step.</summary>
    public string? StepName { get; init; }

    /// <summary>Materialized undo job identifier, or <see langword="null"/> while only a descriptor.</summary>
    public Guid? UndoJobId { get; init; }

    /// <summary>Per-step descriptor ordinal.</summary>
    public required int Ordinal { get; init; }

    /// <summary>Rollback round in which the undo job was published, or <see langword="null"/> while pending.</summary>
    public int? Round { get; init; }

    /// <summary><see langword="true"/> for a static <c>CompensateWith</c> descriptor.</summary>
    public required bool IsStatic { get; init; }

    /// <summary><see langword="true"/> when armed.</summary>
    public required bool IsArmed { get; init; }

    /// <summary>Registered undo function name.</summary>
    public required string Function { get; init; }

    /// <summary>Frozen contract version.</summary>
    public required string ContractVersion { get; init; }

    /// <summary>Current descriptor lifecycle state.</summary>
    public required JobCompensationDescriptorState State { get; init; }

    /// <summary>Current status of the materialized undo job, or <see langword="null"/> while pending.</summary>
    public JobStatus? UndoStatus { get; init; }

    /// <summary>Configured retry budget.</summary>
    public required int Retries { get; init; }

    /// <summary>Retries consumed by the undo job.</summary>
    public int RetryCount { get; init; }

    /// <summary>Failure fingerprint when the undo job failed, or <see langword="null"/>.</summary>
    public string? FailureFingerprint { get; init; }

    /// <summary>Sanitized exception message when the undo job failed, or <see langword="null"/>.</summary>
    public string? ExceptionMessage { get; init; }

    /// <summary>Operator principal when waived.</summary>
    public string? WaivedBy { get; init; }

    /// <summary>Operational reason when waived.</summary>
    public string? WaivedReason { get; init; }

    /// <summary>UTC timestamp when waived.</summary>
    public DateTimeOffset? WaivedAt { get; init; }

    /// <summary>UTC timestamp when descriptor was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>UTC timestamp when the undo job finished, if terminal.</summary>
    public DateTimeOffset? ExecutedAt { get; init; }
}
