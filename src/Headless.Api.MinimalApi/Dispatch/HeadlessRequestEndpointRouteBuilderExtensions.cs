// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>Maps a route whose whole handler is "bind the mediator request, send it, answer its result".</summary>
/// <remarks>
/// <para>
/// The success type comes from the registered handler: a <see cref="Result{T}"/> answers 200 OK with its value and a
/// <see cref="Result"/> answers 204 No Content. A request with no handler fails when it is mapped.
/// </para>
/// <para>
/// GET and DELETE bind the request from the route and the query string. POST, PUT, and PATCH bind it from the JSON body,
/// unless the pattern names one of its members: then the named members come from the route and a member of a complex type
/// is the JSON body, as for <c>record RenameOrder(Guid Id, RenameOrderBody Body)</c> on <c>/orders/{id}</c>.
/// </para>
/// </remarks>
public static partial class HeadlessRequestEndpointRouteBuilderExtensions
{
    /// <summary>Maps a GET route that sends <typeparamref name="TRequest"/>.</summary>
    public static RouteHandlerBuilder MapGet<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IBaseRequest => _Map<TRequest>(endpoints, pattern, HttpMethods.Get);

    /// <summary>Maps a DELETE route that sends <typeparamref name="TRequest"/>.</summary>
    public static RouteHandlerBuilder MapDelete<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IBaseRequest => _Map<TRequest>(endpoints, pattern, HttpMethods.Delete);

    /// <summary>Maps a POST route that sends <typeparamref name="TRequest"/>.</summary>
    public static RouteHandlerBuilder MapPost<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IBaseRequest => _Map<TRequest>(endpoints, pattern, HttpMethods.Post);

    /// <summary>Maps a POST route that answers 201 Created with the location of the new resource.</summary>
    public static RouteHandlerBuilder MapPost<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<TResponse, string> location
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(location);

        var binding = RequestBinding.Of<TRequest>(HttpMethods.Post, pattern);

        return binding.Apply<TRequest>(
            endpoints.MapPost(pattern, Created<TRequest, TResponse>(binding.ReadsBody, location))
        );
    }

    /// <summary>Maps a PUT route that sends <typeparamref name="TRequest"/>.</summary>
    public static RouteHandlerBuilder MapPut<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IBaseRequest => _Map<TRequest>(endpoints, pattern, HttpMethods.Put);

    /// <summary>Maps a PATCH route that sends <typeparamref name="TRequest"/>.</summary>
    public static RouteHandlerBuilder MapPatch<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IBaseRequest => _Map<TRequest>(endpoints, pattern, HttpMethods.Patch);

    private static RouteHandlerBuilder _Map<TRequest>(IEndpointRouteBuilder endpoints, string pattern, string method)
        where TRequest : IBaseRequest
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        var binding = RequestBinding.Of<TRequest>(method, pattern);
        var handler = RequestEndpoint<TRequest>.Find(endpoints.ServiceProvider, binding.ReadsBody);

        return binding.Apply<TRequest>(endpoints.MapMethods(pattern, [method], handler));
    }
}
