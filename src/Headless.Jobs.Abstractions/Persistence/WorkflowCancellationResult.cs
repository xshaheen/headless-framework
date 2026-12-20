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
}
