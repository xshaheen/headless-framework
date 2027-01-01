// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Mediator.Internal;

/// <summary>Finds the route of a request and runs it in the scope this instance was resolved from.</summary>
internal sealed class Sender(RequestRoutes routes, MediatorMetrics metrics, IServiceProvider services) : ISender
{
    public ValueTask<TResponse> Send<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
        where TResponse : IResultFactory<TResponse>
    {
        Argument.IsNotNull(request);

        var route = (RequestRoute<TResponse>)routes.Find<TResponse>(request);

        return metrics.RecordsRequestDuration
            ? _SendMeasuredAsync(route, request, cancellationToken)
            : route.SendAsync(request, services, cancellationToken);
    }

    private async ValueTask<TResponse> _SendMeasuredAsync<TResponse>(
        RequestRoute<TResponse> route,
        IRequest<TResponse> request,
        CancellationToken cancellationToken
    )
        where TResponse : IResultFactory<TResponse>
    {
        var timestamp = Stopwatch.GetTimestamp();
        TResponse response;

        try
        {
            response = await route.SendAsync(request, services, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            metrics.Threw(
                route.RequestName,
                exception,
                canceled: exception is OperationCanceledException && cancellationToken.IsCancellationRequested,
                Stopwatch.GetElapsedTime(timestamp)
            );

            throw;
        }

        metrics.Returned(
            route.RequestName,
            response.TryGetError(out var error) ? error : null,
            Stopwatch.GetElapsedTime(timestamp)
        );

        return response;
    }
}
