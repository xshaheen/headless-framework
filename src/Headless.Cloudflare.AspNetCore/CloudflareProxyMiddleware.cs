// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
        ILogger<CloudflareProxyMiddleware> logger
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
    }

    public Task InvokeAsync(HttpContext context)
    {
        var peer = _Unwrap(context.Connection.RemoteIpAddress);
        var verified = peer is not null && _IsTrustedPeer(peer) && _HasValidSecret(context.Request.Headers);

        if (_options.OriginSecretHeader is { } secretHeader)
        {
            // Removed on every request, verified or not, so no later code or log ever sees a secret.
            context.Request.Headers.Remove(secretHeader);
        }

        if (verified)
        {
            context.Features.Set<ICloudflareRequestFeature>(_Apply(context));

            return _next(context);
        }

        context.Features.Set<ICloudflareRequestFeature>(CloudflareRequestFeature.Unverified);

        if (
            _options.RejectUnverifiedRequests
            && !_IsExcludedPath(context.Request.Path)
            && !(peer is not null && _InAny(_bypassNetworks, peer))
        )
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogUnverifiedRequestRejected(
                    peer?.ToString() ?? "unknown",
                    // The path is the client's own text, so it is cleaned before it reaches a log line.
                    LogSanitizer.Sanitize(context.Request.Path.Value, _MaxForwardedValueLength) ?? string.Empty
                );
            }

            return _RejectAsync(context);
        }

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

        var (rayId, colo) = _SplitRay(_Single(headers, CloudflareHeaders.Ray));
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
            Latitude = _ParseDouble(_Single(headers, CloudflareHeaders.IpLatitude)),
            Longitude = _ParseDouble(_Single(headers, CloudflareHeaders.IpLongitude)),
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
        var problemDetails =
            context.RequestServices.GetService<IProblemDetailsCreator>()?.Forbidden()
            ?? new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Forbidden" };

        // The same URL answers 200 through Cloudflare, so no cache may keep this answer.
        context.Response.Headers.CacheControl = "no-store";

        return TenantCatalogRejectionWriter.WriteAsync(context, StatusCodes.Status403Forbidden, problemDetails);
    }

    private static IPAddress? _Unwrap(IPAddress? address) =>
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
        return headers.TryGetValue(name, out var values) && values.Count == 1 && values[0] is { Length: > 0 } value
            ? value.Trim()
            : null;
    }

    private static IPAddress? _ParseAddress(IHeaderDictionary headers, string name)
    {
        var value = _Single(headers, name);

        return value is { Length: <= _MaxForwardedValueLength } && IPAddress.TryParse(value, out var address)
            ? _Unwrap(address)
            : null;
    }

    private static string? _ParseScheme(IHeaderDictionary headers)
    {
        if (_Single(headers, CloudflareHeaders.Visitor) is { } visitor)
        {
            return _NormalizeScheme(_ReadVisitorScheme(visitor));
        }

        return _NormalizeScheme(_Single(headers, "X-Forwarded-Proto"));
    }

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
        if (ray is null)
        {
            return (null, null);
        }

        var dash = ray.LastIndexOf('-');

        return dash <= 0 || dash == ray.Length - 1 ? (ray, null) : (ray[..dash], ray[(dash + 1)..]);
    }

    private static double? _ParseDouble(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
        && double.IsFinite(result)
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
}
