// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Headless.Api;

// ASP.NET Core names the default OpenAPI tag after the class that declares the delegate, so the delegates stay in the
// class the application calls.
public static partial class HeadlessRequestEndpointRouteBuilderExtensions
{
    internal static Delegate Created<TRequest, T>(bool readsBody, Func<T, string> location)
        where TRequest : IBaseRequest
        where T : notnull
    {
        return readsBody
            ? (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
                HttpContext httpContext,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
                _IsMissingBody(request, httpContext)
                    ? Task.FromResult<Results<Created<T>, ApiErrorHttpResult>>(Error.InvalidRequest().ToHttpResult())
                    : sender.DispatchCreatedAsync(_As<TRequest, T>(request), location, cancellationToken)
            : ([AsParameters] TRequest request, [FromServices] ISender sender, CancellationToken cancellationToken) =>
                sender.DispatchCreatedAsync(_As<TRequest, T>(request), location, cancellationToken);
    }

    internal static Task<Results<Ok<T>, ApiErrorHttpResult>> FromParameters<TRequest, T>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where T : notnull => sender.DispatchAsync(_As<TRequest, T>(request), cancellationToken);

    internal static Task<Results<NoContent, ApiErrorHttpResult>> FromParameters<TRequest>(
        [AsParameters] TRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest => sender.DispatchAsync((IRequest<Result>)request, cancellationToken);

    // EmptyBodyBehavior.Allow binds an empty body as null for reference types and default(T) for value types
    // without reading the stream; checking CanHaveBody ensures value-type requests also answer 400 ProblemDetails.
    internal static Task<Results<Ok<T>, ApiErrorHttpResult>> FromBody<TRequest, T>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where T : notnull
    {
        return _IsMissingBody(request, httpContext)
            ? Task.FromResult<Results<Ok<T>, ApiErrorHttpResult>>(Error.InvalidRequest().ToHttpResult())
            : sender.DispatchAsync(_As<TRequest, T>(request), cancellationToken);
    }

    internal static Task<Results<NoContent, ApiErrorHttpResult>> FromBody<TRequest>(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
    {
        return _IsMissingBody(request, httpContext)
            ? Task.FromResult<Results<NoContent, ApiErrorHttpResult>>(Error.InvalidRequest().ToHttpResult())
            : sender.DispatchAsync((IRequest<Result>)request, cancellationToken);
    }

    // The route that gave T was registered for IRequest<Result<T>>, so the cast cannot fail.
    private static IRequest<Result<T>> _As<TRequest, T>(TRequest request)
        where TRequest : IBaseRequest
        where T : notnull => (IRequest<Result<T>>)request;

    private static bool _IsMissingBody<TRequest>([NotNullWhen(false)] TRequest? request, HttpContext httpContext)
    {
        return request is null
            || (
                typeof(TRequest).IsValueType
                && httpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
            );
    }
}
