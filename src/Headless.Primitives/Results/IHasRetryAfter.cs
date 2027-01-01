// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// An exception that knows how long the failing dependency asked its caller to wait, such as an HTTP
/// <c>Retry-After</c>.
/// </summary>
/// <remarks>
/// Jobs and Messaging retry a handler that threw it no earlier than this wait, up to the longest delay the handler's
/// failure policy allows.
/// </remarks>
public interface IHasRetryAfter
{
    /// <summary>How long to wait before a retry, or <see langword="null"/> when it is not known.</summary>
    TimeSpan? RetryAfter { get; }
}
