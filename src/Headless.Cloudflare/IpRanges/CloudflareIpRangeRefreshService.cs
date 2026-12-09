// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Cloudflare;

/// <summary>
/// Replaces the compiled-in Cloudflare IP ranges with the list Cloudflare publishes, on
/// <see cref="CloudflareIpRangeOptions.RefreshInterval"/>, when <see cref="CloudflareIpRangeOptions.EnableBackgroundRefresh"/>
/// is on. A response that fails any check is dropped whole and the current ranges stay.
/// </summary>
internal sealed class CloudflareIpRangeRefreshService(
    CloudflareIpRangeProvider provider,
    IHttpClientFactory httpClientFactory,
    IOptions<CloudflareIpRangeOptions> options,
    TimeProvider timeProvider,
    ILogger<CloudflareIpRangeRefreshService> logger
) : BackgroundService
{
    // Cloudflare publishes about 20 networks, about 50 with the JD Cloud ones. The cap only stops a response that
    // would make every forwarded-header check scan an unbounded list.
    internal const int MaxNetworkCount = 4096;

    private const int _MinIPv4PrefixLength = 8;
    private const int _MinIPv6PrefixLength = 16;

    // Ranges no CDN edge can own: a refresh that lists one would make a private or spoofable address trusted.
    private static readonly IPNetwork[] _ReservedIPv4 =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
    ];

    private static readonly IPNetwork[] _ReservedIPv6 =
    [
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("::ffff:0:0/96"),
        IPNetwork.Parse("100::/64"),
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    private readonly CloudflareIpRangeOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableBackgroundRefresh)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var refreshed = await RefreshOnceAsync(stoppingToken).ConfigureAwait(false);
                var delay = refreshed ? _options.RefreshInterval : _options.RetryDelay;

                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    /// <summary>Fetches the published ranges once and swaps them in when they pass every check.</summary>
    /// <returns><see langword="true"/> when the ranges were replaced.</returns>
    internal async Task<bool> RefreshOnceAsync(CancellationToken cancellationToken)
    {
        CloudflareIpsEnvelope? envelope;

        try
        {
            var client = httpClientFactory.CreateClient(CloudflareDefaults.IpRangesHttpClientName);
            var path = _options.IncludeJdCloudRanges ? "ips?networks=jdcloud" : "ips";

            using var response = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogIpRangesRejected(
                    string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)response.StatusCode}"),
                    _options.RetryDelay
                );

                return false;
            }

            envelope = await response
                .Content.ReadFromJsonAsync(
                    CloudflareJsonSerializerContext.Default.CloudflareIpsEnvelope,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A loop boundary: any failed fetch (network, timeout, oversized or malformed body) keeps the current ranges and must not end the host.
        catch (Exception e)
#pragma warning restore CA1031
        {
            logger.LogIpRangesRefreshFailed(e, _options.RetryDelay);

            return false;
        }

        if (
            !TryCreateRanges(
                envelope,
                _options.IncludeJdCloudRanges,
                timeProvider.GetUtcNow(),
                out var ranges,
                out var reason
            )
        )
        {
            logger.LogIpRangesRejected(reason, _options.RetryDelay);

            return false;
        }

        provider.Update(ranges);
        logger.LogIpRangesRefreshed(ranges.IPv4Networks.Count, ranges.IPv6Networks.Count);

        return true;
    }

    /// <summary>Checks a <c>/ips</c> response and builds the ranges it lists.</summary>
    /// <returns><see langword="true"/> when every entry passed; otherwise <paramref name="reason"/> names the first failure.</returns>
    internal static bool TryCreateRanges(
        CloudflareIpsEnvelope? envelope,
        bool includeJdCloudRanges,
        DateTimeOffset refreshedAt,
        [NotNullWhen(true)] out CloudflareIpRanges? ranges,
        out string reason
    )
    {
        ranges = null;

        if (envelope is not { Success: true, Result: { } result })
        {
            reason = "the response did not report success";

            return false;
        }

        if (result.Ipv4Cidrs is not { Count: > 0 } || result.Ipv6Cidrs is not { Count: > 0 })
        {
            reason = "the response listed no IPv4 or no IPv6 networks";

            return false;
        }

        var jdCloud = includeJdCloudRanges ? result.JdCloudCidrs ?? [] : [];

        if (result.Ipv4Cidrs.Count + result.Ipv6Cidrs.Count + jdCloud.Count > MaxNetworkCount)
        {
            reason = $"the response listed more than {MaxNetworkCount} networks";

            return false;
        }

        var ipv4 = new List<IPNetwork>(result.Ipv4Cidrs.Count);
        var ipv6 = new List<IPNetwork>(result.Ipv6Cidrs.Count);

        if (
            !_TryAddAll(result.Ipv4Cidrs, AddressFamily.InterNetwork, ipv4, ipv6, out reason)
            || !_TryAddAll(result.Ipv6Cidrs, AddressFamily.InterNetworkV6, ipv4, ipv6, out reason)
            || !_TryAddAll(jdCloud, requiredFamily: null, ipv4, ipv6, out reason)
        )
        {
            return false;
        }

        ranges = new CloudflareIpRanges
        {
            IPv4Networks = ipv4.AsReadOnly(),
            IPv6Networks = ipv6.AsReadOnly(),
            RefreshedAt = refreshedAt,
        };
        reason = string.Empty;

        return true;
    }

    private static bool _TryAddAll(
        List<string> cidrs,
        AddressFamily? requiredFamily,
        List<IPNetwork> ipv4,
        List<IPNetwork> ipv6,
        out string reason
    )
    {
        foreach (var cidr in cidrs)
        {
            if (!IPNetwork.TryParse(cidr, out var network))
            {
                reason = "an entry is not a network in CIDR notation";

                return false;
            }

            // .NET 10 masks host bits away and accepts 104.16.0.1/13 as 104.16.0.0/13; a published range with host
            // bits set is malformed, so the address part must already be the network address.
            var slash = cidr.IndexOf('/', StringComparison.Ordinal);

            if (!IPAddress.TryParse(cidr.AsSpan(0, slash), out var address) || !address.Equals(network.BaseAddress))
            {
                reason = $"the network {cidr} has host bits set";

                return false;
            }

            var family = network.BaseAddress.AddressFamily;

            if (requiredFamily is { } required && family != required)
            {
                reason = $"the {_FamilyName(required)} list holds a {_FamilyName(family)} network";

                return false;
            }

            var isIPv4 = family == AddressFamily.InterNetwork;
            var minPrefix = isIPv4 ? _MinIPv4PrefixLength : _MinIPv6PrefixLength;

            if (network.PrefixLength < minPrefix)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"the network {cidr} is wider than /{minPrefix}");

                return false;
            }

            foreach (var reserved in isIPv4 ? _ReservedIPv4 : _ReservedIPv6)
            {
                if (_Overlaps(network, reserved))
                {
                    reason = string.Create(
                        CultureInfo.InvariantCulture,
                        $"the network {cidr} overlaps the reserved range {reserved}"
                    );

                    return false;
                }
            }

            (isIPv4 ? ipv4 : ipv6).Add(network);
        }

        reason = string.Empty;

        return true;
    }

    // Two CIDR blocks of one family overlap exactly when their addresses agree on the shorter prefix. Compared on the
    // bytes because IPNetwork.Contains on .NET 10 misreads IPv4-mapped addresses: 2400:cb00::/32 reports that it
    // contains ::ffff:0:0, and ::ffff:0:0/96 reports that it does not contain ::ffff:104.16.0.0.
    private static bool _Overlaps(IPNetwork first, IPNetwork second)
    {
        Span<byte> a = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];

        if (
            !first.BaseAddress.TryWriteBytes(a, out var length)
            || !second.BaseAddress.TryWriteBytes(b, out var otherLength)
            || length != otherLength
        )
        {
            return false;
        }

        var bits = Math.Min(first.PrefixLength, second.PrefixLength);
        var wholeBytes = bits / 8;

        if (!a[..wholeBytes].SequenceEqual(b[..wholeBytes]))
        {
            return false;
        }

        var remainingBits = bits % 8;

        if (remainingBits == 0)
        {
            return true;
        }

        var mask = (byte)(0xFF << (8 - remainingBits));

        return (a[wholeBytes] & mask) == (b[wholeBytes] & mask);
    }

    private static string _FamilyName(AddressFamily family) => family == AddressFamily.InterNetwork ? "IPv4" : "IPv6";
}
