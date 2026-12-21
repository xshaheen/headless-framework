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
[PublicAPI]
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

        if (context.User.Identity?.IsAuthenticated != true)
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

            if (session is null)
            {
                var error = context.User.IsImpersonating()
                    ? AuthenticationErrors.ImpersonationInactive()
                    : AuthenticationErrors.SessionInactive();
                context.Fail(new StepUpAuthorizationFailureReason(this, error.Code, error.Description));
                return;
            }
        }

        var evaluator = _serviceProvider.GetService<IAuthenticationFlowEvaluator>();
        var subjectFromClaims = session is null ? _BuildSubjectFromClaims(context.User) : null;
        var roles = context.User.FindAll(UserClaimTypes.Roles).Select(static c => c.Value).ToArray();
        var accountType = session?.AccountType ?? context.User.FindFirst(UserClaimTypes.AccountType)?.Value;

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
                            AccountType = accountType,
                            Requirement = requirement.Requirement,
                            TenantId = session?.TenantId ?? context.User.FindFirst(UserClaimTypes.TenantId)?.Value,
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : _EvaluateInline(session, subjectFromClaims, requirement.Requirement, _timeProvider);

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

    private static VerifiedSubject _BuildSubjectFromClaims(ClaimsPrincipal principal)
    {
        var subjectId = principal.FindFirst(JwtClaimTypes.Subject)?.Value
            ?? principal.FindFirst(UserClaimTypes.UserId)?.Value
            ?? string.Empty;

        var acr = principal.FindFirst(JwtClaimTypes.AuthenticationContextClassReference)?.Value;
        var assurance = _ParseAcr(acr);

        // Fail closed on missing or unparseable auth_time: keep DateTimeOffset.MinValue so MaxAge checks never
        // falsely pass by synthesizing the current wall-clock time.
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
                    ProvedAt = provedAt,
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
                    ProvedAt = provedAt,
                }
            );
        }

        return new VerifiedSubject
        {
            SubjectId = subjectId,
            TenantId = principal.FindFirst(UserClaimTypes.TenantId)?.Value,
            AccountId = principal.FindFirst(UserClaimTypes.AccountId)?.Value,
            AccountType = principal.FindFirst(UserClaimTypes.AccountType)?.Value,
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
