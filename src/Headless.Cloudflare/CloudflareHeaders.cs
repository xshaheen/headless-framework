// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>
/// Names of the HTTP headers (and the one cookie) Cloudflare adds to requests it proxies to an origin, and of the
/// response headers it reads from the origin.
/// </summary>
/// <remarks>
/// Any client can send these request headers straight to an origin. Trust a value only after confirming the request
/// came from a Cloudflare edge address, for example with <see cref="ICloudflareIpRangeProvider.IsCloudflareIp"/>.
/// </remarks>
[PublicAPI]
public static class CloudflareHeaders
{
    /// <summary>The visitor's IP address as Cloudflare saw it: <c>CF-Connecting-IP</c>.</summary>
    public const string ConnectingIp = "CF-Connecting-IP";

    /// <summary>
    /// The visitor's IPv6 address when Pseudo IPv4 rewrites <see cref="ConnectingIp"/> to an IPv4 address:
    /// <c>CF-Connecting-IPv6</c>.
    /// </summary>
    public const string ConnectingIpv6 = "CF-Connecting-IPv6";

    /// <summary>The Pseudo IPv4 address Cloudflare derived for an IPv6 visitor: <c>CF-Pseudo-IPv4</c>.</summary>
    public const string PseudoIpv4 = "CF-Pseudo-IPv4";

    /// <summary>
    /// The visitor's IP address, sent only on Enterprise zones with the True-Client-IP transform enabled:
    /// <c>True-Client-IP</c>.
    /// </summary>
    public const string TrueClientIp = "True-Client-IP";

    /// <summary>The identifier of the request at Cloudflare's edge, ending in the data center code: <c>CF-Ray</c>.</summary>
    public const string Ray = "CF-Ray";

    /// <summary>A JSON object naming the scheme the visitor used, such as <c>{"scheme":"https"}</c>: <c>CF-Visitor</c>.</summary>
    public const string Visitor = "CF-Visitor";

    /// <summary>
    /// The visitor's two-letter country code, <c>XX</c> when unknown and <c>T1</c> for Tor: <c>CF-IPCountry</c>.
    /// </summary>
    public const string IpCountry = "CF-IPCountry";

    /// <summary>The visitor's city, sent when the visitor location headers are enabled: <c>CF-IPCity</c>.</summary>
    public const string IpCity = "CF-IPCity";

    /// <summary>The visitor's continent code, sent when the visitor location headers are enabled: <c>CF-IPContinent</c>.</summary>
    public const string IpContinent = "CF-IPContinent";

    /// <summary>The visitor's latitude, sent when the visitor location headers are enabled: <c>CF-IPLatitude</c>.</summary>
    public const string IpLatitude = "CF-IPLatitude";

    /// <summary>The visitor's longitude, sent when the visitor location headers are enabled: <c>CF-IPLongitude</c>.</summary>
    public const string IpLongitude = "CF-IPLongitude";

    /// <summary>The visitor's postal code, sent when the visitor location headers are enabled: <c>CF-Postal-Code</c>.</summary>
    public const string PostalCode = "CF-Postal-Code";

    /// <summary>The visitor's region name, sent when the visitor location headers are enabled: <c>CF-Region</c>.</summary>
    public const string Region = "CF-Region";

    /// <summary>The visitor's region code, sent when the visitor location headers are enabled: <c>CF-Region-Code</c>.</summary>
    public const string RegionCode = "CF-Region-Code";

    /// <summary>The visitor's metro code, sent when the visitor location headers are enabled: <c>CF-Metro-Code</c>.</summary>
    public const string MetroCode = "CF-Metro-Code";

    /// <summary>
    /// The visitor's IANA time zone, such as <c>Africa/Cairo</c>, sent when the visitor location headers are enabled:
    /// <c>CF-Timezone</c>.
    /// </summary>
    public const string Timezone = "CF-Timezone";

    /// <summary>The zone of the Cloudflare Worker that made a subrequest to the origin: <c>CF-Worker</c>.</summary>
    public const string Worker = "CF-Worker";

    /// <summary>The loop-detection header Cloudflare adds to every proxied request: <c>CDN-Loop</c>.</summary>
    public const string CdnLoop = "CDN-Loop";

    /// <summary>The signed Cloudflare Access JWT for an authenticated request: <c>Cf-Access-Jwt-Assertion</c>.</summary>
    public const string AccessJwtAssertion = "Cf-Access-Jwt-Assertion";

    /// <summary>
    /// The email of the user Cloudflare Access authenticated: <c>Cf-Access-Authenticated-User-Email</c>. Unsigned;
    /// read identity from the <see cref="AccessJwtAssertion"/> token instead.
    /// </summary>
    public const string AccessAuthenticatedUserEmail = "Cf-Access-Authenticated-User-Email";

    /// <summary>The name of the cookie that carries the Cloudflare Access JWT in a browser: <c>CF_Authorization</c>.</summary>
    public const string AccessAuthorizationCookie = "CF_Authorization";

    /// <summary>
    /// The response header that sets how long Cloudflare caches a response, read only by Cloudflare and removed before
    /// the response leaves the edge: <c>Cloudflare-CDN-Cache-Control</c>.
    /// </summary>
    public const string CloudflareCdnCacheControl = "Cloudflare-CDN-Cache-Control";

    /// <summary>
    /// The RFC 9213 response header that sets how long any CDN caches a response, Cloudflare included:
    /// <c>CDN-Cache-Control</c>.
    /// </summary>
    public const string CdnCacheControl = "CDN-Cache-Control";

    /// <summary>
    /// The response header listing comma-separated tags to purge the response by later, removed before the response
    /// leaves the edge: <c>Cache-Tag</c>.
    /// </summary>
    public const string CacheTag = "Cache-Tag";

    /// <summary>The response header Cloudflare adds to report whether it served from cache: <c>CF-Cache-Status</c>.</summary>
    public const string CacheStatus = "CF-Cache-Status";
}
