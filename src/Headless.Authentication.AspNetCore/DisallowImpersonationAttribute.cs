// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: attribute, requirement, and handler for disallowing impersonated callers.

/// <summary>
/// Declares that an MVC controller/action or Minimal API handler cannot be invoked by an impersonated session
/// (any principal carrying an RFC 8693 <c>act</c> claim).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DisallowImpersonationAttribute : Attribute, IAuthorizationRequirementData
{
    /// <inheritdoc/>
    public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new DisallowImpersonationRequirement()];
}

/// <summary>Authorization requirement rejecting any caller carrying an RFC 8693 <c>act</c> impersonation claim.</summary>
public sealed class DisallowImpersonationRequirement : IAuthorizationRequirement
{
    public override string ToString() => nameof(DisallowImpersonationRequirement);
}

internal sealed class DisallowImpersonationAuthorizationHandler : AuthorizationHandler<DisallowImpersonationRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        DisallowImpersonationRequirement requirement
    )
    {
        if (!HeadlessAuthenticationPrincipalExtensions.HasAuthenticatedIdentity(context.User))
        {
            // Leave pending so ASP.NET Core challenges with 401 Unauthorized.
            return Task.CompletedTask;
        }

        if (context.User.IsImpersonating())
        {
            var error = AuthenticationErrors.ImpersonationNotAllowed();
            context.Fail(new StepUpAuthorizationFailureReason(this, error.Code, error.Description));
            return Task.CompletedTask;
        }

        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
