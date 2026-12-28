// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using Headless.FluentValidation;

namespace FluentValidation;

/// <summary>FluentValidation extension rules for IP address string properties.</summary>
public static class HeadlessNetworkValidators
{
#nullable disable // keep the builder nullability-agnostic: binds to nullable and non-nullable properties, preserving the caller's nullability
    extension<T>(IRuleBuilder<T, string> rule)
    {
        /// <summary>
        /// Validates that the value is a dotted-quad IPv4 address (for example <c>192.168.0.1</c>).
        /// Shorthand forms accepted by <see cref="IPAddress"/> (such as <c>"1"</c>) are rejected.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> Ipv4()
        {
            return rule.Must(_IsIpv4).WithErrorDescriptor(() => FluentValidatorErrors.InvalidIpv4());
        }

        /// <summary>
        /// Validates that the value is an IPv6 address (for example <c>2001:db8::1</c>).
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> Ipv6()
        {
            return rule.Must(_IsIpv6).WithErrorDescriptor(() => FluentValidatorErrors.InvalidIpv6());
        }

        /// <summary>
        /// Validates that the value is either an IPv4 or IPv6 address.
        /// Passes <see langword="null"/> through without failure.
        /// </summary>
        /// <returns>The rule builder options for chaining.</returns>
        public IRuleBuilderOptions<T, string> IpAddress()
        {
            return rule.Must(_IsIp).WithErrorDescriptor(() => FluentValidatorErrors.InvalidIp());
        }
    }

#nullable restore

    private static bool _IsIpv4(string? value)
    {
        return value is null || _IsIpv4Span(value.AsSpan());
    }

    private static bool _IsIpv4Span(ReadOnlySpan<char> remaining)
    {
        // Strict dotted-quad decimal octets (0..255, no leading zeros, no octal/hex, no whitespace):
        // IPAddress.TryParse accepts shorthand ("1"), octal ("010.0.0.1"), and hex ("0x7f.0.0.1") forms.
        var segments = 0;

        while (true)
        {
            var dot = remaining.IndexOf('.');
            var segment = dot >= 0 ? remaining[..dot] : remaining;

            if (
                segment.Length is 0 or > 3
                || (segment.Length > 1 && segment[0] == '0')
                || !_AreAllAsciiDigits(segment)
                || !byte.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            )
            {
                return false;
            }

            segments++;

            if (dot < 0)
            {
                return segments == 4;
            }

            if (segments == 4)
            {
                return false;
            }

            remaining = remaining[(dot + 1)..];
        }
    }

    private static bool _AreAllAsciiDigits(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsIpv6(string? value)
    {
        if (value is null)
        {
            return true;
        }

        // Reject surrounding whitespace and bracketed endpoint forms ("[::1]", "[::1]:8080") that IPAddress.TryParse accepts.
        if (
            value.Length == 0
            || value.AsSpan().Trim().Length != value.Length
            || value.Contains('[', StringComparison.Ordinal)
            || value.Contains(']', StringComparison.Ordinal)
        )
        {
            return false;
        }

        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        // Strip any zone ID ("%eth0.100", "%eth0:1") before checking for an embedded IPv4 tail.
        var addressPart = value.AsSpan();
        var zoneIndex = addressPart.IndexOf('%');

        if (zoneIndex >= 0)
        {
            addressPart = addressPart[..zoneIndex];
        }

        // For IPv4-mapped IPv6 literals (for example ::ffff:192.168.1.1), enforce canonical decimal octets on the tail.
        if (addressPart.Contains('.'))
        {
            var lastColon = addressPart.LastIndexOf(':');

            if (lastColon < 0)
            {
                return false;
            }

            return _IsIpv4Span(addressPart[(lastColon + 1)..]);
        }

        return true;
    }

    private static bool _IsIp(string? value)
    {
        return value is null || _IsIpv4(value) || _IsIpv6(value);
    }
}
