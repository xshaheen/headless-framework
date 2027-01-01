// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.UnitOfWork;

namespace Headless.Messaging.Retry;

/// <summary>
/// Classifies exceptions by retry behavior for the default retry strategies.
/// </summary>
internal static class RetryExceptionClassifier
{
    /// <summary>
    /// Returns <see langword="true"/> for failures that should not be retried.
    /// </summary>
    /// <remarks>
    /// User code in consumer methods throws bare exceptions (e.g., <see cref="ArgumentException"/>),
    /// but <c>SubscribeExecutor._InvokeConsumerMethodAsync</c> wraps every consumer exception in a
    /// <see cref="SubscriberExecutionFailedException"/> before it reaches the classifier. Unwrapping
    /// the wrapper exactly once mirrors <c>ISubscribeExecutor._PersistFailedStateAsync</c>'s
    /// circuit-breaker reporting path so the classifier observes the same effective exception type.
    /// <para>
    /// A <see cref="UnitOfWorkRollbackOnlyException"/> says that a command the consumer called answered with an error the
    /// consumer did not handle. A business answer is the same on every attempt, so it is permanent, unless the error
    /// itself says the condition passes: a dependency that is unavailable, or a rate limit.
    /// </para>
    /// </remarks>
    public static bool IsPermanent(Exception exception)
    {
        // A dependency that is unavailable and a rate limit pass with time, so the failure policy decides. Any other
        // returned error is an answer, which every attempt would repeat.
        if (exception is SubscriberExecutionFailedException { ReturnedError: { } error })
        {
            return error is not (UnavailableError or RateLimitedError);
        }

        return Unwrap(exception)
            is SubscriberNotFoundException
                or ArgumentNullException
                or ArgumentException
                or NotSupportedException
                or UnitOfWorkRollbackOnlyException { Error: not (UnavailableError or RateLimitedError) };
    }

    /// <summary>
    /// Returns the handler's own exception when <paramref name="exception"/> is the executor's
    /// <see cref="SubscriberExecutionFailedException"/> wrapper with an inner exception; otherwise
    /// <paramref name="exception"/> itself. Unwraps exactly once.
    /// </summary>
    internal static Exception Unwrap(Exception exception)
    {
        return exception is SubscriberExecutionFailedException { InnerException: { } inner } ? inner : exception;
    }
}
