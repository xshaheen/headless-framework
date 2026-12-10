// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IpGeolocation;

namespace Headless.Cloudflare;

/// <summary>When <see cref="ICurrentIpLocation"/> also asks a registered <see cref="IIpGeolocator"/>.</summary>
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
    /// Read the location a verified Cloudflare request carries, then fill each value Cloudflare left empty from
    /// <see cref="IIpGeolocator"/>, such as the autonomous system. When Cloudflare and the geolocator name different
    /// countries, only the autonomous system values are filled, so the location never mixes two countries. A request
    /// that is not verified gets the geolocator's location alone. The default.
    /// </summary>
    EnrichWithGeolocator = 2,
}
