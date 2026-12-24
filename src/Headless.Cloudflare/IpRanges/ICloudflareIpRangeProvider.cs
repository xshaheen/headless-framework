// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;

namespace Headless.Cloudflare;

/// <summary>
/// Tells a Cloudflare edge address from any other. Serves the ranges compiled into the package from the first call,
/// with no network call, and the latest refreshed ranges once a background refresh succeeds.
/// </summary>
[PublicAPI]
public interface ICloudflareIpRangeProvider
{
    /// <summary>The ranges in use now. A refresh replaces the whole snapshot at once, never part of it.</summary>
    CloudflareIpRanges Current { get; }

    /// <summary>
    /// Returns whether <paramref name="address"/> belongs to Cloudflare's edge. An IPv4 address mapped to IPv6 is
    /// checked as the IPv4 address it carries.
    /// </summary>
    /// <param name="address">The address to check, usually the connection's remote address.</param>
    /// <returns><see langword="true"/> when the current ranges contain the address.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    bool IsCloudflareIp(IPAddress address);
}
