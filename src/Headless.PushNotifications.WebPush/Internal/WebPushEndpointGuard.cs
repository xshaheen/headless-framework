// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Validates Web Push subscription endpoints and outbound TCP destinations against non-public, loopback,
/// link-local, and reserved network ranges so browser-supplied subscriptions cannot target internal hosts.
/// </summary>
internal static class WebPushEndpointGuard
{
    private static readonly IPNetwork[] _BlockedIPv4 =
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

    private static readonly IPNetwork[] _BlockedIPv6 =
    [
        // Covers ::/128 (unspecified), ::1/128 (loopback), and deprecated IPv4-compatible ::w.x.y.z addresses.
        IPNetwork.Parse("::/96"),
        // RFC 2765 IPv4-translated addresses (IPv4-mapped ::ffff:0:0/96 is unwrapped via IsIPv4MappedToIPv6 first).
        IPNetwork.Parse("::ffff:0:0:0/96"),
        IPNetwork.Parse("64:ff9b:1::/48"),
        IPNetwork.Parse("100::/64"),
        // RFC 4380 Teredo tunneling.
        IPNetwork.Parse("2001::/32"),
        // RFC 5180 benchmarking.
        IPNetwork.Parse("2001:2::/48"),
        // RFC 7343 ORCHIDv2.
        IPNetwork.Parse("2001:20::/28"),
        // RFC 3849 and RFC 9637 documentation ranges.
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("3fff::/20"),
        // RFC 9602 SRv6 segment identifiers.
        IPNetwork.Parse("5f00::/16"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("fec0::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    // RFC 6052 well-known NAT64 prefix (64:ff9b::/96): inspect the embedded trailing IPv4 address.
    private static readonly IPNetwork _Nat64WellKnownPrefix = IPNetwork.Parse("64:ff9b::/96");

    // RFC 3056 6to4 prefix (2002::/16): inspect the embedded IPv4 address in bytes 2..6.
    private static readonly IPNetwork _SixToFourPrefix = IPNetwork.Parse("2002::/16");

    /// <summary>
    /// Rejects <c>localhost</c> (including <c>*.localhost</c>, trailing-dot, and IDN-normalized forms) and non-public
    /// IP literals without echoing the endpoint host in the thrown exception message.
    /// </summary>
    public static void EnsureAllowedEndpoint(Uri endpointUri, string paramName)
    {
        _EnsureAllowedHost(endpointUri.IdnHost, paramName);

        if (!string.Equals(endpointUri.DnsSafeHost, endpointUri.IdnHost, StringComparison.Ordinal))
        {
            _EnsureAllowedHost(endpointUri.DnsSafeHost, paramName);
        }
    }

    private static void _EnsureAllowedHost(string host, string paramName)
    {
        if (IsBlockedHostName(host))
        {
            throw new ArgumentException("The Web Push subscription endpoint host must be a public address.", paramName);
        }

        if (IPAddress.TryParse(host, out var ipAddress) && IsBlockedAddress(ipAddress))
        {
            throw new ArgumentException("The Web Push subscription endpoint host must be a public address.", paramName);
        }
    }

    public static bool IsBlockedHostName(string host)
    {
        var normalized = host.TrimEnd('.');

        return string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return _IsBlockedIPv4(address.MapToIPv4());
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return _IsBlockedIPv4(address);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return _IsBlockedIPv6(address);
        }

        // Fail closed on unknown address families.
        return true;
    }

    /// <summary>
    /// <see cref="SocketsHttpHandler.ConnectCallback"/> that resolves DNS once, rejects the connection if any
    /// returned IP is non-public, and dials the validated <see cref="IPAddress"/> directly to prevent DNS rebinding.
    /// </summary>
    public static ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken
    )
    {
        return ConnectAsync(context.DnsEndPoint, _ResolveHostAsync, DialAsync, cancellationToken);
    }

    internal static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint endPoint,
        Func<string, CancellationToken, ValueTask<IPAddress[]>> resolveHostAsync,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> dialAsync,
        CancellationToken cancellationToken
    )
    {
        var host = endPoint.Host;

        if (IsBlockedHostName(host))
        {
            throw new WebPushEndpointBlockedException();
        }

        IPAddress[] addresses;

        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await resolveHostAsync(host, cancellationToken).ConfigureAwait(false);

            if (addresses.Length == 0)
            {
                throw new HttpRequestException(
                    HttpRequestError.NameResolutionError,
                    "The Web Push endpoint host did not resolve to any IP address."
                );
            }
        }

        // Reject if any returned address is non-public before opening any socket so mixed DNS records cannot probe
        // internal hosts or bypass validation through address fallback.
        foreach (var address in addresses)
        {
            if (IsBlockedAddress(address))
            {
                throw new WebPushEndpointBlockedException();
            }
        }

        Exception? lastError = null;

        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await dialAsync(address, endPoint.Port, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (lastError is not null)
        {
            ExceptionDispatchInfo.Throw(lastError);
        }

        throw new HttpRequestException(HttpRequestError.ConnectionError, "Unable to connect to the Web Push endpoint.");
    }

    internal static WebPushEndpointBlockedException? FindBlockedException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WebPushEndpointBlockedException blocked)
            {
                return blocked;
            }
        }

        return null;
    }

    private static async ValueTask<IPAddress[]> _ResolveHostAsync(string host, CancellationToken cancellationToken)
    {
        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<Stream> DialAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
#pragma warning disable CA2000 // False positive: socket ownership transfers to NetworkStream (ownsSocket: true); every fault path disposes it.
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000

        try
        {
            await socket.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();

            throw;
        }
    }

    private static bool _IsBlockedIPv4(IPAddress address)
    {
        foreach (var network in _BlockedIPv4)
        {
            if (network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsBlockedIPv6(IPAddress address)
    {
        // Strip any IPv6 zone/scope id before network matching.
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        var normalized = address.ScopeId != 0 ? new IPAddress(bytes) : address;

        if (_Nat64WellKnownPrefix.Contains(normalized))
        {
            return _IsBlockedIPv4(new IPAddress(bytes[12..16]));
        }

        if (_SixToFourPrefix.Contains(normalized))
        {
            return _IsBlockedIPv4(new IPAddress(bytes[2..6]));
        }

        foreach (var network in _BlockedIPv6)
        {
            if (network.Contains(normalized))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Thrown when a Web Push outbound connection target is a blocked host or resolves to a non-public, loopback,
/// link-local, or reserved IP. Never carries the endpoint hostname, URI, or IP address.
/// </summary>
#pragma warning disable CA1064 // Internal transport sentinel exception; caught inside WebPushNotificationService and never exposed publicly.
internal sealed class WebPushEndpointBlockedException()
    : Exception("The Web Push subscription endpoint is not a public destination.");
#pragma warning restore CA1064
