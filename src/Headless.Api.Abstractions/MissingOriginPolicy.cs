// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// How the same-origin guard answers a request that carries neither an <c>Origin</c> nor a <c>Sec-Fetch-Site</c>
/// header. Such a request comes from a client that is not a browser (a native app, a server, a script) or from a
/// browser too old to send <c>Sec-Fetch-Site</c>.
/// </summary>
public enum MissingOriginPolicy
{
    /// <summary>
    /// Passes a safe method (<c>GET</c>, <c>HEAD</c>, <c>OPTIONS</c>, <c>TRACE</c>) and refuses every other method.
    /// The default: a write the request cannot place gets no benefit of the doubt.
    /// </summary>
    AllowSafeMethods = 0,

    /// <summary>
    /// Passes every method. Use it on an endpoint that native apps, servers, or scripts also call, which send neither
    /// header. A browser's cross-site write is still refused, because every current browser sends <c>Origin</c> on it.
    /// A cross-site <c>GET</c> over plain HTTP carries neither header, because browsers send <c>Sec-Fetch-Site</c> only
    /// to HTTPS and localhost origins, so it passes under either policy.
    /// </summary>
    Allow = 1,
}
