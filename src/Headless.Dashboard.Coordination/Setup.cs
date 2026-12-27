// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Coordination;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard.Coordination;

/// <summary>Registers Coordination-membership-based node discovery on the Headless dashboard.</summary>
[PublicAPI]
public static class SetupCoordinationDiscovery
{
    extension(HeadlessDashboardSetupBuilder dashboard)
    {
        /// <summary>
        /// Enables Coordination-membership-based node discovery for the Headless dashboard, binding
        /// <see cref="CoordinationDiscoveryOptions"/> from the <see cref="CoordinationDiscoveryOptions.SectionPath"/>
        /// (<c>Headless:Dashboard:Coordination</c>) configuration section.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public HeadlessDashboardSetupBuilder UseCoordinationDiscovery()
        {
            dashboard.Services.Configure<CoordinationDiscoveryOptions, CoordinationDiscoveryOptionsValidator>(
                CoordinationDiscoveryOptions.SectionPath
            );

            return _AddCoordinationDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Coordination-membership-based node discovery for the Headless dashboard with custom options.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="CoordinationDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseCoordinationDiscovery(Action<CoordinationDiscoveryOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure<CoordinationDiscoveryOptions, CoordinationDiscoveryOptionsValidator>(
                setupAction
            );

            return _AddCoordinationDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Coordination-membership-based node discovery for the Headless dashboard with custom options and the
        /// service provider.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="CoordinationDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseCoordinationDiscovery(
            Action<CoordinationDiscoveryOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure<CoordinationDiscoveryOptions, CoordinationDiscoveryOptionsValidator>(
                setupAction
            );

            return _AddCoordinationDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Coordination-membership-based node discovery for the Headless dashboard bound from
        /// <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseCoordinationDiscovery(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            dashboard.Services.Configure<CoordinationDiscoveryOptions, CoordinationDiscoveryOptionsValidator>(
                configuration
            );

            return _AddCoordinationDiscovery(dashboard);
        }
    }

    private static HeadlessDashboardSetupBuilder _AddCoordinationDiscovery(HeadlessDashboardSetupBuilder dashboard)
    {
        var services = dashboard.Services;

        // Publish this node's dashboard address into CoordinationOptions.Endpoints so MembershipService writes it
        // once as part of normal membership registration, with no extra startup round trip.
        services
            .AddOptions<CoordinationOptions>()
            .Configure<IOptions<CoordinationDiscoveryOptions>>(
                (coordination, discovery) =>
                {
                    var value = discovery.Value;
                    coordination.Endpoints[value.EndpointKey] = value.AdvertisedAddress.TrimEnd('/');
                }
            );

        services.TryAddSingleton(provider =>
        {
            var membership = provider.GetService<INodeMembership>();

            return new CurrentNodeIdentity(() => membership?.Identity?.NodeId.Value);
        });
        services.TryAddSingleton<INodeDiscoveryProvider, CoordinationNodeDiscoveryProvider>();

        return dashboard;
    }
}
