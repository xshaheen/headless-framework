// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Retry;

internal sealed class RetryExecutionState
{
    public bool LeaseClearedByTransition { get; private set; }

    /// <summary>
    /// Whether the attempt puts its row back instead of waiting for a rate-limit permit. A persisted retry holds its row's
    /// claim and its consumer's turn, so waiting would hold both; it takes a permit when it starts or is deferred.
    /// </summary>
    public bool DefersWhenThrottled { get; init; }

    public void RecordLeaseTransition(bool affected, bool keepLease)
    {
        if (affected)
        {
            LeaseClearedByTransition = !keepLease;
        }
    }
}
