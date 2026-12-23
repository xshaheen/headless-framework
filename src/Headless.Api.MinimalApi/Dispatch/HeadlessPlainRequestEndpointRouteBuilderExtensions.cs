// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Primitives;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>
/// Maps a route whose whole handler is "bind the mediator request, send it, return its value", for a request whose
/// handler returns the value itself rather than an <see cref="ApiResult"/>.
/// </summary>
/// <remarks>
/// <para>
/// These methods share their names with <see cref="HeadlessRequestEndpointRouteBuilderExtensions"/>. The compiler
/// picks the family from the request's response type: <c>MapGetRequest&lt;GetOrder, OrderView&gt;</c> maps a
/// <c>GetOrder : IRequest&lt;OrderView&gt;</c> here and a <c>GetOrder : IRequest&lt;ApiResult&lt;OrderView&gt;&gt;</c>
/// there.
/// </para>
/// <para>
/// GET and DELETE bind the request with <see cref="AsParametersAttribute"/>, from route values and the query string.
/// POST, PUT, and PATCH bind it from the JSON body; an empty body or a JSON <see langword="null"/> answers
/// 400 Bad Request without reaching the mediator.
/// </para>
/// <para>
/// A write whose values do not all come from the body maps with the <c>FromParameters</c> form of the same helper, such
/// as <c>MapPutRequestFromParameters</c>. It binds like GET does, and a member of a complex type is the JSON body: for
/// <c>record RenameOrder(Guid Id, RenameOrderBody Body)</c> on <c>/orders/{id}</c>, the id comes from the route and
/// <c>Body</c> from the request. A message with no such member reads no body.
/// </para>
/// <para>
/// The two-type-parameter overloads return 200 OK with the handler's value; the one-type-parameter overloads, for a
/// request whose handler returns <see cref="Unit"/>, return 204 No Content. Every route publishes its success type to
/// OpenAPI. A handler signals a failure by throwing, and the Headless exception handler writes the problem response.
/// </para>
/// </remarks>
[PublicAPI]
public static class HeadlessPlainRequestEndpointRouteBuilderExtensions
{
    /// <summary>Maps a GET route that binds <typeparamref name="TRequest"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapGetRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapGet(pattern, _RequestFromParameters<TRequest, TResponse>);
    }

    /// <summary>Maps a GET route that binds <typeparamref name="TRequest"/> from route and query values and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapGetRequest<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapGet(pattern, _RequestFromParameters<TRequest>);
    }

    /// <summary>Maps a DELETE route that binds <typeparamref name="TRequest"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapDeleteRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapDelete(pattern, _RequestFromParameters<TRequest, TResponse>);
    }

    /// <summary>Maps a DELETE route that binds <typeparamref name="TRequest"/> from route and query values and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapDeleteRequest<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapDelete(pattern, _RequestFromParameters<TRequest>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(pattern, _RequestFromBody<TRequest, TResponse>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(pattern, _RequestFromParameters<TRequest, TResponse>);
    }

    /// <summary>
    /// Maps a POST route that binds <typeparamref name="TRequest"/> from the JSON body and returns 201 Created with a
    /// <c>Location</c> field.
    /// </summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The created resource type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="location">Builds the created resource's URI from the handler's value.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<TResponse, string> location
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(location);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(
            pattern,
            async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
            {
                if (request is null)
                {
                    return new ApiResultCreatedHttpResult<TResponse>(MalformedRequestError.Instance);
                }

                var response = await sender.Send(request, cancellationToken).ConfigureAwait(false);

                return new ApiResultCreatedHttpResult<TResponse>(response, location);
            }
        );
    }

    /// <summary>
    /// Maps a POST route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 201 Created with a
    /// <c>Location</c> field.
    /// </summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The created resource type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="location">Builds the created resource's URI from the handler's value.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<TResponse, string> location
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(location);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(
            pattern,
            async (
                [AsParameters] TRequest request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
            {
                var response = await sender.Send(request, cancellationToken).ConfigureAwait(false);

                return new ApiResultCreatedHttpResult<TResponse>(response, location);
            }
        );
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequest<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _RequestFromBody<TRequest>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequestFromParameters<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _RequestFromParameters<TRequest>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPutRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPut(pattern, _RequestFromBody<TRequest, TResponse>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPutRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPut(pattern, _RequestFromParameters<TRequest, TResponse>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutRequest<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _RequestFromBody<TRequest>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutRequestFromParameters<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _RequestFromParameters<TRequest>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPatch(pattern, _RequestFromBody<TRequest, TResponse>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPatch(pattern, _RequestFromParameters<TRequest, TResponse>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequest<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _RequestFromBody<TRequest>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequestFromParameters<TRequest>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _RequestFromParameters<TRequest>);
    }

    /// <summary>Maps a GET route that binds <typeparamref name="TQuery"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TQuery">The mediator query.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapGetQuery<TQuery, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TQuery : IQuery<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapGet(pattern, _QueryFromParameters<TQuery, TResponse>);
    }

    /// <summary>Maps a GET route that binds <typeparamref name="TQuery"/> from route and query values and returns 204 No Content.</summary>
    /// <typeparam name="TQuery">The mediator query.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapGetQuery<TQuery>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TQuery : IQuery<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapGet(pattern, _QueryFromParameters<TQuery>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TQuery"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TQuery">The mediator query.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostQuery<TQuery, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TQuery : IQuery<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(pattern, _QueryFromBody<TQuery, TResponse>);
    }

    /// <summary>Maps a DELETE route that binds <typeparamref name="TCommand"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapDeleteCommand<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapDelete(pattern, _CommandFromParameters<TCommand, TResponse>);
    }

    /// <summary>Maps a DELETE route that binds <typeparamref name="TCommand"/> from route and query values and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapDeleteCommand<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapDelete(pattern, _CommandFromParameters<TCommand>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TCommand"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostCommand<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(pattern, _CommandFromBody<TCommand, TResponse>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostCommandFromParameters<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(pattern, _CommandFromParameters<TCommand, TResponse>);
    }

    /// <summary>
    /// Maps a POST route that binds <typeparamref name="TCommand"/> from the JSON body and returns 201 Created with a
    /// <c>Location</c> field.
    /// </summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The created resource type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="location">Builds the created resource's URI from the handler's value.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostCommand<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<TResponse, string> location
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(location);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(
            pattern,
            async (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TCommand? command,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
            {
                if (command is null)
                {
                    return new ApiResultCreatedHttpResult<TResponse>(MalformedRequestError.Instance);
                }

                var response = await sender.Send(command, cancellationToken).ConfigureAwait(false);

                return new ApiResultCreatedHttpResult<TResponse>(response, location);
            }
        );
    }

    /// <summary>
    /// Maps a POST route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 201 Created with a
    /// <c>Location</c> field.
    /// </summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The created resource type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="location">Builds the created resource's URI from the handler's value.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPostCommandFromParameters<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<TResponse, string> location
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(location);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPost(
            pattern,
            async (
                [AsParameters] TCommand command,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
            {
                var response = await sender.Send(command, cancellationToken).ConfigureAwait(false);

                return new ApiResultCreatedHttpResult<TResponse>(response, location);
            }
        );
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TCommand"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostCommand<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _CommandFromBody<TCommand>);
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostCommandFromParameters<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _CommandFromParameters<TCommand>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TCommand"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPutCommand<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPut(pattern, _CommandFromBody<TCommand, TResponse>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPutCommandFromParameters<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPut(pattern, _CommandFromParameters<TCommand, TResponse>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TCommand"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutCommand<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _CommandFromBody<TCommand>);
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutCommandFromParameters<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _CommandFromParameters<TCommand>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TCommand"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPatchCommand<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPatch(pattern, _CommandFromBody<TCommand, TResponse>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <typeparam name="TResponse">The handler's return type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="TResponse"/> is <see cref="ApiResult"/> or <see cref="ApiResult{T}"/>.</exception>
    public static RouteHandlerBuilder MapPatchCommandFromParameters<TCommand, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<TResponse>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);
        _EnsurePlainResponse<TResponse>();

        return endpoints.MapPatch(pattern, _CommandFromParameters<TCommand, TResponse>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TCommand"/> from the JSON body and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchCommand<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _CommandFromBody<TCommand>);
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TCommand"/> from route and query values, plus a body member when it has one, and returns 204 No Content.</summary>
    /// <typeparam name="TCommand">The mediator command.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchCommandFromParameters<TCommand>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TCommand : ICommand<Unit>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _CommandFromParameters<TCommand>);
    }

    // A message whose handler returns ApiResult<T> also meets IRequest<TResponse> when the caller names ApiResult<T>
    // as TResponse, which would serialize the wrapper instead of converting it. Fail at mapping, where the call is.
    private static void _EnsurePlainResponse<TResponse>()
    {
        var type = typeof(TResponse);

        if (type == typeof(ApiResult) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ApiResult<>)))
        {
            throw new InvalidOperationException(
                $"The response type {type} is an ApiResult. Name the success type instead: <TMessage, T> for a handler that returns ApiResult<T>, or the <TMessage> overload for ApiResult."
            );
        }
    }

    // The handlers return the ApiResult result types, built from the plain value, so an empty body answers the same
    // 400 problem as the ApiResult family and each route publishes its success type the same way. Static methods
    // instead of lambdas: a method group keeps the parameter attributes the request delegate factory reads, and it
    // allocates no closure per mapping.
    private static async Task<ApiResultHttpResult<TResponse>> _RequestFromParameters<TRequest, TResponse>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<TResponse>
    {
        var response = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult> _RequestFromParameters<TRequest>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Unit>
    {
        await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(ApiResult.Ok());
    }

    // EmptyBodyBehavior.Allow binds an empty body as null so the handler answers it with a problem-details 400; the
    // framework default answers a bare 400 before the handler runs.
    private static async Task<ApiResultHttpResult<TResponse>> _RequestFromBody<TRequest, TResponse>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<TResponse>
    {
        if (request is null)
        {
            return new ApiResultHttpResult<TResponse>(MalformedRequestError.Instance);
        }

        var response = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult> _RequestFromBody<TRequest>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Unit>
    {
        if (request is null)
        {
            return new ApiResultHttpResult(MalformedRequestError.Instance);
        }

        await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(ApiResult.Ok());
    }

    private static async Task<ApiResultHttpResult<TResponse>> _QueryFromParameters<TQuery, TResponse>(
        [AsParameters] TQuery query,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TQuery : IQuery<TResponse>
    {
        var response = await sender.Send(query, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult> _QueryFromParameters<TQuery>(
        [AsParameters] TQuery query,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TQuery : IQuery<Unit>
    {
        await sender.Send(query, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(ApiResult.Ok());
    }

    private static async Task<ApiResultHttpResult<TResponse>> _QueryFromBody<TQuery, TResponse>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TQuery? query,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TQuery : IQuery<TResponse>
    {
        if (query is null)
        {
            return new ApiResultHttpResult<TResponse>(MalformedRequestError.Instance);
        }

        var response = await sender.Send(query, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult<TResponse>> _CommandFromParameters<TCommand, TResponse>(
        [AsParameters] TCommand command,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TCommand : ICommand<TResponse>
    {
        var response = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult> _CommandFromParameters<TCommand>(
        [AsParameters] TCommand command,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TCommand : ICommand<Unit>
    {
        await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(ApiResult.Ok());
    }

    private static async Task<ApiResultHttpResult<TResponse>> _CommandFromBody<TCommand, TResponse>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TCommand? command,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TCommand : ICommand<TResponse>
    {
        if (command is null)
        {
            return new ApiResultHttpResult<TResponse>(MalformedRequestError.Instance);
        }

        var response = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<TResponse>(response);
    }

    private static async Task<ApiResultHttpResult> _CommandFromBody<TCommand>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TCommand? command,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TCommand : ICommand<Unit>
    {
        if (command is null)
        {
            return new ApiResultHttpResult(MalformedRequestError.Instance);
        }

        await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(ApiResult.Ok());
    }
}
