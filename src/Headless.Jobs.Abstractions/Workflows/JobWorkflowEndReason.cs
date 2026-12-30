// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Stored cause explaining why a workflow ended abnormally or entered compensation.
/// </summary>
/// <remarks>
/// Explicit numeric values are persisted, so they never change.
/// </remarks>
public enum JobWorkflowEndReason
{
    /// <summary>An unhandled step failure ended forward execution.</summary>
    Failure = 0,

    /// <summary>Explicit workflow cancellation ended forward execution.</summary>
    Cancellation = 1,

    /// <summary>The workflow's deadline elapsed before forward work finished.</summary>
    Deadline = 2,

    /// <summary>The workflow root did not start within its maximum lateness.</summary>
    MaxLateness = 3,

    /// <summary>The workflow's schedule policy excluded its start instant and the caller chose to skip it.</summary>
    SchedulePolicy = 4,
}
