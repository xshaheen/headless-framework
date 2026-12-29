// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Cloudflare;

/// <summary>
/// Verifies that a request came from Cloudflare, then takes the client address, scheme, Ray ID, and visitor location
/// from its <c>CF-*</c> headers; rejects an unverified request under Origin Lock.
/// </summary>
internal sealed class CloudflareProxyMiddleware
{
    private const int _MaxForwardedValueLength = 256;

    private readonly RequestDelegate _next;
    private readonly ICloudflareIpRangeProvider _ranges;
    private readonly ILogger<CloudflareProxyMiddleware> _logger;
    private readonly CloudflareProxyOptions _options;
    private readonly IPNetwork[] _trustedProxies;
    private readonly IPNetwork[] _bypassNetworks;
    private readonly PathString[] _excludedPaths;
    private readonly byte[][] _secretHashes;

    public CloudflareProxyMiddleware(
        RequestDelegate next,
        ICloudflareIpRangeProvider ranges,
        IOptions<CloudflareProxyOptions> options,
        ILogger<CloudflareProxyMiddleware> logger,
        IConfiguration? configuration = null
    )
    {
        _next = next;
        _ranges = ranges;
        _logger = logger;
        _options = options.Value;
        _trustedProxies = [.. _options.AdditionalTrustedProxies.Select(CloudflareProxyOptions.ParseNetwork)];
        _bypassNetworks = [.. _options.BypassNetworks.Select(CloudflareProxyOptions.ParseNetwork)];
        _excludedPaths = [.. _options.EffectiveExcludedPaths.Select(static path => new PathString(path))];
        // Compared as fixed-length hashes, so neither the comparison time nor an early exit reveals a secret's length.
        _secretHashes =
        [
            .. _options.OriginSecrets.Select(static secret => SHA256.HashData(Encoding.UTF8.GetBytes(secret))),
        ];

        if (
            (
                string.Equals(configuration?["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    configuration?["ASPNETCORE_FORWARDEDHEADERS_ENABLED"],
                    "true",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            && _secretHashes.Length == 0
        )
        {
            throw new InvalidOperationException(
                "ForwardedHeaders_Enabled (or ASPNETCORE_FORWARDEDHEADERS_ENABLED) is true while "
                    + "CloudflareProxyOptions.OriginSecrets is empty. ASP.NET Core's startup forwarded-headers filter "
                    + "runs before UseCloudflareProxy() with cleared KnownProxies, letting a direct client spoof a "
                    + "Cloudflare edge address through X-Forwarded-For. Disable ForwardedHeaders_Enabled / "
                    + "ASPNETCORE_FORWARDEDHEADERS_ENABLED or configure OriginSecretHeader and OriginSecrets."
            );
        }
    }

    public Task InvokeAsync(HttpContext context)
    {
        var peer = Unwrap(context.Connection.RemoteIpAddress);
        var trustedPeer = peer is not null && _IsTrustedPeer(peer);
        var validSecret = trustedPeer && _HasValidSecret(context.Request.Headers);
        var verified = trustedPeer && validSecret;

        if (_options.OriginSecretHeader is { } secretHeader)
        {
            // Removed on every request, verified or not, so no later code or log ever sees a secret.
            context.Request.Headers.Remove(secretHeader);
        }

        if (trustedPeer && !validSecret && _logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogOriginSecretRejected(
                peer!.ToString(),
                LogSanitizer.Sanitize(context.Request.Path.Value, _MaxForwardedValueLength) ?? string.Empty
            );
        }

        if (verified)
        {
            context.Features.Set<ICloudflareRequestFeature>(_Apply(context));
            _RegisterSetCookieGuard(context);

            return _next(context);
        }

        context.Features.Set<ICloudflareRequestFeature>(CloudflareRequestFeature.Unverified);

        if (
            _options.RejectUnverifiedRequests
            && !_IsExcludedPath(context.Request.Path)
            && !(peer is not null && _InAny(_bypassNetworks, peer))
        )
        {
            if (!trustedPeer && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogUnverifiedRequestRejected(
                    peer?.ToString() ?? "unknown",
                    // The path is the client's own text, so it is cleaned before it reaches a log line.
                    LogSanitizer.Sanitize(context.Request.Path.Value, _MaxForwardedValueLength) ?? string.Empty
                );
            }

            return _RejectAsync(context);
        }

        _RegisterSetCookieGuard(context);

        return _next(context);
    }

    private bool _IsTrustedPeer(IPAddress peer) =>
        _ranges.IsCloudflareIp(peer)
        || _InAny(_trustedProxies, peer)
        || (_options.TrustLoopbackProxy && IPAddress.IsLoopback(peer));

    private bool _HasValidSecret(IHeaderDictionary headers)
    {
        if (_secretHashes.Length == 0)
        {
            return true;
        }

        // A repeated header is a request someone shaped by hand; Cloudflare's Transform Rule sets exactly one value.
        if (
            !headers.TryGetValue(_options.OriginSecretHeader!, out var values)
            || values.Count != 1
            || values[0] is not { Length: > 0 } received
        )
        {
            return false;
        }

        Span<byte> receivedHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(received), receivedHash);

        // Every secret is compared, with no early exit, so the time taken does not reveal which one matched.
        var matched = false;

        foreach (var secretHash in _secretHashes)
        {
            matched |= CryptographicOperations.FixedTimeEquals(receivedHash, secretHash);
        }

        return matched;
    }

    private CloudflareRequestFeature _Apply(HttpContext context)
    {
        var headers = context.Request.Headers;

        if (_ParseAddress(headers, CloudflareHeaders.ConnectingIp) is { } clientIp)
        {
            context.Connection.RemoteIpAddress = clientIp;
        }
        else if (
            _options.TrustTrueClientIpHeader
            && !headers.ContainsKey(CloudflareHeaders.ConnectingIp)
            && _ParseAddress(headers, CloudflareHeaders.TrueClientIp) is { } trueClientIp
        )
        {
            context.Connection.RemoteIpAddress = trueClientIp;
        }

        if (_ParseScheme(headers) is { } scheme)
        {
            context.Request.Scheme = scheme;
        }

        var sanitizedRay = LogSanitizer.Sanitize(_Single(headers, CloudflareHeaders.Ray), 64);
        var (rayId, colo) = _SplitRay(sanitizedRay);
        var country = _Single(headers, CloudflareHeaders.IpCountry);

        if (Activity.Current is { } activity && rayId is not null)
        {
            activity.SetTag(CloudflareTelemetry.RayIdTag, rayId);

            if (colo is not null)
            {
                activity.SetTag(CloudflareTelemetry.ColoTag, colo);
            }
        }

        return new CloudflareRequestFeature
        {
            IsFromCloudflare = true,
            RayId = rayId,
            Colo = colo,
            Country = country,
            City = _Single(headers, CloudflareHeaders.IpCity),
            Region = _Single(headers, CloudflareHeaders.Region),
            RegionCode = _Single(headers, CloudflareHeaders.RegionCode),
            PostalCode = _Single(headers, CloudflareHeaders.PostalCode),
            Latitude = _ParseCoordinate(_Single(headers, CloudflareHeaders.IpLatitude), 90),
            Longitude = _ParseCoordinate(_Single(headers, CloudflareHeaders.IpLongitude), 180),
            Timezone = _Single(headers, CloudflareHeaders.Timezone),
            IsTorExitNode = string.Equals(country, "T1", StringComparison.OrdinalIgnoreCase),
        };
    }

    private bool _IsExcludedPath(PathString path)
    {
        foreach (var excluded in _excludedPaths)
        {
            if (path.StartsWithSegments(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Task _RejectAsync(HttpContext context)
    {
        var problemDetails = context.RequestServices.GetService<IProblemDetailsCreator>()?.Forbidden()
            ?? new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Forbidden" };

        // The same URL answers 200 through Cloudflare, so no cache may keep this answer.
        context.Response.Headers.CacheControl = "no-store";

        return TenantCatalogRejectionWriter.WriteAsync(context, StatusCodes.Status403Forbidden, problemDetails);
    }

    /// <summary>Reads an IPv4 address that a dual-stack socket reports as <c>::ffff:a.b.c.d</c> as its IPv4 form.</summary>
    internal static IPAddress? Unwrap(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    private static bool _InAny(IPNetwork[] networks, IPAddress address)
    {
        foreach (var network in networks)
        {
            // Families are matched first: IPNetwork.Contains can misreport an address of the other family.
            if (network.BaseAddress.AddressFamily == address.AddressFamily && network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static string? _Single(IHeaderDictionary headers, string name)
    {
        return headers.TryGetValue(name, out var values) && values.Count == 1 && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]!.Trim()
            : null;
    }

    private static IPAddress? _ParseAddress(IHeaderDictionary headers, string name)
    {
        var value = _Single(headers, name);

        return value is { Length: <= _MaxForwardedValueLength } && IPAddress.TryParse(value, out var address)
            ? Unwrap(address)
            : null;
    }

    private static string? _ParseScheme(IHeaderDictionary headers) =>
        _Single(headers, CloudflareHeaders.Visitor) is { } visitor
            ? _NormalizeScheme(_ReadVisitorScheme(visitor))
            : null;

    private static string? _NormalizeScheme(string? scheme)
    {
        if (string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Uri.UriSchemeHttps;
        }

        return string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? Uri.UriSchemeHttp : null;
    }

    /// <summary>Reads <c>scheme</c> from <c>CF-Visitor</c>, such as <c>{"scheme":"https"}</c>; <see langword="null"/> when malformed.</summary>
    private static string? _ReadVisitorScheme(string visitor)
    {
        if (visitor.Length > _MaxForwardedValueLength)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(visitor);

            return
                document.RootElement.ValueKind is JsonValueKind.Object
                && document.RootElement.TryGetProperty("scheme", out var scheme)
                && scheme.ValueKind is JsonValueKind.String
                ? scheme.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string? RayId, string? Colo) _SplitRay(string? ray)
    {
        if (string.IsNullOrWhiteSpace(ray))
        {
            return (null, null);
        }

        var dash = ray.LastIndexOf('-', StringComparison.Ordinal);

        return dash <= 0 || dash == ray.Length - 1 ? (ray, null) : (ray[..dash], ray[(dash + 1)..]);
    }

    // Registered first (outermost middleware), so this OnStarting callback runs last and catches any Set-Cookie
    // added by inner middleware (such as session) during Response.OnStarting.
    private static void _RegisterSetCookieGuard(HttpContext context) =>
        context.Response.OnStarting(static state => _GuardSetCookieHeaders((HttpContext)state), context);

    private static Task _GuardSetCookieHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;

        if (headers.SetCookie.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (
            headers.TryGetValue(CloudflareHeaders.CloudflareCdnCacheControl, out var cfCdn)
            && !EdgeCacheDirectives.IsRestrictiveHeaderValue(cfCdn)
        )
        {
            headers[CloudflareHeaders.CloudflareCdnCacheControl] = EdgeCacheDirectives.NoStore;
        }

        if (
            headers.Remove(CloudflareHeaders.CacheTag)
            && !headers.ContainsKey(CloudflareHeaders.CloudflareCdnCacheControl)
        )
        {
            headers[CloudflareHeaders.CloudflareCdnCacheControl] = EdgeCacheDirectives.NoStore;
        }

        if (
            headers.TryGetValue(CdnCacheControlOptions.HeaderName, out var cdn)
            && !EdgeCacheDirectives.IsRestrictiveHeaderValue(cdn)
        )
        {
            headers[CdnCacheControlOptions.HeaderName] = EdgeCacheDirectives.NoStore;
        }

        return Task.CompletedTask;
    }

    /// <summary>Parses a coordinate in decimal degrees; <see langword="null"/> when malformed or beyond ±<paramref name="limit"/>.</summary>
    private static double? _ParseCoordinate(string? value, double limit) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
        && double.IsFinite(result)
        && Math.Abs(result) <= limit
            ? result
            : null;
}

internal static partial class CloudflareProxyLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "CloudflareUnverifiedRequestRejected",
        // Information, not Warning: scanners reach a public origin address all day, and Origin Lock exists to turn
        // them away.
        Level = LogLevel.Information,
        Message = "[Cloudflare] Rejected a request to {Path} from {PeerAddress}: it did not come through Cloudflare"
    )]
    internal static partial void LogUnverifiedRequestRejected(this ILogger logger, string peerAddress, string path);

    [LoggerMessage(
        EventId = 2,
        EventName = "CloudflareOriginSecretRejected",
        // Warning: a trusted Cloudflare edge arrived with a missing or mismatched secret, usually a broken secret rotation.
        Level = LogLevel.Warning,
        Message = "[Cloudflare] Rejected origin secret on {Path} from trusted peer {PeerAddress}: header missing or did not match any configured secret"
    )]
    internal static partial void LogOriginSecretRejected(this ILogger logger, string peerAddress, string path);
}
