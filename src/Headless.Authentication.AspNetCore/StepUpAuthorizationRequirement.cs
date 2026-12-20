// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authorization;

namespace Headless.Authentication;

/// <summary>
/// ASP.NET Core authorization requirement demanding a minimum authenticator assurance level, specific authentication
/// methods, and/or recent factor proof timestamps.
/// </summary>
[PublicAPI]
public sealed class StepUpAuthorizationRequirement(StepUpRequirement requirement) : IAuthorizationRequirement
{
    /// <summary>The step-up criteria evaluated by <see cref="StepUpAuthorizationHandler"/>.</summary>
    public StepUpRequirement Requirement { get; } = Argument.IsNotNull(requirement);

    public override string ToString()
    {
        return $"StepUpAuthorizationRequirement(MinimumAssurance={Requirement.MinimumAssurance}, Methods=[{string.Join(',', Requirement.RequiredMethods)}], MaxAge={Requirement.MaxAge})";
    }
}
