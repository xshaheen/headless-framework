// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>A <see cref="RateLimitedError"/> thrown instead of returned: the caller used up a rate or attempt budget. Answers
/// HTTP 429 with <c>Retry-After</c>.</summary>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
public class RateLimitedException(RateLimitedError error, string? message = null, Exception? innerException = null)
    : ErrorException(error, message, innerException),
        IHasRetryAfter
{
    /// <summary>How long the caller must wait before the budget reopens, from the thrown <see cref="RateLimitedError"/>.</summary>
    public TimeSpan RetryAfter => ((RateLimitedError)Error).RetryAfter;

    TimeSpan? IHasRetryAfter.RetryAfter => RetryAfter;
}
