// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Helpers;

/// <summary>The two shapes in which a failing store call reaches its caller.</summary>
internal static class StoreFailures
{
    /// <summary>
    /// The store's own error, or its client's timeout, which arrives as a cancellation nobody asked for and still has to
    /// count as a failure.
    /// </summary>
    public static Exception Create(bool timesOut) =>
        timesOut ? new TaskCanceledException("store client timeout") : new TimeoutException("store unavailable");
}
