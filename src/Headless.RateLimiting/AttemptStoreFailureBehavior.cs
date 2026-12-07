// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.RateLimiting;

/// <summary>
/// Decides how <see cref="PartitionedAttemptRateLimiter{TResource}" /> handles a counter-store outage or timeout.
/// </summary>
[PublicAPI]
public enum AttemptStoreFailureBehavior
{
    /// <summary>
    /// Propagates the store failure as an exception so the caller fails closed. Use for security quotas such as login
    /// or OTP budgets.
    /// </summary>
    FailClosed = 0,

    /// <summary>
    /// Admits the request when the counter store fails or times out. Use for coarse load shedding where a cache outage
    /// must not take the API offline.
    /// </summary>
    FailOpen = 1,
}

/// <summary>
/// Describes a counter-store failure or timeout observed by <see cref="PartitionedAttemptRateLimiter{TResource}" />.
/// Carries only the non-PII <see cref="Purpose" />, never the caller's subject.
/// </summary>
/// <param name="Purpose">The attempt purpose that failed to acquire.</param>
/// <param name="IsTimeout"><see langword="true" /> when <see cref="PartitionedAttemptRateLimiterOptions.StoreTimeout" /> elapsed.</param>
/// <param name="Exception">The timeout or counter-store exception.</param>
[PublicAPI]
public sealed record AttemptStoreFailureContext(string Purpose, bool IsTimeout, Exception Exception);
