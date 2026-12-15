// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Headless.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ConformanceHost;

/// <summary>
/// Issues short-lived access tokens and rotating refresh tokens on the real clock. A token is never minted outside a
/// sign-in or a refresh, so a client exercises the same path a real host gives it.
/// </summary>
public sealed class TokenService(ConformanceSettings settings, TimeProvider timeProvider)
{
    private const string _Issuer = "headless-conformance-host";
    private const string _Audience = "headless-conformance-client";

    // One key per process: tokens never outlive the host that signed them.
    private static readonly SymmetricSecurityKey _SigningKey = new(RandomNumberGenerator.GetBytes(32));

    private readonly JsonWebTokenHandler _handler = new();
    private readonly ConcurrentDictionary<string, RefreshGrant> _refreshTokens = new(StringComparer.Ordinal);

    /// <summary>Validation that rejects a token the moment it expires: no clock skew.</summary>
    public static TokenValidationParameters CreateValidationParameters()
    {
        return new TokenValidationParameters
        {
            ValidIssuer = _Issuer,
            ValidAudience = _Audience,
            IssuerSigningKey = _SigningKey,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
        };
    }

    /// <summary>Signs a user in: a new access token and a new refresh token.</summary>
    public TokenPair Issue(string userName)
    {
        var now = timeProvider.GetUtcNow();
        var refreshToken = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

        _refreshTokens[refreshToken] = new RefreshGrant(userName, now + settings.RefreshTokenLifetime);

        return new TokenPair(_CreateAccessToken(userName, now), refreshToken, now + settings.RefreshTokenLifetime);
    }

    /// <summary>
    /// Exchanges a refresh token for a new pair. The old refresh token stops working at once, so a replayed or stolen
    /// one is refused.
    /// </summary>
    public bool TryRefresh(string refreshToken, out TokenPair pair)
    {
        pair = default!;

        if (!_refreshTokens.TryRemove(refreshToken, out var grant) || grant.ExpiresAt <= timeProvider.GetUtcNow())
        {
            return false;
        }

        pair = Issue(grant.UserName);

        return true;
    }

    private string _CreateAccessToken(string userName, DateTimeOffset now)
    {
        return _handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = _Issuer,
                Audience = _Audience,
                IssuedAt = now.UtcDateTime,
                NotBefore = now.UtcDateTime,
                Expires = (now + settings.AccessTokenLifetime).UtcDateTime,
                // The framework reads the signed-in user from these claim types; idempotency keys its records by the user id.
                Subject = new ClaimsIdentity([
                    new Claim(UserClaimTypes.UserId, userName),
                    new Claim(UserClaimTypes.Name, userName),
                    // Lifetimes have whole-second precision, so without a unique id a refresh in the same
                    // second as sign-in would hand back the identical token and look like no rotation.
                    new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
                ]),
                SigningCredentials = new SigningCredentials(_SigningKey, SecurityAlgorithms.HmacSha256),
            }
        );
    }

    private sealed record RefreshGrant(string UserName, DateTimeOffset ExpiresAt);
}

/// <summary>An access token and the refresh token that replaces it.</summary>
public sealed record TokenPair(string AccessToken, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);
