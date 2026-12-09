// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Restricts an MVC action or controller, or a Minimal API handler, to one host environment. When the current
/// environment does not match <see cref="Environment"/>, the endpoint returns a 404 Not Found problem-details response
/// and the handler is never invoked. Matching environments pass through normally.
/// </summary>
/// <remarks>
/// A Minimal API endpoint enforces it under the <c>EnforceEndpointAttributes()</c> convention from
/// <c>Headless.Api.MinimalApi</c>, which <c>MapApiSurface</c> applies to every surface endpoint. Without the convention
/// the endpoint keeps serving while Headless.OpenApi leaves it out of the document.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireEnvironmentAttribute(string environment)
    : Attribute,
        IAsyncResourceFilter,
        IEnvironmentRestrictionMetadata
{
    /// <summary>Gets the environment name required to access the endpoint.</summary>
    public string Environment { get; } = environment;

    /// <inheritdoc/>
    public bool IsAvailableIn(IHostEnvironment environment)
    {
        Argument.IsNotNull(environment);

        return environment.IsEnvironment(Environment);
    }

    /// <inheritdoc/>
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var env = services.GetRequiredService<IWebHostEnvironment>();

        if (IsAvailableIn(env))
        {
            await next().ConfigureAwait(false);

            return;
        }

        await EnvironmentRestriction.WriteNotFoundAsync(context.HttpContext).ConfigureAwait(false);
    }
}
