// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.RateLimiting;

/// <summary>Identifies the distributed attempt-limiter budget charged for one resource.</summary>
[PublicAPI]
public sealed record AttemptPartition
{
    /// <summary>Creates an attempt partition targeting <paramref name="purpose" /> and <paramref name="subject" />.</summary>
    /// <param name="purpose">The flow or bucket name (carried in the cache key in the clear; must not contain PII).</param>
    /// <param name="subject">The normalized caller identifier (pseudonymised before reaching the store).</param>
    /// <param name="quota">The quota enforced for this partition.</param>
    public AttemptPartition(string purpose, string subject, AttemptQuota quota)
    {
        Purpose = Argument.IsNotNullOrWhiteSpace(purpose);
        Subject = Argument.IsNotNullOrWhiteSpace(subject);
        Quota = Argument.IsNotNull(quota);
    }

    /// <summary>Gets the non-PII purpose name.</summary>
    public string Purpose { get; }

    /// <summary>Gets the normalized caller subject identifier.</summary>
    public string Subject { get; }

    /// <summary>Gets the quota enforced for this partition.</summary>
    public AttemptQuota Quota { get; }
}
