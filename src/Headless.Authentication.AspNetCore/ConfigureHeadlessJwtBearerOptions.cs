// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication.AspNetCore;

/// <summary>
/// Configures <see cref="JwtBearerOptions"/> for Headless-issued JWTs: signing keys, issuer/audience, claim-type
/// mapping, <see cref="TimeProvider"/> lifetime validation, automatic store liveness validation for <c>act</c>-bearing
/// impersonation tokens, and opt-in liveness validation for all sessions.
/// </summary>
internal sealed class ConfigureHeadlessJwtBearerOptions(
    JwtSigningKeySet keySet,
    IOptions<JwtTokenOptions> jwtOptionsAccessor,
    IOptions<HeadlessAuthenticationAspNetCoreOptions> aspNetCoreOptionsAccessor,
    TimeProvider timeProvider
) : IPostConfigureOptions<JwtBearerOptions>
{
    private readonly JwtSigningKeySet _keySet = Argument.IsNotNull(keySet);
    private readonly JwtTokenOptions _jwtOptions = Argument.IsNotNull(jwtOptionsAccessor).Value;
    private readonly HeadlessAuthenticationAspNetCoreOptions _aspNetCoreOptions = Argument
        .IsNotNull(aspNetCoreOptionsAccessor)
        .Value;
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public void PostConfigure(string? name, JwtBearerOptions options)
    {
        if (!string.Equals(name, _aspNetCoreOptions.AuthenticationScheme, StringComparison.Ordinal))
        {
            return;
        }

        options.MapInboundClaims = false;
        options.TimeProvider = _timeProvider;

        var tvp = options.TokenValidationParameters;
        tvp.ValidateIssuer = true;
        tvp.ValidIssuer = _jwtOptions.Issuer;
        tvp.ValidateAudience = true;
        tvp.ValidAudiences = _jwtOptions.Audiences;
        tvp.ValidateIssuerSigningKey = true;
        tvp.IssuerSigningKeys = _keySet.ValidationKeys;
        tvp.ValidateLifetime = true;
        tvp.ClockSkew = _jwtOptions.ClockSkew;
        tvp.NameClaimType = UserClaimTypes.Name;
        tvp.RoleClaimType = UserClaimTypes.Roles;
        tvp.LifetimeValidator = (notBefore, expires, _, parameters) =>
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var skew = parameters.ClockSkew;

            if (notBefore.HasValue && now + skew < notBefore.Value)
            {
                return false;
            }

            if (expires.HasValue && now - skew >= expires.Value)
            {
                return false;
            }

            return true;
        };

        var existingEvents = options.Events ?? new JwtBearerEvents();
        var previousOnTokenValidated = existingEvents.OnTokenValidated;

        existingEvents.OnTokenValidated = async context =>
        {
            if (previousOnTokenValidated is not null)
            {
                await previousOnTokenValidated(context).ConfigureAwait(false);

                if (context.Result?.Failure is not null)
                {
                    return;
                }
            }

            var principal = context.Principal;

            if (principal is null)
            {
                return;
            }

            var isImpersonating = principal.IsImpersonating();
            var mustCheckLiveness =
                _aspNetCoreOptions.ValidateSessionLivenessOnAllRequests
                || (isImpersonating && _aspNetCoreOptions.ValidateImpersonationLiveness);

            if (!mustCheckLiveness)
            {
                return;
            }

            if (!principal.TryGetSessionId(out var sessionId))
            {
                context.Fail(
                    isImpersonating
                        ? AuthenticationErrors.ImpersonationInactive().Description
                        : AuthenticationErrors.SessionInactive().Description
                );
                return;
            }

            var sessionStore = context.HttpContext.RequestServices.GetService<ISessionStore>();

            if (sessionStore is null)
            {
                context.Fail("ISessionStore is required to validate session or impersonation liveness.");
                return;
            }

            var isActive = await sessionStore
                .IsActiveAsync(sessionId, context.HttpContext.RequestAborted)
                .ConfigureAwait(false);

            if (!isActive)
            {
                context.Fail(
                    isImpersonating
                        ? AuthenticationErrors.ImpersonationInactive().Description
                        : AuthenticationErrors.SessionInactive().Description
                );
            }
        };

        options.Events = existingEvents;
    }
}
