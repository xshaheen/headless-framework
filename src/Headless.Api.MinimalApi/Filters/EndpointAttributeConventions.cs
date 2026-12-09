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
/// It runs from a final convention, once the handler's attributes and every group and endpoint convention have added
/// their metadata; a regular convention on a group runs before the handler's attributes join the metadata. The host
/// environment cannot change while the app runs, so the environment is judged once, here: an endpoint missing from it
/// answers 404 and nothing else, and an available one pays nothing per request.
/// </para>
/// <para>
/// A check applied from several places (a surface, a group, the endpoint's own convention method) applies once. On an
/// MVC action, MVC already runs the action's and controller's attributes as filters, and its <c>If-Match</c> filter reads
/// the endpoint's metadata, so only an environment or <c>Vary</c> attribute that a convention added as metadata
/// (<c>MapControllers().WithMetadata(...)</c>) is enforced here.
/// </para>
/// </remarks>
internal static class EndpointAttributeConventions
{
    /// <summary>Applies the check of each attribute <paramref name="endpoint"/> carries.</summary>
    public static void Apply(EndpointBuilder endpoint)
    {
        var (ifMatch, vary, environment) = (false, false, false);

        foreach (var item in endpoint.Metadata)
        {
            ifMatch |= item is RequireIfMatchAttribute;
            vary |= item is VaryByAcceptLanguageAttribute;
            environment |= item is IEnvironmentRestrictionMetadata;
        }

        if (!ifMatch && !vary && !environment)
        {
            return;
        }

        var mvcFilters = vary || environment ? _MvcFilters(endpoint) : null;

        if (vary && endpoint.Metadata.OfType<VaryByAcceptLanguageAttribute>().Any(x => mvcFilters?.Contains(x) != true))
        {
            AcceptLanguageVary.Apply(endpoint);
        }

        if (ifMatch)
        {
            ApplyIfMatch(endpoint);
        }

        // Last, so an endpoint missing from this environment answers 404 in place of every check above; the request
        // wrappers skip an endpoint already found missing, so a later convention cannot put a check in front of it.
        if (environment)
        {
            _ApplyEnvironment(endpoint, mvcFilters);
        }
    }

    /// <summary>Wraps <paramref name="endpoint"/>'s request delegate with the <c>If-Match</c> check when it requires one.</summary>
    public static void ApplyIfMatch(EndpointBuilder endpoint)
    {
        if (
            endpoint.Metadata.Contains(IfMatchAppliedMarker.Instance)
            || EnvironmentRestriction.IsUnavailable(endpoint)
            || endpoint.RequestDelegate is not { } next
            || _IsMvcAction(endpoint)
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

    private static void _ApplyEnvironment(EndpointBuilder endpoint, HashSet<object>? mvcFilters)
    {
        // Again on each later run, so a wrapper another convention added since sits behind the 404.
        if (EnvironmentRestriction.IsUnavailable(endpoint))
        {
            EnvironmentRestriction.MarkUnavailable(endpoint);

            return;
        }

        if (endpoint.Metadata.Contains(EnvironmentAppliedMarker.Instance))
        {
            return;
        }

        endpoint.Metadata.Add(EnvironmentAppliedMarker.Instance);
        var environment = endpoint.ApplicationServices.GetRequiredService<IHostEnvironment>();

        foreach (var restriction in endpoint.Metadata.OfType<IEnvironmentRestrictionMetadata>())
        {
            if (mvcFilters?.Contains(restriction) != true && !restriction.IsAvailableIn(environment))
            {
                EnvironmentRestriction.MarkUnavailable(endpoint);

                return;
            }
        }
    }

    // An MVC action's endpoint carries its descriptor; MVC checks If-Match there with its own filter.
    private static bool _IsMvcAction(EndpointBuilder endpoint) => endpoint.Metadata.OfType<ActionDescriptor>().Any();

    // The filters MVC runs on an action endpoint, which it also copies into the endpoint's metadata; null for an endpoint
    // that is not an MVC action. Compared by reference, so the same attribute added again as metadata still counts.
    private static HashSet<object>? _MvcFilters(EndpointBuilder endpoint)
    {
        return endpoint.Metadata.OfType<ActionDescriptor>().FirstOrDefault() is { } action
            ? new HashSet<object>(
                action.FilterDescriptors?.Select(x => (object)x.Filter) ?? [],
                ReferenceEqualityComparer.Instance
            )
            : null;
    }

    private sealed class IfMatchAppliedMarker
    {
        public static readonly IfMatchAppliedMarker Instance = new();
    }

    private sealed class EnvironmentAppliedMarker
    {
        public static readonly EnvironmentAppliedMarker Instance = new();
    }
}
