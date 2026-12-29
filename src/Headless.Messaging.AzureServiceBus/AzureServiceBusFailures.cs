// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.WebSockets;
using Azure.Messaging.ServiceBus;
using Headless.Messaging.Transport;

namespace Headless.Messaging.AzureServiceBus;

/// <summary>Tells a Service Bus call that could not reach the namespace from one the service refused.</summary>
internal static class AzureServiceBusFailures
{
    /// <summary>
    /// Whether the call failed to communicate with the namespace or timed out (including <c>AmqpWebSockets</c>
    /// <see cref="WebSocketException"/> and aggregated inner faults). A missing or disabled entity, a message
    /// over the size limit, an exceeded quota, or throttling is the service answering, so it returns
    /// <see langword="false" />.
    /// </summary>
    public static bool IsUnreachable(Exception exception)
    {
        if (
            exception
                is ServiceBusException
                    {
                        Reason: ServiceBusFailureReason.ServiceCommunicationProblem
                            or ServiceBusFailureReason.ServiceTimeout,
                    }
                    or WebSocketException
            || BrokerFailures.IsConnectivity(exception)
        )
        {
            return true;
        }

        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (IsUnreachable(inner))
                {
                    return true;
                }
            }

            return false;
        }

        return exception.InnerException is { } innerException && IsUnreachable(innerException);
    }

    /// <summary>Whether the service refused the message because it is over the entity's size limit.</summary>
    public static bool IsMessageTooLarge(Exception exception) =>
        exception is ServiceBusException { Reason: ServiceBusFailureReason.MessageSizeExceeded };

    /// <summary>
    /// Whether the credentials may not send to the entity, which no resend fixes until an operator grants the
    /// permission. A missing entity is not here: it may still be provisioned.
    /// </summary>
    public static bool IsAccessDenied(Exception exception) => exception is UnauthorizedAccessException;

    /// <summary>Builds the result of a send that failed with <paramref name="exception"/>.</summary>
    public static OperateResult SendFailed(Exception exception)
    {
        var failure = new MessageSendFailedException(exception.Message, exception);

        if (IsUnreachable(exception))
        {
            return OperateResult.BrokerUnreachable(failure);
        }

        if (IsMessageTooLarge(exception))
        {
            return BrokerFailures.MessageTooLarge(exception.Message, exception);
        }

        return IsAccessDenied(exception) ? OperateResult.Permanent(failure) : OperateResult.Failed(failure);
    }
}
