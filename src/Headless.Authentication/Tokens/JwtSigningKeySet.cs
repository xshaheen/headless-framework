// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: JwtSigningKeyRegistry manages named JwtSigningKeySet instances.

/// <summary>
/// Manages materialized <see cref="JwtSigningKeySet"/> instances for the default realm and any named realms registered
/// via <c>AddJwtRealm</c>, reacting to <see cref="IOptionsMonitor{JwtTokenOptions}"/> updates.
/// </summary>
internal sealed class JwtSigningKeyRegistry : IDisposable
{
    private readonly IOptionsMonitor<JwtTokenOptions> _optionsMonitor;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, (JwtTokenOptions Options, JwtSigningKeySet KeySet)> _entries = new(
        StringComparer.Ordinal
    );
    private readonly List<JwtSigningKeySet> _retiredSets = [];
    private readonly IDisposable? _changeSubscription;
    private long _generation;
    private bool _disposed;

    public JwtSigningKeyRegistry(IOptionsMonitor<JwtTokenOptions> optionsMonitor)
    {
        _optionsMonitor = Argument.IsNotNull(optionsMonitor);
        _changeSubscription = _optionsMonitor.OnChange(
            (_, name) =>
            {
                var key = name ?? Options.DefaultName;

                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _generation++;

                    // Never dispose a key set while in-flight signing or validation operations may still reference it;
                    // retain retired snapshots until host shutdown disposes the registry.
                    if (_entries.TryRemove(key, out var removed))
                    {
                        _retiredSets.Add(removed.KeySet);
                    }
                }
            }
        );
    }

    public (JwtTokenOptions Options, JwtSigningKeySet KeySet) GetRealm(string? realm)
    {
        var key = string.IsNullOrWhiteSpace(realm) ? Options.DefaultName : realm;

        if (_entries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        while (true)
        {
            long observedGeneration;

            lock (_gate)
            {
                Ensure.NotDisposed(_disposed, this);

                if (_entries.TryGetValue(key, out cached))
                {
                    return cached;
                }

                observedGeneration = _generation;
            }

            var options = _optionsMonitor.Get(key);
            var set = new JwtSigningKeySet(options);

            lock (_gate)
            {
                if (_disposed)
                {
                    set.Dispose();
                    Ensure.NotDisposed(_disposed, this);
                }

                if (_entries.TryGetValue(key, out cached))
                {
                    set.Dispose();
                    return cached;
                }

                if (_generation != observedGeneration)
                {
                    // Options reloaded while we built this snapshot; discard it and rebuild from the newer options.
                    set.Dispose();
                    continue;
                }

                var entry = (options, set);
                _entries[key] = entry;
                return entry;
            }
        }
    }

    public void Dispose()
    {
        _changeSubscription?.Dispose();

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var entry in _entries.Values)
            {
                entry.KeySet.Dispose();
            }

            _entries.Clear();

            foreach (var retired in _retiredSets)
            {
                retired.Dispose();
            }

            _retiredSets.Clear();
        }
    }
}

internal sealed record JwtValidationKeyEntry(SecurityKey Key, string KeyId, string Algorithm);

/// <summary>
/// Materializes and owns the disposable cryptographic keys built from <see cref="JwtTokenOptions.SigningKeys"/>.
/// </summary>
internal sealed class JwtSigningKeySet : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    public JwtSigningKeySet(JwtTokenOptions options)
    {
        Argument.IsNotNull(options);
        var validationKeys = new List<SecurityKey>(options.SigningKeys.Count);
        var validationEntries = new List<JwtValidationKeyEntry>(options.SigningKeys.Count);
        var algorithms = new HashSet<string>(StringComparer.Ordinal);
        var jwkKeys = new List<JwkKey>();
        SigningCredentials? active = null;
        string? activeKeyId = null;

        try
        {
            foreach (var entry in options.SigningKeys)
            {
                var (signingKey, validationKey, jwk) = _Materialize(entry);
                validationKeys.Add(validationKey);
                validationEntries.Add(new JwtValidationKeyEntry(validationKey, entry.KeyId, entry.Algorithm));
                algorithms.Add(entry.Algorithm);

                if (jwk is not null)
                {
                    jwkKeys.Add(jwk);
                }

                if (entry.IsActive)
                {
                    active = new SigningCredentials(signingKey, entry.Algorithm);
                    activeKeyId = entry.KeyId;
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        ActiveSigningCredentials = active
            ?? throw new InvalidOperationException("No active signing key is configured in JwtTokenOptions.");
        ActiveKeyId = activeKeyId!;
        ValidationKeys = validationKeys;
        ValidationEntries = validationEntries;
        ValidAlgorithms = [.. algorithms];
        Jwks = new JwksDocument { Keys = jwkKeys };
    }

    public SigningCredentials ActiveSigningCredentials { get; }
    public string ActiveKeyId { get; }
    public IReadOnlyList<SecurityKey> ValidationKeys { get; }
    public IReadOnlyList<JwtValidationKeyEntry> ValidationEntries { get; }
    public IReadOnlyList<string> ValidAlgorithms { get; }
    public JwksDocument Jwks { get; }

    public IEnumerable<SecurityKey> ResolveValidationKeys(string? keyId, string? algorithm)
    {
        if (string.IsNullOrWhiteSpace(algorithm))
        {
            return [];
        }

        var matched = new List<SecurityKey>();

        foreach (var entry in ValidationEntries)
        {
            if (!string.Equals(entry.Algorithm, algorithm, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(keyId) && !string.Equals(entry.KeyId, keyId, StringComparison.Ordinal))
            {
                continue;
            }

            matched.Add(entry.Key);
        }

        return matched;
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _disposables.Clear();
    }

    private (SecurityKey SigningKey, SecurityKey ValidationKey, JwkKey? PublicJwk) _Materialize(
        JwtSigningKeyOptions entry
    )
    {
        switch (entry.Kind)
        {
            case JwtSigningKeyKind.Symmetric:
            {
                var bytes = Encoding.UTF8.GetBytes(entry.Key);
                var key = new SymmetricSecurityKey(bytes) { KeyId = entry.KeyId };
                return (key, key, null);
            }

            case JwtSigningKeyKind.RsaPem:
            {
                var rsa = RSA.Create();
                _disposables.Add(rsa);
                rsa.ImportFromPem(entry.Key);
                var securityKey = new RsaSecurityKey(rsa) { KeyId = entry.KeyId };
                var parameters = rsa.ExportParameters(includePrivateParameters: false);

                var jwk = new JwkKey
                {
                    KeyType = "RSA",
                    Use = "sig",
                    KeyId = entry.KeyId,
                    Algorithm = entry.Algorithm,
                    Modulus = Base64Url.EncodeToString(parameters.Modulus!),
                    Exponent = Base64Url.EncodeToString(parameters.Exponent!),
                };

                return (securityKey, securityKey, jwk);
            }

            case JwtSigningKeyKind.ECDsaPem:
            {
                var ecdsa = ECDsa.Create();
                _disposables.Add(ecdsa);
                ecdsa.ImportFromPem(entry.Key);
                var securityKey = new ECDsaSecurityKey(ecdsa) { KeyId = entry.KeyId };
                var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
                var curve = _CurveName(parameters.Curve);

                var jwk = new JwkKey
                {
                    KeyType = "EC",
                    Use = "sig",
                    KeyId = entry.KeyId,
                    Algorithm = entry.Algorithm,
                    Curve = curve,
                    X = Base64Url.EncodeToString(parameters.Q.X!),
                    Y = Base64Url.EncodeToString(parameters.Q.Y!),
                };

                return (securityKey, securityKey, jwk);
            }

            default:
                throw new InvalidOperationException($"Unsupported JWT signing key kind '{entry.Kind}'.");
        }
    }

    private static string _CurveName(ECCurve curve)
    {
        var oid = curve.Oid?.Value;

        return oid switch
        {
            "1.2.840.10045.3.1.7" => "P-256",
            "1.3.132.0.34" => "P-384",
            "1.3.132.0.35" => "P-521",
            _ => curve.Oid?.FriendlyName ?? "P-256",
        };
    }
}
