// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

internal sealed class AuthenticationFlowEvaluator(
    TimeProvider timeProvider,
    IOptionsMonitor<SignInFlowPolicyOptions> optionsMonitor,
    IEnumerable<ISignInFlowPolicy> customPolicies
) : IAuthenticationFlowEvaluator
{
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<SignInFlowPolicyOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);
    private readonly IReadOnlyList<ISignInFlowPolicy> _customPolicies = [.. Argument.IsNotNull(customPolicies)];

    public async Task<FlowEvaluationResult> EvaluateAsync(
        FlowEvaluationContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);

        var options = _optionsMonitor.CurrentValue;
        var proofs = context.Session?.FactorProofs ?? context.Subject?.Proofs ?? [];
        var achievedAssurance = VerifiedSubject.ComputeAssuranceLevel(proofs);

        // 1. Role-based and account-type-based MFA requirement
        var requiresMfa = false;

        if (options.RolesRequiringMfa.Count > 0)
        {
            var roles = context.Roles.Count > 0 ? context.Roles : (context.Subject?.Roles ?? []);

            foreach (var role in roles)
            {
                if (options.RolesRequiringMfa.Contains(role))
                {
                    requiresMfa = true;
                    break;
                }
            }
        }

        if (!requiresMfa && options.AccountTypesRequiringMfa.Count > 0)
        {
            var accountType = context.AccountType ?? context.Session?.AccountType ?? context.Subject?.AccountType;

            if (!string.IsNullOrWhiteSpace(accountType) && options.AccountTypesRequiringMfa.Contains(accountType))
            {
                requiresMfa = true;
            }
        }

        if (requiresMfa && achievedAssurance < options.RoleMfaAssuranceLevel)
        {
            return FlowEvaluationResult.RequireMfa(
                options.RoleMfaAssuranceLevel,
                reason: "Multi-factor authentication is required for this role or account type."
            );
        }

        // 2. Step-up requirement (evaluated against per-factor proof timestamps, never session creation time)
        if (context.Requirement is { } requirement)
        {
            var maxAge = requirement.MaxAge ?? options.DefaultStepUpMaxAge;

            Argument.IsPositive(maxAge, "A step-up maximum age must be positive.", nameof(context));

            var now = _timeProvider.GetUtcNow();
            var cutoff = maxAge.HasValue ? now.SafeAdd(-maxAge.Value) : (DateTimeOffset?)null;

            var eligibleProofs = cutoff.HasValue
                ? proofs.Where(p => p.ProvedAt > DateTimeOffset.MinValue && p.ProvedAt >= cutoff.Value).ToArray()
                : proofs;

            var freshAssurance = VerifiedSubject.ComputeAssuranceLevel(eligibleProofs);

            if (freshAssurance < requirement.MinimumAssurance)
            {
                return FlowEvaluationResult.RequireStepUp(
                    requirement.MinimumAssurance,
                    requirement.RequiredMethods,
                    maxAge,
                    reason: "Session does not satisfy the required assurance level or factor freshness."
                );
            }

            if (requirement.RequiredMethods.Count > 0)
            {
                var provedMethods = new HashSet<string>(
                    eligibleProofs.Select(static p => p.Method),
                    StringComparer.Ordinal
                );

                var satisfied = requirement.RequireAllMethods
                    ? requirement.RequiredMethods.All(provedMethods.Contains)
                    : requirement.RequiredMethods.Any(provedMethods.Contains);

                if (!satisfied)
                {
                    return FlowEvaluationResult.RequireStepUp(
                        requirement.MinimumAssurance,
                        requirement.RequiredMethods,
                        maxAge,
                        reason: "Session does not carry a recent proof for the required authentication method."
                    );
                }
            }
        }

        // 3. Application-supplied custom policies
        foreach (var policy in _customPolicies)
        {
            var decision = await policy.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);

            if (!decision.IsAllowed)
            {
                return decision;
            }
        }

        return FlowEvaluationResult.Allow();
    }
}
