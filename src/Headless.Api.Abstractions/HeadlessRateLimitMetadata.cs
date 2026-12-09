// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace System.Threading.RateLimiting;

/// <summary>
/// Typed <see cref="MetadataName{T}"/> keys for optional quota metadata on a rejected <see cref="RateLimitLease"/>.
/// </summary>
/// <remarks>
/// Lives in <see cref="System.Threading.RateLimiting"/> alongside <see cref="MetadataName"/> so callers writing or
/// reading custom leases need no extra import. Uses the string keys from <see cref="RateLimitMetadataNames"/>.
/// </remarks>
[PublicAPI]
public static class HeadlessRateLimitMetadata
{
    /// <summary>
    /// The maximum number of permits allowed per window. Written to <c>limit</c> in 429 ProblemDetails when positive.
    /// </summary>
    public static MetadataName<int> Limit { get; } = MetadataName.Create<int>(RateLimitMetadataNames.Limit);

    /// <summary>
    /// The length of the rate-limit window. Written to <c>windowSeconds</c> (whole seconds, rounded up, at least 1)
    /// in 429 ProblemDetails when positive.
    /// </summary>
    public static MetadataName<TimeSpan> Window { get; } = MetadataName.Create<TimeSpan>(RateLimitMetadataNames.Window);
}
