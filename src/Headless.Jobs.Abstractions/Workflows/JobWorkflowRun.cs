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

    /// <summary>Gets the tenant that owns this workflow, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the workflow's correlation identifier, or <see langword="null"/>.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets a value indicating whether workflow cancellation was requested.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>Gets the UTC timestamp when the workflow instance was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the UTC timestamp when the workflow instance finished, or <see langword="null"/> while running.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>
    /// Gets the count of member steps grouped by <see cref="JobStatus"/>, excluding the internal completion row.
    /// </summary>
    public required IReadOnlyDictionary<JobStatus, int> StepCounts { get; init; }
}
