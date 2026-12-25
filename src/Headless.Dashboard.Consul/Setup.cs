// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard.Consul;

/// <summary>Registers Consul-based node discovery on the Headless dashboard.</summary>
[PublicAPI]
public static class SetupConsulDiscovery
{
    extension(HeadlessDashboardSetupBuilder dashboard)
    {
        /// <summary>
        /// Enables Consul-based node discovery for the Headless dashboard, binding <see cref="ConsulDiscoveryOptions"/>
        /// from the <see cref="ConsulDiscoveryOptions.SectionPath"/> (<c>Headless:Dashboard:Consul</c>) configuration
        /// section when <see cref="IConfiguration"/> is registered, or using defaults.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public HeadlessDashboardSetupBuilder UseConsulDiscovery()
        {
            dashboard
                .Services.AddOptions<ConsulDiscoveryOptions>()
                .BindOptionalSection(ConsulDiscoveryOptions.SectionPath);

            return _AddConsulDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Consul-based node discovery for the Headless dashboard with custom options.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="ConsulDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseConsulDiscovery(Action<ConsulDiscoveryOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure(setupAction);

            return _AddConsulDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Consul-based node discovery for the Headless dashboard with custom options and the service provider.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="ConsulDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseConsulDiscovery(
            Action<ConsulDiscoveryOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.AddOptions<ConsulDiscoveryOptions>().Configure<IServiceProvider>(setupAction);

            return _AddConsulDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Consul-based node discovery for the Headless dashboard bound from <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseConsulDiscovery(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            dashboard.Services.BindOptions<ConsulDiscoveryOptions>(configuration);

            return _AddConsulDiscovery(dashboard);
        }
    }

    private static HeadlessDashboardSetupBuilder _AddConsulDiscovery(HeadlessDashboardSetupBuilder dashboard)
    {
        var services = dashboard.Services;

        services.TryAddSingleton(provider => provider.GetRequiredService<IOptions<ConsulDiscoveryOptions>>().Value);
        // Consul addresses nodes by name with no namespace; forwarding reads this to recognize the current node in
        // the list discovery returns and never call it as a peer.
        services.TryAddSingleton(provider => new CurrentNodeIdentity(
            provider.GetRequiredService<ConsulDiscoveryOptions>().NodeName
        ));
        services.TryAddSingleton<INodeDiscoveryProvider, ConsulNodeDiscoveryProvider>();
        services.AddHostedService<ConsulNodeRegistrationService>();

        return dashboard;
    }
}
