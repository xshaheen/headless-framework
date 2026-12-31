// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Checks;

namespace Headless.Messaging.Transport;

/// <summary>
/// Helpers that translate framework message names into broker-native identifiers so subject, queue, and group names
/// behave consistently across providers.
/// </summary>
public static partial class TransportNaming
{
    [GeneratedRegex(
        "[\\>\\.\\ \\*]",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: Timeout.Infinite
    )]
    private static partial Regex _NormalizeRegex { get; }

    /// <summary>
    /// Replaces characters that brokers disallow in subject/queue/group names (<c>&gt;</c>, <c>.</c>, space, <c>*</c>)
    /// with underscores. Returns the input unchanged when it contains none of them.
    /// </summary>
    /// <param name="name">The name to normalize.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static string Normalize(string name)
    {
        Argument.IsNotNull(name);

        if (name.Length == 0)
        {
            return name;
        }

        return _NormalizeRegex.IsMatch(name) ? _NormalizeRegex.Replace(name, "_") : name;
    }

    /// <summary>
    /// Normalizes a broker identity and appends a stable discriminator when normalization changes it.
    /// </summary>
    /// <param name="name">The broker identity to normalize.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static string NormalizeDistinct(string name)
    {
        Argument.IsNotNull(name);

        var normalized = Normalize(name);
        if (string.Equals(name, normalized, StringComparison.Ordinal))
        {
            return normalized;
        }

        return $"{normalized}_{name.ToSha256()[..12]}";
    }
}
