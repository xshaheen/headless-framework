// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication;

/// <summary>
/// Materializes and owns the disposable cryptographic keys built from <see cref="JwtTokenOptions.SigningKeys"/> so
/// <see cref="JwtAccessTokenIssuer"/>, <see cref="DefaultJwksProvider"/>, and ASP.NET Core JWT Bearer validation
/// share one validated key set.
/// </summary>
internal sealed class JwtSigningKeySet : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    public JwtSigningKeySet(IOptions<JwtTokenOptions> optionsAccessor)
    {
        var options = Argument.IsNotNull(optionsAccessor).Value;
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
