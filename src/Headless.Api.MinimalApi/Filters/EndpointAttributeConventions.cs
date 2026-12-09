// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Makes the request attributes a Minimal API endpoint carries act on it as MVC makes them act on an action:
/// <see cref="RequireIfMatchAttribute"/>, every <see cref="IEnvironmentRestrictionMetadata"/> such as
/// <see cref="RequireEnvironmentAttribute"/> and <see cref="BlockInEnvironmentAttribute"/>, and
/// <see cref="VaryByAcceptLanguageAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each check reads only the request, so it wraps the request delegate from a final convention. A final convention runs
/// once the handler's attributes and every group and endpoint convention have added their metadata; a regular
/// convention on a group runs before the handler's attributes join the metadata and would miss them.
/// </para>
/// <para>
/// An endpoint that carries none of the attributes runs unwrapped. A check applied from several places (a surface, a
/// group, the endpoint's own convention method) wraps the endpoint once. An MVC action is left alone, because MVC
/// already runs these attributes as filters.
/// </para>
/// </remarks>
internal static class EndpointAttributeConventions
{
    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate with the check of each attribute it carries.</summary>
    public static void Apply(EndpointBuilder endpoint)
    {
        if (_IsMvcAction(endpoint))
        {
            return;
        }

        // Innermost first: the environment check wraps last, so an endpoint that does not exist here answers 404 before
        // any other check runs, as an MVC resource filter answers before action filters.
        if (endpoint.Metadata.OfType<VaryByAcceptLanguageAttribute>().Any())
        {
            AcceptLanguageVary.Apply(endpoint);
        }

        _ApplyIfMatch(endpoint);
        _ApplyEnvironment(endpoint);
    }

    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate with the <c>If-Match</c> check when it requires one.</summary>
    public static void ApplyIfMatch(EndpointBuilder endpoint)
    {
        if (!_IsMvcAction(endpoint))
        {
            _ApplyIfMatch(endpoint);
        }
    }

    private static void _ApplyIfMatch(EndpointBuilder endpoint)
    {
        if (
            endpoint.Metadata.Contains(IfMatchAppliedMarker.Instance)
            || endpoint.RequestDelegate is not { } next
            || !endpoint.Metadata.OfType<RequireIfMatchAttribute>().Any()
        )
        {
            return;
        }

        endpoint.Metadata.Add(IfMatchAppliedMarker.Instance);
        endpoint.RequestDelegate = context =>
            IfMatchRequestValidator.Validate(context) is { } problem
                ? TypedResults.Problem(problem).ExecuteAsync(context)
                : next(context);
    }

    private static void _ApplyEnvironment(EndpointBuilder endpoint)
    {
        if (endpoint.Metadata.Contains(EnvironmentAppliedMarker.Instance) || endpoint.RequestDelegate is not { } next)
        {
            return;
        }

        IEnvironmentRestrictionMetadata[] restrictions =
        [
            .. endpoint.Metadata.OfType<IEnvironmentRestrictionMetadata>(),
        ];

        if (restrictions.Length == 0)
        {
            return;
        }

        endpoint.Metadata.Add(EnvironmentAppliedMarker.Instance);
        endpoint.RequestDelegate = context =>
        {
            var environment = context.RequestServices.GetRequiredService<IHostEnvironment>();

            foreach (var restriction in restrictions)
            {
                if (!restriction.IsAvailableIn(environment))
                {
                    return EnvironmentRestriction.WriteNotFoundAsync(context);
                }
            }

            return next(context);
        };
    }

    // An MVC endpoint carries its action descriptor; MVC runs the same attributes as filters on it.
    private static bool _IsMvcAction(EndpointBuilder endpoint) => endpoint.Metadata.OfType<ActionDescriptor>().Any();

    private sealed class IfMatchAppliedMarker
    {
        public static readonly IfMatchAppliedMarker Instance = new();
    }

    private sealed class EnvironmentAppliedMarker
    {
        public static readonly EnvironmentAppliedMarker Instance = new();
    }
}
