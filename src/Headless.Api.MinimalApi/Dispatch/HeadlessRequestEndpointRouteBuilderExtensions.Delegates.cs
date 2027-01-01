// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Headless.Api;

// The delegates are lambdas because ASP.NET Core names the default OpenAPI tag after the class that declares a method, and
// after the application for a lambda.
public static partial class HeadlessRequestEndpointRouteBuilderExtensions
{
    internal static Delegate Handle<TRequest, T>(bool readsJson, RequestAnswer.Value<T> answer)
        where TRequest : IBaseRequest
        where T : notnull
    {
        return readsJson
            ? async Task<IResult> (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
                HttpContext httpContext,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
                _IsMissingBody(request, httpContext)
                    ? Error.InvalidRequest().ToHttpResult()
                    : answer.Of(await sender.Send(_As<TRequest, T>(request), cancellationToken).ConfigureAwait(false))
            : async Task<IResult> (
                [AsParameters] TRequest request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) => answer.Of(await sender.Send(_As<TRequest, T>(request), cancellationToken).ConfigureAwait(false));
    }

    internal static Delegate Handle<TRequest>(bool readsJson, RequestAnswer.NoValue answer)
        where TRequest : IBaseRequest
    {
        return readsJson
            ? async Task<IResult> (
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TRequest? request,
                HttpContext httpContext,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
                _IsMissingBody(request, httpContext)
                    ? Error.InvalidRequest().ToHttpResult()
                    : answer.Of(await sender.Send((IRequest<Result>)request, cancellationToken).ConfigureAwait(false))
            : async Task<IResult> (
                [AsParameters] TRequest request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) => answer.Of(await sender.Send((IRequest<Result>)request, cancellationToken).ConfigureAwait(false));
    }

    // The route that gave T was registered for IRequest<Result<T>>, so the cast cannot fail.
    private static IRequest<Result<T>> _As<TRequest, T>(TRequest request)
        where TRequest : IBaseRequest
        where T : notnull => (IRequest<Result<T>>)request;

    // EmptyBodyBehavior.Allow binds an empty body as null for reference types and default(T) for value types
    // without reading the stream; checking CanHaveBody ensures value-type requests also answer 400 ProblemDetails.
    private static bool _IsMissingBody<TRequest>([NotNullWhen(false)] TRequest? request, HttpContext httpContext)
    {
        return request is null
            || (
                typeof(TRequest).IsValueType
                && httpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
            );
    }
}
