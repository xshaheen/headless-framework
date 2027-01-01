// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Mediator;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>The endpoint delegate of a request, and the success answer it writes.</summary>
internal sealed record RequestEndpoint(Delegate Handler, RequestAnswer Answer)
{
    /// <summary>Builds the endpoint of a request, typed by what its registered handler returns.</summary>
    public static RequestEndpoint Find<TRequest>(IServiceProvider services, bool readsJson)
        where TRequest : IBaseRequest
    {
        var routes = services.GetService<RequestRoutes>()
            ?? throw new InvalidOperationException(
                $"The request '{typeof(TRequest)}' cannot be mapped to an endpoint, because the host registers no request "
                    + "handler. Add the module of its project with services.AddModule<TModule>()."
            );

        return routes.FindOnly(typeof(TRequest)).AcceptResponseType(new Visitor<TRequest>(readsJson));
    }

    // The handler's route knows its response type, so nothing closes a generic method by reflection.
    private sealed class Visitor<TRequest>(bool readsJson) : IResultTypeVisitor<RequestEndpoint>
        where TRequest : IBaseRequest
    {
        public RequestEndpoint VisitNoValue()
        {
            var answer = new RequestAnswer.NoValue(typeof(TRequest));

            return new(HeadlessRequestEndpointRouteBuilderExtensions.Handle<TRequest>(readsJson, answer), answer);
        }

        public RequestEndpoint VisitValue<T>()
            where T : notnull
        {
            var answer = new RequestAnswer.Value<T>(typeof(TRequest));

            return new(HeadlessRequestEndpointRouteBuilderExtensions.Handle<TRequest, T>(readsJson, answer), answer);
        }
    }
}
