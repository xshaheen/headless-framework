// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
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
/// <see cref="Result"/> answers 204 No Content. Chain <see cref="Created{TResponse}"/> or
/// <see cref="Accepted(RouteHandlerBuilder)"/> to answer 201 or 202 instead. A request with no handler fails when it is
/// mapped.
/// </para>
/// <para>
/// GET and DELETE bind the request from the route and the query string. POST, PUT, and PATCH bind it from the JSON body,
/// except that a member the route names takes its value from the route: <c>record RenameOrder(Guid Id, string Name)</c> on
/// <c>/orders/{id}</c> reads <c>{ "name": "..." }</c>. An <c>id</c> in the body is ignored. A request whose members are
/// all in the route reads no body.
/// </para>
/// <para>
/// A binding attribute on any member, such as <c>[FromQuery]</c> or <c>[FromBody]</c>, turns that off for the request:
/// ASP.NET Core then binds each member from its own source, as <c>[AsParameters]</c> does.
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

    /// <summary>Answers 201 Created with the handler's value and the location of the new resource.</summary>
    /// <param name="builder">An endpoint mapped for a mediator request, such as <c>MapPost&lt;TRequest&gt;</c>.</param>
    /// <param name="location">Builds the resource's URI from the handler's value. It runs only on success.</param>
    /// <exception cref="InvalidOperationException">
    /// The endpoint is not mapped for a request, or its handler does not return a <typeparamref name="TResponse"/>.
    /// </exception>
    public static RouteHandlerBuilder Created<TResponse>(
        this RouteHandlerBuilder builder,
        Func<TResponse, string> location
    )
        where TResponse : notnull
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(location);

        RequestAnswer.Of(builder).UseCreated(location);

        return builder;
    }

    /// <summary>
    /// Answers 202 Accepted, with the handler's value when it returns one. Use it when the handler only starts the work,
    /// such as enqueuing a job.
    /// </summary>
    /// <param name="builder">An endpoint mapped for a mediator request, such as <c>MapPost&lt;TRequest&gt;</c>.</param>
    /// <exception cref="InvalidOperationException">The endpoint is not mapped for a request.</exception>
    public static RouteHandlerBuilder Accepted(this RouteHandlerBuilder builder)
    {
        Argument.IsNotNull(builder);

        RequestAnswer.Of(builder).UseAccepted();

        return builder;
    }

    /// <summary>
    /// Answers 202 Accepted with the handler's value and the location where the caller follows the work.
    /// </summary>
    /// <param name="builder">An endpoint mapped for a mediator request, such as <c>MapPost&lt;TRequest&gt;</c>.</param>
    /// <param name="location">Builds the URI from the handler's value. It runs only on success.</param>
    /// <exception cref="InvalidOperationException">
    /// The endpoint is not mapped for a request, or its handler does not return a <typeparamref name="TResponse"/>.
    /// </exception>
    public static RouteHandlerBuilder Accepted<TResponse>(
        this RouteHandlerBuilder builder,
        Func<TResponse, string> location
    )
        where TResponse : notnull
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(location);

        RequestAnswer.Of(builder).UseAccepted(location);

        return builder;
    }

    /// <summary>
    /// Requires exactly one strong <c>If-Match</c> entity tag, and gives the request the version it names:
    /// <c>MapPut&lt;RenameOrder&gt;("/{id}").RequireIfMatch((RenameOrder x) => x.Version)</c>.
    /// </summary>
    /// <remarks>
    /// The header is the member's only source: a value the client also sends in the body or the query string is ignored,
    /// and the document publishes the header in place of the member. A <see cref="uint"/> member takes the version that
    /// <see cref="EntityTag.FromUInt32"/> wrote, and a <see cref="string"/> member takes the text of the tag. The check
    /// runs before the request binds, so a missing tag answers 428 even when the body is malformed too.
    /// </remarks>
    /// <param name="builder">An endpoint mapped for a mediator request, such as <c>MapPut&lt;TRequest&gt;</c>.</param>
    /// <param name="version">The member that takes the version.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="version"/> is not a member of the request, or its type is neither <see cref="uint"/> nor
    /// <see cref="string"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The endpoint is not mapped for a <typeparamref name="TRequest"/>.
    /// </exception>
    public static RouteHandlerBuilder RequireIfMatch<TRequest, TVersion>(
        this RouteHandlerBuilder builder,
        Expression<Func<TRequest, TVersion>> version
    )
        where TRequest : IBaseRequest
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(version);

        RequestAnswer.Of(builder).EnsureRequest(typeof(TRequest));

        if (version.Body is not MemberExpression { Member: PropertyInfo member, Expression: ParameterExpression })
        {
            throw new ArgumentException(
                $"'{version}' does not name a member of '{typeof(TRequest)}', such as x => x.Version.",
                nameof(version)
            );
        }

        _ = IfMatchValue.Of(member.PropertyType);

        // The marker tells IfMatchMatcherPolicy this endpoint already has its check, so the precondition runs once.
        return builder.WithMetadata(
            new RequireIfMatchAttribute(),
            new IfMatchMember(member.Name, member.PropertyType),
            IfMatchEnforcedMetadata.Instance
        );
    }

    /// <summary>
    /// Answers every request mapped in the group with its value in a <see cref="DataEnvelope{T}"/>:
    /// <c>{ "data": ... }</c>.
    /// </summary>
    /// <remarks>
    /// It covers inner groups, and endpoints mapped before or after the call. A value that is already an envelope or a
    /// page, such as <see cref="CollectionEnvelope{T}"/> or <see cref="IndexPage{T}"/>, and a request without a value
    /// answer as they do without it. An endpoint with a handler of your own is not changed.
    /// </remarks>
    /// <param name="group">The route group.</param>
    public static RouteGroupBuilder WithDataEnvelope(this RouteGroupBuilder group)
    {
        Argument.IsNotNull(group);

        return group.WithMetadata(DataEnvelopeMetadata.Instance);
    }

    /// <summary>
    /// Answers with the handler's value in a <see cref="DataEnvelope{T}"/>: <c>{ "data": ... }</c>. A value that is
    /// already an envelope or a page, and a request without a value, answer as they do without it.
    /// </summary>
    /// <param name="builder">An endpoint mapped for a mediator request, such as <c>MapGet&lt;TRequest&gt;</c>.</param>
    /// <exception cref="InvalidOperationException">The endpoint is not mapped for a request.</exception>
    public static RouteHandlerBuilder WithDataEnvelope(this RouteHandlerBuilder builder)
    {
        Argument.IsNotNull(builder);

        RequestAnswer.Of(builder).UseDataEnvelope();

        return builder;
    }

    private static RouteHandlerBuilder _Map<TRequest>(IEndpointRouteBuilder endpoints, string pattern, string method)
        where TRequest : IBaseRequest
    {
        Argument.IsNotNull(endpoints);
        Argument.IsNotNull(pattern);

        var binding = RequestBinding.Of<TRequest>(method);
        var endpoint = RequestEndpoint.Find<TRequest>(endpoints.ServiceProvider, binding.ReadsJson);
        var builder = endpoints.MapMethods(pattern, [method], endpoint.Handler);

        endpoint.Answer.Attach(builder, endpoint.Handler.Method);

        return binding.Apply<TRequest>(builder);
    }
}
