// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http;
using System.Net.Sockets;
using Headless.Checks;

namespace Headless.Messaging.Transport;

/// <summary>
/// Tells a failure that could not reach the broker from one the broker answered, for the failures every transport
/// shares. A transport adds its own client's connection errors on top, and reports a match with
/// <see cref="OperateResult.BrokerUnreachable" />. A refusal no resend can fix is reported with
/// <see cref="OperateResult.Permanent" />, and one for a body over the broker's size limit with
/// <see cref="MessageTooLarge" />.
/// </summary>
/// <remarks>
/// Only a reachability failure may count toward the host's readiness: a missing topic, a rejected message, or one too
/// large is a problem with that message, and counting it would let one bad message take the host out of rotation.
/// </remarks>
public static class BrokerFailures
{
    /// <summary>
    /// Whether <paramref name="exception" /> or any exception it wraps is a socket, I/O, HTTP transport, or timeout
    /// failure.
    /// </summary>
    /// <param name="exception">The failure to classify; <see langword="null"/> is not a connectivity failure.</param>
    public static bool IsConnectivity(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException or IOException or HttpRequestException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds the permanent result for a message the broker refused because its body is over the size limit, with a
    /// failure text that states the broker's reason and names the fix.
    /// </summary>
    /// <param name="brokerReason">What the broker or client reported, such as the limit and the body's size.</param>
    /// <param name="brokerException">The client's exception for the refusal, or <see langword="null"/> when the
    /// transport refused the body before sending it.</param>
    /// <returns>A failed result with <see cref="OperateResult.IsPermanent" /> set.</returns>
    public static OperateResult MessageTooLarge(string brokerReason, Exception? brokerException = null)
    {
        Argument.IsNotNullOrWhiteSpace(brokerReason);

        var message =
            $"{brokerReason} Resending the same body cannot succeed: move large bodies out of the broker with ClaimCheck(thresholdBytes) on this message's lane (Headless.Messaging.ClaimCheck).";

        return OperateResult.Permanent(new PublisherSentFailedException(message, brokerException));
    }
}
