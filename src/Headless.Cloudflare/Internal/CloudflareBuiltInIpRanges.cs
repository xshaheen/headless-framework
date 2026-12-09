// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;

namespace Headless.Cloudflare;

/// <summary>
/// Cloudflare's published edge ranges (https://www.cloudflare.com/ips-v4 and /ips-v6, matching
/// <c>/client/v4/ips</c>), compiled in so a host can tell Cloudflare traffic apart from its first request without a
/// network call. Cloudflare changes these rarely; a host that must follow a change before the next package release
/// opts into the background refresh.
/// </summary>
internal static class CloudflareBuiltInIpRanges
{
    internal static readonly string[] IPv4 =
    [
        "173.245.48.0/20",
        "103.21.244.0/22",
        "103.22.200.0/22",
        "103.31.4.0/22",
        "141.101.64.0/18",
        "108.162.192.0/18",
        "190.93.240.0/20",
        "188.114.96.0/20",
        "197.234.240.0/22",
        "198.41.128.0/17",
        "162.158.0.0/15",
        "104.16.0.0/13",
        "104.24.0.0/14",
        "172.64.0.0/13",
        "131.0.72.0/22",
    ];

    internal static readonly string[] IPv6 =
    [
        "2400:cb00::/32",
        "2606:4700::/32",
        "2803:f800::/32",
        "2405:b500::/32",
        "2405:8100::/32",
        "2a06:98c0::/29",
        "2c0f:f248::/32",
    ];

    internal static readonly CloudflareIpRanges Snapshot = new()
    {
        IPv4Networks = Array.AsReadOnly(Array.ConvertAll(IPv4, static cidr => IPNetwork.Parse(cidr))),
        IPv6Networks = Array.AsReadOnly(Array.ConvertAll(IPv6, static cidr => IPNetwork.Parse(cidr))),
    };
}
