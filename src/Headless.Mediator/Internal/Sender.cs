// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Mediator.Internal;

/// <summary>Finds the route of a request and runs it in the scope this instance was resolved from.</summary>
internal sealed class Sender(RequestRoutes routes, IServiceProvider services) : ISender
{
    public ValueTask<TResponse> Send<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
        where TResponse : IResultFactory<TResponse>
    {
        Argument.IsNotNull(request);

        return ((RequestRoute<TResponse>)routes.Find<TResponse>(request)).SendAsync(
            request,
            services,
            cancellationToken
        );
    }
}
