// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Read projection of a persisted workflow instance and its current per-status step counts.</summary>
/// <remarks>This record grows by <see langword="init"/> properties.</remarks>
[PublicAPI]
public sealed record JobWorkflowRun
{
    /// <summary>Gets the workflow identifier, equal to the root job's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the workflow name (explicit via <c>Named(...)</c>, or the root step's function name).</summary>
    public required string Name { get; init; }

    /// <summary>Gets the registered function name of the workflow's root step.</summary>
    public required string RootFunction { get; init; }

    /// <summary>Gets the workflow's current lifecycle status.</summary>
    public required JobWorkflowStatus Status { get; init; }

    /// <summary>Gets the monotonic workflow revision, incremented on every persisted instance transition.</summary>
    public long Revision { get; init; } = 1;

    /// <summary>Gets the stored abnormal cause (<c>Failure</c>, <c>Cancellation</c>, or <c>Deadline</c>), or <see langword="null"/>.</summary>
    public JobWorkflowEndReason? EndReason { get; init; }

    /// <summary>Gets the optional UTC deadline instant for this workflow, or <see langword="null"/> when unbounded.</summary>
    public DateTimeOffset? DeadlineAt { get; init; }

    /// <summary>Gets the tenant that owns this workflow, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the workflow's correlation identifier, or <see langword="null"/>.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets a value indicating whether workflow cancellation was recorded, derived from <see cref="EndReason"/>.
    /// </summary>
    public bool CancelRequested => EndReason == JobWorkflowEndReason.Cancellation;

    /// <summary>Gets the UTC timestamp when the workflow instance was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the UTC timestamp when the workflow instance reached a final status, or <see langword="null"/>.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>Gets the UTC instant after which this finished workflow is eligible for purge, or <see langword="null"/>.</summary>
    public DateTimeOffset? PurgeAfter { get; init; }

    /// <summary>
    /// Gets the count of forward member steps grouped by <see cref="JobStatus"/>, excluding the internal completion row
    /// and compensation undo rows.
    /// </summary>
    public required IReadOnlyDictionary<JobStatus, int> StepCounts { get; init; }

    /// <summary>
    /// Gets the count of materialized compensation undo jobs grouped by <see cref="JobStatus"/>.
    /// </summary>
    public IReadOnlyDictionary<JobStatus, int> CompensationStepCounts
    {
        get => field ?? _EmptyStatusCounts;
        init;
    }

    /// <summary>
    /// Gets a bounded, stably ordered list of failed undo job identifiers currently requiring operator repair.
    /// </summary>
    public IReadOnlyList<Guid> FailedCompensationJobIds
    {
        get => field ?? [];
        init;
    }

    /// <summary>Gets the total count of failed undo jobs currently requiring operator repair.</summary>
    public int TotalFailedCompensationCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="FailedCompensationJobIds"/> was truncated to the summary bound
    /// (<see cref="TotalFailedCompensationCount"/> exceeds <see cref="FailedCompensationJobIds"/> count).
    /// </summary>
    public bool HasMoreFailedCompensations { get; init; }

    /// <summary>
    /// Gets the compensations explicitly waived by an operator via <see cref="IJobScheduler.SkipCompensationAsync"/>.
    /// Remains visible on <see cref="JobWorkflowStatus.Compensated"/> workflows.
    /// </summary>
    public IReadOnlyList<JobWorkflowWaivedCompensation> WaivedCompensations
    {
        get => field ?? [];
        init;
    }

    /// <summary>Gets the workflow-level actions currently valid for this instance.</summary>
    public JobWorkflowActions AvailableActions { get; init; }

    private static readonly IReadOnlyDictionary<JobStatus, int> _EmptyStatusCounts = new Dictionary<
        JobStatus,
        int
    >().AsReadOnly();
}
