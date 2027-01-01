// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Mediator;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>Builds the endpoint delegate of a request, typed by what its registered handler returns.</summary>
/// <remarks>The handler's route knows its response type, so nothing closes a generic method by reflection.</remarks>
internal sealed class RequestEndpoint<TRequest>(bool readsBody) : IResultTypeVisitor<Delegate>
    where TRequest : IBaseRequest
{
    public static Delegate Find(IServiceProvider services, bool readsBody)
    {
        var routes = services.GetService<RequestRoutes>()
            ?? throw new InvalidOperationException(
                $"The request '{typeof(TRequest)}' cannot be mapped to an endpoint, because the host registers no request "
                    + "handler. Add the module of its project with services.AddModule<TModule>()."
            );

        return routes.FindOnly(typeof(TRequest)).AcceptResponseType(new RequestEndpoint<TRequest>(readsBody));
    }

    public Delegate VisitNoValue() =>
        readsBody
            ? HeadlessRequestEndpointRouteBuilderExtensions.FromBody<TRequest>
            : HeadlessRequestEndpointRouteBuilderExtensions.FromParameters<TRequest>;

    public Delegate VisitValue<T>()
        where T : notnull
    {
        return readsBody
            ? HeadlessRequestEndpointRouteBuilderExtensions.FromBody<TRequest, T>
            : HeadlessRequestEndpointRouteBuilderExtensions.FromParameters<TRequest, T>;
    }
}
