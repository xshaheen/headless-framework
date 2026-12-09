// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Cloudflare;

/// <summary>Registers the Cloudflare integration.</summary>
[PublicAPI]
public static class SetupCloudflare
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the Cloudflare features <paramref name="configure"/> selects: the edge IP ranges
        /// (<see cref="HeadlessCloudflareSetupBuilder.UseIpRanges()"/>), a default zone's cache purger
        /// (<c>UseCachePurge</c>), and named zones' purgers (<c>AddNamedZone</c>).
        /// </summary>
        /// <param name="configure">The delegate that selects the features.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// <c>AddHeadlessCloudflare</c> was already called on this collection, or <paramref name="configure"/> selected
        /// no feature.
        /// </exception>
        public IServiceCollection AddHeadlessCloudflare(Action<HeadlessCloudflareSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            if (services.Any(static descriptor => descriptor.ServiceType == typeof(CloudflareRegistration)))
            {
                throw new InvalidOperationException(
                    "AddHeadlessCloudflare was already called on this service collection. Configure every Cloudflare "
                        + "feature in a single AddHeadlessCloudflare call."
                );
            }

            var setup = new HeadlessCloudflareSetupBuilder();
            configure(setup);

            if (setup.RequiresIpRanges && !setup.HasIpRanges)
            {
                setup.UseIpRanges();
            }

            if (setup.Registrations.Count == 0)
            {
                throw new InvalidOperationException(
                    "AddHeadlessCloudflare requires at least one feature. Call UseIpRanges, UseCachePurge, or AddNamedZone."
                );
            }

            services.AddSingleton(new CloudflareRegistration());
            services.TryAddSingleton(TimeProvider.System);

            foreach (var registration in setup.Registrations)
            {
                registration(services);
            }

            if (setup.HasCachePurge)
            {
                var zoneNames = setup.ZoneNames.ToFrozenSet(StringComparer.Ordinal);

                services.TryAddSingleton<ICloudflareCachePurgerProvider>(
                    sp => new KeyedServiceCloudflareCachePurgerProvider(sp, zoneNames)
                );
            }

            return services;
        }
    }

    private sealed record CloudflareRegistration;
}
