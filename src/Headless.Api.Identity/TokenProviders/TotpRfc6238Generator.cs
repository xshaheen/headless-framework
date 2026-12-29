// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Headless.Checks;

namespace Headless.Api.Identity;

/// <summary>
/// Generates and validates RFC 6238 TOTP codes using HMAC-SHA1, HMAC-SHA256, or HMAC-SHA512.
/// </summary>
/// <param name="timeProvider">The time provider used to obtain the current UTC time for step calculation.</param>
public sealed class TotpRfc6238Generator(TimeProvider timeProvider)
{
    internal const int MaxVariance = 3;
    private const int _StackallocThreshold = 256;

    private static readonly UTF8Encoding _Encoding = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    /// <summary>Generates a 6-digit TOTP code for the current time step.</summary>
    /// <param name="securityToken">The HMAC key (user's security token bytes).</param>
    /// <param name="timestep">Duration of each time step (e.g. 3 minutes). Must be positive.</param>
    /// <param name="modifier">Optional UTF-8 modifier string appended to the time-step bytes before hashing.</param>
    /// <param name="hashMode">HMAC algorithm to use. Defaults to <see cref="TotpHashMode.Sha1"/>.</param>
    /// <returns>A 6-digit integer TOTP code (0–999999).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="securityToken"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timestep"/> is not positive.</exception>
    /// <exception cref="InvalidEnumArgumentException"><paramref name="hashMode"/> is not a defined <see cref="TotpHashMode"/> value.</exception>
    /// <exception cref="InvalidOperationException">The time provider returned a timestamp earlier than the Unix epoch (1970-01-01T00:00:00Z).</exception>
    public int GenerateCode(
        byte[] securityToken,
        TimeSpan timestep,
        string? modifier = null,
        TotpHashMode hashMode = TotpHashMode.Sha1
    )
    {
        Argument.IsNotNull(securityToken);
        Argument.IsPositive(timestep);
        Argument.IsInEnum(hashMode);

        var modifierBytes = modifier is not null ? _Encoding.GetBytes(modifier) : null;

        return _ComputeTotp(securityToken, _GetCurrentTimeStepNumber(timestep), modifierBytes, hashMode);
    }

    /// <summary>
    /// Validates a TOTP <paramref name="code"/> against the current time step, accepting codes
    /// within ±<paramref name="variance"/> steps of the current step.
    /// </summary>
    /// <remarks>
    /// The result does not say which step matched, so it cannot stop a second use of the same code. Call
    /// <see cref="FindMatchingTimeStep"/> when the caller refuses a step it already accepted.
    /// </remarks>
    /// <param name="securityToken">The HMAC key (user's security token bytes).</param>
    /// <param name="code">The 6-digit TOTP code to validate.</param>
    /// <param name="timestep">Duration of each time step. Must be positive.</param>
    /// <param name="variance">
    /// Number of adjacent steps (before and after) to accept. Defaults to 2.
    /// Must be between 0 and 3.
    /// </param>
    /// <param name="modifier">Optional UTF-8 modifier string used during code generation.</param>
    /// <param name="hashMode">HMAC algorithm used during code generation.</param>
    /// <returns><see langword="true"/> if <paramref name="code"/> matches any step in the acceptance window.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="securityToken"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timestep"/> is not positive, or <paramref name="variance"/> is outside 0–3.
    /// </exception>
    /// <exception cref="InvalidEnumArgumentException"><paramref name="hashMode"/> is not a defined <see cref="TotpHashMode"/> value.</exception>
    /// <exception cref="InvalidOperationException">The time provider returned a timestamp earlier than the Unix epoch (1970-01-01T00:00:00Z).</exception>
    public bool ValidateCode(
        byte[] securityToken,
        int code,
        TimeSpan timestep,
        int variance = 2,
        string? modifier = null,
        TotpHashMode hashMode = TotpHashMode.Sha1
    )
    {
        return FindMatchingTimeStep(securityToken, code, timestep, variance, modifier, hashMode) is not null;
    }

    /// <summary>
    /// Validates a TOTP <paramref name="code"/> exactly as <see cref="ValidateCode"/> does, and returns the newest time
    /// step in the acceptance window that produces it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The method stores nothing. To accept each code once, persist the returned step with one conditional write that
    /// succeeds only when the step is greater than the stored one, and reject the code when the write changes nothing.
    /// </para>
    /// <para>
    /// Steps count from the Unix epoch in units of <paramref name="timestep"/>, so compare only steps produced with the
    /// same <paramref name="timestep"/>. The clock is read once, and every step in the window is compared in fixed time.
    /// </para>
    /// </remarks>
    /// <param name="securityToken">The HMAC key (user's security token bytes).</param>
    /// <param name="code">The 6-digit TOTP code to validate.</param>
    /// <param name="timestep">Duration of each time step. Must be positive.</param>
    /// <param name="variance">
    /// Number of adjacent steps (before and after) to accept. Defaults to 2.
    /// Must be between 0 and 3.
    /// </param>
    /// <param name="modifier">Optional UTF-8 modifier string used during code generation.</param>
    /// <param name="hashMode">HMAC algorithm used during code generation.</param>
    /// <returns>
    /// The newest matching time step, which can be later than the current one, or <see langword="null"/> if
    /// <paramref name="code"/> matches no step in the acceptance window.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="securityToken"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timestep"/> is not positive, or <paramref name="variance"/> is outside 0–3.
    /// </exception>
    /// <exception cref="InvalidEnumArgumentException"><paramref name="hashMode"/> is not a defined <see cref="TotpHashMode"/> value.</exception>
    /// <exception cref="InvalidOperationException">The time provider returned a timestamp earlier than the Unix epoch (1970-01-01T00:00:00Z).</exception>
    public long? FindMatchingTimeStep(
        byte[] securityToken,
        int code,
        TimeSpan timestep,
        int variance = 2,
        string? modifier = null,
        TotpHashMode hashMode = TotpHashMode.Sha1
    )
    {
        Argument.IsNotNull(securityToken);
        Argument.IsPositive(timestep);
        Argument.IsPositiveOrZero(variance);
        Argument.IsLessThanOrEqualTo(variance, MaxVariance);
        Argument.IsInEnum(hashMode);

        var currentTimeStep = _GetCurrentTimeStepNumber(timestep);
        var modifierBytes = modifier is not null ? _Encoding.GetBytes(modifier) : null;
        var presented = MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in code));
        long? matchedStep = null;

        // Check every step without stopping at a match, so response timing never tells which step matched. Steps ascend,
        // so the last match is the newest.
        for (var i = -variance; i <= variance; i++)
        {
            var step = (long)currentTimeStep + i;

            if (step < 0)
            {
                continue;
            }

            var computedTotp = _ComputeTotp(securityToken, (ulong)step, modifierBytes, hashMode);

            if (
                CryptographicOperations.FixedTimeEquals(
                    MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in computedTotp)),
                    presented
                )
            )
            {
                matchedStep = step;
            }
        }

        return matchedStep;
    }

    private ulong _GetCurrentTimeStepNumber(TimeSpan timestep)
    {
        var utcNow = timeProvider.GetUtcNow();
        Ensure.True(
            utcNow >= DateTimeOffset.UnixEpoch,
            $"Current UTC time '{utcNow:O}' must not be earlier than the Unix epoch (1970-01-01T00:00:00Z)."
        );

        var delta = utcNow - DateTimeOffset.UnixEpoch;

        return (ulong)(delta.Ticks / timestep.Ticks);
    }

    private static int _ComputeTotp(byte[] key, ulong timestepNumber, byte[]? modifierBytes, TotpHashMode hashMode)
    {
        // See https://tools.ietf.org/html/rfc4226
        // We can add an optional modifier
        Span<byte> timestepAsBytes = stackalloc byte[sizeof(long)];
        var bitSuccess = BitConverter.TryWriteBytes(
            timestepAsBytes,
            IPAddress.HostToNetworkOrder((long)timestepNumber)
        );

        Debug.Assert(bitSuccess);

        var totalLength = modifierBytes is null
            ? timestepAsBytes.Length
            : checked(timestepAsBytes.Length + modifierBytes.Length);
        Span<byte> combinedBuffer =
            totalLength <= _StackallocThreshold ? stackalloc byte[totalLength] : new byte[totalLength];

        if (modifierBytes is not null)
        {
            timestepAsBytes.CopyTo(combinedBuffer);
            modifierBytes.AsSpan().CopyTo(combinedBuffer[timestepAsBytes.Length..]);
        }

        ReadOnlySpan<byte> modifierCombinedBytes = modifierBytes is not null ? combinedBuffer : timestepAsBytes;

        const int mod = 1000000; // # of 0's = length of pin

        var hashSizeInBytes = hashMode switch
        {
            TotpHashMode.Sha1 => HMACSHA1.HashSizeInBytes,
            TotpHashMode.Sha256 => HMACSHA256.HashSizeInBytes,
            TotpHashMode.Sha512 => HMACSHA512.HashSizeInBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(hashMode), hashMode, "Unsupported TOTP hash mode."),
        };

        Span<byte> hash = stackalloc byte[hashSizeInBytes];

        var hashSuccess = _TryHashData(hashMode, key, modifierCombinedBytes, hash);

        Debug.Assert(hashSuccess);

        // Generate DT string
        var offset = hash[^1] & 0xf;
        Debug.Assert(offset + 4 < hash.Length);

        var binaryCode =
            ((hash[offset] & 0x7f) << 24)
            | ((hash[offset + 1] & 0xff) << 16)
            | ((hash[offset + 2] & 0xff) << 8)
            | (hash[offset + 3] & 0xff);

        return binaryCode % mod;
    }

    private static bool _TryHashData(TotpHashMode hashMode, byte[] key, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        return hashMode switch
        {
#pragma warning disable CA5350 // Uses a weak cryptographic algorithm HMACSHA1
            TotpHashMode.Sha1 => HMACSHA1.TryHashData(key, data, destination, out _),
#pragma warning restore CA5350
            TotpHashMode.Sha256 => HMACSHA256.TryHashData(key, data, destination, out _),
            TotpHashMode.Sha512 => HMACSHA512.TryHashData(key, data, destination, out _),
            _ => throw new ArgumentOutOfRangeException(nameof(hashMode), hashMode, "Unsupported TOTP hash mode."),
        };
    }
}
