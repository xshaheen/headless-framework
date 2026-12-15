// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>
/// What Cloudflare said about the current request. <c>UseCloudflareProxy()</c> sets it on every request; read it with
/// <c>HttpContext.GetCloudflareRequest()</c> instead of the raw <c>CF-*</c> headers, which any client can send.
/// </summary>
/// <remarks>
/// Every property except <see cref="IsFromCloudflare"/> is <see langword="null"/> or <see langword="false"/> on a
/// request that is not verified. A verified request may still lack a value: Cloudflare sends the location headers only
/// when the zone's "Add visitor location headers" Managed Transform is on.
/// </remarks>
[PublicAPI]
public interface ICloudflareRequestFeature
{
    /// <summary>
    /// Whether the request came from a Cloudflare edge (or a trusted proxy) and carried a valid origin secret when one
    /// is required.
    /// </summary>
    bool IsFromCloudflare { get; }

    /// <summary>The Ray ID from <c>CF-Ray</c>, without the data center suffix, such as <c>8f1a2b3c4d5e6f70</c>.</summary>
    string? RayId { get; }

    /// <summary>The IATA code of the Cloudflare data center from the <c>CF-Ray</c> suffix, such as <c>LHR</c>.</summary>
    string? Colo { get; }

    /// <summary>
    /// The visitor's ISO 3166-1 alpha-2 country from <c>CF-IPCountry</c>. Cloudflare sends <c>XX</c> for an unknown
    /// country and <c>T1</c> for a Tor exit node.
    /// </summary>
    string? Country { get; }

    /// <summary>The visitor's city from <c>CF-IPCity</c>.</summary>
    string? City { get; }

    /// <summary>The visitor's region from <c>CF-Region</c>, such as <c>Texas</c>.</summary>
    string? Region { get; }

    /// <summary>The visitor's ISO 3166-2 region code from <c>CF-Region-Code</c>, such as <c>TX</c>.</summary>
    string? RegionCode { get; }

    /// <summary>The visitor's postal code from <c>CF-Postal-Code</c>.</summary>
    string? PostalCode { get; }

    /// <summary>
    /// The visitor's latitude from <c>CF-IPLatitude</c>; <see langword="null"/> when malformed or outside -90 to 90.
    /// </summary>
    double? Latitude { get; }

    /// <summary>
    /// The visitor's longitude from <c>CF-IPLongitude</c>; <see langword="null"/> when malformed or outside -180 to 180.
    /// </summary>
    double? Longitude { get; }

    /// <summary>The visitor's IANA time zone from <c>CF-Timezone</c>, such as <c>Europe/London</c>.</summary>
    string? Timezone { get; }

    /// <summary>Whether <c>CF-IPCountry</c> marks the visitor as a Tor exit node (<c>T1</c>).</summary>
    bool IsTorExitNode { get; }
}

internal sealed class CloudflareRequestFeature : ICloudflareRequestFeature
{
    public static readonly CloudflareRequestFeature Unverified = new();

    public bool IsFromCloudflare { get; init; }

    public string? RayId { get; init; }

    public string? Colo { get; init; }

    public string? Country { get; init; }

    public string? City { get; init; }

    public string? Region { get; init; }

    public string? RegionCode { get; init; }

    public string? PostalCode { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public string? Timezone { get; init; }

    public bool IsTorExitNode { get; init; }
}
