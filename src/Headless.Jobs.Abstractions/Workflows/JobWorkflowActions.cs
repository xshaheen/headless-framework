// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Operator and lifecycle actions currently valid for a persisted workflow instance.
/// </summary>
[PublicAPI]
[Flags]
public enum JobWorkflowActions
{
    /// <summary>No workflow-level action is currently available.</summary>
    None = 0,

    /// <summary>The workflow is running and undecided, so <see cref="IJobScheduler.CancelWorkflowAsync"/> may cancel it.</summary>
    Cancel = 1 << 0,

    /// <summary>
    /// The workflow is in <see cref="JobWorkflowStatus.CompensationFailed"/> with at least one failed undo job, so
    /// <see cref="IJobScheduler.ResumeCompensationAsync"/> may reset failed undos in place.
    /// </summary>
    ResumeCompensation = 1 << 1,

    /// <summary>
    /// The workflow is in <see cref="JobWorkflowStatus.CompensationFailed"/> with at least one failed undo job, so
    /// <see cref="IJobScheduler.SkipCompensationAsync"/> may waive an individual failed undo.
    /// </summary>
    SkipCompensation = 1 << 2,

    /// <summary>
    /// The workflow is in <see cref="JobWorkflowStatus.CompensationFailed"/> with no active rollback leases, so
    /// <see cref="IJobScheduler.ResolveWorkflowAsync"/> may accept the outstanding rollback risk.
    /// </summary>
    Resolve = 1 << 3,

    /// <summary>
    /// The workflow ended <see cref="JobWorkflowStatus.Failed"/> with <see cref="JobWorkflowEndReason.Failure"/>,
    /// has no rollback jobs, has no elapsed deadline, and has an eligible reset set, so
    /// <see cref="IJobScheduler.RetryWorkflowAsync"/> may reopen forward execution.
    /// </summary>
    Retry = 1 << 4,
}
