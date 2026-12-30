// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Kind of durable workflow instance transition recorded in <see cref="JobWorkflowEvent"/>.
/// </summary>
/// <remarks>
/// Explicit numeric values leave room for future workflow transitions (deadlines, forward retries) without
/// renumbering.
/// </remarks>
public enum JobWorkflowEventKind
{
    /// <summary>The workflow instance was enqueued at revision 1.</summary>
    Enqueued = 0,

    /// <summary>Cancellation was durably requested on a running workflow while forward work was still draining.</summary>
    CancelRequested = 1,

    /// <summary>Forward work drained with an unhandled failure or cancellation and rollback Round 1 was published.</summary>
    CompensationStarted = 2,

    /// <summary>A subsequent rollback round was published after the previous round drained cleanly.</summary>
    CompensationRoundPublished = 3,

    /// <summary>Rollback halted because an undo job failed or a rollback graph invariant incident occurred.</summary>
    CompensationFailed = 4,

    /// <summary>An operator resumed failed undo jobs in place and returned the workflow to <see cref="JobWorkflowStatus.Compensating"/>.</summary>
    CompensationResumed = 5,

    /// <summary>An operator waived a single failed undo job.</summary>
    CompensationSkipped = 6,

    /// <summary>An operator accepted outstanding rollback risk and ended the workflow as <see cref="JobWorkflowStatus.Resolved"/>.</summary>
    WorkflowResolved = 7,

    /// <summary>The workflow reached a final status (<c>Succeeded</c>, <c>Failed</c>, <c>Cancelled</c>, <c>Compensated</c>, or <c>Skipped</c>).</summary>
    Completed = 8,

    /// <summary>The workflow deadline elapsed while forward work was still draining.</summary>
    DeadlineExceeded = 9,

    /// <summary>An operator retried eligible unhandled forward failures and returned the workflow to <see cref="JobWorkflowStatus.Running"/>.</summary>
    WorkflowRetried = 10,
}
