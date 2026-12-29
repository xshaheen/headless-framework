// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Headless.Checks;

namespace Headless.Authentication;

/// <summary>
/// RFC 6238 time-based one-time password (TOTP) primitives and recovery-code utilities: HMAC-SHA1, 6 digits,
/// 30-second time steps, unpadded RFC 4648 Base32 secrets, constant-time drift verification, and subject-bound
/// SHA-256 recovery-code digests.
/// </summary>
public static class TotpAlgorithm
{
    /// <summary>Number of decimal digits produced per TOTP code (6).</summary>
    public const int Digits = 6;

    /// <summary>Duration of each TOTP time step (30 seconds).</summary>
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(30);

    internal const int MaxAllowedDriftSteps = 3;

    // 160 bits matches the HMAC-SHA1 block size recommended by RFC 4226 / RFC 6238 and standard authenticator apps.
    private const int _KeyBytes = 20;

    // Unambiguous 32-character alphabet (no 0/O or 1/I) so printed recovery codes are typed accurately; 16 chars = 80 bits.
    private const string _RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string _Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Generates a cryptographically random 160-bit shared secret encoded as unpadded RFC 4648 Base32.</summary>
    public static string NewSharedKey() => _EncodeBase32(RandomNumberGenerator.GetBytes(_KeyBytes));

    /// <summary>Computes the 6-digit RFC 6238 TOTP code for <paramref name="sharedKey"/> at <paramref name="at"/>.</summary>
    public static string ComputeCode(string sharedKey, DateTimeOffset at)
    {
        Argument.IsNotNullOrWhiteSpace(sharedKey);

        var key = _DecodeBase32(sharedKey);

        try
        {
            return _Compute(key, GetTimeStep(at));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Verifies <paramref name="code"/> against <paramref name="sharedKey"/> across
    /// <c>[-<paramref name="allowedDriftSteps"/>, +<paramref name="allowedDriftSteps"/>]</c> in constant time.
    /// Returns the matching time step (highest on rare collision), or <see langword="null"/> when no step matches.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="allowedDriftSteps"/> is outside 0–3.</exception>
    public static long? Verify(string sharedKey, string code, DateTimeOffset now, int allowedDriftSteps = 1)
    {
        Argument.IsNotNullOrWhiteSpace(sharedKey);
        Argument.IsPositiveOrZero(allowedDriftSteps);
        Argument.IsLessThanOrEqualTo(allowedDriftSteps, MaxAllowedDriftSteps);

        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var normalized = NormalizeCode(code);

        if (normalized.Length != Digits)
        {
            return null;
        }

        foreach (var ch in normalized)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return null;
            }
        }

        var key = _DecodeBase32(sharedKey);

        try
        {
            Span<byte> presented = stackalloc byte[Digits];
            Encoding.ASCII.GetBytes(normalized, presented);

            Span<byte> expected = stackalloc byte[Digits];
            var currentStep = GetTimeStep(now);
            long? matchedStep = null;

            // Evaluate every candidate step in constant time so response timing never leaks which drift offset matched.
            for (var drift = -allowedDriftSteps; drift <= allowedDriftSteps; drift++)
            {
                var candidate = _Compute(key, currentStep + drift);
                Encoding.ASCII.GetBytes(candidate, expected);

                if (CryptographicOperations.FixedTimeEquals(expected, presented))
                {
                    matchedStep = currentStep + drift;
                }
            }

            return matchedStep;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Computes the RFC 6238 30-second time step index for <paramref name="at"/>.</summary>
    public static long GetTimeStep(DateTimeOffset at) => at.ToUnixTimeSeconds() / (long)Step.TotalSeconds;

    /// <summary>Strips whitespace and hyphens from a user-entered TOTP code.</summary>
    public static string NormalizeCode(string code)
    {
        Argument.IsNotNull(code);

        return string.Concat(code.Where(static c => !char.IsWhiteSpace(c) && c != '-'));
    }

    /// <summary>Builds a standard <c>otpauth://totp/...</c> provisioning URI compatible with authenticator apps.</summary>
    public static string BuildProvisioningUri(string issuer, string accountLabel, string sharedKey)
    {
        Argument.IsNotNullOrWhiteSpace(issuer);
        Argument.IsNotNullOrWhiteSpace(accountLabel);
        Argument.IsNotNullOrWhiteSpace(sharedKey);

        var escapedIssuer = Uri.EscapeDataString(issuer);
        var escapedAccount = Uri.EscapeDataString(accountLabel);
        var escapedSecret = Uri.EscapeDataString(sharedKey);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"otpauth://totp/{escapedIssuer}:{escapedAccount}?secret={escapedSecret}&issuer={escapedIssuer}&algorithm=SHA1&digits={Digits}&period={(int)Step.TotalSeconds}"
        );
    }

    /// <summary>Generates <paramref name="count"/> unique, formatted plaintext recovery codes.</summary>
    public static IReadOnlyList<string> GenerateRecoveryCodes(int count = 10, int length = 16, int groupLength = 4)
    {
        Argument.IsPositive(count);
        Argument.IsGreaterThanOrEqualTo(length, 12);
        Argument.IsPositive(groupLength);

        var codes = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (codes.Count < count)
        {
            var raw = RandomNumberGenerator.GetString(_RecoveryAlphabet, length);

            if (!seen.Add(raw))
            {
                continue;
            }

            codes.Add(string.Join('-', raw.Chunk(groupLength).Select(static group => new string(group))));
        }

        return codes;
    }

    /// <summary>
    /// Computes the subject-bound SHA-256 digest of a recovery code, ignoring case, whitespace, and hyphens.
    /// Length-prefixing <paramref name="subjectId"/> eliminates delimiter ambiguity across subject identifiers.
    /// </summary>
    public static byte[] HashRecoveryCode(string subjectId, string recoveryCode)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(recoveryCode);

        var normalized = string.Concat(
            recoveryCode.Where(static c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToUpperInvariant)
        );
        var input = string.Create(CultureInfo.InvariantCulture, $"{subjectId.Length}:{subjectId}:{normalized}");

        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }

    private static string _Compute(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
#pragma warning disable CA5350 // RFC 6238 authenticator apps compute HMAC-SHA1; stronger hashes do not match standard apps.
        HMACSHA1.HashData(key, counter, hash);
#pragma warning restore CA5350

        var offset = hash[^1] & 0x0F;
        var value = (BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF) % 1_000_000;

        return value.ToString("D6", CultureInfo.InvariantCulture);
    }

    private static string _EncodeBase32(ReadOnlySpan<byte> data)
    {
        var builder = new StringBuilder(((data.Length * 8) + 4) / 5);
        var buffer = 0;
        var bits = 0;

        foreach (var b in data)
        {
            buffer = ((buffer << 8) | b) & 0xFFFF;
            bits += 8;

            while (bits >= 5)
            {
                builder.Append(_Base32Alphabet[(buffer >> (bits - 5)) & 0x1F]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            builder.Append(_Base32Alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return builder.ToString();
    }

    private static byte[] _DecodeBase32(string text)
    {
        var output = new List<byte>(text.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;

        foreach (var c in text)
        {
            if (c is '=' or ' ' or '-')
            {
                continue;
            }

            var index = _Base32Alphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);

            if (index < 0)
            {
                throw new FormatException("The TOTP shared key is not valid RFC 4648 Base32.");
            }

            buffer = ((buffer << 5) | index) & 0xFFFF;
            bits += 5;

            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }

        if (output.Count == 0)
        {
            throw new FormatException("The TOTP shared key is not valid RFC 4648 Base32.");
        }

        return [.. output];
    }
}
