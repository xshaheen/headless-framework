// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IpGeolocation;

namespace Headless.Cloudflare;

/// <summary>When <see cref="ICloudflareIpLocation"/> also asks a registered <see cref="IIpGeolocator"/>.</summary>
/// <remarks>
/// Whatever the mode, the geolocator never supplies a geographic value for a Tor exit node (<c>CF-IPCountry: T1</c>):
/// only <see cref="IpLocation.AutonomousSystemNumber"/> and <see cref="IpLocation.AutonomousSystemOrganization"/> come
/// from it, because the exit relay's location is not the visitor's.
/// </remarks>
[PublicAPI]
public enum CloudflareGeolocationFallbackMode
{
    /// <summary>
    /// Read only the location a verified Cloudflare request carries; never call <see cref="IIpGeolocator"/>. A request
    /// that is not verified, or carries no location, has no location.
    /// </summary>
    CloudflareOnly = 0,

    /// <summary>
    /// Read the location a verified Cloudflare request carries, and call <see cref="IIpGeolocator"/> only when it
    /// carries none, or the request is not verified.
    /// </summary>
    FallbackWhenUnavailable = 1,

    /// <summary>
    /// Read the location a verified Cloudflare request carries, then enrich it from <see cref="IIpGeolocator"/>. When
    /// Cloudflare sent only a country (and optional time zone) matching the geolocator's country, the geolocator fills
    /// the remaining fields; when Cloudflare also sent sub-country place details (city, subdivision, postal code, or
    /// coordinates), the geolocator adds only country name, time zone, and autonomous system values so sub-country
    /// places are never mixed. When countries disagree, or Cloudflare sent a place without a country, only the
    /// autonomous system values are added. A request that is not verified gets the geolocator's location alone. The
    /// default.
    /// </summary>
    EnrichWithGeolocator = 2,
}
