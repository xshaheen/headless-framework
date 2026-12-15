// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>Endpoint conventions for declaring where an If-Match write gets its entity tag.</summary>
[PublicAPI]
public static class EntityTagSourceEndpointConventionBuilderExtensions
{
    /// <summary>Names the GET operation that returns the strong entity tag this If-Match write accepts.</summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute"/>.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint convention builder to configure.</param>
    /// <param name="operationId">The source GET's published operation id.</param>
    /// <returns>The same endpoint convention builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
    public static TBuilder WithEntityTagSource<TBuilder>(this TBuilder builder, string operationId)
        where TBuilder : IEndpointConventionBuilder
    {
        return builder.WithMetadata(new EntityTagSourceAttribute(operationId));
    }

    /// <summary>
    /// Names the MVC GET action that returns the strong entity tag this If-Match write accepts.
    /// </summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute"/>.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint convention builder to configure.</param>
    /// <param name="controllerType">
    /// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
    /// </param>
    /// <param name="actionName">
    /// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
    /// </param>
    /// <returns>The same endpoint convention builder.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="controllerType"/> or <paramref name="actionName"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
    public static TBuilder WithEntityTagSource<TBuilder>(this TBuilder builder, Type controllerType, string actionName)
        where TBuilder : IEndpointConventionBuilder
    {
        return builder.WithMetadata(new EntityTagSourceAttribute(controllerType, actionName));
    }

    /// <summary>
    /// Names the MVC GET action on <typeparamref name="TController"/> that returns the strong entity tag this
    /// If-Match write accepts.
    /// </summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute{TController}"/>.
    /// </remarks>
    /// <typeparam name="TController">
    /// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
    /// </typeparam>
    /// <param name="builder">The route handler builder to configure.</param>
    /// <param name="actionName">
    /// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
    /// </param>
    /// <returns>The same route handler builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="actionName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
    public static RouteHandlerBuilder WithEntityTagSource<TController>(
        this RouteHandlerBuilder builder,
        string actionName
    )
        where TController : class
    {
        return builder.WithMetadata(new EntityTagSourceAttribute<TController>(actionName));
    }

    /// <summary>
    /// Names the MVC GET action on <typeparamref name="TController"/> that returns the strong entity tag the
    /// group's If-Match writes accept.
    /// </summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute{TController}"/>.
    /// </remarks>
    /// <typeparam name="TController">
    /// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
    /// </typeparam>
    /// <param name="builder">The route group builder to configure.</param>
    /// <param name="actionName">
    /// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
    /// </param>
    /// <returns>The same route group builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="actionName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
    public static RouteGroupBuilder WithEntityTagSource<TController>(this RouteGroupBuilder builder, string actionName)
        where TController : class
    {
        return builder.WithMetadata(new EntityTagSourceAttribute<TController>(actionName));
    }

    /// <summary>
    /// Names the MVC GET action on <typeparamref name="TController"/> that returns the strong entity tag this
    /// If-Match write accepts.
    /// </summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute{TController}"/>.
    /// </remarks>
    /// <typeparam name="TController">
    /// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
    /// </typeparam>
    /// <param name="builder">The endpoint convention builder to configure.</param>
    /// <param name="actionName">
    /// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
    /// </param>
    /// <returns>The same endpoint convention builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="actionName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
    public static IEndpointConventionBuilder WithEntityTagSource<TController>(
        this IEndpointConventionBuilder builder,
        string actionName
    )
        where TController : class
    {
        return builder.WithMetadata(new EntityTagSourceAttribute<TController>(actionName));
    }
}
