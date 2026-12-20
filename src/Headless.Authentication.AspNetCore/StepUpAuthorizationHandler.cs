// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Checks;
using Headless.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Authentication;

/// <summary>
/// Evaluates <see cref="StepUpAuthorizationRequirement"/> against the authoritative session's per-factor proof
/// timestamps (when <see cref="ISessionStore"/> is registered and <c>sid</c> is present) or against the JWT's
/// <c>amr</c>, <c>acr</c>, and <c>auth_time</c> claims. Fails with <see cref="AuthorizationFailureReason"/> carrying
/// the localized step-up message.
/// </summary>
internal sealed class StepUpAuthorizationHandler(IServiceProvider serviceProvider, TimeProvider timeProvider)
    : IAuthorizationHandler
{
    private readonly IServiceProvider _serviceProvider = Argument.IsNotNull(serviceProvider);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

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

        if (context.User.Identity?.IsAuthenticated != true)
        {
            // Leave pending so ASP.NET Core challenges with 401 Unauthorized.
            return;
        }

        var sessionStore = _serviceProvider.GetService<ISessionStore>();
        SessionRecord? session = null;

        if (sessionStore is not null && context.User.TryGetSessionId(out var sessionId))
        {
            var isActive = await sessionStore.IsActiveAsync(sessionId, CancellationToken.None).ConfigureAwait(false);

            if (!isActive)
            {
                context.Fail(new AuthorizationFailureReason(this, AuthenticationErrors.SessionInactive().Description));
                return;
            }

            var stored = await sessionStore.GetAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            session = stored?.Session;
        }

        var evaluator = _serviceProvider.GetService<IAuthenticationFlowEvaluator>();
        var subjectFromClaims = session is null ? _BuildSubjectFromClaims(context.User, _timeProvider) : null;
        var roles = context.User.FindAll(UserClaimTypes.Roles).Select(static c => c.Value).ToArray();

        foreach (var requirement in requirements)
        {
            var decision = evaluator is not null
                ? await evaluator
                    .EvaluateAsync(
                        new FlowEvaluationContext
                        {
                            Session = session,
                            Subject = subjectFromClaims,
                            Roles = roles,
                            Requirement = requirement.Requirement,
                            TenantId = context.User.FindFirst(UserClaimTypes.TenantId)?.Value,
                        },
                        CancellationToken.None
                    )
                    .ConfigureAwait(false)
                : _EvaluateInline(session, subjectFromClaims, requirement.Requirement, _timeProvider);

            if (decision.IsAllowed)
            {
                context.Succeed(requirement);
            }
            else
            {
                context.Fail(new AuthorizationFailureReason(this, AuthenticationErrors.StepUpRequired().Description));
            }
        }
    }

    private static VerifiedSubject _BuildSubjectFromClaims(ClaimsPrincipal principal, TimeProvider timeProvider)
    {
        var subjectId = principal.FindFirst(JwtClaimTypes.Subject)?.Value
            ?? principal.FindFirst(UserClaimTypes.UserId)?.Value
            ?? string.Empty;

        var acr = principal.FindFirst(JwtClaimTypes.AuthenticationContextClassReference)?.Value;
        var assurance = _ParseAcr(acr);

        var authTimeClaim = principal.FindFirst(JwtClaimTypes.AuthenticationTime)?.Value;
        var provedAt = long.TryParse(authTimeClaim, CultureInfo.InvariantCulture, out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : DateTimeOffset.MinValue;

        var amrClaims = principal.FindAll(JwtClaimTypes.AuthenticationMethod).Select(static c => c.Value).ToList();
        var proofs = new List<AuthenticationMethodProof>(amrClaims.Count);

        foreach (var method in amrClaims)
        {
            proofs.Add(
                new AuthenticationMethodProof
                {
                    Method = method,
                    AssuranceLevel = assurance,
                    ProvedAt = provedAt == DateTimeOffset.MinValue ? timeProvider.GetUtcNow() : provedAt,
                }
            );
        }

        if (proofs.Count == 0 && assurance > AssuranceLevel.None)
        {
            proofs.Add(
                new AuthenticationMethodProof
                {
                    Method = AuthenticationMethodNames.External,
                    AssuranceLevel = assurance,
                    ProvedAt = provedAt == DateTimeOffset.MinValue ? timeProvider.GetUtcNow() : provedAt,
                }
            );
        }

        return new VerifiedSubject
        {
            SubjectId = subjectId,
            TenantId = principal.FindFirst(UserClaimTypes.TenantId)?.Value,
            Roles = [.. principal.FindAll(UserClaimTypes.Roles).Select(static c => c.Value)],
            Proofs = proofs,
        };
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
        TimeProvider timeProvider
    )
    {
        var proofs = session?.FactorProofs ?? subject?.Proofs ?? [];
        var cutoff = requirement.MaxAge.HasValue
            ? timeProvider.GetUtcNow() - requirement.MaxAge.Value
            : (DateTimeOffset?)null;
        var eligible = cutoff.HasValue ? proofs.Where(p => p.ProvedAt >= cutoff.Value).ToArray() : proofs;

        if (VerifiedSubject.ComputeAssuranceLevel(eligible) < requirement.MinimumAssurance)
        {
            return FlowEvaluationResult.RequireStepUp(
                requirement.MinimumAssurance,
                requirement.RequiredMethods,
                requirement.MaxAge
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
                    requirement.MaxAge
                );
            }
        }

        return FlowEvaluationResult.Allow();
    }
}
