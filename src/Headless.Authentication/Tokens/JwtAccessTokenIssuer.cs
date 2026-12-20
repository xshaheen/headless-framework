// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Security.Claims;
using System.Text.Json;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Security;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication;

internal sealed class JwtAccessTokenIssuer(
    JwtSigningKeySet keySet,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
    IOptions<JwtTokenOptions> optionsAccessor,
    IEnumerable<IClaimsEnricher> enrichers
) : IAccessTokenIssuer
{
    private static readonly FrozenSet<string> _ReservedClaims = FrozenSet.ToFrozenSet(
        [
            JwtClaimTypes.Subject,
            JwtClaimTypes.SessionId,
            JwtClaimTypes.JwtId,
            JwtClaimTypes.Issuer,
            JwtClaimTypes.IssuedAt,
            JwtClaimTypes.NotBefore,
            JwtClaimTypes.Expiration,
            JwtClaimTypes.Audience,
            JwtClaimTypes.Actor,
            JwtClaimTypes.AuthenticationMethod,
            JwtClaimTypes.AuthenticationContextClassReference,
            JwtClaimTypes.AuthenticationTime,
        ],
        StringComparer.Ordinal
    );

    private readonly JwtSigningKeySet _keySet = Argument.IsNotNull(keySet);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly JwtTokenOptions _options = Argument.IsNotNull(optionsAccessor).Value;
    private readonly IReadOnlyList<IClaimsEnricher> _enrichers = [.. Argument.IsNotNull(enrichers)];
    private readonly JsonWebTokenHandler _tokenHandler = new() { SetDefaultTimesOnTokenCreation = false };

    public async Task<AccessTokenIssued> IssueAsync(
        AccessTokenIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Session);

        var session = request.Session;
        var now = _timeProvider.GetUtcNow();
        var lifetime = session.Impersonation is not null
            ? _options.ImpersonationAccessTokenLifetime
            : _options.AccessTokenLifetime;
        var expiresAt = now + lifetime;

        // Clamp access token expiry so it never outlives the session's absolute deadline.
        if (expiresAt > session.AbsoluteExpiresAt)
        {
            expiresAt = session.AbsoluteExpiresAt;
        }

        if (expiresAt <= now)
        {
            expiresAt = now.AddSeconds(1);
        }

        var tokenId = _guidGenerator.Create().ToString("N");

        var customClaims = new List<Claim>();

        if (request.Subject is { } subject)
        {
            if (!string.IsNullOrWhiteSpace(subject.UserName))
            {
                customClaims.Add(new Claim(UserClaimTypes.UserName, subject.UserName));
            }

            if (!string.IsNullOrWhiteSpace(subject.Email))
            {
                customClaims.Add(new Claim(UserClaimTypes.Email, subject.Email));
            }

            if (!string.IsNullOrWhiteSpace(subject.AccountId))
            {
                customClaims.Add(new Claim(UserClaimTypes.AccountId, subject.AccountId));
            }

            if (!string.IsNullOrWhiteSpace(subject.SecurityStamp))
            {
                customClaims.Add(new Claim(UserClaimTypes.SecurityStamp, subject.SecurityStamp));
            }

            foreach (var role in subject.Roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    customClaims.Add(new Claim(UserClaimTypes.Roles, role));
                }
            }

            foreach (var claim in subject.AdditionalClaims)
            {
                customClaims.Add(claim);
            }
        }

        foreach (var claim in request.AdditionalClaims)
        {
            customClaims.Add(claim);
        }

        if (_enrichers.Count > 0)
        {
            var enrichmentContext = new ClaimsEnrichmentContext
            {
                Session = session,
                Subject = request.Subject,
                IsRefresh = request.IsRefresh,
                AdditionalClaims = request.AdditionalClaims,
            };

            foreach (var enricher in _enrichers)
            {
                await enricher.EnrichAsync(enrichmentContext, customClaims, cancellationToken).ConfigureAwait(false);
            }
        }

        var claims = new Dictionary<string, object>(StringComparer.Ordinal);

        // Apply custom and enriched claims first, rejecting attempts to spoof reserved framework claims.
        foreach (var group in customClaims.GroupBy(static c => c.Type, StringComparer.Ordinal))
        {
            if (_ReservedClaims.Contains(group.Key))
            {
                continue;
            }

            var values = group.Select(static c => c.Value).Distinct(StringComparer.Ordinal).ToList();
            claims[group.Key] = values.Count == 1 ? values[0] : values;
        }

        // Framework-owned claims always take authoritative precedence.
        claims[JwtClaimTypes.Subject] = session.SubjectId;
        claims[UserClaimTypes.UserId] = session.SubjectId;
        claims[JwtClaimTypes.SessionId] = session.SessionId.ToString("D");
        claims[JwtClaimTypes.JwtId] = tokenId;
        claims[JwtClaimTypes.AuthenticationContextClassReference] = _FormatAcr(session.AssuranceLevel);

        if (!string.IsNullOrWhiteSpace(session.TenantId))
        {
            claims[UserClaimTypes.TenantId] = session.TenantId;
        }

        if (!string.IsNullOrWhiteSpace(session.AccountType))
        {
            claims[UserClaimTypes.AccountType] = session.AccountType;
        }

        if (_options.Audiences.Count == 1)
        {
            claims[JwtClaimTypes.Audience] = _options.Audiences[0];
        }
        else if (_options.Audiences.Count > 1)
        {
            claims[JwtClaimTypes.Audience] = _options.Audiences.ToArray();
        }

        if (session.FactorProofs.Count > 0)
        {
            var methods = session.FactorProofs.Select(static p => p.Method).Distinct(StringComparer.Ordinal).ToArray();
            claims[JwtClaimTypes.AuthenticationMethod] = methods;

            if (session.LatestAuthenticationAt is { } authTime)
            {
                claims[JwtClaimTypes.AuthenticationTime] = authTime.ToUnixTimeSeconds();
            }
        }

        if (session.Impersonation is { } impersonation)
        {
            claims[JwtClaimTypes.Actor] = _BuildActorDictionary(impersonation.ActorChain);
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            Claims = claims,
            SigningCredentials = _keySet.ActiveSigningCredentials,
        };

        var token = _tokenHandler.CreateToken(descriptor);

        return new AccessTokenIssued
        {
            Token = token,
            TokenId = tokenId,
            IssuedAt = now,
            ExpiresAt = expiresAt,
            KeyId = _keySet.ActiveKeyId,
        };
    }

    private static string _FormatAcr(AssuranceLevel level) =>
        level switch
        {
            AssuranceLevel.Aal1 => "aal1",
            AssuranceLevel.Aal2 => "aal2",
            AssuranceLevel.Aal3 => "aal3",
            _ => "aal0",
        };

    private static Dictionary<string, object> _BuildActorDictionary(ActorClaim actor)
    {
        var dict = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [JwtClaimTypes.Subject] = actor.SubjectId,
            [JwtClaimTypes.SessionId] = actor.SessionId.ToString("D"),
        };

        if (!string.IsNullOrWhiteSpace(actor.TenantId))
        {
            dict[UserClaimTypes.TenantId] = actor.TenantId;
        }

        if (actor.Actor is not null)
        {
            dict[JwtClaimTypes.Actor] = _BuildActorDictionary(actor.Actor);
        }

        return dict;
    }
}
