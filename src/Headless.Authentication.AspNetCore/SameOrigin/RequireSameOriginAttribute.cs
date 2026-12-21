// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.AspNetCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Authentication;

/// <summary>
/// Refuses requests to an MVC controller or action unless they pass <see cref="SameOriginOptions"/>, answering HTTP 403
/// before model binding. Apply to cookie-authenticating endpoints such as refresh and logout.
/// </summary>
/// <remarks>
/// For Minimal API endpoints or route groups, call <c>RequireSameOrigin()</c> instead; attributes alone are metadata
/// on Minimal API handlers and do not run as filters.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class RequireSameOriginAttribute : Attribute, IAuthorizationFilter
{
    /// <inheritdoc/>
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var problem = SameOriginRequestValidator.Validate(context.HttpContext);

        if (problem is not null)
        {
            context.Result = new ObjectResult(problem) { StatusCode = problem.Status };
        }
    }
}
