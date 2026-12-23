// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Minimal member projection read inside the workflow completion transaction to compute the workflow's final outcome.
/// </summary>
[PublicAPI]
public sealed record WorkflowMemberProjection
{
    /// <summary>Gets the member job's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the member job's parent identifier, or <see langword="null"/> for the root step.</summary>
    public Guid? ParentId { get; init; }

    /// <summary>Gets the member job's run condition relative to its parent.</summary>
    public RunCondition? RunCondition { get; init; }

    /// <summary>Gets the join identifier when this member is a fan-out branch.</summary>
    public Guid? JoinId { get; init; }

    /// <summary>Gets the join policy when this member is a fan-out join.</summary>
    public JoinPolicy? JoinPolicy { get; init; }

    /// <summary>Gets the member job's current lifecycle status.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Gets the store-stamped UTC terminal completion instant of this member, or <see langword="null"/> if not terminal.</summary>
    public DateTimeOffset? ExecutedAt { get; init; }

    /// <summary>Gets the persisted skip reason when <see cref="Status"/> is <see cref="JobStatus.Skipped"/>, if any.</summary>
    public string? SkippedReason { get; init; }
}
