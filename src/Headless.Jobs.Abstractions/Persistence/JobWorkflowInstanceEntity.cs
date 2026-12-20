// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Persistent row for a workflow instance created by <see cref="IJobScheduler.EnqueueAsync(JobWorkflow, CancellationToken)"/>.
/// Its <see cref="Id"/> equals the root time job's identifier.
/// </summary>
/// <remarks>
/// The setters are public so third-party <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}"/> implementations can
/// hydrate and stamp the row without internal access.
/// </remarks>
[PublicAPI]
public class JobWorkflowInstanceEntity
{
    /// <summary>Workflow identifier, equal to the root time job's <see cref="BaseJobEntity.Id"/>.</summary>
    public virtual Guid Id { get; set; }

    /// <summary>Workflow display name (explicit via <see cref="JobWorkflowBuilder.Named"/> or the root step's function).</summary>
    public virtual string Name { get; set; } = null!;

    /// <summary>Registered function name of the workflow's root step.</summary>
    public virtual string RootFunction { get; set; } = null!;

    /// <summary>Current lifecycle status of the workflow instance.</summary>
    public virtual JobWorkflowStatus Status { get; set; }

    /// <summary>Tenant that owns the workflow, or <see langword="null"/> for system scope.</summary>
    public virtual string? TenantId { get; set; }

    /// <summary>Root business correlation identifier, or <see langword="null"/>.</summary>
    public virtual string? CorrelationId { get; set; }

    /// <summary>Whether workflow cancellation was durably requested while members were unfinished.</summary>
    public virtual bool CancelRequested { get; set; }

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
    public virtual DateTime ChangedAt { get; set; }
}
