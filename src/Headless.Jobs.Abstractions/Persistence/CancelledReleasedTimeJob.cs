// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Describes a time job row whose release from <c>Queued</c> settled to <c>Cancelled</c> because
/// <c>CancelRequested</c> was set.
/// </summary>
[PublicAPI]
public sealed record CancelledReleasedTimeJob
{
    /// <summary>Gets the cancelled time job's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the cancelled time job's function name.</summary>
    public required string Function { get; init; }

    /// <summary>Gets the cancelled time job's parent identifier, or <see langword="null"/>.</summary>
    public Guid? ParentId { get; init; }

    /// <summary>Gets the cancelled time job's workflow identifier, or <see langword="null"/>.</summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Gets the cancelled time job's join identifier, or <see langword="null"/>.</summary>
    public Guid? JoinId { get; init; }

    /// <summary>Gets the cancelled time job's retry count.</summary>
    public int RetryCount { get; init; }
}
