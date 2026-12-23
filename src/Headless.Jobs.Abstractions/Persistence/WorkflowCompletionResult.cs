// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Outcome of one fenced workflow-completion transaction executed by
/// <see cref="IJobPersistenceProvider{TTimeJob,TCronJob}.CompleteWorkflowAsync"/>.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowCompletionResult
{
    /// <summary>Gets a result indicating the completion row's lease fence was lost and nothing committed.</summary>
    public static WorkflowCompletionResult Lost => new() { LeaseLost = true };

    /// <summary>Gets a result indicating at least one member was still unfinished and the row returned to <c>Idle</c>.</summary>
    public static WorkflowCompletionResult Waiting => new() { ReleasedWaiting = true };

    /// <summary>Gets a value indicating whether this call transitioned the instance from <c>Running</c> to a final status.</summary>
    public bool InstanceTransitioned { get; init; }

    /// <summary>Gets a value indicating whether the completion row settled cleanly (even if the instance was already terminal).</summary>
    public bool Settled { get; init; }

    /// <summary>Gets a value indicating whether unfinished members remained and the completion row returned to <c>Idle</c> uncharged.</summary>
    public bool ReleasedWaiting { get; init; }

    /// <summary>Gets a value indicating whether the completion row's lease fence rejected the write.</summary>
    public bool LeaseLost { get; init; }

    /// <summary>Gets the final workflow status when <see cref="InstanceTransitioned"/> is <see langword="true"/>.</summary>
    public JobWorkflowStatus? FinalStatus { get; init; }

    /// <summary>Gets the workflow's root function name when <see cref="InstanceTransitioned"/> is <see langword="true"/>.</summary>
    public string? RootFunction { get; init; }

    /// <summary>Gets the compensation round number published during this pass, if any.</summary>
    public int? PublishedCompensationRound { get; init; }

    /// <summary>Gets a value indicating whether the scheduler should wake to claim newly published undo rows or re-armed completion.</summary>
    public bool WakeScheduler { get; init; }

    /// <summary>Gets a value indicating whether the workflow instance row transitioned (for example recording a deadline drain).</summary>
    public bool WorkflowChanged { get; init; }

    /// <summary>Gets the idle member job IDs cancelled immediately during a deadline drain.</summary>
    public IReadOnlyList<Guid> CancelledMemberIds
    {
        get => field ?? [];
        init;
    }
}
