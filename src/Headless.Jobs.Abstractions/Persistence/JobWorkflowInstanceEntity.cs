// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent row for a workflow instance created by <see cref="IJobScheduler.EnqueueAsync(JobWorkflow, CancellationToken)"/>.
/// Its <see cref="Id"/> equals the root time job's identifier.
/// </summary>
/// <remarks>
/// The setters are public so third-party <see cref="IJobPersistenceProvider"/> implementations can
/// hydrate and stamp the row without internal access.
/// </remarks>
public class JobWorkflowInstanceEntity
{
    /// <summary>Workflow identifier, equal to the root time job's <see cref="BaseJobEntity.Id"/>.</summary>
    public virtual Guid Id { get; set; }

    /// <summary>Workflow display name (explicit via <see cref="JobWorkflow.Named"/> or the root step's function).</summary>
    public virtual string Name { get; set; } = null!;

    /// <summary>Registered function name of the workflow's root step.</summary>
    public virtual string RootFunction { get; set; } = null!;

    /// <summary>
    /// The recurring workflow definition that started this workflow, or <see langword="null"/> when it was enqueued
    /// directly. Kept after the definition is deleted.
    /// </summary>
    public virtual Guid? CronJobId { get; set; }

    /// <summary>Current lifecycle status of the workflow instance.</summary>
    public virtual JobWorkflowStatus Status { get; set; }

    /// <summary>
    /// Monotonic workflow revision starting at <c>1</c> on enqueue and incremented atomically on every instance
    /// transition. Serves both as the optimistic concurrency token for repair commands and as the event sequence.
    /// </summary>
    public virtual long Revision { get; set; } = 1;

    /// <summary>
    /// Stored cause explaining why the workflow ended abnormally or entered compensation, or <see langword="null"/>
    /// while undecided or after normal success.
    /// </summary>
    public virtual JobWorkflowEndReason? EndReason { get; set; }

    /// <summary>
    /// Optional UTC deadline instant after which running forward work is terminated with
    /// <see cref="JobWorkflowEndReason.Deadline"/>, stored once on the workflow instance.
    /// </summary>
    public virtual DateTimeOffset? DeadlineAt { get; set; }

    /// <summary>
    /// Current rollback round number (<c>1, 2, ...</c>) once compensation has started, or <c>0</c> otherwise.
    /// </summary>
    public virtual int CurrentCompensationRound { get; set; }

    /// <summary>Tenant that owns the workflow, or <see langword="null"/> for system scope.</summary>
    public virtual string? TenantId { get; set; }

    /// <summary>Root business correlation identifier, or <see langword="null"/>.</summary>
    public virtual string? CorrelationId { get; set; }

    /// <summary>
    /// Derived cancellation flag computed from <see cref="EndReason"/> (<see langword="true"/> when
    /// <see cref="JobWorkflowEndReason.Cancellation"/> is recorded). Not persisted as a separate column.
    /// </summary>
    public bool CancelRequested => EndReason == JobWorkflowEndReason.Cancellation;

    /// <summary>
    /// Enqueuing host's configured retention duration in whole seconds, or <see langword="null"/> when retention
    /// purging is disabled for this workflow.
    /// </summary>
    public virtual int? RetentionSeconds { get; set; }

    /// <summary>
    /// UTC instant after which this finished workflow is eligible for retention purge, computed from
    /// <see cref="CompletedAt"/> plus <see cref="RetentionSeconds"/> on the store clock, or <see langword="null"/>.
    /// </summary>
    public virtual DateTimeOffset? PurgeAfter { get; set; }

    /// <summary>UTC timestamp when the workflow instance was created.</summary>
    public virtual DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC timestamp when the workflow reached a terminal status, stamped on the store clock.</summary>
    public virtual DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Store-owned monotonic UTC change marker, matching <see cref="BaseJobEntity.ChangedAt"/>.</summary>
    public virtual DateTimeOffset ChangedAt { get; set; }
}
