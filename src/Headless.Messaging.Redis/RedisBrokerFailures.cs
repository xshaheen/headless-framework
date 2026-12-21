// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

/// <summary>Tells a Redis call that could not reach the server from one the server answered with an error.</summary>
internal static class RedisBrokerFailures
{
    /// <summary>
    /// Whether the call lost its connection, timed out, or reached a server that cannot serve yet (loading its data, or
    /// a cluster or primary that is down). An error the server answered about this command, such as a wrong type or a
    /// missing script, returns <see langword="false" />.
    /// </summary>
    public static bool IsUnreachable(Exception exception) =>
        exception
            is RedisConnectionException
                or RedisTimeoutException
                or RedisServerException
                {
                    Kind: RedisErrorKind.ConnectionFault
                        or RedisErrorKind.Timeout
                        or RedisErrorKind.Loading
                        or RedisErrorKind.ClusterDown
                        or RedisErrorKind.MasterDown,
                }
        || BrokerFailures.IsConnectivity(exception);

    /// <summary>
    /// Whether the server refused the command for the connection's user (<c>NOPERM</c>, <c>NOAUTH</c>, or a wrong
    /// password), which no resend fixes until an operator grants the permission. A body over the server's
    /// <c>proto-max-bulk-len</c> is not classified: the server reports it only as free text.
    /// </summary>
    public static bool IsAccessDenied(Exception exception) =>
        exception
            is RedisServerException
            {
                Kind: RedisErrorKind.NoPermission or RedisErrorKind.NoAuth or RedisErrorKind.WrongPass,
            };

    /// <summary>Builds the result of a send that failed with <paramref name="exception"/>.</summary>
    public static OperateResult SendFailed(Exception exception)
    {
        var failure = new PublisherSentFailedException(exception.Message, exception);

        if (IsUnreachable(exception))
        {
            return OperateResult.BrokerUnreachable(failure);
        }

        return IsAccessDenied(exception) ? OperateResult.Permanent(failure) : OperateResult.Failed(failure);
    }
}
