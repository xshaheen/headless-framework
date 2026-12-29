// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using FluentValidation;
using Headless.Checks;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator and nested key config live alongside JwtTokenOptions by repository convention.

/// <summary>Key material kind for JWT signing and verification.</summary>
public enum JwtSigningKeyKind
{
    /// <summary>Symmetric HMAC secret (<c>HS256</c>, <c>HS384</c>, <c>HS512</c>). Never exported in JWKS.</summary>
    Symmetric = 0,

    /// <summary>RSA private/public key in PEM format (<c>RS256</c>, <c>PS256</c>, etc.). Public key exported in JWKS.</summary>
    RsaPem = 1,

    /// <summary>ECDSA private/public key in PEM format (<c>ES256</c>, <c>ES384</c>, <c>ES512</c>). Public key exported in JWKS.</summary>
    ECDsaPem = 2,
}

/// <summary>One signing/verification key entry in the JWT key ring.</summary>
public sealed class JwtSigningKeyOptions
{
    /// <summary>Unique key identifier (<c>kid</c> JWT header and JWKS entry).</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>JWA algorithm name (e.g., <c>HS256</c>, <c>RS256</c>, <c>ES256</c>).</summary>
    public string Algorithm { get; set; } = string.Empty;

    /// <summary>Kind of key material held in <see cref="Key"/>.</summary>
    public JwtSigningKeyKind Kind { get; set; }

    /// <summary>Secret string (for symmetric) or PEM-encoded key material (for RSA/ECDSA).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Whether this key is used to sign newly issued tokens. Exactly one key must be active.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Configures JWT access-token issuance, signing key ring, and JWKS publication.</summary>
public sealed class JwtTokenOptions
{
    /// <summary>RFC 9068 access-token <c>typ</c> header value (<c>at+jwt</c>).</summary>
    public const string DefaultTokenType = "at+jwt";

    /// <summary>JWT issuer (<c>iss</c> claim). Required.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>JWT audiences (<c>aud</c> claim). At least one required.</summary>
    public List<string> Audiences { get; set; } = [];

    /// <summary>
    /// JWT <c>typ</c> header emitted on issued access tokens and enforced by <c>AddHeadlessJwtBearer</c> to prevent
    /// cross-JWT confusion (e.g., presenting an OIDC <c>id_token</c> as an access token). Defaults to <c>"at+jwt"</c>
    /// per RFC 9068.
    /// </summary>
    public string TokenType { get; set; } = DefaultTokenType;

    /// <summary>Access token lifetime for normal sessions. Defaults to 15 minutes.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Access token lifetime for impersonation sessions. Defaults to 10 minutes.</summary>
    public TimeSpan ImpersonationAccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Optional per-account-type access token lifetime overrides keyed by account type.</summary>
    public Dictionary<string, TimeSpan> AccountTypeAccessTokenLifetimes { get; set; } =
    [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Controls whether the <c>nbf</c> (Not Before) claim is emitted on issued JWTs. When <see langword="null"/>
    /// (default), <c>nbf</c> is emitted only when <see cref="ClockSkew"/> is greater than <see cref="TimeSpan.Zero"/>
    /// so zero-skew deployments avoid false rejections across slightly skewed replicas.
    /// </summary>
    public bool? EmitNotBefore { get; set; }

    /// <summary>Clock skew tolerance used when validating tokens. Defaults to 1 minute.</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Signing and verification keys. Exactly one entry must have <see cref="JwtSigningKeyOptions.IsActive"/> set.</summary>
    public List<JwtSigningKeyOptions> SigningKeys { get; set; } = [];

    /// <summary>Adds a symmetric HMAC signing/verification key.</summary>
    public JwtTokenOptions AddSymmetricKey(
        string keyId,
        string secret,
        string algorithm = "HS256",
        bool isActive = true
    )
    {
        Argument.IsNotNullOrWhiteSpace(keyId);
        Argument.IsNotNullOrWhiteSpace(secret);
        Argument.IsNotNullOrWhiteSpace(algorithm);

        SigningKeys.Add(
            new JwtSigningKeyOptions
            {
                KeyId = keyId,
                Algorithm = algorithm,
                Kind = JwtSigningKeyKind.Symmetric,
                Key = secret,
                IsActive = isActive,
            }
        );

        return this;
    }

    /// <summary>Adds an RSA PEM signing/verification key (public modulus/exponent exported in JWKS).</summary>
    public JwtTokenOptions AddRsaPemKey(string keyId, string pem, string algorithm = "RS256", bool isActive = true)
    {
        Argument.IsNotNullOrWhiteSpace(keyId);
        Argument.IsNotNullOrWhiteSpace(pem);
        Argument.IsNotNullOrWhiteSpace(algorithm);

        SigningKeys.Add(
            new JwtSigningKeyOptions
            {
                KeyId = keyId,
                Algorithm = algorithm,
                Kind = JwtSigningKeyKind.RsaPem,
                Key = pem,
                IsActive = isActive,
            }
        );

        return this;
    }

    /// <summary>Adds an ECDSA PEM signing/verification key (public curve coordinates exported in JWKS).</summary>
    public JwtTokenOptions AddECDsaPemKey(string keyId, string pem, string algorithm = "ES256", bool isActive = true)
    {
        Argument.IsNotNullOrWhiteSpace(keyId);
        Argument.IsNotNullOrWhiteSpace(pem);
        Argument.IsNotNullOrWhiteSpace(algorithm);

        SigningKeys.Add(
            new JwtSigningKeyOptions
            {
                KeyId = keyId,
                Algorithm = algorithm,
                Kind = JwtSigningKeyKind.ECDsaPem,
                Key = pem,
                IsActive = isActive,
            }
        );

        return this;
    }
}

internal sealed class JwtTokenOptionsValidator : AbstractValidator<JwtTokenOptions>
{
    private static readonly byte[] _SigningProbe = [0];

    public JwtTokenOptionsValidator()
    {
        RuleFor(x => x.Issuer).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
        RuleFor(x => x.TokenType).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
        RuleFor(x => x.Audiences)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(static list => list.TrueForAll(static a => !string.IsNullOrWhiteSpace(a)))
            .WithMessage("At least one non-empty JWT audience is required.");
        RuleFor(x => x.AccessTokenLifetime).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(24));
        RuleFor(x => x.ImpersonationAccessTokenLifetime)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(TimeSpan.FromHours(4));
        RuleFor(x => x.AccountTypeAccessTokenLifetimes).NotNull();
        RuleForEach(x => x.AccountTypeAccessTokenLifetimes)
            .Must(static kvp =>
                !string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value > TimeSpan.Zero && kvp.Value <= TimeSpan.FromHours(24)
            )
            .WithMessage(
                "Each AccountTypeAccessTokenLifetimes entry must have a non-empty account type and lifetime in (0, 24h]."
            );
        RuleFor(x => x.ClockSkew).GreaterThanOrEqualTo(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromMinutes(10));
        RuleFor(x => x.SigningKeys)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(static keys => keys.TrueForAll(static k => k is not null))
            .WithMessage("JwtTokenOptions.SigningKeys must not contain null entries.")
            .Must(static keys => keys.Where(static k => k.IsActive).Take(2).Count() == 1)
            .WithMessage("JwtTokenOptions.SigningKeys must contain exactly one active signing key.")
            .Must(static keys =>
                new HashSet<string?>(keys.Select(static k => k.KeyId), StringComparer.Ordinal).Count == keys.Count
            )
            .WithMessage("JwtTokenOptions.SigningKeys must have unique KeyId values.");
        RuleForEach(x => x.SigningKeys)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .ChildRules(key =>
            {
                key.RuleFor(k => k.KeyId).NotEmpty().MaximumLength(128);
                key.RuleFor(k => k.Algorithm).NotEmpty();
                key.RuleFor(k => k.Kind).IsInEnum();
                key.RuleFor(k => k.Key).NotEmpty();
                key.RuleFor(k => k)
                    .Must(_ValidateKeyMaterialAndAlgorithm)
                    .WithMessage(
                        static (_, k) =>
                            $"Signing key '{k.KeyId}' is incompatible with algorithm '{k.Algorithm}', fails minimum cryptographic strength requirements, or is missing private key material while active."
                    );
            });
    }

    private static bool _ValidateKeyMaterialAndAlgorithm(JwtSigningKeyOptions entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Algorithm))
        {
            return false;
        }

        switch (entry.Kind)
        {
            case JwtSigningKeyKind.Symmetric:
            {
                var minBytes = entry.Algorithm switch
                {
                    "HS256" => 32,
                    "HS384" => 48,
                    "HS512" => 64,
                    _ => -1,
                };
                return minBytes > 0 && Encoding.UTF8.GetByteCount(entry.Key) >= minBytes;
            }

            case JwtSigningKeyKind.RsaPem:
            {
                var (rsaHash, rsaPadding) = entry.Algorithm switch
                {
                    "RS256" => (Hash: HashAlgorithmName.SHA256, Padding: RSASignaturePadding.Pkcs1),
                    "RS384" => (Hash: HashAlgorithmName.SHA384, Padding: RSASignaturePadding.Pkcs1),
                    "RS512" => (Hash: HashAlgorithmName.SHA512, Padding: RSASignaturePadding.Pkcs1),
                    "PS256" => (Hash: HashAlgorithmName.SHA256, Padding: RSASignaturePadding.Pss),
                    "PS384" => (Hash: HashAlgorithmName.SHA384, Padding: RSASignaturePadding.Pss),
                    "PS512" => (Hash: HashAlgorithmName.SHA512, Padding: RSASignaturePadding.Pss),
                    _ => default,
                };

                if (rsaPadding is null)
                {
                    return false;
                }

                try
                {
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(entry.Key);

                    if (rsa.KeySize < 2048)
                    {
                        return false;
                    }

                    if (entry.IsActive)
                    {
                        _ = rsa.SignData(_SigningProbe, rsaHash, rsaPadding);
                    }

                    return true;
                }
                catch (CryptographicException)
                {
                    return false;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            }

            case JwtSigningKeyKind.ECDsaPem:
            {
                var ecParams = entry.Algorithm switch
                {
                    "ES256" => (Oid: "1.2.840.10045.3.1.7", Hash: HashAlgorithmName.SHA256),
                    "ES384" => (Oid: "1.3.132.0.34", Hash: HashAlgorithmName.SHA384),
                    "ES512" => (Oid: "1.3.132.0.35", Hash: HashAlgorithmName.SHA512),
                    _ => default,
                };

                if (ecParams.Oid is null)
                {
                    return false;
                }

                try
                {
                    using var ecdsa = ECDsa.Create();
                    ecdsa.ImportFromPem(entry.Key);
                    var curve = ecdsa.ExportParameters(includePrivateParameters: false).Curve;

                    if (!string.Equals(curve.Oid?.Value, ecParams.Oid, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    if (entry.IsActive)
                    {
                        _ = ecdsa.SignData(_SigningProbe, ecParams.Hash);
                    }

                    return true;
                }
                catch (CryptographicException)
                {
                    return false;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            }

            default:
                return false;
        }
    }
}
