// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// Sends a dashboard call to another node through the <c>Headless.Dashboard.Forwarding</c> client,
/// with the hop marker, the operator's name, and the serving node's view or operate decision.
/// </summary>
/// <remarks>
/// A peer whose address is not https gets no request, unless <see cref="DashboardForwardingOptions.AllowInsecurePeers"/>
/// is set. A failure is never retried against this node's own data: the caller shows the peer's state.
/// </remarks>
internal sealed class ForwardingClient(
    IHttpClientFactory clients,
    PeerDirectory directory,
    IOptions<HeadlessDashboardOptions> dashboard,
    ILogger<ForwardingClient> logger
)
{
    /// <summary>How long a command or an Operation chunk waits for a peer.</summary>
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a read waits for a peer.</summary>
    public TimeSpan ReadTimeout => dashboard.Value.Forwarding.ReadTimeout;

    /// <summary>
    /// Sends <paramref name="method"/> <paramref name="path"/>, relative to the peer's module API, to
    /// <paramref name="peer"/>.
    /// </summary>
    /// <param name="operate">
    /// Whether this node decided the operator may operate; the peer acts at the lower of this and its own ceiling.
    /// </param>
    /// <param name="payload">
    /// Whether this node decided the operator may read the module's payloads; the peer withholds them otherwise.
    /// </param>
    public Task<ForwardResponse> SendAsync(
        DiscoveredPeer peer,
        string moduleId,
        string fromNode,
        HttpMethod method,
        string path,
        ClaimsPrincipal? user,
        bool operate,
        bool payload,
        byte[]? json,
        CancellationToken cancellationToken
    )
    {
        return _SendAsync(
            peer,
            moduleId,
            fromNode,
            method,
            path,
            user,
            operate,
            payload,
            json,
            relayed: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Sends a viewer's read, whose <paramref name="path"/> is escaped and relative to the peer's module API, to
    /// <paramref name="peer"/> at view access. A relayed read never reaches the peer endpoints, which only this node's
    /// own calls use.
    /// </summary>
    public Task<ForwardResponse> RelayAsync(
        DiscoveredPeer peer,
        string moduleId,
        string fromNode,
        string path,
        ClaimsPrincipal? user,
        bool payload,
        CancellationToken cancellationToken
    )
    {
        return RelayAsync(peer, moduleId, fromNode, HttpMethod.Get, path, json: null, user, payload, cancellationToken);
    }

    /// <summary>
    /// Sends a viewer's read as <paramref name="method"/> with the body <paramref name="json"/>: a search, whose text
    /// travels in a body so it never sits in a URL. A read other than <c>GET</c> waits as long as a write does, so the
    /// peer's own search timeout ends it first.
    /// </summary>
    public Task<ForwardResponse> RelayAsync(
        DiscoveredPeer peer,
        string moduleId,
        string fromNode,
        HttpMethod method,
        string path,
        byte[]? json,
        ClaimsPrincipal? user,
        bool payload,
        CancellationToken cancellationToken
    )
    {
        return _SendAsync(
            peer,
            moduleId,
            fromNode,
            method,
            path,
            user,
            operate: false,
            payload,
            json,
            relayed: true,
            cancellationToken
        );
    }

    private async Task<ForwardResponse> _SendAsync(
        DiscoveredPeer peer,
        string moduleId,
        string fromNode,
        HttpMethod method,
        string path,
        ClaimsPrincipal? user,
        bool operate,
        bool payload,
        byte[]? json,
        bool relayed,
        CancellationToken cancellationToken
    )
    {
        var forwarding = dashboard.Value.Forwarding;
        var isWrite = operate && method != HttpMethod.Get;
        var attempted = false;
        var sawInsecure = false;
        var timedOut = false;

        foreach (var address in peer.Addresses)
        {
            // Refused before the request exists, so neither the signed call nor the operator's name leaves over plain http.
            if (
                !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !forwarding.AllowInsecurePeers
            )
            {
                sawInsecure = true;
                continue;
            }

            attempted = true;

            var attempt = await _SendOneAsync(
                    peer,
                    address,
                    moduleId,
                    fromNode,
                    method,
                    path,
                    user,
                    operate,
                    payload,
                    json,
                    relayed,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Another instance of the same node may answer when this one does not.
            if (attempt.Response.State != PeerState.NotAnswering)
            {
                directory.Report(peer.Name, attempt.Response.State);

                return attempt.Response;
            }

            timedOut = attempt.Response.TimedOut;

            // A write whose request may already have reached the peer is never sent on to another address.
            if (isWrite && !attempt.CanRetryWrite)
            {
                break;
            }
        }

        var state = !attempted && sawInsecure ? PeerState.InsecurePeer : PeerState.NotAnswering;
        directory.Report(peer.Name, state);
        logger.PeerNotReached(peer.Name, state);

        return ForwardResponse.Failed(state) with
        {
            TimedOut = state == PeerState.NotAnswering && timedOut,
        };
    }

    private async Task<AttemptResult> _SendOneAsync(
        DiscoveredPeer peer,
        Uri address,
        string moduleId,
        string fromNode,
        HttpMethod method,
        string path,
        ClaimsPrincipal? user,
        bool operate,
        bool payload,
        byte[]? json,
        bool relayed,
        CancellationToken cancellationToken
    )
    {
        var api = dashboard.Value.BasePath + "/api/" + moduleId;
        var target = _Resolve(address, api + path);

        // The signed call and the operator's name go only to the peer's module API, whatever the path held: the relay
        // escapes a viewer's path, and this check holds if a caller ever passes one unescaped.
        if (!_IsInside(target, address, api, relayed))
        {
            throw new InvalidOperationException("A forwarded call must stay inside the peer's module API.");
        }

        using var request = new HttpRequestMessage(method, target);

        // A fresh body per attempt: sending disposes the request and its content.
        if (json is not null)
        {
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        request.Headers.TryAddWithoutValidation(ForwardingProtocol.HopHeader, Uri.EscapeDataString(fromNode));
        request.Headers.TryAddWithoutValidation(ForwardingProtocol.NodeHeader, Uri.EscapeDataString(peer.Name));
        request.Headers.TryAddWithoutValidation(
            ForwardingProtocol.AccessHeader,
            operate ? ForwardingProtocol.AccessOperate : ForwardingProtocol.AccessView
        );

        if (payload)
        {
            request.Headers.TryAddWithoutValidation(
                ForwardingProtocol.PayloadHeader,
                ForwardingProtocol.PayloadAllowed
            );
        }

        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation(CommandEndpoints.ChannelHeader, "ui");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_ActorOf(user) is { } actor)
        {
            request.Headers.TryAddWithoutValidation(ForwardingProtocol.ActorHeader, Uri.EscapeDataString(actor));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(method == HttpMethod.Get ? ReadTimeout : WriteTimeout);

        try
        {
            using var response = await clients
                .CreateClient(ForwardingProtocol.ClientName)
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);

            // The client caps the buffered answer at Forwarding.MaxResponseBytes, and a larger one fails the send.
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);

            return new AttemptResult(
                new ForwardResponse(_StateOf(response), (int)response.StatusCode, body),
                CanRetryWrite: false
            );
        }
        catch (Exception e)
            when ((e is HttpRequestException or OperationCanceledException)
                && !cancellationToken.IsCancellationRequested
            )
        {
            // Only the exception's type is logged: a handler's message could quote a request header.
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.PeerCallFailed(peer.Name, e.GetType().Name);
            }

            var canRetryWrite =
                e is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError
                        or HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError
                        or HttpRequestError.ProxyTunnelError
                };

            // HttpClient reports its own timeout, and this call's, as a cancellation.
            return new AttemptResult(
                ForwardResponse.Failed(PeerState.NotAnswering) with
                {
                    TimedOut = e is OperationCanceledException,
                },
                CanRetryWrite: canRetryWrite
            );
        }
    }

    private readonly record struct AttemptResult(ForwardResponse Response, bool CanRetryWrite);

    private static Uri _Resolve(Uri address, string suffix)
    {
        var basePath = address.AbsolutePath.TrimEnd('/');
        var builder = new UriBuilder(address)
        {
            Path = basePath + "/",
            Query = string.Empty,
            Fragment = string.Empty,
        };

        // Prefixing "./" prevents a first path segment containing ':' from being parsed as a URI scheme (RFC 3986,
        // section 4.2), while keeping any base path on the peer's address, escaping, and dot-segment removal.
        return new Uri(builder.Uri, "./" + suffix.TrimStart('/'));
    }

    private static bool _IsInside(Uri target, Uri address, string api, bool relayed)
    {
        // Resolved with the same helper, so both sides carry the peer's base path, escaping, and dot-segment removal.
        var root = _Resolve(address, api + "/").AbsolutePath;
        var peer = _Resolve(address, api + "/peer").AbsolutePath;
        var path = target.AbsolutePath;

        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !relayed
            || !(
                string.Equals(path, peer, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(peer + "/", StringComparison.OrdinalIgnoreCase)
            );
    }

    private PeerState _StateOf(HttpResponseMessage response)
    {
        var refusal = response.Headers.TryGetValues(ForwardingProtocol.RefusalHeader, out var values)
            ? values.FirstOrDefault()
            : null;

        return response.StatusCode switch
        {
            // Redirects are not followed, so a peer that answers one has not answered: following it would send the
            // signed call and the operator's name to wherever the peer points.
            >= HttpStatusCode.Ambiguous and < HttpStatusCode.BadRequest => PeerState.NotAnswering,
            HttpStatusCode.Unauthorized
                when string.Equals(refusal, ForwardingProtocol.RefusalWrongNode, StringComparison.Ordinal) =>
                PeerState.WrongNode,
            HttpStatusCode.Unauthorized when dashboard.Value.Forwarding.Key is not null => PeerState.KeyRejected,
            HttpStatusCode.Unauthorized => PeerState.PolicyDenied,
            HttpStatusCode.Forbidden
                when string.Equals(refusal, ForwardingProtocol.RefusalPolicy, StringComparison.Ordinal) =>
                PeerState.PolicyDenied,
            HttpStatusCode.Forbidden
                when string.Equals(refusal, ForwardingProtocol.RefusalKey, StringComparison.Ordinal) =>
                PeerState.KeyRejected,
            // The peer admitted this node but caps forwarded calls at view, so a write was refused there.
            HttpStatusCode.Forbidden
                when string.Equals(refusal, ForwardingProtocol.RefusalAccess, StringComparison.Ordinal) =>
                PeerState.ViewOnly,
            _ => PeerState.Answering,
        };
    }

    private static string? _ActorOf(ClaimsPrincipal? user)
    {
        if (user?.Identity is not { IsAuthenticated: true } identity)
        {
            return null;
        }

        string? candidate = null;

        if (!string.IsNullOrWhiteSpace(identity.Name))
        {
            candidate = identity.Name;
        }
        else if (identity is ClaimsIdentity claimsIdentity)
        {
            candidate = claimsIdentity
                .FindFirst(claim =>
                    string.Equals(claim.Type, ClaimTypes.NameIdentifier, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(claim.Value)
                )
                ?.Value
                ?? claimsIdentity
                    .FindFirst(claim =>
                        string.Equals(claim.Type, "sub", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(claim.Value)
                    )
                    ?.Value;
        }

        if (
            string.IsNullOrWhiteSpace(candidate)
            || string.Equals(candidate, "anonymous", StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate, "host-user", StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        return candidate;
    }
}

internal static partial class ForwardingClientLog
{
    [LoggerMessage(
        EventId = 2151,
        EventName = "MessagingDiscoveredPeerCallFailed",
        Level = LogLevel.Debug,
        Message = "A forwarded call to Messaging node {Node} got no answer ({Failure})"
    )]
    public static partial void PeerCallFailed(this ILogger logger, string node, string failure);

    [LoggerMessage(
        EventId = 2152,
        EventName = "MessagingDiscoveredPeerNotReached",
        Level = LogLevel.Information,
        Message = "Messaging node {Node} was not reached: {State}"
    )]
    public static partial void PeerNotReached(this ILogger logger, string node, PeerState state);
}
