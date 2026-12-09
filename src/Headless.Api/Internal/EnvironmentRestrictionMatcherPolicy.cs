// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Api;

/// <summary>
/// Keeps routing from selecting an endpoint whose <see cref="IEnvironmentRestrictionMetadata"/> excludes the current host
/// environment, so the request answers as if the endpoint did not exist.
/// </summary>
/// <remarks>
/// It acts before any endpoint code runs, so no wrapper, filter, or convention order can put a check in front of the
/// 404, and an MVC action and a Minimal API endpoint behave alike. The host environment cannot change while the app
/// runs, so each endpoint is judged once; routing runs the policy per request only where an unavailable endpoint can
/// match, and a host with none pays nothing.
/// </remarks>
internal sealed class EnvironmentRestrictionMatcherPolicy(IServiceProvider services)
    : MatcherPolicy,
        IEndpointSelectorPolicy
{
    // Endpoints are rebuilt when a data source changes, so the verdicts die with their endpoints.
    private readonly ConditionalWeakTable<Endpoint, StrongBox<bool>> _available = [];

    // Without a host there is no environment to compare with, so nothing is left out.
    private readonly IHostEnvironment? _environment = services.GetService<IHostEnvironment>();

    // Before the default selector picks among the candidates, so an unavailable one never makes a route ambiguous.
    public override int Order => 0;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        var applies = false;

        foreach (var endpoint in endpoints)
        {
            applies |= !_IsAvailable(endpoint);
        }

        return applies;
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates.IsValidCandidate(i) && !_IsAvailable(candidates[i].Endpoint))
            {
                candidates.SetValidity(i, value: false);
            }
        }

        return Task.CompletedTask;
    }

    private bool _IsAvailable(Endpoint endpoint)
    {
        if (_environment is null)
        {
            return true;
        }

        if (_available.TryGetValue(endpoint, out var known))
        {
            return known.Value;
        }

        var available = true;

        foreach (var restriction in endpoint.Metadata.GetOrderedMetadata<IEnvironmentRestrictionMetadata>())
        {
            available &= restriction.IsAvailableIn(_environment);
        }

        _available.AddOrUpdate(endpoint, new StrongBox<bool>(available));

        return available;
    }
}
