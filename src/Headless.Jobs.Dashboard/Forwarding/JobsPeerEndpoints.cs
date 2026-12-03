// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Headless.Jobs;

/// <summary>
/// The peer-only endpoint another node calls at <c>{base}/api/jobs/peer/scheduler</c> to read this node's scheduler
/// running state.
/// </summary>
/// <remarks>
/// Answers only a call the forwarding scheme admitted, and is <c>404</c> to anything else, so a signed-in user cannot
/// reach the node-to-node surface.
/// </remarks>
internal static class JobsPeerEndpoints
{
    public static void Map(IEndpointRouteBuilder routes, IJobsHostScheduler scheduler)
    {
        var peer = routes.MapGroup("/peer");

        peer.MapGet(
            "/scheduler",
            IResult (HttpContext context) =>
            {
                if (
                    !DashboardPeerAdmission.IsAdmitted(context, JobsDashboardOptions.ModuleId)
                    || !JobsForwarding.IsForwarded(context.User)
                )
                {
                    return Results.NotFound();
                }

                return TypedResults.Json(
                    new JobsPeerSchedulerState(scheduler.IsRunning, JobsForwarding.RunsScheduler(scheduler)),
                    JobsDashboardJsonContext.Default.JobsPeerSchedulerState
                );
            }
        );

        peer.ExcludeFromDescription();
    }
}
