// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Security.Claims;
using Headless.Checks;
using Headless.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication;

internal sealed class JwtAccessTokenIssuer(
    JwtSigningKeyRegistry keyRegistry,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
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

    private readonly JwtSigningKeyRegistry _keyRegistry = Argument.IsNotNull(keyRegistry);
    private readonly IGuidGenerator _guidGenerator = Argument.IsNotNull(guidGenerator);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IReadOnlyList<IClaimsEnricher> _enrichers = [.. Argument.IsNotNull(enrichers)];
    private readonly JsonWebTokenHandler _tokenHandler = new() { SetDefaultTimesOnTokenCreation = false };

    public async Task<AccessTokenIssued> IssueAsync(
        AccessTokenIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Session);

        var (options, keySet) = _keyRegistry.GetRealm(request.Realm);
        var session = request.Session;
        var now = _timeProvider.GetUtcNow();

        var lifetime = _ResolveLifetime(options, session, request.AccessTokenLifetime);

        // Clamp access token expiry so it never outlives the session's absolute deadline, and refuse already-expired
        // sessions rather than extending them. When the session came from a store with its own clock (e.g. PostgreSQL
        // or SQL Server), project AbsoluteExpiresAt onto the host TimeProvider via StoreClockOffset so host/DB skew or
        // an advanced FakeTimeProvider succeeds while caller edits to AbsoluteExpiresAt are still honored.
        var absoluteExpiresAt = session.StoreClockOffset is { } offset
            ? _AddClamped(session.AbsoluteExpiresAt, offset)
            : session.AbsoluteExpiresAt;

        if (absoluteExpiresAt <= now)
        {
            throw new InvalidOperationException("Cannot issue an access token for an already-expired session.");
        }

        var remaining = absoluteExpiresAt - now;
        var expiresAt = lifetime >= remaining ? absoluteExpiresAt : now + lifetime;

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

        var accountId = session.AccountId ?? request.Subject?.AccountId;

        if (!string.IsNullOrWhiteSpace(accountId))
        {
            claims[UserClaimTypes.AccountId] = accountId;
        }

        if (!string.IsNullOrWhiteSpace(session.AccountType))
        {
            claims[UserClaimTypes.AccountType] = session.AccountType;
        }

        if (options.Audiences.Count == 1)
        {
            claims[JwtClaimTypes.Audience] = options.Audiences[0];
        }
        else if (options.Audiences.Count > 1)
        {
            claims[JwtClaimTypes.Audience] = options.Audiences.ToArray();
        }

        if (session.FactorProofs.Count > 0)
        {
            var methods = session.FactorProofs.Select(static p => p.Method).Distinct(StringComparer.Ordinal).ToList();

            // Automatically include RFC 8176 "mfa" whenever combined proofs achieve AAL2+.
            if (
                session.AssuranceLevel >= AssuranceLevel.Aal2
                && !methods.Contains(AuthenticationMethodNames.MultiFactor, StringComparer.Ordinal)
            )
            {
                methods.Add(AuthenticationMethodNames.MultiFactor);
            }

            claims[JwtClaimTypes.AuthenticationMethod] = methods.ToArray();

            if (session.LatestAuthenticationAt is { } authTime)
            {
                claims[JwtClaimTypes.AuthenticationTime] = authTime.ToUnixTimeSeconds();
            }
        }

        if (session.Impersonation is { } impersonation)
        {
            claims[JwtClaimTypes.Actor] = _BuildActorDictionary(impersonation.ActorChain);
        }

        var emitNotBefore = options.EmitNotBefore ?? (options.ClockSkew > TimeSpan.Zero);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            TokenType = options.TokenType,
            IssuedAt = now.UtcDateTime,
            NotBefore = emitNotBefore ? now.UtcDateTime : null,
            Expires = expiresAt.UtcDateTime,
            Claims = claims,
            SigningCredentials = keySet.ActiveSigningCredentials,
        };

        var token = _tokenHandler.CreateToken(descriptor);

        return new AccessTokenIssued
        {
            Token = token,
            TokenId = tokenId,
            IssuedAt = now,
            ExpiresAt = expiresAt,
            KeyId = keySet.ActiveKeyId,
        };
    }

    private static TimeSpan _ResolveLifetime(JwtTokenOptions options, SessionRecord session, TimeSpan? requestOverride)
    {
        if (requestOverride is { } custom)
        {
            Argument.IsPositive(custom, paramName: nameof(AccessTokenIssueRequest.AccessTokenLifetime));
            return custom;
        }

        if (session.Impersonation is not null)
        {
            return options.ImpersonationAccessTokenLifetime;
        }

        if (
            !string.IsNullOrWhiteSpace(session.AccountType)
            && options.AccountTypeAccessTokenLifetimes.TryGetValue(session.AccountType, out var accountTypeLifetime)
        )
        {
            return accountTypeLifetime;
        }

        return options.AccessTokenLifetime;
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

    private static DateTimeOffset _AddClamped(DateTimeOffset instant, TimeSpan offset)
    {
        if (offset > DateTimeOffset.MaxValue - instant)
        {
            return DateTimeOffset.MaxValue;
        }

        if (offset < DateTimeOffset.MinValue - instant)
        {
            return DateTimeOffset.MinValue;
        }

        return instant + offset;
    }
}
