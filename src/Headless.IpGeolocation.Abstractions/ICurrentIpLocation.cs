// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.IpGeolocation;

/// <summary>The approximate location of the client that sent the current request.</summary>
/// <remarks>
/// <para>
/// Where <see cref="IIpGeolocator"/> looks up any address you pass it, this contract answers for the request being
/// served: an implementation decides which client address to trust and which source to read, such as a CDN's verified
/// location headers, a local database, or both. Inject it into request-scoped code instead of reading the client
/// address and calling <see cref="IIpGeolocator.Locate"/> yourself.
/// </para>
/// <para>Implementations are scoped services and are not thread-safe; read <see cref="Current"/> on the request's own flow.</para>
/// </remarks>
[PublicAPI]
public interface ICurrentIpLocation
{
    /// <summary>
    /// The location of the current request's client, or <see langword="null"/> outside an HTTP request, or when no
    /// source knows the client's location.
    /// </summary>
    IpLocation? Current { get; }
}
