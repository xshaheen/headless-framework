// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging.Transport;

/// <summary>
/// Classifies a consumer-client connect failure the way the messaging core consumes it: cancellation of the
/// factory's token is always cancellation, and anything else is a broker connection failure.
/// </summary>
public static class BrokerConnectGuard
{
    /// <summary>
    /// Returns the exception a consumer client factory must throw for a failed connect attempt: an
    /// <see cref="OperationCanceledException"/> carrying <paramref name="cancellationToken"/> when that token is
    /// cancelled, otherwise <paramref name="failure"/> wrapped in a <see cref="BrokerConnectionException"/> —
    /// or passed through when it already is one, so a terminal broker fault keeps its original inner detail.
    /// </summary>
    /// <remarks>
    /// A cancelled connect can still fail with the broker client's own exception before it observes the token —
    /// awaiting a task that races a cancelled token propagates whichever completed first — and the messaging core
    /// treats a <see cref="BrokerConnectionException"/> as a broker outage, so a wrapped shutdown would report
    /// one. Callers must still observe the token before they create the half-connected client, so an
    /// already-cancelled caller never builds one.
    /// </remarks>
    /// <param name="failure">The exception the connect attempt failed with.</param>
    /// <param name="cancellationToken">The token passed to <see cref="IConsumerClientFactory.CreateAsync"/>.</param>
    /// <returns>The exception to throw; never <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> is <see langword="null"/>.</exception>
    public static Exception ConnectFailure(Exception failure, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(failure);

        if (cancellationToken.IsCancellationRequested)
        {
            return failure is OperationCanceledException oce && oce.CancellationToken == cancellationToken
                ? oce
                : new OperationCanceledException(failure.Message, failure, cancellationToken);
        }

        return failure is BrokerConnectionException ? failure : new BrokerConnectionException(failure);
    }
}
