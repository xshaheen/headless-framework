// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// Answers every request to a dashboard with <c>503</c> while its sign-in mode differs from the one the host started
/// with. A restart applies the new mode, and setting the old mode back ends the refusal.
/// </summary>
/// <remarks>
/// An endpoint takes its access rule from the mode the host started with, but a credential is checked against the
/// current options, so after a change the two would belong to different modes. The check runs in routing, ahead of the
/// host's authentication and authorization, so every caller gets the same answer on every endpoint, SignalR hubs
/// included.
/// </remarks>
internal sealed class DashboardModeChangePolicy(
    IOptionsMonitor<DashboardAuthenticationOptions> options,
    ILogger<DashboardModeChangePolicy> logger
) : MatcherPolicy, IEndpointSelectorPolicy
{
    // Allows anonymous access so that a host's fallback policy does not answer first. One endpoint serves every
    // refusal, because authorization caches a policy for each endpoint it sees.
    private static readonly Endpoint _Refusal = new(
        static context =>
            Results
                .Problem(
                    detail: "The dashboard's sign-in mode changed while the host was running. Restart the host to apply it.",
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The dashboard needs a restart."
                )
                .ExecuteAsync(context),
        new EndpointMetadataCollection(new AllowAnonymousAttribute()),
        displayName: "Dashboard needs a restart"
    );

    private readonly ConcurrentDictionary<string, DashboardAuthenticationMode?> _startModes = new(
        StringComparer.Ordinal
    );

    // After every other policy, so this one sees the endpoint they settled on. The refusal also carries none of the
    // metadata they choose by, such as the action constraints of MVC.
    public override int Order => int.MaxValue;

    /// <summary>
    /// Gets the mode that decides the access rule of the dashboard's endpoints. <see cref="DashboardStartModeFilter"/>
    /// makes the first call while the host starts, and the mode then stays, so an endpoint built later gets the same
    /// rule.
    /// </summary>
    public DashboardAuthenticationMode? GetStartMode(string authenticationName)
    {
        return _startModes.GetOrAdd(authenticationName, static (name, monitor) => monitor.Get(name).Mode, options);
    }

    // An earlier policy may replace a dynamic endpoint with one of a dashboard, so those are checked for each request.
    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        return ContainsDynamicEndpoints(endpoints)
            || endpoints.Any(static endpoint => endpoint.Metadata.GetMetadata<DashboardModeMetadata>() is not null);
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var index = 0; index < candidates.Count; index++)
        {
            if (!candidates.IsValidCandidate(index))
            {
                continue;
            }

            if (_IsRefused(candidates[index].Endpoint))
            {
                candidates.ReplaceEndpoint(index, _Refusal, candidates[index].Values);
            }

            // Routing takes the first valid candidate. One behind it, such as a dashboard's catch-all behind a page of
            // the host, does not answer the request.
            break;
        }

        return Task.CompletedTask;
    }

    private bool _IsRefused(Endpoint endpoint)
    {
        var dashboards = endpoint.Metadata.GetOrderedMetadata<DashboardModeMetadata>();

        for (var index = 0; index < dashboards.Count; index++)
        {
            var name = dashboards[index].AuthenticationName;
            var startMode = GetStartMode(name);
            var currentMode = options.Get(name).Mode;

            if (currentMode != startMode)
            {
                logger.LogDashboardModeChanged(name, startMode, currentMode);

                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Reads the mode a dashboard starts with while the host builds its request pipeline, so a mode that changes before
/// the first request counts as changed. Building the endpoints is not enough: the auth endpoints take no rule from the
/// mode, and a host may publish others later.
/// </summary>
internal sealed class DashboardStartModeFilter(DashboardModeChangePolicy policy, string authenticationName)
    : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            _ = policy.GetStartMode(authenticationName);
            next(app);
        };
    }
}

internal static partial class DashboardModeChangePolicyLog
{
    [LoggerMessage(
        EventId = 2232,
        EventName = "DashboardModeChanged",
        Level = LogLevel.Warning,
        Message = "Refused a request: the sign-in mode of dashboard '{AuthenticationName}' changed from {StartMode} to {CurrentMode} while the host was running. Restart the host to apply it."
    )]
    internal static partial void LogDashboardModeChanged(
        this ILogger logger,
        string authenticationName,
        DashboardAuthenticationMode? startMode,
        DashboardAuthenticationMode? currentMode
    );
}
