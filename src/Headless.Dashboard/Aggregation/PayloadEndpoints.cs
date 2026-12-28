// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// <c>GET api/payload?module=&amp;kind=&amp;id=</c>: one object's payload, read from its module and redacted by the
/// module's formatter before it is sent, because redaction in the browser is not redaction.
/// </summary>
internal static class PayloadEndpoints
{
    /// <summary>Maps the endpoint on <paramref name="dashboard"/>, the route group at the dashboard's base path.</summary>
    internal static void Map(IEndpointRouteBuilder dashboard)
    {
        dashboard
            .MapGet("/api/payload", _GetAsync)
            .RequireDashboardShellAccess(moduleId: null)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> _GetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var moduleId = query["module"].ToString();
        var kind = query["kind"].ToString();
        var id = query["id"].ToString();

        if (moduleId.Length == 0 || kind.Length == 0 || id.Length == 0)
        {
            return Results.BadRequest();
        }

        var services = context.RequestServices;
        var manifest = services.GetRequiredService<DashboardManifestProvider>().Manifest;
        var owner = manifest.Modules.FirstOrDefault(m => string.Equals(m.Id, moduleId, StringComparison.Ordinal));

        if (owner is not { IsRefused: false, Module: IDashboardPayloadSource source })
        {
            return Results.NotFound();
        }

        var user = context.User;

        var access = await services
            .GetRequiredService<DashboardPermissions>()
            .GetSessionSnapshotAsync(context)
            .ConfigureAwait(false);

        // Reading a payload needs the view permission and, for a module with a payload policy, that policy too.
        if (!access.MayReadPayload(owner.Id))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var target = new ObjectRef
        {
            Module = moduleId,
            Kind = kind,
            Id = id,
        };

        var limit = services.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value.AggregationTimeout;
        // The registered clock, as ModuleFanOut uses for the same AggregationTimeout.
        using var timeout = new CancellationTokenSource(limit, services.GetRequiredService<TimeProvider>());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        DashboardPayload? raw;
        Task<DashboardPayload?>? call = null;

        try
        {
            // Dispatch onto the thread pool so synchronous blocking before the first await cannot bypass WaitAsync.
            call = Task.Run(
                () =>
                    source.GetPayloadAsync(new DashboardPayloadRequest { Target = target, User = user }, linked.Token),
                linked.Token
            );

            // WaitAsync bounds a module that ignores its token, as the other aggregation calls do.
            raw = await call.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ModuleFanOut.ObserveLateFailure(call);
            throw;
        }
        catch (OperationCanceledException)
            when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            ModuleFanOut.ObserveLateFailure(call);

            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }
        catch (PeerUnavailableException exception)
        {
            return PeerUnavailableResults.ToProblem(exception, context);
        }
        catch (ArgumentException exception)
            when (string.Equals(exception.ParamName, "request", StringComparison.Ordinal))
        {
            return DashboardValidation.Problem(
                "request",
                DashboardValidation.InvalidRule,
                DashboardValidation.RefusalMessage(exception)
            );
        }

        if (raw is null)
        {
            return Results.NotFound();
        }

        var payload = await services
            .GetRequiredService<DashboardPayloadFormatting>()
            .FormatAsync(target, raw, user, cancellationToken)
            .ConfigureAwait(false);

        return Results.Json(new PayloadResponse(payload.Content, payload.ContentType, payload.Headers), ShellJson.Web);
    }

    private sealed record PayloadResponse(
        string Content,
        string ContentType,
        IReadOnlyDictionary<string, string> Headers
    );
}
