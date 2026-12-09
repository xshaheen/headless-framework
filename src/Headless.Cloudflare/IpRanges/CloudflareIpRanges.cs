// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using Headless.Checks;

namespace Headless.Cloudflare;

/// <summary>One immutable snapshot of the address ranges Cloudflare's edge connects to an origin from.</summary>
[PublicAPI]
public sealed class CloudflareIpRanges
{
    /// <summary>The IPv4 ranges.</summary>
    public required IReadOnlyList<IPNetwork> IPv4Networks { get; init; }

    /// <summary>The IPv6 ranges.</summary>
    public required IReadOnlyList<IPNetwork> IPv6Networks { get; init; }

    /// <summary>
    /// When the ranges were fetched from Cloudflare's API, or <see langword="null"/> for the snapshot compiled into
    /// the package.
    /// </summary>
    public DateTimeOffset? RefreshedAt { get; init; }

    /// <summary>
    /// Returns whether <paramref name="address"/> falls in one of the ranges. An IPv4 address mapped to IPv6
    /// (<c>::ffff:104.16.0.1</c>), as a dual-stack socket reports it, is checked as the IPv4 address it carries.
    /// </summary>
    /// <param name="address">The address to check, usually the connection's remote address.</param>
    /// <returns><see langword="true"/> when a range contains the address.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    public bool Contains(IPAddress address)
    {
        Argument.IsNotNull(address);

        // Unwrapping also keeps a mapped address away from IPNetwork.Contains on .NET 10, which can report it inside
        // an unrelated IPv6 network (2400:cb00::/32 "contains" ::ffff:0:0), so a spoofable IPv4 peer would pass.
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var networks = address.AddressFamily is AddressFamily.InterNetwork ? IPv4Networks : IPv6Networks;

        foreach (var network in networks)
        {
            if (network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }
}
