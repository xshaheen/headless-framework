// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Headless.Messaging.Internal;

/// <summary>
/// The <c>server.address</c> and <c>server.port</c> values derived from a <see cref="BrokerAddress.Endpoint"/>.
/// </summary>
/// <param name="Address">The host name or IP of the first broker in the endpoint, or <see langword="null"/>.</param>
/// <param name="Port">The port of that broker, or <see langword="null"/> when the endpoint names none.</param>
internal readonly record struct MessagingServerEndpoint(string? Address, int? Port)
{
    // Endpoints come from transport configuration, so a host sees a handful of distinct values. Caching the parse
    // keeps every publish and receive measurement from re-slicing the same string.
    private static readonly ConcurrentDictionary<string, MessagingServerEndpoint> _Cache = new(StringComparer.Ordinal);

    public static MessagingServerEndpoint From(BrokerAddress broker)
    {
        var endpoint = broker.Endpoint;

        return string.IsNullOrEmpty(endpoint) ? default : _Cache.GetOrAdd(endpoint, static e => _Parse(e));
    }

    private static MessagingServerEndpoint _Parse(string endpoint)
    {
        // A multi-broker endpoint (Kafka bootstrap servers, NATS seeds) is reported by its first entry: the attribute
        // holds one server, and the first configured broker is the one an operator recognises.
        var commaIndex = endpoint.IndexOf(',', StringComparison.Ordinal);
        var first = (commaIndex < 0 ? endpoint : endpoint[..commaIndex]).Trim();

        if (first.Length == 0)
        {
            return default;
        }

        if (
            first.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(first, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.DnsSafeHost)
        )
        {
            return new MessagingServerEndpoint(uri.DnsSafeHost, uri.IsDefaultPort || uri.Port < 0 ? null : uri.Port);
        }

        if (first[0] == '[')
        {
            var closeBracket = first.IndexOf(']', StringComparison.Ordinal);

            if (closeBracket <= 1)
            {
                return default;
            }

            var address = first[1..closeBracket];
            var rest = first.AsSpan(closeBracket + 1);
            int? bracketedPort = rest.Length > 1 && rest[0] == ':' ? _ParsePort(rest[1..]) : null;

            return new MessagingServerEndpoint(address, bracketedPort);
        }

        var separatorIndex = first.IndexOf(':', StringComparison.Ordinal);

        if (separatorIndex < 0)
        {
            return new MessagingServerEndpoint(first, Port: null);
        }

        // An unbracketed literal with more than one colon is an IPv6 address (for example "::1" or "::1:5672"),
        // never host:port, so keep the whole literal as the address without stripping a port.
        if (first.AsSpan(separatorIndex + 1).Contains(':'))
        {
            return new MessagingServerEndpoint(first, Port: null);
        }

        var port = _ParsePort(first.AsSpan(separatorIndex + 1));

        return new MessagingServerEndpoint(first[..separatorIndex], port);
    }

    private static int? _ParsePort(ReadOnlySpan<char> portSpan)
    {
        return
            int.TryParse(portSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed is > 0 and <= 65535
            ? parsed
            : null;
    }
}
