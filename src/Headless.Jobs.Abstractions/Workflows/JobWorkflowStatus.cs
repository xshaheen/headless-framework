// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Lifecycle status of a persisted workflow instance.</summary>
[PublicAPI]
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
}
