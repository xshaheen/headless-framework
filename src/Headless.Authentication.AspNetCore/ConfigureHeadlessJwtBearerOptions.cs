// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // Topic file: scheme registration record paired with its JwtBearerOptions configurator.

internal sealed record HeadlessJwtBearerSchemeRegistration(
    string Scheme,
    string? Realm,
    Action<HeadlessAuthenticationAspNetCoreOptions>? ConfigureAspNetCore
);

/// <summary>
/// Configures <see cref="JwtBearerOptions"/> for Headless-issued JWTs across one or more explicitly registered
/// authentication schemes and JWT realms. Base <see cref="TokenValidationParameters"/> are applied in
/// <see cref="IConfigureNamedOptions{TOptions}"/> so caller delegates can override individual parameters, while event
/// chaining (automatic store liveness for <c>act</c> impersonation tokens, opt-in <c>sid</c> liveness, and optional
/// <c>Token-Expired</c> header) runs in <see cref="IPostConfigureOptions{TOptions}"/> without clobbering caller events.
/// </summary>
internal sealed class ConfigureHeadlessJwtBearerOptions
    : IConfigureNamedOptions<JwtBearerOptions>,
        IPostConfigureOptions<JwtBearerOptions>
{
    private readonly JwtSigningKeyRegistry _keyRegistry;
    private readonly IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions> _aspNetCoreOptionsMonitor;
    private readonly Dictionary<string, HeadlessJwtBearerSchemeRegistration> _registrations;
    private readonly TimeProvider _timeProvider;

    public ConfigureHeadlessJwtBearerOptions(
        JwtSigningKeyRegistry keyRegistry,
        IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions> aspNetCoreOptionsMonitor,
        IEnumerable<HeadlessJwtBearerSchemeRegistration> registrations,
        TimeProvider timeProvider
    )
    {
        _keyRegistry = Argument.IsNotNull(keyRegistry);
        _aspNetCoreOptionsMonitor = Argument.IsNotNull(aspNetCoreOptionsMonitor);
        _timeProvider = Argument.IsNotNull(timeProvider);

        _registrations = new Dictionary<string, HeadlessJwtBearerSchemeRegistration>(StringComparer.Ordinal);

        foreach (var reg in Argument.IsNotNull(registrations))
        {
            _registrations[reg.Scheme] = reg;
        }
    }

    public void Configure(JwtBearerOptions options) => Configure(Options.DefaultName, options);

    public void Configure(string? name, JwtBearerOptions options)
    {
        if (!_TryResolveScheme(name, out var aspNetCoreOptions, out var realm))
        {
            return;
        }

        var (jwtOptions, _) = _keyRegistry.GetRealm(realm);

        options.MapInboundClaims = false;
        options.TimeProvider = _timeProvider;

        var tvp = options.TokenValidationParameters;
        tvp.ValidateIssuer = true;
        tvp.ValidIssuer = jwtOptions.Issuer;
        tvp.ValidateAudience = true;
        tvp.ValidAudiences = jwtOptions.Audiences;
        tvp.ValidateIssuerSigningKey = true;
        tvp.ValidTypes = [jwtOptions.TokenType];
        tvp.RequireSignedTokens = true;
        tvp.RequireExpirationTime = true;
        tvp.ValidateLifetime = true;
        tvp.ClockSkew = jwtOptions.ClockSkew;
        tvp.NameClaimType = aspNetCoreOptions.NameClaimType;
        tvp.RoleClaimType = UserClaimTypes.Roles;

        // Resolve validation keys dynamically on every token validation so hot signing-key rotation via
        // IOptionsMonitor takes effect without host restart AND enforces per-key algorithm pinning.
        tvp.IssuerSigningKeyResolver = (_, securityToken, kid, _) =>
        {
            var (_, liveKeySet) = _keyRegistry.GetRealm(realm);
            var alg = securityToken is JsonWebToken jwt ? jwt.Alg : null;
            return liveKeySet.ResolveValidationKeys(kid, alg);
        };

        tvp.AlgorithmValidator = (algorithm, _, _, _) =>
        {
            var (_, liveKeySet) = _keyRegistry.GetRealm(realm);
            return liveKeySet.ValidAlgorithms.Contains(algorithm, StringComparer.Ordinal);
        };

        tvp.LifetimeValidator = (notBefore, expires, _, parameters) =>
        {
            if (parameters.RequireExpirationTime && !expires.HasValue)
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var skew = parameters.ClockSkew;

            if (notBefore.HasValue && now + skew < notBefore.Value)
            {
                throw new SecurityTokenNotYetValidException("The token is not yet valid.")
                {
                    NotBefore = notBefore.Value,
                };
            }

            if (expires.HasValue && now - skew >= expires.Value)
            {
                throw new SecurityTokenExpiredException("The token has expired.") { Expires = expires.Value };
            }

            return true;
        };
    }

    public void PostConfigure(string? name, JwtBearerOptions options)
    {
        if (!_TryResolveScheme(name, out var aspNetCoreOptions, out _))
        {
            return;
        }

        // ASP.NET Core ignores options.Events whenever EventsType is configured, which would silently disable
        // automatic impersonation/session liveness checks and Token-Expired headers.
        if (options.EventsType is not null)
        {
            throw new InvalidOperationException(
                $"JwtBearer scheme '{name}' cannot set EventsType when configured via AddHeadlessJwtBearer because "
                    + "ASP.NET Core replaces options.Events and would bypass Headless liveness enforcement. "
                    + "Attach custom handlers on options.Events instead."
            );
        }

        var existingEvents = options.Events ?? new JwtBearerEvents();
        JwtTokenSourceResolver.Attach(existingEvents, aspNetCoreOptions.Transport);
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
                aspNetCoreOptions.ValidateSessionLivenessOnAllRequests
                || (isImpersonating && aspNetCoreOptions.ValidateImpersonationLiveness);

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

            try
            {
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
            }
            catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                context.NoResult();
            }
        };

        if (aspNetCoreOptions.WriteTokenExpiredHeader)
        {
            var previousOnAuthenticationFailed = existingEvents.OnAuthenticationFailed;

            existingEvents.OnAuthenticationFailed = async context =>
            {
                if (previousOnAuthenticationFailed is not null)
                {
                    await previousOnAuthenticationFailed(context).ConfigureAwait(false);
                }

                if (context.Exception is SecurityTokenExpiredException && !context.Response.HasStarted)
                {
                    context.Response.Headers["Token-Expired"] = "true";
                }
            };
        }

        options.Events = existingEvents;
    }

    private bool _TryResolveScheme(
        string? name,
        out HeadlessAuthenticationAspNetCoreOptions resolvedOptions,
        out string? realm
    )
    {
        var defaultOptions = _aspNetCoreOptionsMonitor.CurrentValue;

        if (!string.IsNullOrEmpty(name) && _registrations.TryGetValue(name, out var registration))
        {
            resolvedOptions = defaultOptions.Clone();
            resolvedOptions.AuthenticationScheme = registration.Scheme;

            if (registration.Realm is not null)
            {
                resolvedOptions.Realm = registration.Realm;
            }

            if (registration.ConfigureAspNetCore is not null)
            {
                registration.ConfigureAspNetCore(resolvedOptions);
                new HeadlessAuthenticationAspNetCoreOptionsValidator().ValidateAndThrow(resolvedOptions);
            }

            realm = resolvedOptions.Realm;
            return true;
        }

        resolvedOptions = defaultOptions;
        realm = null;
        return false;
    }
}
