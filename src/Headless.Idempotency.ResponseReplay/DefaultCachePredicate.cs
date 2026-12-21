// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Headless.Idempotency;

/// <summary>
/// Default predicate that decides whether a completed response should be cached for replay.
/// Caches all 2xx and a conservative subset of 4xx; excludes transient 4xx (408/425/429),
/// authentication/authorization/not-found outcomes (401/403/404 — these are transient w.r.t.
/// idempotency: a client whose token expires gets a 401, refreshes, and retries the same
/// Idempotency-Key; caching the 401 would lock that client out for the full TTL), all 5xx,
/// 1xx, and 3xx. Whatever its status, a response whose endpoint set <c>Cache-Control: no-store</c>
/// or <c>Cache-Control: private</c>, or one that sets a cookie, is never cached.
/// </summary>
internal static class DefaultCachePredicate
{
    private static readonly HashSet<int> _Cacheable4Xx = [400, 405, 409, 410, 411, 412, 413, 414, 415, 416, 422, 451];

    /// <summary>
    /// Singleton predicate instance used when <see cref="HttpIdempotencyOptions.ShouldCacheResponse"/>
    /// is <see langword="null"/>. Replace via options for custom caching rules.
    /// </summary>
    public static readonly Func<HttpContext, bool> Instance = ctx =>
        ShouldCache(ctx, ctx.Response.Headers.CacheControl);

    /// <summary>Decides with the <c>Cache-Control</c> the endpoint set, which can differ from the response's header.</summary>
    /// <param name="context">The completed request.</param>
    /// <param name="endpointCacheControl">
    /// The <c>Cache-Control</c> the endpoint set, read before any wrapping middleware filled in its own default.
    /// </param>
    public static bool ShouldCache(HttpContext context, StringValues endpointCacheControl)
    {
        return _IsCacheableStatus(context.Response.StatusCode)
            && _AllowsStoring(context.Response.Headers, endpointCacheControl);
    }

    private static bool _IsCacheableStatus(int status)
    {
        if (status is >= 200 and <= 299)
        {
            return true;
        }

        if (status is >= 400 and <= 499)
        {
            return _Cacheable4Xx.Contains(status);
        }

        return false;
    }

    private static bool _AllowsStoring(IHeaderDictionary headers, StringValues cacheControl)
    {
        // The snapshot drops Set-Cookie, so a replay would answer without the cookie the handler meant to set.
        if (!StringValues.IsNullOrEmpty(headers.SetCookie))
        {
            return false;
        }

        // A response that says it must not be stored (a TOTP secret, recovery codes, a fresh access token) would
        // otherwise sit in the idempotency store for the whole retention window.
        return !HeaderUtilities.ContainsCacheDirective(cacheControl, CacheControlHeaderValue.NoStoreString)
            && !HeaderUtilities.ContainsCacheDirective(cacheControl, CacheControlHeaderValue.PrivateString);
    }
}
