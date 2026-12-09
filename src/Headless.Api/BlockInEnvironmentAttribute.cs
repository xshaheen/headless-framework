// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Blocks an MVC action or controller, or a Minimal API endpoint, when the host environment matches
/// <see cref="Environment"/>. When the environment matches, the endpoint answers 404 Not Found and no code of the
/// endpoint runs. All other environments pass through normally.
/// </summary>
/// <remarks>
/// Routing enforces it once <c>AddHeadlessProblemDetails()</c> (which <c>AddHeadless()</c> calls) is registered: an
/// endpoint excluded from the environment is never matched, so the request gets the 404 it would get if the endpoint
/// did not exist, which <c>UseHeadless()</c> writes as problem details. It needs no convention, and the environment is
/// judged once per endpoint, not per request. Headless.OpenApi leaves the endpoint out of documents generated there.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class BlockInEnvironmentAttribute(string environment) : Attribute, IEnvironmentRestrictionMetadata
{
    /// <summary>Gets the environment name in which the endpoint is blocked.</summary>
    public string Environment { get; } = environment;

    /// <inheritdoc/>
    public bool IsAvailableIn(IHostEnvironment environment)
    {
        Argument.IsNotNull(environment);

        return !environment.IsEnvironment(Environment);
    }
}
