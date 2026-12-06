// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Checks;

namespace Headless.Emails;

/// <summary>
/// Maps transport-level signals to an <see cref="EmailFailureKind" />, so providers classify failures consistently for
/// retry and routing decisions. Provider-specific signals (typed SDK exceptions, SMTP status codes, documented error
/// codes) are classified by each provider from its own contract.
/// </summary>
[PublicAPI]
public static class EmailFailureKinds
{
    /// <summary>Classifies an exception caught while dispatching an email send.</summary>
    /// <remarks>
    /// <see cref="EmailFailureKind.Transient" /> is reserved for failures that happened before the request left this
    /// process, so a retry cannot send the message twice: a connection that could not be opened (an
    /// <see cref="HttpRequestException" /> whose <see cref="HttpRequestException.HttpRequestError" /> is a connection,
    /// name-resolution, or TLS-handshake error, or a <see cref="SocketException" /> for a refused, unreachable, or
    /// temporarily unresolvable host). The exception's <see cref="Exception.InnerException" /> chain is walked so
    /// provider SDK wrappers surface the underlying pre-send fault. A timeout, a reset, or any other I/O fault can
    /// happen after the provider accepted the message, so it is <see cref="EmailFailureKind.Unknown" />: the message
    /// may have been delivered, and a blind retry can deliver it twice.
    /// </remarks>
    /// <param name="exception">The caught exception.</param>
    /// <returns>The classified <see cref="EmailFailureKind" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception" /> is <see langword="null" />.</exception>
    public static EmailFailureKind FromException(Exception exception)
    {
        Argument.IsNotNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (_IsPreSendTransient(current))
            {
                return EmailFailureKind.Transient;
            }
        }

        return EmailFailureKind.Unknown;
    }

    private static bool _IsPreSendTransient(Exception exception)
    {
        return exception
            is HttpRequestException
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
