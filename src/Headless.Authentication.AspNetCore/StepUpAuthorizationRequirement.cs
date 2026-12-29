// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authorization;

namespace Headless.Authentication;

/// <summary>
/// ASP.NET Core authorization requirement demanding a minimum authenticator assurance level, specific authentication
/// methods, and/or recent factor proof timestamps.
/// </summary>
public sealed class StepUpAuthorizationRequirement : IAuthorizationRequirement
{
    public StepUpAuthorizationRequirement(StepUpRequirement requirement)
    {
        Argument.IsNotNull(requirement);
        Argument.IsPositive(requirement.MaxAge, "A step-up maximum age must be positive.", nameof(requirement));

        Requirement = requirement;
    }

    /// <summary>The step-up criteria evaluated by <see cref="StepUpAuthorizationHandler"/>.</summary>
    public StepUpRequirement Requirement { get; }

    public override string ToString()
    {
        return $"StepUpAuthorizationRequirement(MinimumAssurance={Requirement.MinimumAssurance}, Methods=[{string.Join(',', Requirement.RequiredMethods)}], MaxAge={Requirement.MaxAge})";
    }
}
