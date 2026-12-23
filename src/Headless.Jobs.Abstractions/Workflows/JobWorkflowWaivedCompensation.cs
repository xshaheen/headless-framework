// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Summary of an individual failed compensation that an operator waived through
/// <see cref="IJobScheduler.SkipCompensationAsync"/>.
/// </summary>
/// <remarks>This record grows by <see langword="init"/> properties.</remarks>
[PublicAPI]
public sealed record JobWorkflowWaivedCompensation
{
    /// <summary>Identifier of the forward workflow step whose compensation was waived.</summary>
    public required Guid StepId { get; init; }

    /// <summary>Identifier of the undo job row that was waived.</summary>
    public required Guid CompensationJobId { get; init; }

    /// <summary>Per-step descriptor ordinal of the waived compensation.</summary>
    public required int Ordinal { get; init; }

    /// <summary>Registered undo function name.</summary>
    public required string Function { get; init; }

    /// <summary>Operator principal who waived the failed compensation.</summary>
    public required string Actor { get; init; }

    /// <summary>Operational reason recorded for waiving the failed compensation.</summary>
    public required string Reason { get; init; }

    /// <summary>Store-clock UTC timestamp when the waiver was committed.</summary>
    public required DateTimeOffset WaivedAt { get; init; }
}
