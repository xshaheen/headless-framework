// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Lifecycle status of a persisted workflow instance.</summary>
public enum JobWorkflowStatus
{
    /// <summary>The workflow has been enqueued and has not reached a final outcome yet.</summary>
    Running = 0,

    /// <summary>All workflow steps finished and no unhandled failure or cancellation occurred.</summary>
    Succeeded = 1,

    /// <summary>All workflow steps finished and at least one failure went unhandled.</summary>
    Failed = 2,

    /// <summary>
    /// All workflow steps finished after workflow cancellation was requested, or at least one cancellation went
    /// unhandled with no unhandled failure.
    /// </summary>
    Cancelled = 3,

    /// <summary>
    /// Forward execution drained with an unhandled failure or cancellation and armed compensation rounds are running.
    /// </summary>
    Compensating = 4,

    /// <summary>
    /// Every armed compensation descriptor completed (or was explicitly waived by an operator).
    /// </summary>
    Compensated = 5,

    /// <summary>
    /// Compensation halted because at least one undo job failed or a rollback graph invariant incident requires
    /// operator action (<c>Resume</c>, <c>Skip</c>, or <c>Resolve</c>).
    /// </summary>
    CompensationFailed = 6,

    /// <summary>
    /// An operator accepted the outstanding rollback risk via <see cref="IJobScheduler.ResolveWorkflowAsync"/>.
    /// </summary>
    Resolved = 7,

    /// <summary>
    /// The workflow root did not start within its maximum lateness, so no step of the workflow ran.
    /// </summary>
    Skipped = 8,
}

/// <summary>Lifecycle classification helpers for <see cref="JobWorkflowStatus"/>.</summary>
internal static class JobWorkflowStatusExtensions
{
    /// <summary>
    /// Returns <see langword="true"/> only for final workflow statuses that stamp <c>CompletedAt</c> /
    /// <c>PurgeAfter</c> and permit workflow deletion and retention purge.
    /// </summary>
    internal static bool IsFinal(this JobWorkflowStatus status) =>
        status
            is JobWorkflowStatus.Succeeded
                or JobWorkflowStatus.Failed
                or JobWorkflowStatus.Cancelled
                or JobWorkflowStatus.Compensated
                or JobWorkflowStatus.Resolved
                or JobWorkflowStatus.Skipped;
}
