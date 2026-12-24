// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;

namespace Headless.Authentication.Internal;

/// <summary>
/// Derives and verifies counter-based refresh tokens using per-session salt, generation counter, key id, and a
/// server-side HMAC pepper: <c>rt1.{sessionId:N}.{generation}.{keyId}.{macBase64Url}</c>.
/// </summary>
internal static class RefreshTokenProtector
{
    private const string _VersionPrefix = "rt1";
    private const int _MacLengthBytes = 32;

    internal readonly record struct ParsedRefreshToken(Guid SessionId, long Generation, string KeyId, byte[] Mac);

    public static string Protect(
        SecretKeyRing keyRing,
        ReadOnlySpan<byte> sessionSalt,
        Guid sessionId,
        long generation,
        string keyId
    )
    {
        var input = SecretKeyRing.BuildRefreshTokenInput(sessionSalt, sessionId, generation, keyId);
        var mac = keyRing.ComputeHmacSha256(keyId, input);
        var macText = Base64Url.EncodeToString(mac);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{_VersionPrefix}.{sessionId:N}.{generation}.{keyId}.{macText}"
        );
    }

    public static bool TryParse(string? token, out ParsedRefreshToken parsed)
    {
        parsed = default;

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Split('.');

        if (parts.Length != 5)
        {
            return false;
        }

        if (!string.Equals(parts[0], _VersionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!Guid.TryParseExact(parts[1], "N", out var sessionId) || sessionId == Guid.Empty)
        {
            return false;
        }

        if (
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation < 1
        )
        {
            return false;
        }

        var keyId = parts[3];

        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > SessionFieldLimits.KeyIdMaxLength)
        {
            return false;
        }

        byte[] mac;

        try
        {
            mac = Base64Url.DecodeFromChars(parts[4]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (mac.Length != _MacLengthBytes)
        {
            return false;
        }

        parsed = new ParsedRefreshToken(sessionId, generation, keyId, mac);
        return true;
    }

    public static bool Verify(SecretKeyRing keyRing, ReadOnlySpan<byte> sessionSalt, in ParsedRefreshToken parsed)
    {
        var input = SecretKeyRing.BuildRefreshTokenInput(
            sessionSalt,
            parsed.SessionId,
            parsed.Generation,
            parsed.KeyId
        );

        if (!keyRing.TryComputeHmacSha256(parsed.KeyId, input, out var expected))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expected, parsed.Mac);
    }
}
