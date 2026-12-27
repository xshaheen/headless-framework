// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>A <see cref="ServiceUnavailableError"/> thrown instead of returned: a dependency the request needs cannot answer now.
/// Answers HTTP 503.</summary>
/// <remarks>
/// A dependency's own exception text can name a host, a key, or a connection string. Pass that exception as the inner
/// exception, and say in <paramref name="message"/> what is unavailable in words that are safe to log.
/// </remarks>
/// <param name="error">The error to throw.</param>
/// <param name="message">The text for the logs, or <see langword="null"/> for the code and message of <paramref name="error"/>.</param>
/// <param name="innerException">The exception that caused this failure, if any.</param>
/// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
[PublicAPI]
public class ServiceUnavailableException(
    ServiceUnavailableError error,
    string? message = null,
    Exception? innerException = null
) : ErrorException(error, message, innerException)
{
    /// <summary>
    /// How long to wait before a retry, from the thrown <see cref="ServiceUnavailableError"/>, or <see langword="null"/>
    /// when it is not known.
    /// </summary>
    public TimeSpan? RetryAfter => ((ServiceUnavailableError)Error).RetryAfter;
}
