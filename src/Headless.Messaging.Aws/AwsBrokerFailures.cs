// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.Runtime;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS.Model;
using Headless.Messaging.Transport;

namespace Headless.Messaging.Aws;

/// <summary>Tells an AWS call that could not reach SNS or SQS from one the service answered with a refusal.</summary>
internal static class AwsBrokerFailures
{
    /// <summary>
    /// Whether the call failed on the network or the service reported itself unavailable (a 5xx). A 4xx, such as a
    /// missing topic or a denied action, is a refusal of this message and returns <see langword="false" />.
    /// </summary>
    public static bool IsUnreachable(Exception exception) =>
        exception is AmazonServiceException { StatusCode: >= HttpStatusCode.InternalServerError }
        || BrokerFailures.IsConnectivity(exception);

    /// <summary>
    /// Whether the service rejected the request as invalid, which a body over the queue's or topic's size limit is one
    /// case of; resending the same message fails the same way. SQS reports it as <c>InvalidParameterValue</c> or
    /// <c>InvalidMessageContents</c>, and SNS as <c>InvalidParameter</c>.
    /// </summary>
    public static bool IsMessageRejected(Exception exception) =>
        exception
            is InvalidMessageContentsException
                or InvalidParameterException
                or InvalidParameterValueException
                or AmazonServiceException { ErrorCode: "InvalidParameterValue" };

    /// <summary>
    /// Whether the credentials may not perform the send or use its encryption key, which no resend fixes until an
    /// operator grants the permission. A missing topic or queue is not here: it may still be provisioned.
    /// </summary>
    public static bool IsAccessDenied(Exception exception) =>
        exception
            is AuthorizationErrorException
                or KMSAccessDeniedException
                or KmsAccessDeniedException
                or AmazonServiceException { ErrorCode: "AccessDenied" or "AccessDeniedException" };

    /// <summary>Builds the result of a send that failed with <paramref name="exception"/>.</summary>
    public static OperateResult SendFailed(Exception exception, OperateError errors)
    {
        var failure = new PublisherSentFailedException(exception.Message, exception);

        if (IsUnreachable(exception))
        {
            return OperateResult.BrokerUnreachable(failure, errors);
        }

        if (IsMessageRejected(exception))
        {
            return BrokerFailures.MessageRejected(exception.Message, exception, errors);
        }

        return IsAccessDenied(exception)
            ? OperateResult.Permanent(failure, errors)
            : OperateResult.Failed(failure, errors);
    }
}
