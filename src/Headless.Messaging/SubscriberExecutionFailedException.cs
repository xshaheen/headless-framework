// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging;

/// <summary>
/// Wraps the original exception thrown by a subscriber (<see cref="IConsume{TMessage}"/>), or the error it returned, so the retry
/// pipeline can carry the failure while preserving the inner exception's stack trace and source. The
/// retry classifier unwraps this to inspect the real handler exception.
/// </summary>
public sealed class SubscriberExecutionFailedException(string message, Exception ex) : MessagingException(message, ex)
{
    private readonly Exception _originException = ex;

    /// <summary>
    /// The error the subscriber returned, or <see langword="null"/> when it threw. A returned error is an answer, so the
    /// classifier judges it by its kind; the same error thrown is judged as any other exception.
    /// </summary>
    internal Error? ReturnedError { get; private init; }

    internal static SubscriberExecutionFailedException Returned(Error error)
    {
        var exception = error.ToException();

        return new SubscriberExecutionFailedException(LogSanitizer.Sanitize(exception.Message), exception)
        {
            ReturnedError = error,
        };
    }

    public override string? StackTrace => _originException.StackTrace;

    public override string? Source => _originException.Source;
}
