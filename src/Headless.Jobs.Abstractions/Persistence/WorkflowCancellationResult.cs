// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Result of <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.CancelWorkflowAsync"/>.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowCancellationResult
{
    /// <summary>Gets a result indicating no cancellation was recorded.</summary>
    public static WorkflowCancellationResult Refused => default;

    /// <summary>Gets a value indicating whether workflow cancellation was recorded against at least one unfinished member.</summary>
    public bool Accepted { get; init; }

    /// <summary>Gets the member rows this call moved immediately from <c>Idle</c> to <c>Cancelled</c>.</summary>
    public IReadOnlyList<Guid> CancelledIds
    {
        get => field ?? [];
        init;
    }

    /// <summary>
    /// Gets a value indicating whether all forward work drained immediately during cancellation and the workflow
    /// transitioned directly to a final status or <see cref="JobWorkflowStatus.Compensating"/>.
    /// </summary>
    public bool InstanceTransitioned { get; init; }

    /// <summary>
    /// Gets the final workflow status when cancellation drained immediately with no armed undos (for metric emission).
    /// </summary>
    public JobWorkflowStatus? FinalStatus { get; init; }

    /// <summary>Gets the workflow's root function name when <see cref="FinalStatus"/> is set.</summary>
    public string? RootFunction { get; init; }

    /// <summary>Gets the published compensation round number when cancellation immediately entered <c>Compensating</c>.</summary>
    public int? PublishedCompensationRound { get; init; }

    /// <summary>Gets a value indicating whether the scheduler should wake to claim newly published undo rows or completion.</summary>
    public bool WakeScheduler { get; init; }
}
