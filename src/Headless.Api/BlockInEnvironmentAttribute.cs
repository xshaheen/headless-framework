// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Blocks an MVC action or controller, or a Minimal API handler, when the host environment matches
/// <see cref="Environment"/>. When the environment matches, the endpoint returns a 404 Not Found problem-details
/// response and the handler is never invoked. All other environments pass through normally.
/// </summary>
/// <remarks>
/// A Minimal API endpoint enforces it under the <c>EnforceEndpointAttributes()</c> convention from
/// <c>Headless.Api.MinimalApi</c>, which <c>MapApiSurface</c> applies to every surface endpoint. Without the convention
/// the endpoint keeps serving while Headless.OpenApi leaves it out of the document.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class BlockInEnvironmentAttribute(string environment)
    : Attribute,
        IAsyncResourceFilter,
        IEnvironmentRestrictionMetadata
{
    /// <summary>Gets the environment name in which the endpoint is blocked.</summary>
    public string Environment { get; } = environment;

    /// <inheritdoc/>
    public bool IsAvailableIn(IHostEnvironment environment)
    {
        Argument.IsNotNull(environment);

        return !environment.IsEnvironment(Environment);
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
