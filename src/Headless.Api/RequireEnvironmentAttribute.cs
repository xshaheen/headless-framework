// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Restricts an MVC action or controller, or a Minimal API endpoint, to one host environment. When the current
/// environment does not match <see cref="Environment"/>, the endpoint answers 404 Not Found and no code of the
/// endpoint runs. Matching environments pass through normally.
/// </summary>
/// <remarks>
/// Routing enforces it once <c>AddHeadlessProblemDetails()</c> (which <c>AddHeadless()</c> calls) is registered: an
/// endpoint excluded from the environment is never matched, so the request gets the 404 it would get if the endpoint
/// did not exist, which <c>UseHeadless()</c> writes as problem details. It needs no convention, and the environment is
/// judged once per endpoint, not per request. Headless.OpenApi leaves the endpoint out of documents generated there.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireEnvironmentAttribute(string environment) : Attribute, IEnvironmentRestrictionMetadata
{
    /// <summary>Gets the environment name required to access the endpoint.</summary>
    public string Environment { get; } = environment;

    /// <inheritdoc/>
    public bool IsAvailableIn(IHostEnvironment environment)
    {
        Argument.IsNotNull(environment);

        return environment.IsEnvironment(Environment);
    }
}
