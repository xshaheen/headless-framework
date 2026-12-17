// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Cryptography;
using Headless.Checks;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Generates and caches RFC 8292 VAPID <c>Authorization</c> headers (<c>vapid t=&lt;jwt&gt;, k=&lt;pubkey&gt;</c>).
/// </summary>
/// <remarks>
/// Tokens are cached per <c>(audience, subject)</c> up to a fixed capacity so large multicasts do not re-sign an
/// ECDSA JWT for every recipient, while keeping memory bounded across arbitrary push-service origins.
/// </remarks>
internal sealed class WebPushVapidTokenGenerator(TimeProvider timeProvider) : IDisposable
{
    private const int _MaxCachedOrigins = 128;

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Audience, string Subject, TimeSpan TokenLifetime), CachedToken> _cache = [];
    private SignerState? _signer;
    private bool _disposed;

    /// <summary>
    /// Returns the RFC 8292 <c>Authorization</c> header value (<c>vapid t=..., k=...</c>) for
    /// <paramref name="audience"/> and <paramref name="options"/>.
    /// </summary>
    public string GetAuthorizationHeader(string audience, WebPushOptions options)
    {
        Argument.IsNotNullOrWhiteSpace(audience);
        Argument.IsNotNull(options);

        lock (_lock)
        {
            Ensure.NotDisposed(_disposed, this);

            var signer = _GetOrUpdateSigner(options.PublicKey, options.PrivateKey);
            var now = timeProvider.GetUtcNow();
            var key = (audience, options.Subject, options.TokenLifetime);

            if (_cache.TryGetValue(key, out var cached) && now < cached.RefreshAt)
            {
                return cached.HeaderValue;
            }

            if (_cache.Count >= _MaxCachedOrigins && !_cache.ContainsKey(key))
            {
                // Keep memory bounded across arbitrary origins; prune expired entries first, then clear if still full.
                _PruneOrClear(now);
            }

            var expiresAt = now + options.TokenLifetime;
            var refreshLead = TimeSpan.FromTicks(
                Math.Min(TimeSpan.FromMinutes(5).Ticks, options.TokenLifetime.Ticks / 5)
            );
            var refreshAt = expiresAt - refreshLead;

            var jwt = _SignJwt(signer.Key, audience, options.Subject, expiresAt);
            var headerValue = $"vapid t={jwt}, k={signer.CanonicalPublicKey}";

            _cache[key] = new CachedToken(headerValue, refreshAt);

            return headerValue;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _signer?.Dispose();
            _signer = null;
            _cache.Clear();
        }
    }

    private SignerState _GetOrUpdateSigner(string publicKey, string privateKey)
    {
        if (
            _signer is not null
            && string.Equals(_signer.PublicKeySource, publicKey, StringComparison.Ordinal)
            && string.Equals(_signer.PrivateKeySource, privateKey, StringComparison.Ordinal)
        )
        {
            return _signer;
        }

        if (!WebPushBase64Url.TryDecode(publicKey, out var pubBytes) || pubBytes.Length != 65 || pubBytes[0] != 0x04)
        {
            throw new InvalidOperationException("WebPush PublicKey is not a valid 65-byte uncompressed P-256 key.");
        }

        if (!WebPushBase64Url.TryDecode(privateKey, out var privBytes) || privBytes.Length != 32)
        {
            throw new InvalidOperationException("WebPush PrivateKey is not a valid 32-byte P-256 private key.");
        }

        SignerState next;

        try
        {
            next = new SignerState(publicKey, privateKey, pubBytes, privBytes);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("WebPush VAPID key pair could not be loaded.", e);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privBytes);
        }

        var previous = _signer;
        _signer = next;
        _cache.Clear();
        previous?.Dispose();

        return next;
    }

    private void _PruneOrClear(DateTimeOffset now)
    {
        List<(string Audience, string Subject, TimeSpan TokenLifetime)>? expired = null;

        foreach (var (entryKey, token) in _cache)
        {
            if (now >= token.RefreshAt)
            {
                expired ??= [];
                expired.Add(entryKey);
            }
        }

        if (expired is not null)
        {
            foreach (var entryKey in expired)
            {
                _cache.Remove(entryKey);
            }
        }

        if (_cache.Count >= _MaxCachedOrigins)
        {
            _cache.Clear();
        }
    }

    private static string _SignJwt(ECDsa key, string audience, string subject, DateTimeOffset expiresAt)
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("typ", "JWT");
            writer.WriteString("alg", "ES256");
            writer.WriteEndObject();
        }

        var header = WebPushBase64Url.Encode(buffer.WrittenSpan);
        buffer.ResetWrittenCount();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("aud", audience);
            writer.WriteNumber("exp", expiresAt.ToUnixTimeSeconds());
            writer.WriteString("sub", subject);
            writer.WriteEndObject();
        }

        var signingInput = $"{header}.{WebPushBase64Url.Encode(buffer.WrittenSpan)}";

        // ECDsa.SignData emits IEEE P1363 r||s by default, which is what JWS ES256 requires.
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);

        return $"{signingInput}.{WebPushBase64Url.Encode(signature)}";
    }

    private sealed record CachedToken(string HeaderValue, DateTimeOffset RefreshAt);

    private sealed class SignerState : IDisposable
    {
        public SignerState(string publicKeySource, string privateKeySource, byte[] pubBytes, byte[] privBytes)
        {
            PublicKeySource = publicKeySource;
            PrivateKeySource = privateKeySource;
            CanonicalPublicKey = WebPushBase64Url.Encode(pubBytes);
            Key = ECDsa.Create(
                new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    D = privBytes,
                    Q = new ECPoint { X = pubBytes[1..33], Y = pubBytes[33..65] },
                }
            );
        }

        public string PublicKeySource { get; }

        public string PrivateKeySource { get; }

        public string CanonicalPublicKey { get; }

        public ECDsa Key { get; }

        public void Dispose()
        {
            Key.Dispose();
        }
    }
}
