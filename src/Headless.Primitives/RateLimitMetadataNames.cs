// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Well-known <c>System.Threading.RateLimiting.RateLimitLease</c> metadata keys for optional quota details published
/// by rate limiters and read by <c>Headless.Api</c> when writing 429 responses.
/// </summary>
[PublicAPI]
public static class RateLimitMetadataNames
{
    /// <summary>
    /// Metadata key for the maximum number of permits allowed per window (value type: <see cref="int"/>).
    /// </summary>
    public const string Limit = "HEADLESS_RATE_LIMIT_LIMIT";

    /// <summary>
    /// Metadata key for the length of the rate-limit window (value type: <see cref="TimeSpan"/>).
    /// </summary>
    public const string Window = "HEADLESS_RATE_LIMIT_WINDOW";
}
