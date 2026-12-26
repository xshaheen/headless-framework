// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Options;
using Headless.Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

[PublicAPI]
public static class SetupMvc
{
    /// <summary>
    /// Registers Headless MVC defaults on the service collection:
    /// <list type="bullet">
    ///   <item>Headless JSON serialization options for <c>Microsoft.AspNetCore.Mvc.JsonOptions</c>
    ///         (camel-case, enum strings, etc.) with indented output in Development and Test environments.</item>
    ///   <item>MVC behavior options: enables 406 Not Acceptable for unsupported MIME types, clears the
    ///         default model-validator providers, and shapes the automatic <c>[ApiController]</c> 400 for a value
    ///         that cannot be bound.</item>
    ///   <item>Request binding shared with Minimal API: enums outside the body bind by the host's <c>EnumNaming</c>
    ///         when it has one, and a Minimal API endpoint refuses a content type only after authorization.</item>
    ///   <item>The mediator's <see cref="ISender"/>, so a send in a host with no handler names the request.</item>
    /// </list>
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection ConfigureHeadlessMvc(this IServiceCollection services)
    {
        services.ConfigureOptions<ConfigureMvcJsonOptions>();
        services.ConfigureOptions<ConfigureMvcApiOptions>();
        services.AddRequestBinding();
        services.AddRequestSender();

        return services;
    }

    /// <summary>
    /// Registers Headless MVC defaults on <paramref name="builder"/>: same JSON and API behavior
    /// options as <see cref="ConfigureHeadlessMvc(IServiceCollection)"/>.
    /// </summary>
    /// <param name="builder">The <see cref="WebApplicationBuilder"/> to configure.</param>
    /// <returns><paramref name="builder"/> for chaining.</returns>
    public static WebApplicationBuilder ConfigureHeadlessMvc(this WebApplicationBuilder builder)
    {
        builder.Services.ConfigureHeadlessMvc();

        return builder;
    }

    /// <summary>
    /// Adds the opt-in MVC profile that validates every action argument whose type has a registered FluentValidation
    /// <c>IValidator&lt;T&gt;</c> before the action runs, answering one 422 with the failures of all of them, as
    /// <c>ValidateArguments()</c> does for a Minimal API endpoint.
    /// </summary>
    /// <remarks>
    /// A mediator request is left out, because sending it validates it. An action that takes one and never sends it is
    /// therefore not validated. Registration is idempotent.
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessMvcArgumentValidation(this IServiceCollection services)
    {
        services.ConfigureOptions<ConfigureArgumentValidationMvcOptions>();

        return services;
    }

    /// <summary>
    /// Adds the opt-in MVC profile for strong ETag responses and <c>If-Match</c> preconditions.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessMvcEntityTagConcurrency(this IServiceCollection services)
    {
        services.AddHeadlessEntityTagConcurrencyCore();
        services.ConfigureOptions<ConfigureEntityTagConcurrencyMvcOptions>();

        return services;
    }

    /// <summary>
    /// Adds the opt-in MVC profile for strong ETag responses and <c>If-Match</c> preconditions with
    /// representation-specific validation.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Configures entity-tag concurrency validation.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddHeadlessMvcEntityTagConcurrency(
        this IServiceCollection services,
        Action<EntityTagConcurrencyOptions> configure
    )
    {
        services.AddHeadlessMvcEntityTagConcurrency();
        services.Configure(configure);

        return services;
    }
}
