// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.RateLimiting;

/// <summary>Configures a <see cref="PartitionedAttemptRateLimiter{TResource}" />.</summary>
[PublicAPI]
public sealed class PartitionedAttemptRateLimiterOptions
{
    /// <summary>
    /// Controls whether a counter-store failure or timeout refuses the caller (<see cref="AttemptStoreFailureBehavior.FailClosed" />,
    /// the default) or admits it (<see cref="AttemptStoreFailureBehavior.FailOpen" />).
    /// </summary>
    public AttemptStoreFailureBehavior StoreFailureBehavior { get; set; } = AttemptStoreFailureBehavior.FailClosed;

    /// <summary>
    /// Optional wall-clock bound on waiting for the counter store to answer <see cref="IAttemptLimiter.AcquireAsync" />.
    /// When exceeded, the limiter stops waiting (observing any abandoned task fault) and applies
    /// <see cref="StoreFailureBehavior" />. <see langword="null" /> waits until the store finishes or the caller cancels.
    /// </summary>
    public TimeSpan? StoreTimeout { get; set; }

    /// <summary>
    /// Optional callback invoked when the counter store fails or times out, before <see cref="StoreFailureBehavior" />
    /// is applied. Receives only the non-PII purpose, never the subject.
    /// </summary>
    public Action<AttemptStoreFailureContext>? OnStoreUnavailable { get; set; }
}
