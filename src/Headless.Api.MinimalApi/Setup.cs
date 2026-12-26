// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Options;
using Headless.Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

[PublicAPI]
public static class SetupMinimalApi
{
    /// <summary>
    /// Registers the request-scoped services the Minimal API entity-tag concurrency filters use, and the check that
    /// enforces <see cref="RequireIfMatchAttribute"/> on a Minimal API endpoint that carries it only as metadata.
    /// </summary>
    /// <remarks>
    /// An endpoint carries the attribute as metadata through <c>WithMetadata(new RequireIfMatchAttribute())</c>, its route
    /// group's metadata, or the attribute on the handler method. Such an endpoint answers a missing or invalid
    /// <c>If-Match</c> as <see cref="RouteBuilderExtensions.RequireIfMatch(RouteHandlerBuilder)"/> does.
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessMinimalApiEntityTagConcurrency(this IServiceCollection services)
    {
        return services.AddHeadlessEntityTagConcurrencyCore()._AddIfMatchMetadataCheck();
    }

    /// <summary>
    /// Registers the request-scoped services the Minimal API entity-tag concurrency filters use, with
    /// representation-specific validation, and the check that enforces <see cref="RequireIfMatchAttribute"/> on a
    /// Minimal API endpoint that carries it only as metadata.
    /// </summary>
    /// <remarks>
    /// An endpoint carries the attribute as metadata through <c>WithMetadata(new RequireIfMatchAttribute())</c>, its route
    /// group's metadata, or the attribute on the handler method. Such an endpoint answers a missing or invalid
    /// <c>If-Match</c> as <see cref="RouteBuilderExtensions.RequireIfMatch(RouteHandlerBuilder)"/> does.
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Configures entity-tag concurrency validation.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessMinimalApiEntityTagConcurrency(
        this IServiceCollection services,
        Action<EntityTagConcurrencyOptions> configure
    )
    {
        return services.AddHeadlessEntityTagConcurrencyCore(configure)._AddIfMatchMetadataCheck();
    }

    private static IServiceCollection _AddIfMatchMetadataCheck(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, IfMatchMatcherPolicy>());

        return services;
    }

    /// <summary>
    /// Registers Headless Minimal API defaults on the service collection: Headless JSON serialization
    /// options for <c>Microsoft.AspNetCore.Http.Json.JsonOptions</c> (camel-case, enum strings, etc.)
    /// with indented output enabled in Development and Test environments.
    /// </summary>
    /// <remarks>
    /// Enums outside the body bind by the host's <c>EnumNaming</c> when it has one, and a request is refused for its
    /// content type only after CORS, authentication, rate limiting, and authorization ran. The mediator's
    /// <see cref="ISender"/> is registered too, so a send in a host with no handler names the request.
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection ConfigureHeadlessMinimalApi(this IServiceCollection services)
    {
        services.ConfigureOptions<ConfigureMinimalApiJsonOptions>();
        services.AddRequestBinding();
        services.AddRequestSender();

        return services;
    }

    /// <summary>
    /// Registers Headless Minimal API defaults on <paramref name="builder"/>: Headless JSON serialization
    /// options for <c>Microsoft.AspNetCore.Http.Json.JsonOptions</c> (camel-case, enum strings, etc.)
    /// with indented output enabled in Development and Test environments.
    /// </summary>
    /// <remarks><inheritdoc cref="ConfigureHeadlessMinimalApi(IServiceCollection)" path="/remarks"/></remarks>
    /// <param name="builder">The <see cref="WebApplicationBuilder"/> to configure.</param>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static void ConfigureHeadlessMinimalApi(this WebApplicationBuilder builder)
    {
        builder.Services.ConfigureHeadlessMinimalApi();
    }
}
