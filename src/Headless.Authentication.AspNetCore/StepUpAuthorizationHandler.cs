// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Authentication.AspNetCore;
using Headless.Checks;
using Headless.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: structured failure reason paired with StepUpAuthorizationHandler.

/// <summary>
/// Structured authorization failure reason emitted by Headless step-up and impersonation-guard handlers so custom
/// <c>IAuthorizationMiddlewareResultHandler</c> implementations can return typed problem details without parsing
/// localized error strings.
/// </summary>
public sealed class StepUpAuthorizationFailureReason(
    IAuthorizationHandler handler,
    string errorCode,
    string message,
    FlowEvaluationResult? evaluationResult = null
) : AuthorizationFailureReason(handler, message)
{
    /// <summary>Machine-readable error code (e.g., <c>auth:step_up_required</c>, <c>auth:impersonation_not_allowed</c>).</summary>
    public string ErrorCode { get; } = Argument.IsNotNullOrWhiteSpace(errorCode);

    /// <summary>Optional flow evaluation details describing the missing assurance level, methods, or freshness.</summary>
    public FlowEvaluationResult? EvaluationResult { get; } = evaluationResult;
}

/// <summary>
/// Evaluates <see cref="StepUpAuthorizationRequirement"/> against the authoritative session's per-factor proof
/// timestamps (when <see cref="ISessionStore"/> is registered, <c>sid</c> is present, and
/// <see cref="HeadlessAuthenticationAspNetCoreOptions.StepUpValidationMode"/> allows store reads) or against the JWT's
/// <c>amr</c>, <c>acr</c>, and <c>auth_time</c> claims. Fails with <see cref="StepUpAuthorizationFailureReason"/>.
/// </summary>
internal sealed class StepUpAuthorizationHandler(
    IServiceProvider serviceProvider,
    TimeProvider timeProvider,
    IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions>? optionsMonitor = null,
    IHttpContextAccessor? httpContextAccessor = null
) : IAuthorizationHandler
{
    private readonly IServiceProvider _serviceProvider = Argument.IsNotNull(serviceProvider);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<HeadlessAuthenticationAspNetCoreOptions>? _optionsMonitor = optionsMonitor;
    private readonly IHttpContextAccessor? _httpContextAccessor = httpContextAccessor;

    public async Task HandleAsync(AuthorizationHandlerContext context)
    {
        List<StepUpAuthorizationRequirement>? requirements = null;

        foreach (var requirement in context.Requirements)
        {
            if (requirement is StepUpAuthorizationRequirement stepUp)
            {
                (requirements ??= []).Add(stepUp);
            }
        }

        if (requirements is null)
        {
            return;
        }

        if (!HeadlessAuthenticationPrincipalExtensions.HasAuthenticatedIdentity(context.User))
        {
            // Leave pending so ASP.NET Core challenges with 401 Unauthorized.
            return;
        }

        var cancellationToken = (context.Resource as HttpContext)?.RequestAborted
            ?? _httpContextAccessor?.HttpContext?.RequestAborted
            ?? CancellationToken.None;

        var validationMode = _optionsMonitor?.CurrentValue.StepUpValidationMode
            ?? StepUpValidationMode.StoreWhenAvailable;
        var sessionStore =
            validationMode == StepUpValidationMode.StoreWhenAvailable
                ? _serviceProvider.GetService<ISessionStore>()
                : null;
        SessionRecord? session = null;

        if (sessionStore is not null && context.User.TryGetSessionId(out var sessionId))
        {
            session = await sessionStore.GetActiveAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var principalSub = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                context.User,
                JwtClaimTypes.Subject
            )
                ?? HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                    context.User,
                    UserClaimTypes.UserId
                );

            var realmMatches = true;

            if (
                session is not null
                && HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                    context.User,
                    JwtClaimTypes.Issuer
                )
                    is { } tokenIssuer
                && _serviceProvider.GetService<JwtSigningKeyRegistry>() is not null
                && _serviceProvider.GetService<IOptionsMonitor<JwtTokenOptions>>() is { } jwtOptionsMonitor
            )
            {
                var realmKey = string.IsNullOrWhiteSpace(session.Realm) ? Options.DefaultName : session.Realm;
                var realmIssuer = jwtOptionsMonitor.Get(realmKey).Issuer;
                realmMatches =
                    !string.IsNullOrEmpty(realmIssuer)
                    && string.Equals(realmIssuer, tokenIssuer, StringComparison.Ordinal);
            }

            if (
                session is null
                || string.IsNullOrEmpty(principalSub)
                || !string.Equals(session.SubjectId, principalSub, StringComparison.Ordinal)
                || !realmMatches
            )
            {
                var error = context.User.IsImpersonating()
                    ? AuthenticationErrors.ImpersonationInactive()
                    : AuthenticationErrors.SessionInactive();
                context.Fail(new StepUpAuthorizationFailureReason(this, error.Code, error.Description));
                return;
            }
        }

        var evaluator = _serviceProvider.GetService<IAuthenticationFlowEvaluator>();
        var defaultStepUpMaxAge = _serviceProvider
            .GetService<IOptionsMonitor<SignInFlowPolicyOptions>>()
            ?.CurrentValue.DefaultStepUpMaxAge;
        var (subjectFromClaims, statelessNonMetaCount) = session is null
            ? _BuildSubjectFromClaims(context.User, _timeProvider)
            : (null, 0);
        var roles = HeadlessAuthenticationPrincipalExtensions
            .FindAuthenticatedAllValues(context.User, UserClaimTypes.Roles)
            .ToArray();
        var accountType = session?.AccountType
            ?? HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                context.User,
                UserClaimTypes.AccountType
            );

        foreach (var requirement in requirements)
        {
            var effectiveMaxAge = requirement.Requirement.MaxAge ?? defaultStepUpMaxAge;

            // In stateless claim mode, scalar OIDC `auth_time` records only the latest authentication event across all
            // factors, not per-factor proof times. Fail closed when MaxAge is combined with a factor-specific or
            // multi-factor requirement over multiple distinct `amr` methods so a fresh password cannot falsely refresh
            // a stale second factor.
            if (
                session is null
                && effectiveMaxAge.HasValue
                && statelessNonMetaCount > 1
                && (
                    requirement.Requirement.RequiredMethods.Count > 0
                    || requirement.Requirement.MinimumAssurance >= AssuranceLevel.Aal2
                )
            )
            {
                var stepUpError = AuthenticationErrors.StepUpRequired();
                var denied = FlowEvaluationResult.RequireStepUp(
                    requirement.Requirement.MinimumAssurance,
                    requirement.Requirement.RequiredMethods,
                    effectiveMaxAge
                );
                context.Fail(
                    new StepUpAuthorizationFailureReason(this, stepUpError.Code, stepUpError.Description, denied)
                );
                continue;
            }

            var decision = evaluator is not null
                ? await evaluator
                    .EvaluateAsync(
                        new FlowEvaluationContext
                        {
                            Session = session,
                            Subject = subjectFromClaims,
                            Roles = roles,
                            AccountType = accountType,
                            Requirement = requirement.Requirement,
                            TenantId = session?.TenantId
                                ?? HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                                    context.User,
                                    UserClaimTypes.TenantId
                                ),
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : _EvaluateInline(session, subjectFromClaims, requirement.Requirement, effectiveMaxAge, _timeProvider);

            if (decision.IsAllowed)
            {
                context.Succeed(requirement);
            }
            else
            {
                var error = AuthenticationErrors.StepUpRequired();
                context.Fail(new StepUpAuthorizationFailureReason(this, error.Code, error.Description, decision));
            }
        }
    }

    private static (VerifiedSubject Subject, int NonMetaMethodCount) _BuildSubjectFromClaims(
        ClaimsPrincipal principal,
        TimeProvider timeProvider
    )
    {
        var subjectId = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
            principal,
            JwtClaimTypes.Subject
        )
            ?? HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(principal, UserClaimTypes.UserId)
            ?? string.Empty;

        var acr = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
            principal,
            JwtClaimTypes.AuthenticationContextClassReference
        );
        var assurance = _ParseAcr(acr);
        var now = timeProvider.GetUtcNow();

        // Fail closed on missing, non-positive, unparseable, or future auth_time claims so MaxAge checks never
        // falsely pass.
        var authTimeClaim = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
            principal,
            JwtClaimTypes.AuthenticationTime
        );
        var provedAt = DateTimeOffset.MinValue;

        if (
            long.TryParse(authTimeClaim, CultureInfo.InvariantCulture, out var epoch)
            && epoch > 0
            && epoch <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
        )
        {
            var parsed = DateTimeOffset.FromUnixTimeSeconds(epoch);

            if (parsed <= now + TimeSpan.FromMinutes(5))
            {
                provedAt = parsed;
            }
        }

        var amrClaims = HeadlessAuthenticationPrincipalExtensions
            .FindAuthenticatedAllValues(principal, JwtClaimTypes.AuthenticationMethod)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var proofs = new List<AuthenticationMethodProof>(amrClaims.Count);
        var nonMetaCount = 0;

        foreach (var method in amrClaims)
        {
            var proof = new AuthenticationMethodProof
            {
                Method = method,
                AssuranceLevel = assurance,
                ProvedAt = provedAt,
            };

            if (VerifiedSubject.ResolveFactorCategory(proof) != AuthenticationFactorCategory.Metadata)
            {
                nonMetaCount++;
            }

            proofs.Add(proof);
        }

        if (proofs.Count == 0 && assurance > AssuranceLevel.None)
        {
            proofs.Add(
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.External,
                    AssuranceLevel = assurance,
                    ProvedAt = provedAt,
                }
            );
            nonMetaCount = 1;
        }

        var subject = new VerifiedSubject
        {
            SubjectId = subjectId,
            TenantId = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                principal,
                UserClaimTypes.TenantId
            ),
            AccountId = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                principal,
                UserClaimTypes.AccountId
            ),
            AccountType = HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedFirstValue(
                principal,
                UserClaimTypes.AccountType
            ),
            Roles =
            [
                .. HeadlessAuthenticationPrincipalExtensions.FindAuthenticatedAllValues(
                    principal,
                    UserClaimTypes.Roles
                ),
            ],
            Proofs = proofs,
        };

        return (subject, nonMetaCount);
    }

    private static AssuranceLevel _ParseAcr(string? acr)
    {
        return acr?.ToLowerInvariant() switch
        {
            "aal1" => AssuranceLevel.Aal1,
            "aal2" => AssuranceLevel.Aal2,
            "aal3" => AssuranceLevel.Aal3,
            _ => AssuranceLevel.None,
        };
    }

    private static FlowEvaluationResult _EvaluateInline(
        SessionRecord? session,
        VerifiedSubject? subject,
        StepUpRequirement requirement,
        TimeSpan? effectiveMaxAge,
        TimeProvider timeProvider
    )
    {
        Argument.IsPositive(effectiveMaxAge);

        var proofs = session?.FactorProofs ?? subject?.Proofs ?? [];
        var cutoff = effectiveMaxAge.HasValue
            ? timeProvider.GetUtcNow().SafeAdd(-effectiveMaxAge.Value)
            : (DateTimeOffset?)null;
        var eligible = cutoff.HasValue
            ? proofs.Where(p => p.ProvedAt > DateTimeOffset.MinValue && p.ProvedAt >= cutoff.Value).ToArray()
            : proofs;

        if (VerifiedSubject.ComputeAssuranceLevel(eligible) < requirement.MinimumAssurance)
        {
            return FlowEvaluationResult.RequireStepUp(
                requirement.MinimumAssurance,
                requirement.RequiredMethods,
                effectiveMaxAge
            );
        }

        if (requirement.RequiredMethods.Count > 0)
        {
            var set = new HashSet<string>(eligible.Select(static p => p.Method), StringComparer.Ordinal);
            var ok = requirement.RequireAllMethods
                ? requirement.RequiredMethods.All(set.Contains)
                : requirement.RequiredMethods.Any(set.Contains);

            if (!ok)
            {
                return FlowEvaluationResult.RequireStepUp(
                    requirement.MinimumAssurance,
                    requirement.RequiredMethods,
                    effectiveMaxAge
                );
            }
        }

        return FlowEvaluationResult.Allow();
    }
}
