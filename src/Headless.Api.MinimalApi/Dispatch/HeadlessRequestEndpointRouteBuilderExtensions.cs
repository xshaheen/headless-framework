// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>
/// Maps a route whose whole handler is "bind the mediator request, send it, return its <see cref="Result"/> or
/// <see cref="Result{T}"/>".
/// </summary>
/// <remarks>
/// <para>
/// GET and DELETE bind the request with <see cref="AsParametersAttribute"/>, from route values and the query string.
/// POST, PUT, and PATCH bind it from the JSON body; an empty body answers 400 Bad Request without reaching the
/// mediator.
/// </para>
/// <para>
/// A write whose values do not all come from the body maps with the <c>FromParameters</c> form of the same helper, such
/// as <c>MapPutRequestFromParameters</c>. It binds like GET does, and a member of a complex type is the JSON body: for
/// <c>record RenameOrder(Guid Id, RenameOrderBody Body)</c> on <c>/orders/{id}</c>, the id comes from the route and
/// <c>Body</c> from the request. A message with no such member reads no body.
/// </para>
/// <para>
/// The two-type-parameter overloads return 200 OK with the handler's value; the one-type-parameter overloads, for a
/// request whose handler returns <see cref="Result"/>, return 204 No Content. Every route publishes its success type to
/// OpenAPI; <c>Headless.OpenApi</c> documents the problem responses on every operation.
/// </para>
/// <para>
/// A request whose handler returns a plain value instead of a result maps through the same method
/// names on <see cref="HeadlessPlainRequestEndpointRouteBuilderExtensions"/>.
/// </para>
/// </remarks>
public static class HeadlessRequestEndpointRouteBuilderExtensions
{
    /// <summary>Maps a GET route that binds <typeparamref name="TRequest"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapGetRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapGet(pattern, _FromParameters<TRequest, TResponse>).NamedAfter<TRequest>();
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapGet(pattern, _FromParameters<TRequest>).NamedAfter<TRequest>();
    }

    /// <summary>Maps a DELETE route that binds <typeparamref name="TRequest"/> from route and query values and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapDeleteRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapDelete(pattern, _FromParameters<TRequest, TResponse>).NamedAfter<TRequest>();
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapDelete(pattern, _FromParameters<TRequest>).NamedAfter<TRequest>();
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPost(pattern, _FromBody<TRequest, TResponse>).NamedAfter<TRequest>()
        );
    }

    /// <summary>Maps a POST route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _FromParameters<TRequest, TResponse>).NamedAfter<TRequest>();
    }

    /// <summary>
    /// Maps a POST route that binds <typeparamref name="TRequest"/> from the JSON body and returns 201 Created with a
    /// <c>Location</c> field.
    /// </summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The created resource type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequest<TRequest, TResponse>(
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

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints
                .MapPost(
                    pattern,
                    (
                        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
                        HttpContext httpContext,
                        [FromServices] ISender sender,
                        CancellationToken cancellationToken
                    ) =>
                        _IsMissingBody(request, httpContext)
                            ? Task.FromResult(new ApiCreatedHttpResult<TResponse>(Error.InvalidRequest()))
                            : sender.DispatchCreatedAsync(request, location, cancellationToken)
                )
                .NamedAfter<TRequest>()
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
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/>, <paramref name="pattern"/>, or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPostRequestFromParameters<TRequest, TResponse>(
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

        return endpoints
            .MapPost(
                pattern,
                ([AsParameters] TRequest request, [FromServices] ISender sender, CancellationToken cancellationToken) =>
                    sender.DispatchCreatedAsync(request, location, cancellationToken)
            )
            .NamedAfter<TRequest>();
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPost(pattern, _FromBody<TRequest>).NamedAfter<TRequest>()
        );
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPost(pattern, _FromParameters<TRequest>).NamedAfter<TRequest>();
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPut(pattern, _FromBody<TRequest, TResponse>).NamedAfter<TRequest>()
        );
    }

    /// <summary>Maps a PUT route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPutRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _FromParameters<TRequest, TResponse>).NamedAfter<TRequest>();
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPut(pattern, _FromBody<TRequest>).NamedAfter<TRequest>()
        );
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPut(pattern, _FromParameters<TRequest>).NamedAfter<TRequest>();
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from the JSON body and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequest<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPatch(pattern, _FromBody<TRequest, TResponse>).NamedAfter<TRequest>()
        );
    }

    /// <summary>Maps a PATCH route that binds <typeparamref name="TRequest"/> from route and query values, plus a body member when it has one, and returns 200 OK.</summary>
    /// <typeparam name="TRequest">The mediator request.</typeparam>
    /// <typeparam name="TResponse">The success value type.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder for further conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="pattern"/> is <see langword="null"/>.</exception>
    public static RouteHandlerBuilder MapPatchRequestFromParameters<TRequest, TResponse>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _FromParameters<TRequest, TResponse>).NamedAfter<TRequest>();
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return RejectEmptyValueTypeBody<TRequest>(
            endpoints.MapPatch(pattern, _FromBody<TRequest>).NamedAfter<TRequest>()
        );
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
        where TRequest : IRequest<Result>
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        return endpoints.MapPatch(pattern, _FromParameters<TRequest>).NamedAfter<TRequest>();
    }

    // Static methods instead of lambdas: a method group converts to a Delegate whose parameter attributes the
    // request delegate factory reads the same way, and it allocates no closure per mapping.
    private static Task<ApiHttpResult<TResponse>> _FromParameters<TRequest, TResponse>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        return sender.DispatchAsync<TResponse>(request, cancellationToken);
    }

    // EmptyBodyBehavior.Allow binds an empty body as null for reference types and default(T) for value types
    // without reading the stream; checking CanHaveBody ensures value-type requests also answer 400 ProblemDetails.
    private static Task<ApiHttpResult<TResponse>> _FromBody<TRequest, TResponse>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Result<TResponse>>
        where TResponse : notnull
    {
        return _IsMissingBody(request, httpContext)
            ? Task.FromResult(new ApiHttpResult<TResponse>(Error.InvalidRequest()))
            : sender.DispatchAsync<TResponse>(request, cancellationToken);
    }

    private static Task<ApiHttpResult> _FromBody<TRequest>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Result>
    {
        return _IsMissingBody(request, httpContext)
            ? Task.FromResult(new ApiHttpResult(Error.InvalidRequest()))
            : sender.DispatchAsync(request, cancellationToken);
    }

    // EmptyBodyBehavior.Allow binds an empty body on a value type as boxed default(TRequest) without failing
    // binding; inserting this filter at index 0 runs it ahead of group-level and endpoint-level validation filters
    // so an empty body answers 400 Bad Request rather than validating default(TRequest) as 422.
    internal static RouteHandlerBuilder RejectEmptyValueTypeBody<TRequest>(RouteHandlerBuilder builder)
    {
        if (!typeof(TRequest).IsValueType)
        {
            return builder;
        }

        builder.Add(static endpoint =>
            endpoint.FilterFactories.Insert(0, static (_, next) =>
                context =>
                    context.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
                        ? ValueTask.FromResult<object?>(ApiHttpResult.MalformedRequest)
                        : next(context)
            )
        );

        return builder;
    }

    /// <summary>Names the operation after <typeparamref name="TRequest"/> in the API document.</summary>
    internal static RouteHandlerBuilder NamedAfter<TRequest>(this RouteHandlerBuilder builder)
    {
        return builder.WithMetadata(new RequestNameMetadata(typeof(TRequest).Name));
    }

    private static bool _IsMissingBody<TRequest>(TRequest? request, HttpContext httpContext)
    {
        return request is null
            || (
                typeof(TRequest).IsValueType
                && httpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
            );
    }

    private static Task<ApiHttpResult> _FromParameters<TRequest>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IRequest<Result>
    {
        return sender.DispatchAsync(request, cancellationToken);
    }
}
