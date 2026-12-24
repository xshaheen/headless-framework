// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures built-in sign-in flow policy rules such as role-based MFA requirements.</summary>
[PublicAPI]
public sealed class SignInFlowPolicyOptions
{
    /// <summary>Role names whose bearers must achieve at least <see cref="RoleMfaAssuranceLevel"/>.</summary>
    public HashSet<string> RolesRequiringMfa { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Account types whose bearers must achieve at least <see cref="RoleMfaAssuranceLevel"/>.</summary>
    public HashSet<string> AccountTypesRequiringMfa { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Assurance level demanded for roles or account types requiring MFA. Defaults to <see cref="AssuranceLevel.Aal2"/>.</summary>
    public AssuranceLevel RoleMfaAssuranceLevel { get; set; } = AssuranceLevel.Aal2;

    /// <summary>Optional default recency window applied when a step-up check omits <see cref="StepUpRequirement.MaxAge"/>.</summary>
    public TimeSpan? DefaultStepUpMaxAge { get; set; }
}

internal sealed class SignInFlowPolicyOptionsValidator : AbstractValidator<SignInFlowPolicyOptions>
{
    public SignInFlowPolicyOptionsValidator()
    {
        RuleFor(x => x.RoleMfaAssuranceLevel).IsInEnum();
        RuleFor(x => x.DefaultStepUpMaxAge).GreaterThan(TimeSpan.Zero).When(static x => x.DefaultStepUpMaxAge.HasValue);
    }
}
