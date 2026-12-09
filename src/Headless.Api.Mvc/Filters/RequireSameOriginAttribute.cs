// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Api;

/// <summary>
/// Refuses, with 403 <c>g:cross_origin_request_refused</c>, every request to the action, or to every action of the
/// controller, that does not come from the request's own origin. Apply it to an action a browser reaches with the
/// user's cookies, so a page on another site, or on a sibling subdomain, cannot act or read as the user.
/// </summary>
/// <remarks>
/// <see cref="SameOriginRequest.IsAllowed"/> decides, before model binding and the action run. The check is exact and
/// ignores CORS: an origin a CORS policy allows is still refused. For Minimal API endpoints, route groups, or every
/// controller at once, use the <c>RequireSameOrigin()</c> endpoint convention from <c>Headless.Api</c>. When both
/// apply, the attribute's <see cref="MissingOriginPolicy"/> wins, and an action's attribute wins over its
/// controller's. MVC runs the attribute as a filter, so on a Minimal API handler it guards nothing: use the
/// convention there.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class RequireSameOriginAttribute : Attribute, IAuthorizationFilter, ISameOriginMetadata
{
    /// <summary>
    /// Gets or sets how the action answers a request that carries neither <c>Origin</c> nor <c>Sec-Fetch-Site</c>,
    /// which a native app, a server, or a script sends. Defaults to <see cref="MissingOriginPolicy.AllowSafeMethods"/>,
    /// which passes safe methods and refuses writes.
    /// </summary>
    public MissingOriginPolicy MissingOriginPolicy { get; set; }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        Argument.IsNotNull(context);

        // The routed endpoint lists the controller's and the action's attributes and any MapControllers() convention;
        // resolving over all of them gives the action's own attribute the say and keeps this filter and the
        // convention's check on one answer.
        var deciding = context.HttpContext.GetEndpoint()?.Metadata is { } metadata
            ? SameOriginGuard.Resolve(metadata) ?? this
            : this;

        if (!SameOriginRequest.IsAllowed(context.HttpContext.Request, deciding.MissingOriginPolicy))
        {
            context.Result = new ObjectResult(SameOriginGuard.CreateRefusal(context.HttpContext))
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }
    }
}
