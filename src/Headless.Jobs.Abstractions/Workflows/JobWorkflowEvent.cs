// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable audit record of one persisted workflow instance transition, keyed by <see cref="WorkflowId"/> and
/// <see cref="Revision"/>.
/// </summary>
/// <remarks>This record grows by <see langword="init"/> properties.</remarks>
[PublicAPI]
public sealed record JobWorkflowEvent
{
    /// <summary>Workflow identifier.</summary>
    public required Guid WorkflowId { get; init; }

    /// <summary>Monotonic workflow instance revision assigned to this transition.</summary>
    public required long Revision { get; init; }

    /// <summary>Kind of transition recorded by this event.</summary>
    public required JobWorkflowEventKind Kind { get; init; }

    /// <summary>Workflow lifecycle status after this transition committed.</summary>
    public required JobWorkflowStatus Status { get; init; }

    /// <summary>Stored abnormal end reason on the instance at this transition, if any.</summary>
    public JobWorkflowEndReason? EndReason { get; init; }

    /// <summary>Rollback round number associated with this transition, if any.</summary>
    public int? CompensationRound { get; init; }

    /// <summary>Target job identifier associated with this transition (such as a waived or failed undo job), if any.</summary>
    public Guid? TargetJobId { get; init; }

    /// <summary>Operator principal attributed to this transition for repair actions, if any.</summary>
    public string? Actor { get; init; }

    /// <summary>Operator reason recorded for this transition, if any.</summary>
    public string? Reason { get; init; }

    /// <summary>Bounded sanitized diagnostic summary (such as archived undo failure details), if any.</summary>
    public string? Diagnostics { get; init; }

    /// <summary>Store-clock UTC instant when this transition committed.</summary>
    public required DateTimeOffset OccurredAt { get; init; }
}
