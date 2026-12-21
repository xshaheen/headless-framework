// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator and nested key config live alongside JwtTokenOptions by repository convention.

/// <summary>Key material kind for JWT signing and verification.</summary>
[PublicAPI]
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
[PublicAPI]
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
[PublicAPI]
public sealed class JwtTokenOptions
{
    /// <summary>JWT issuer (<c>iss</c> claim). Required.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>JWT audiences (<c>aud</c> claim). At least one required.</summary>
    public List<string> Audiences { get; set; } = [];

    /// <summary>Access token lifetime for normal sessions. Defaults to 15 minutes.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Access token lifetime for impersonation sessions. Defaults to 10 minutes.</summary>
    public TimeSpan ImpersonationAccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Optional per-account-type access token lifetime overrides keyed by account type.</summary>
    public Dictionary<string, TimeSpan> AccountTypeAccessTokenLifetimes { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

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
    public JwtTokenOptionsValidator()
    {
        RuleFor(x => x.Issuer).NotEmpty().Must(static s => !string.IsNullOrWhiteSpace(s));
        RuleFor(x => x.Audiences)
            .NotEmpty()
            .Must(static list => list.TrueForAll(static a => !string.IsNullOrWhiteSpace(a)))
            .WithMessage("At least one non-empty JWT audience is required.");
        RuleFor(x => x.AccessTokenLifetime).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(24));
        RuleFor(x => x.ImpersonationAccessTokenLifetime)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(TimeSpan.FromHours(4));
        RuleForEach(x => x.AccountTypeAccessTokenLifetimes)
            .Must(static kvp =>
                !string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value > TimeSpan.Zero && kvp.Value <= TimeSpan.FromHours(24)
            )
            .WithMessage(
                "Each AccountTypeAccessTokenLifetimes entry must have a non-empty account type and lifetime in (0, 24h]."
            );
        RuleFor(x => x.ClockSkew).GreaterThanOrEqualTo(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromMinutes(10));
        RuleFor(x => x.SigningKeys)
            .NotEmpty()
            .Must(static keys => keys.Where(static k => k.IsActive).Take(2).Count() == 1)
            .WithMessage("JwtTokenOptions.SigningKeys must contain exactly one active signing key.")
            .Must(static keys =>
                new HashSet<string>(keys.Select(static k => k.KeyId), StringComparer.Ordinal).Count == keys.Count
            )
            .WithMessage("JwtTokenOptions.SigningKeys must have unique KeyId values.");
        RuleForEach(x => x.SigningKeys)
            .ChildRules(key =>
            {
                key.RuleFor(k => k.KeyId).NotEmpty().MaximumLength(128);
                key.RuleFor(k => k.Algorithm).NotEmpty();
                key.RuleFor(k => k.Kind).IsInEnum();
                key.RuleFor(k => k.Key).NotEmpty();
                key.RuleFor(k => k.Key)
                    .MinimumLength(32)
                    .When(static k => k.Kind == JwtSigningKeyKind.Symmetric)
                    .WithMessage("Symmetric JWT signing keys must be at least 32 characters.");
            });
    }
}
