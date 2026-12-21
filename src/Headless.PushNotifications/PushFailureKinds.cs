// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Checks;
using Polly.CircuitBreaker;
using Polly.RateLimiting;

namespace Headless.PushNotifications;

/// <summary>
/// Maps transport-level signals to a <see cref="PushFailureKind"/>, so push notification providers classify
/// exceptions consistently for retry and routing decisions. Provider-specific signals (FCM error codes, APNs
/// reasons, Web Push HTTP statuses) are classified by each provider from its own contract.
/// </summary>
[PublicAPI]
public static class PushFailureKinds
{
    /// <summary>Classifies an exception caught while dispatching a push notification send.</summary>
    /// <remarks>
    /// <see cref="PushFailureKind.Transient"/> is reserved for failures that happened before the request left this
    /// process, so a retry cannot deliver the notification twice: a connection that could not be opened (an
    /// <see cref="HttpRequestException"/> whose <see cref="HttpRequestException.HttpRequestError"/> is a connection,
    /// name-resolution, or TLS-handshake error, or a <see cref="SocketException"/> for a refused, unreachable, or
    /// temporarily unresolvable host), and the resilience pipeline's open-circuit and rate-limiter rejections. The
    /// exception's <see cref="Exception.InnerException"/> chain is walked so provider SDK wrappers surface the
    /// underlying pre-send fault. A timeout, reset, or any other I/O fault can happen after the provider accepted the
    /// push, so it is <see cref="PushFailureKind.Unknown"/>: the notification may have been delivered, and a blind
    /// retry can deliver it twice.
    /// </remarks>
    /// <param name="exception">The caught exception.</param>
    /// <returns>The classified <see cref="PushFailureKind"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static PushFailureKind FromException(Exception exception)
    {
        Argument.IsNotNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (_IsPreSendTransient(current))
            {
                return PushFailureKind.Transient;
            }
        }

        return PushFailureKind.Unknown;
    }

    private static bool _IsPreSendTransient(Exception exception)
    {
        return exception
            is BrokenCircuitException
                or RateLimiterRejectedException
                or HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError
                        or HttpRequestError.NameResolutionError
                        or HttpRequestError.SecureConnectionError,
                }
                or SocketException
                {
                    SocketErrorCode: SocketError.ConnectionRefused
                        or SocketError.HostNotFound
                        or SocketError.HostUnreachable
                        or SocketError.NetworkUnreachable
                        or SocketError.TryAgain,
                };
    }
}
