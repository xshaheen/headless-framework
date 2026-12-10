// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.IpGeolocation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Headless.Cloudflare;

/// <summary>
/// Reads the visitor location of a verified Cloudflare request from <see cref="ICloudflareRequestFeature"/>, and asks
/// <see cref="IIpGeolocator"/> as <see cref="CloudflareGeolocationOptions.FallbackMode"/> says.
/// </summary>
internal sealed class CloudflareCurrentIpLocation(
    IHttpContextAccessor httpContextAccessor,
    IOptions<CloudflareGeolocationOptions> options,
    IIpGeolocator? geolocator = null
) : ICurrentIpLocation
{
    private readonly CloudflareGeolocationFallbackMode _mode = options.Value.FallbackMode;

    // The answer is kept for the inputs it was computed from. A read before UseCloudflareProxy() sees the edge's
    // address and no feature; the middleware then replaces both, so a later read computes again instead of returning
    // the edge's location.
    private Resolved? _resolved;

    public IpLocation? Current
    {
        get
        {
            var context = httpContextAccessor.HttpContext;

            if (context is null)
            {
                return null;
            }

            var feature = context.Features.Get<ICloudflareRequestFeature>();
            var address = CloudflareProxyMiddleware.Unwrap(context.Connection.RemoteIpAddress);

            if (
                _resolved is { } resolved
                && ReferenceEquals(resolved.Context, context)
                && ReferenceEquals(resolved.Feature, feature)
                && Equals(resolved.Address, address)
            )
            {
                return resolved.Location;
            }

            var location = _Resolve(feature, address);
            _resolved = new Resolved(context, feature, address, location);

            return location;
        }
    }

    private IpLocation? _Resolve(ICloudflareRequestFeature? feature, IPAddress? address)
    {
        var verified = feature is { IsFromCloudflare: true };
        var cloudflare = verified ? _NullIfEmpty(_FromCloudflare(feature!)) : null;

        if (
            _mode == CloudflareGeolocationFallbackMode.CloudflareOnly
            || geolocator is null
            || address is null
            || (_mode == CloudflareGeolocationFallbackMode.FallbackWhenUnavailable && cloudflare is not null)
        )
        {
            return cloudflare;
        }

        var located = geolocator.Locate(address);

        if (located is null)
        {
            return cloudflare;
        }

        var torExitNode = verified && feature!.IsTorExitNode;

        // A Tor exit relay's database location is not the visitor's, a countryless Cloudflare location (such as XX
        // with a city) cannot confirm country agreement, and two sources naming different countries cannot both be
        // right: in each of those cases the geolocator adds only who owns the network.
        var networkOnly =
            torExitNode
            || (
                cloudflare is not null
                && (
                    cloudflare.CountryCode is null
                    || (
                        located.CountryCode is { } locatedCountry
                        && !string.Equals(cloudflare.CountryCode, locatedCountry, StringComparison.OrdinalIgnoreCase)
                    )
                )
            );

        return _NullIfEmpty(networkOnly ? _AddNetwork(cloudflare, located) : _Fill(cloudflare, located));
    }

    private static IpLocation _FromCloudflare(ICloudflareRequestFeature feature)
    {
        // A latitude without its longitude, or the reverse, is no point at all.
        var hasPoint = feature is { Latitude: not null, Longitude: not null };

        return new IpLocation
        {
            CountryCode = _CountryCode(feature.Country),
            City = feature.City,
            SubdivisionName = feature.Region,
            SubdivisionCode = feature.RegionCode,
            PostalCode = feature.PostalCode,
            Latitude = hasPoint ? feature.Latitude : null,
            Longitude = hasPoint ? feature.Longitude : null,
            TimeZone = feature.Timezone,
        };
    }

    /// <summary>Cloudflare's <c>XX</c> (unknown) and <c>T1</c> (Tor) are markers, not ISO 3166-1 countries.</summary>
    private static string? _CountryCode(string? country) =>
        country is null
        || string.Equals(country, "XX", StringComparison.OrdinalIgnoreCase)
        || string.Equals(country, "T1", StringComparison.OrdinalIgnoreCase)
            ? null
            : country.ToUpperInvariant();

    /// <summary>Adds only the autonomous system values, an allowlist, so no geographic value crosses over.</summary>
    private static IpLocation _AddNetwork(IpLocation? cloudflare, IpLocation located) =>
        (cloudflare ?? new IpLocation()) with
        {
            AutonomousSystemNumber = cloudflare?.AutonomousSystemNumber ?? located.AutonomousSystemNumber,
            AutonomousSystemOrganization =
                cloudflare?.AutonomousSystemOrganization ?? located.AutonomousSystemOrganization,
        };

    /// <summary>
    /// Keeps Cloudflare's values and fills the rest from the geolocator without mixing sub-country places. When
    /// Cloudflare supplied any place detail (subdivision, city, postal code, or coordinates), only country name,
    /// time zone, and autonomous system values come from the geolocator.
    /// </summary>
    private static IpLocation _Fill(IpLocation? cloudflare, IpLocation located)
    {
        if (cloudflare is null)
        {
            return located;
        }

        var keepCloudflarePlace = _HasPlace(cloudflare);

        return new IpLocation
        {
            CountryCode = cloudflare.CountryCode,
            CountryName = cloudflare.CountryName ?? located.CountryName,
            SubdivisionCode = keepCloudflarePlace ? cloudflare.SubdivisionCode : located.SubdivisionCode,
            SubdivisionName = keepCloudflarePlace ? cloudflare.SubdivisionName : located.SubdivisionName,
            City = keepCloudflarePlace ? cloudflare.City : located.City,
            PostalCode = keepCloudflarePlace ? cloudflare.PostalCode : located.PostalCode,
            // Coordinates and their accuracy describe one point, so they come from one source.
            Latitude = keepCloudflarePlace ? cloudflare.Latitude : located.Latitude,
            Longitude = keepCloudflarePlace ? cloudflare.Longitude : located.Longitude,
            AccuracyRadiusKilometers = keepCloudflarePlace
                ? cloudflare.AccuracyRadiusKilometers
                : located.AccuracyRadiusKilometers,
            TimeZone = cloudflare.TimeZone ?? located.TimeZone,
            AutonomousSystemNumber = cloudflare.AutonomousSystemNumber ?? located.AutonomousSystemNumber,
            AutonomousSystemOrganization =
                cloudflare.AutonomousSystemOrganization ?? located.AutonomousSystemOrganization,
        };
    }

    private static bool _HasPlace(IpLocation location) =>
        location.SubdivisionCode is not null
        || location.SubdivisionName is not null
        || location.City is not null
        || location.PostalCode is not null
        // _FromCloudflare always sets Latitude and Longitude together or leaves both null.
        || location.Latitude is not null;

    private static IpLocation? _NullIfEmpty(IpLocation? location) =>
        location
            is null
                or {
                    CountryCode: null,
                    CountryName: null,
                    SubdivisionCode: null,
                    SubdivisionName: null,
                    City: null,
                    PostalCode: null,
                    Latitude: null,
                    Longitude: null,
                    AccuracyRadiusKilometers: null,
                    TimeZone: null,
                    AutonomousSystemNumber: null,
                    AutonomousSystemOrganization: null,
                }
            ? null
            : location;

    private sealed record Resolved(
        HttpContext Context,
        ICloudflareRequestFeature? Feature,
        IPAddress? Address,
        IpLocation? Location
    );
}
