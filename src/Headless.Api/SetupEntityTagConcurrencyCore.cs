// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

internal static class SetupEntityTagConcurrencyCore
{
    public static IServiceCollection AddHeadlessEntityTagConcurrencyCore(
        this IServiceCollection services,
        Action<EntityTagConcurrencyOptions>? configure = null
    )
    {
        services.AddOptions<EntityTagConcurrencyOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddScoped<IfMatchContext>();
        services.TryAddScoped<IIfMatchContext>(static provider => provider.GetRequiredService<IfMatchContext>());

        // The MVC filter and the Minimal API checks write their 428 and 400 problems through the creator, so a host
        // that registers only this profile still answers a broken precondition with the Headless body, not a 500.
        services.TryAddHeadlessProblemDetailsCreator();
        return services;
    }
}
