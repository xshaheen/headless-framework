// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent audit event for one workflow instance transition, keyed by (<see cref="WorkflowId"/>,
/// <see cref="Revision"/>).
/// </summary>
/// <remarks>
/// Setters are public so third-party <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}"/> implementations can
/// hydrate and persist events without internal access.
/// </remarks>
[PublicAPI]
public class JobWorkflowEventEntity
{
    /// <summary>Maximum bounded length of <see cref="Diagnostics"/>.</summary>
    public const int DiagnosticsMaxLength = 2_000;

    /// <summary>Owning workflow instance identifier (part 1 of composite primary key).</summary>
    public virtual Guid WorkflowId { get; set; }

    /// <summary>Monotonic workflow instance revision assigned to this transition (part 2 of composite primary key).</summary>
    public virtual long Revision { get; set; }

    /// <summary>Transition kind recorded by this event.</summary>
    public virtual JobWorkflowEventKind Kind { get; set; }

    /// <summary>Workflow lifecycle status after this transition.</summary>
    public virtual JobWorkflowStatus Status { get; set; }

    /// <summary>Stored abnormal end reason on the instance at this transition, if any.</summary>
    public virtual JobWorkflowEndReason? EndReason { get; set; }

    /// <summary>Rollback round number associated with this transition, if any.</summary>
    public virtual int? CompensationRound { get; set; }

    /// <summary>Target job identifier (such as a waived or failed undo job), if any.</summary>
    public virtual Guid? TargetJobId { get; set; }

    /// <summary>Operator principal attributed to this transition, if any.</summary>
    public virtual string? Actor { get; set; }

    /// <summary>Operator justification recorded for this transition, if any.</summary>
    public virtual string? Reason { get; set; }

    /// <summary>Bounded sanitized diagnostic text, if any.</summary>
    public virtual string? Diagnostics { get; set; }

    /// <summary>Store-clock UTC instant when this transition committed.</summary>
    public virtual DateTimeOffset OccurredAt { get; set; }

    internal JobWorkflowEvent ToEvent() =>
        new()
        {
            WorkflowId = WorkflowId,
            Revision = Revision,
            Kind = Kind,
            Status = Status,
            EndReason = EndReason,
            CompensationRound = CompensationRound,
            TargetJobId = TargetJobId,
            Actor = Actor,
            Reason = Reason,
            Diagnostics = Diagnostics,
            OccurredAt = OccurredAt,
        };
}
