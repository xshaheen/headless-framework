// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Messaging.Internal;

/// <summary>The claim-check reference a <see cref="Headers.ClaimCheck"/> header carries.</summary>
/// <param name="Location">The opaque location the claim check returned when it stored the body.</param>
/// <param name="Length">The body's length in bytes.</param>
/// <param name="Sha256">The body's SHA-256, as lowercase hex.</param>
internal readonly record struct ClaimCheckReference(string Location, long Length, string Sha256)
{
    private const string _Version = "v1";
    private const string _LengthKey = "length=";
    private const string _Sha256Key = "sha256=";
    private const string _LocationKey = "location=";
    private const int _Sha256HexLength = 64;

    /// <summary>Formats the header value. The location goes last, so it may contain the separator.</summary>
    public string Format()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{_Version};{_LengthKey}{Length};{_Sha256Key}{Sha256};{_LocationKey}{Location}"
        );
    }

    public static bool TryParse(string? value, out ClaimCheckReference reference)
    {
        reference = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var parts = value.Split(';', 4);
        if (
            parts.Length != 4
            || !string.Equals(parts[0], _Version, StringComparison.Ordinal)
            || !parts[1].StartsWith(_LengthKey, StringComparison.Ordinal)
            || !parts[2].StartsWith(_Sha256Key, StringComparison.Ordinal)
            || !parts[3].StartsWith(_LocationKey, StringComparison.Ordinal)
        )
        {
            return false;
        }

        if (
            !long.TryParse(
                parts[1].AsSpan(_LengthKey.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var length
            )
        )
        {
            return false;
        }

        var sha256 = parts[2][_Sha256Key.Length..];
        var location = parts[3][_LocationKey.Length..];
        if (sha256.Length != _Sha256HexLength || !_IsLowerHex(sha256) || location.Length == 0)
        {
            return false;
        }

        reference = new ClaimCheckReference(location, length, sha256);
        return true;
    }

    private static bool _IsLowerHex(string value)
    {
        foreach (var c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}
