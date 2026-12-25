// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>
/// Result of peeking the indexed workflow-deadline scan: the store's current UTC instant, the earliest instant the
/// scheduler should wake for an active workflow deadline (accounting for completion retry backoff), and whether at
/// least one expired workflow's completion row is immediately claimable.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct WorkflowDeadlinePeek
{
    /// <summary>No active workflow deadlines and no store read performed.</summary>
    public static WorkflowDeadlinePeek None => default;

    /// <summary>The store's UTC instant observed during the peek, or <see langword="null"/> when no read was made.</summary>
    public DateTimeOffset? StoreNow { get; init; }

    /// <summary>
    /// The earliest store UTC instant at which an undecided running workflow deadline becomes claimable (accounting
    /// for stored completion retry backoff), or <see langword="null"/> when none is pending.
    /// </summary>
    public DateTimeOffset? NextWakeAt { get; init; }

    /// <summary>
    /// <see langword="true"/> when at least one running, undecided workflow has passed its deadline on the store
    /// clock and its completion row is claimable right now (not in retry backoff).
    /// </summary>
    public bool HasDueExpired { get; init; }
}
