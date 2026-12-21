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
    private readonly ConcurrentDictionary<string, JwtSigningKeySet> _sets = new(StringComparer.Ordinal);
    private readonly IDisposable? _changeSubscription;

    public JwtSigningKeyRegistry(IOptionsMonitor<JwtTokenOptions> optionsMonitor)
    {
        _optionsMonitor = Argument.IsNotNull(optionsMonitor);
        _changeSubscription = _optionsMonitor.OnChange(
            (_, name) =>
            {
                var key = name ?? Options.DefaultName;

                if (_sets.TryRemove(key, out var removed))
                {
                    removed.Dispose();
                }
            }
        );
    }

    public (JwtTokenOptions Options, JwtSigningKeySet KeySet) GetRealm(string? realm)
    {
        var key = string.IsNullOrWhiteSpace(realm) ? Options.DefaultName : realm;
        var options = _optionsMonitor.Get(key);
        var set = _sets.GetOrAdd(key, static (_, opts) => new JwtSigningKeySet(opts), options);
        return (options, set);
    }

    public void Dispose()
    {
        _changeSubscription?.Dispose();

        foreach (var set in _sets.Values)
        {
            set.Dispose();
        }

        _sets.Clear();
    }
}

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
        var jwkKeys = new List<JwkKey>();
        SigningCredentials? active = null;
        string? activeKeyId = null;

        try
        {
            foreach (var entry in options.SigningKeys)
            {
                var (signingKey, validationKey, jwk) = _Materialize(entry);
                validationKeys.Add(validationKey);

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
        Jwks = new JwksDocument { Keys = jwkKeys };
    }

    public SigningCredentials ActiveSigningCredentials { get; }
    public string ActiveKeyId { get; }
    public IReadOnlyList<SecurityKey> ValidationKeys { get; }
    public JwksDocument Jwks { get; }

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
