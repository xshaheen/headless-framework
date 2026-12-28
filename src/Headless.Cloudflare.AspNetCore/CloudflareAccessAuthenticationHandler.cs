// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace Headless.Cloudflare;

/// <summary>
/// Authenticates a request from the Cloudflare Access token in its <c>Cf-Access-Jwt-Assertion</c> header, or in its
/// <c>CF_Authorization</c> cookie under <see cref="CloudflareAccessOptions.AllowCookieFallback"/>.
/// </summary>
/// <remarks>
/// <para>
/// A request with no token gets no result, so another scheme may still authenticate it. A request with a token
/// authenticates only when every check passes, and fails otherwise: the token is at most
/// <see cref="CloudflareAccessOptions.MaxTokenLength"/> long, signed with <c>RS256</c> or <c>ES256</c> by one of the
/// team's keys, issued by <c>https://{TeamDomain}</c> for one of
/// <see cref="CloudflareAccessOptions.AllowedAudiences"/>, unexpired, and of <c>type</c> <c>app</c>.
/// </para>
/// <para>
/// A token with a <c>sub</c> is a person. One with an empty <c>sub</c> and a <c>common_name</c> is a service token, which
/// authenticates only under <see cref="CloudflareAccessOptions.AllowServiceTokens"/>. One with neither fails.
/// </para>
/// </remarks>
internal sealed class CloudflareAccessAuthenticationHandler(
    IOptionsMonitor<CloudflareAccessOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    CloudflareAccessConfigurationCache keys
) : AuthenticationHandler<CloudflareAccessOptions>(options, logger, encoder)
{
    private const string _FailureMessage = "The Cloudflare Access token is not valid.";

    private static readonly string[] _Algorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256];

    private static readonly JsonWebTokenHandler _TokenHandler = new()
    {
        MaximumTokenSizeInBytes = CloudflareAccessOptionsValidator.MaxTokenLengthLimit,
    };

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = _ReadToken(out var failure);

        if (failure is not null)
        {
            return _Fail(failure);
        }

        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (token.Length > Options.MaxTokenLength)
        {
            return _Fail("the token is longer than MaxTokenLength");
        }

        // Every check that needs no key runs before the key lookup, because a token naming an unknown key makes the
        // lookup fetch the team's keys: a forged, expired, or foreign token must not spend that fetch.
        if (!_TryReadClaimsWithoutKey(token, out var keyId, out failure))
        {
            return _Fail(failure);
        }

        var signingKey = await keys.GetSigningKeyAsync(
                Scheme.Name,
                Options,
                keyId,
                TimeProvider,
                Context.RequestAborted
            )
            .ConfigureAwait(false);

        if (signingKey is null)
        {
            return _Fail("no signing key of the team matches the token's key ID");
        }

        var result = await _TokenHandler.ValidateTokenAsync(token, _Parameters(signingKey)).ConfigureAwait(false);

        if (!result.IsValid || result.SecurityToken is not JsonWebToken validated)
        {
            return _Fail("the token failed validation (" + (result.Exception?.GetType().Name ?? "no exception") + ")");
        }

        var identity = _CreateIdentity(validated);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    private string? _ReadToken(out string? failure)
    {
        failure = null;

        if (Request.Headers.TryGetValue(CloudflareAccessDefaults.HeaderName, out var values))
        {
            // Two tokens cannot both be the caller's; picking one would let a client choose which one counts.
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
            {
                failure = "the Cf-Access-Jwt-Assertion header must carry exactly one token";

                return null;
            }

            return values[0];
        }

        if (Options.AllowCookieFallback)
        {
            if (_HasDuplicateCookie(Request.Headers.Cookie, CloudflareAccessDefaults.CookieName))
            {
                failure = "the Cookie header must not carry more than one CF_Authorization cookie";

                return null;
            }

            var cookie = Request.Cookies[CloudflareAccessDefaults.CookieName];

            return string.IsNullOrEmpty(cookie) ? null : cookie;
        }

        return null;
    }

    private static bool _HasDuplicateCookie(Microsoft.Extensions.Primitives.StringValues cookieHeaders, string name)
    {
        if (cookieHeaders.Count == 0 || !CookieHeaderValue.TryParseList(cookieHeaders, out var cookies))
        {
            return false;
        }

        var count = 0;

        foreach (var cookie in cookies)
        {
            if (cookie.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && ++count > 1)
            {
                return true;
            }
        }

        return false;
    }

    private bool _TryReadClaimsWithoutKey(string token, out string keyId, [NotNullWhen(false)] out string? failure)
    {
        keyId = "";

        // A compact JWS has exactly three segments; five would be an encrypted token, which Access never issues.
        if (token.AsSpan().Count('.') != 2)
        {
            failure = "the token is not a compact JWS";

            return false;
        }

        JsonWebToken jwt;

        try
        {
            jwt = _TokenHandler.ReadJsonWebToken(token);
        }
        catch (ArgumentException)
        {
            failure = "the token is malformed";

            return false;
        }

        if (!_Algorithms.Contains(jwt.Alg, StringComparer.Ordinal))
        {
            failure = "the token's algorithm is not RS256 or ES256";

            return false;
        }

        if (string.IsNullOrEmpty(jwt.Kid))
        {
            failure = "the token names no key ID";

            return false;
        }

        if (!string.Equals(jwt.Issuer, Options.Issuer, StringComparison.Ordinal))
        {
            failure = "the token was issued by another team";

            return false;
        }

        if (!jwt.Audiences.Any(audience => Options.AllowedAudiences.Contains(audience, StringComparer.Ordinal)))
        {
            failure = "the token was issued for another application";

            return false;
        }

        var now = TimeProvider.GetUtcNow().UtcDateTime;
        var skew = Options.ClockSkew;

        if (!jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Exp, out _) || jwt.ValidTo <= now - skew)
        {
            failure = "the token has expired or has no expiry";

            return false;
        }

        if (
            jwt.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Nbf, out _)
            && (jwt.ValidFrom > jwt.ValidTo || jwt.ValidFrom > now + skew)
        )
        {
            failure = "the token is not valid yet";

            return false;
        }

        // Access also signs other token types (an organization token for the team's own login); only an application
        // token proves access to an application. Checking here stops non-app or disabled service tokens from spending a
        // key fetch on an unknown kid.
        if (
            !jwt.TryGetPayloadValue<string>("type", out var type)
            || !string.Equals(type, "app", StringComparison.Ordinal)
        )
        {
            failure = "the token is not an application token";

            return false;
        }

        if (_StringClaim(jwt, JwtRegisteredClaimNames.Sub) is null)
        {
            if (_StringClaim(jwt, "common_name") is null)
            {
                failure = "the token has neither a sub nor a common_name";

                return false;
            }

            if (!Options.AllowServiceTokens)
            {
                failure = "the token is a service token and AllowServiceTokens is off";

                return false;
            }
        }

        keyId = jwt.Kid;
        failure = null;

        return true;
    }

    private TokenValidationParameters _Parameters(SecurityKey signingKey) =>
        new()
        {
            ValidAlgorithms = _Algorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            TryAllIssuerSigningKeys = false,
            ValidateIssuer = true,
            ValidIssuer = Options.Issuer,
            ValidateAudience = true,
            ValidAudiences = Options.AllowedAudiences,
            ValidateLifetime = true,
            ClockSkew = Options.ClockSkew,
            // IdentityModel reads the wall clock for lifetimes; the scheme's clock decides instead, so the expiry check
            // here agrees with the one that ran before the key lookup, and a test's fake clock drives both.
            LifetimeValidator = _IsWithinLifetime,
        };

    private bool _IsWithinLifetime(
        DateTime? notBefore,
        DateTime? expires,
        SecurityToken token,
        TokenValidationParameters parameters
    )
    {
        if (expires is not { } expiresAt)
        {
            return false;
        }

        var now = TimeProvider.GetUtcNow().UtcDateTime;
        var skew = Options.ClockSkew;

        // Subtract/add skew only on now, never on clamped DateTime.MaxValue/MinValue from an untrusted token.
        return (notBefore is not { } notBeforeAt || (notBeforeAt <= expiresAt && notBeforeAt <= now + skew))
            && expiresAt > now - skew;
    }

    // Called only after _TryReadClaimsWithoutKey verified type == "app" and a valid human/service-token identity,
    // and ValidateTokenAsync verified the signature against the team's signing key.
    private ClaimsIdentity _CreateIdentity(JsonWebToken token)
    {
        var issuer = Options.Issuer;
        var subject = _StringClaim(token, JwtRegisteredClaimNames.Sub);
        var claims = new List<Claim>(5);

        if (subject is not null)
        {
            var email = _StringClaim(token, JwtRegisteredClaimNames.Email);
            var country = _StringClaim(token, CloudflareAccessDefaults.CountryClaimType);

            claims.Add(new Claim(ClaimTypes.NameIdentifier, subject, ClaimValueTypes.String, issuer));
            claims.Add(new Claim(Options.NameClaimType, email ?? subject, ClaimValueTypes.String, issuer));

            if (email is not null)
            {
                claims.Add(new Claim(ClaimTypes.Email, email, ClaimValueTypes.String, issuer));
            }

            if (country is not null)
            {
                claims.Add(
                    new Claim(CloudflareAccessDefaults.CountryClaimType, country, ClaimValueTypes.String, issuer)
                );
            }

            claims.Add(
                new Claim(
                    CloudflareAccessDefaults.IdentityTypeClaimType,
                    CloudflareAccessDefaults.UserIdentityType,
                    ClaimValueTypes.String,
                    issuer
                )
            );
        }
        else
        {
            var commonName = _StringClaim(token, "common_name")!;

            claims.Add(new Claim(ClaimTypes.NameIdentifier, commonName, ClaimValueTypes.String, issuer));
            claims.Add(new Claim(Options.NameClaimType, commonName, ClaimValueTypes.String, issuer));
            claims.Add(
                new Claim(
                    CloudflareAccessDefaults.IdentityTypeClaimType,
                    CloudflareAccessDefaults.ServiceTokenIdentityType,
                    ClaimValueTypes.String,
                    issuer
                )
            );
        }

        return new ClaimsIdentity(claims, Scheme.Name, Options.NameClaimType, Options.RoleClaimType);
    }

    private static string? _StringClaim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    // The reason is a fixed phrase: the token, and the identity inside it, never reach a log.
    private AuthenticateResult _Fail(string reason)
    {
        Logger.LogAccessTokenRejected(Scheme.Name, reason);

        return AuthenticateResult.Fail(_FailureMessage);
    }
}

internal static partial class CloudflareAccessLoggerExtensions
{
    [LoggerMessage(
        EventId = 10,
        EventName = "CloudflareAccessTokenRejected",
        // Information, not Warning: an expired token is routine, and scanners send garbage.
        Level = LogLevel.Information,
        Message = "[Cloudflare] {Scheme} rejected a Cloudflare Access token: {Reason}"
    )]
    internal static partial void LogAccessTokenRejected(this ILogger logger, string scheme, string reason);

    [LoggerMessage(
        EventId = 11,
        EventName = "CloudflareAccessKeysRefreshed",
        Level = LogLevel.Information,
        Message = "[Cloudflare] {Scheme} fetched {KeyCount} Cloudflare Access signing keys"
    )]
    internal static partial void LogAccessKeysRefreshed(this ILogger logger, string scheme, int keyCount);

    [LoggerMessage(
        EventId = 12,
        EventName = "CloudflareAccessKeysRejected",
        Level = LogLevel.Warning,
        Message = "[Cloudflare] {Scheme} rejected the Cloudflare Access signing keys ({Reason}); keeping the current keys"
    )]
    internal static partial void LogAccessKeysRejected(this ILogger logger, string scheme, string reason);

    [LoggerMessage(
        EventId = 13,
        EventName = "CloudflareAccessKeysFetchFailed",
        Level = LogLevel.Warning,
        Message = "[Cloudflare] {Scheme} could not fetch the Cloudflare Access signing keys; keeping the current keys"
    )]
    internal static partial void LogAccessKeysFetchFailed(this ILogger logger, Exception exception, string scheme);
}
