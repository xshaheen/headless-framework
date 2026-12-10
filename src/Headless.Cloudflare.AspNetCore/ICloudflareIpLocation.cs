// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IpGeolocation;

namespace Headless.Cloudflare;

/// <summary>
/// The approximate location of the visitor that sent the current request, resolved from the verified Cloudflare
/// request headers and optionally enriched with a registered <see cref="IIpGeolocator"/>.
/// </summary>
/// <remarks>
/// <para>
/// Registered by <c>UseCloudflareGeolocation</c> alongside <c>UseCloudflareProxy</c>. Reads Cloudflare's location
/// headers only on requests verified by <c>app.UseCloudflareProxy()</c>, maps Cloudflare's <c>XX</c> and <c>T1</c>
/// markers, and combines them with a registered <see cref="IIpGeolocator"/> according to
/// <see cref="CloudflareGeolocationOptions.FallbackMode"/>.
/// </para>
/// <para>Implementations are scoped services and are not thread-safe; read <see cref="Current"/> on the request's own flow.</para>
/// </remarks>
[PublicAPI]
public interface ICloudflareIpLocation
{
    /// <summary>
    /// The visitor's location for the current request, or <see langword="null"/> outside an HTTP request, or when no
    /// source knows the visitor's location.
    /// </summary>
    IpLocation? Current { get; }
}
