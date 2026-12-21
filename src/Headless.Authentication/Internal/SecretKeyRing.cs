// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Checks;

namespace Headless.Authentication.Internal;

/// <summary>
/// Holds an active HMAC pepper and optional previous peppers for zero-downtime key rotation.
/// </summary>
internal sealed class SecretKeyRing
{
    private readonly Dictionary<string, byte[]> _keys;

    public SecretKeyRing(string activeKeyId, string activePepper, IReadOnlyDictionary<string, string>? previousPeppers)
    {
        Argument.IsNotNullOrWhiteSpace(activeKeyId);
        Argument.IsNotNullOrWhiteSpace(activePepper);

        ActiveKeyId = activeKeyId;
        _keys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [activeKeyId] = Encoding.UTF8.GetBytes(activePepper),
        };

        if (previousPeppers is not null)
        {
            foreach (var (keyId, secret) in previousPeppers)
            {
                if (!string.IsNullOrWhiteSpace(keyId) && !string.IsNullOrWhiteSpace(secret))
                {
                    _keys[keyId] = Encoding.UTF8.GetBytes(secret);
                }
            }
        }
    }

    public string ActiveKeyId { get; }

    public byte[] ComputeHmacSha256(string keyId, ReadOnlySpan<byte> data)
    {
        if (!_keys.TryGetValue(keyId, out var key))
        {
            throw new InvalidOperationException($"Unknown HMAC key id '{keyId}'.");
        }

        return HMACSHA256.HashData(key, data);
    }

    public bool TryComputeHmacSha256(string keyId, ReadOnlySpan<byte> data, out byte[] digest)
    {
        if (!_keys.TryGetValue(keyId, out var key))
        {
            digest = [];
            return false;
        }

        digest = HMACSHA256.HashData(key, data);
        return true;
    }

    public IReadOnlyList<ReadOnlyMemory<byte>> ComputeAllCandidateHmacSha256(ReadOnlySpan<byte> data)
    {
        var results = new List<ReadOnlyMemory<byte>>(_keys.Count);

        foreach (var key in _keys.Values)
        {
            results.Add(HMACSHA256.HashData(key, data));
        }

        return results;
    }

    public static byte[] BuildChallengeInput(Guid challengeId, string purpose, string secret)
    {
        return Encoding.UTF8.GetBytes($"{challengeId:N}|{purpose}|{secret}");
    }

    public static byte[] BuildRefreshTokenInput(
        ReadOnlySpan<byte> sessionSalt,
        Guid sessionId,
        long generation,
        string keyId
    )
    {
        var suffix = Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"|{sessionId:N}|{generation}|{keyId}")
        );
        var buffer = new byte[sessionSalt.Length + suffix.Length];
        sessionSalt.CopyTo(buffer);
        suffix.CopyTo(buffer.AsSpan(sessionSalt.Length));
        return buffer;
    }
}
