// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Stored cause explaining why a workflow ended abnormally or entered compensation.
/// </summary>
/// <remarks>
/// Explicit numeric values are persisted and leave room for future causes (such as workflow deadlines) without
/// renumbering.
/// </remarks>
[PublicAPI]
public enum JobWorkflowEndReason
{
    /// <summary>An unhandled step failure ended forward execution.</summary>
    Failure = 0,

    /// <summary>Explicit workflow cancellation ended forward execution.</summary>
    Cancellation = 1,

    /// <summary>The workflow's deadline elapsed before forward work finished.</summary>
    Deadline = 2,
}
