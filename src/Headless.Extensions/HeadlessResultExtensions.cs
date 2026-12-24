// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Primitives;

/// <summary>
/// Turns a failed <see cref="Result{T}"/> into an exception, for a caller that cannot return the failure: a job, a message
/// consumer, or a hosted service, whose retry policy acts on exceptions.
/// </summary>
[PublicAPI]
public static class HeadlessResultExtensions
{
    extension<T>(Result<T> result)
        where T : notnull
    {
        /// <summary>Gets the value of a successful result, or throws the exception of its error.</summary>
        /// <returns>The value.</returns>
        /// <exception cref="Exception">The operation failed; <see cref="ToException"/> lists the exception types.</exception>
        /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
        public T GetValueOrThrow()
        {
            return result.TryGetValue(out var value, out var error) ? value : throw error.ToException();
        }
    }

    extension(Error error)
    {
        /// <summary>
        /// Creates the exception that answers an HTTP request the way returning this error does.
        /// </summary>
        /// <remarks>
        /// <see cref="NotFoundError"/> gives <see cref="EntityNotFoundException"/>, <see cref="ConflictError"/>
        /// <see cref="ConflictException"/>, <see cref="ForbiddenError"/> <see cref="ForbiddenException"/>,
        /// <see cref="UnauthorizedError"/> <see cref="UnauthorizedException"/>, <see cref="TooManyRequestsError"/>
        /// <see cref="TooManyRequestsException"/>, and <see cref="ServiceUnavailableError"/>
        /// <see cref="ServiceUnavailableException"/>. Every other kind gives an <see cref="ErrorException"/> that carries
        /// the error.
        /// </remarks>
        /// <returns>A new exception; the caller throws it.</returns>
        /// <exception cref="ArgumentNullException">The error is <see langword="null"/>.</exception>
        public Exception ToException()
        {
            return Argument.IsNotNull(error) switch
            {
                NotFoundError notFound => new EntityNotFoundException(notFound.Entity, notFound.Key),
                ConflictError conflict => new ConflictException(conflict.Errors),
                ForbiddenError forbidden => new ForbiddenException(forbidden.Descriptor),
                UnauthorizedError unauthorized => unauthorized.Descriptor is { } descriptor
                    ? new UnauthorizedException(descriptor)
                    : new UnauthorizedException(),
                TooManyRequestsError tooMany => new TooManyRequestsException(tooMany.RetryAfter, tooMany.Descriptor)
                {
                    Limit = tooMany.Limit,
                    WindowSeconds = tooMany.WindowSeconds,
                },
                ServiceUnavailableError unavailable => new ServiceUnavailableException(
                    unavailable.Message,
                    unavailable.Descriptor
                )
                {
                    RetryAfter = unavailable.RetryAfter,
                },
                ValidationError or PreconditionFailedError or CustomError => new ErrorException(error),
            };
        }
    }
}
