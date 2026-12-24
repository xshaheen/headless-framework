// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless;

/// <summary>
/// An exception that signals a dependency the request needs (a counter store, a cache, a remote service) cannot answer
/// now, so the same request can succeed once it recovers. Maps to HTTP 503 Service Unavailable with
/// <c>Cache-Control: no-store</c> in the API exception handler.
/// </summary>
/// <remarks>
/// The message is logged, never written to the response, but a store's own exception text can name a host, a key, or
/// a connection string, so a derived exception states the failure in its own words and keeps the store's exception
/// only as <see cref="Exception.InnerException"/>. The response carries <c>Retry-After</c> only when
/// <see cref="RetryAfter"/> is set. Set it only for a known recovery time: an invented value would have clients
/// synchronize their retries on it.
/// </remarks>
[PublicAPI]
public class ServiceUnavailableException : Exception
{
    /// <summary>Initializes a service-unavailable exception with a log-safe message.</summary>
    /// <param name="message">What is unavailable, in words that are safe to log.</param>
    public ServiceUnavailableException(string message)
        : base(Argument.IsNotNull(message)) { }

    /// <summary>Initializes a service-unavailable exception with a log-safe message and a response descriptor.</summary>
    /// <param name="message">What is unavailable, in words that are safe to log.</param>
    /// <param name="error">
    /// Optional descriptor for the response; <see langword="null"/> leaves it with the generic 503 title and detail only.
    /// </param>
    public ServiceUnavailableException(string message, ErrorDescriptor? error)
        : base(Argument.IsNotNull(message))
    {
        Error = error;
    }

    /// <summary>Initializes a service-unavailable exception with a log-safe message and the underlying failure.</summary>
    /// <param name="message">What is unavailable, in words that are safe to log.</param>
    /// <param name="innerException">The dependency's own failure, for the logs.</param>
    public ServiceUnavailableException(string message, Exception? innerException)
        : base(Argument.IsNotNull(message), innerException) { }

    /// <summary>
    /// Initializes a service-unavailable exception with a log-safe message, an optional response descriptor, and the
    /// underlying failure.
    /// </summary>
    /// <param name="message">What is unavailable, in words that are safe to log.</param>
    /// <param name="error">
    /// Optional descriptor for the response; <see langword="null"/> leaves it with the generic 503 title and detail only.
    /// </param>
    /// <param name="innerException">The dependency's own failure, for the logs.</param>
    public ServiceUnavailableException(string message, ErrorDescriptor? error, Exception? innerException)
        : base(Argument.IsNotNull(message), innerException)
    {
        Error = error;
    }

    /// <summary>The descriptor for the response, when the thrower supplied one.</summary>
    public ErrorDescriptor? Error { get; }

    /// <summary>How long to wait before the dependency answers again, when the recovery time is known.</summary>
    public TimeSpan? RetryAfter { get; init; }
}
