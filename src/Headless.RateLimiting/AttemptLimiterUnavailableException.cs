// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.RateLimiting;

/// <summary>
/// Thrown when the attempt limiter cannot confirm the outcome of a counter-store call. Answers HTTP 503, like every
/// <see cref="ServiceUnavailableException"/>.
/// </summary>
/// <remarks>
/// The message names only the purpose. The store's exception, whose text can name the counter key or the server, is
/// kept as <see cref="Exception.InnerException"/> for the logs and never reaches the response.
/// </remarks>
/// <param name="purpose">The limiter purpose the caller passed.</param>
/// <param name="innerException">The counter store's failure.</param>
[PublicAPI]
public sealed class AttemptLimiterUnavailableException(string purpose, Exception innerException)
    : ServiceUnavailableException(
        Error.ServiceUnavailable(),
        $"The attempt limiter for '{purpose}' is unavailable.",
        innerException
    )
{
    /// <summary>The limiter purpose whose counter could not be read or written.</summary>
    public string Purpose { get; } = purpose;
}
