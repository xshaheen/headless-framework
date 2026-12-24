// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 429 Too Many Requests responses.
/// </summary>
public sealed class TooManyRequestsProblemDetails : HeadlessProblemDetails
{
    /// <summary>The number of seconds after which the client may retry the request.</summary>
    public required int RetryAfter { get; init; }

    /// <summary>The maximum number of requests allowed per rate-limit window, when the rejecting limiter publishes it.</summary>
    public int? Limit { get; init; }

    /// <summary>The length of the rate-limit window in whole seconds, when the rejecting limiter publishes it.</summary>
    public int? WindowSeconds { get; init; }

    /// <summary>The stable descriptor identifying which limit was exceeded, when one was supplied.</summary>
    public ErrorDescriptor? Error { get; init; }
}
