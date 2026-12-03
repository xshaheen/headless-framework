// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard.K8s;

/// <summary>Registers Kubernetes-based node discovery on the Headless dashboard.</summary>
// ReSharper disable once InconsistentNaming
[PublicAPI]
public static class SetupK8sDiscovery
{
    extension(HeadlessDashboardSetupBuilder dashboard)
    {
        /// <summary>
        /// Enables Kubernetes-based node discovery for the Headless dashboard using default options.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery()
        {
            return dashboard.UseK8sDiscovery(static _ => { });
        }

        /// <summary>
        /// Enables Kubernetes-based node discovery for the Headless dashboard with custom options.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="K8sDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery(Action<K8sDiscoveryOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure(setupAction);

            return _AddK8sDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Kubernetes-based node discovery for the Headless dashboard with custom options and the service provider.
        /// </summary>
        /// <param name="setupAction">Configures <see cref="K8sDiscoveryOptions"/>.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery(Action<K8sDiscoveryOptions, IServiceProvider> setupAction)
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.AddOptions<K8sDiscoveryOptions>().Configure<IServiceProvider>(setupAction);

            return _AddK8sDiscovery(dashboard);
        }

        /// <summary>
        /// Enables Kubernetes-based node discovery for the Headless dashboard bound from <paramref name="configuration"/>.
        /// </summary>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            dashboard.Services.Configure<K8sDiscoveryOptions>(configuration);

            return _AddK8sDiscovery(dashboard);
        }
    }

    private static HeadlessDashboardSetupBuilder _AddK8sDiscovery(HeadlessDashboardSetupBuilder dashboard)
    {
        var services = dashboard.Services;

        services.TryAddSingleton(provider => provider.GetRequiredService<IOptions<K8sDiscoveryOptions>>().Value);
        services.TryAddSingleton<INodeDiscoveryProvider, K8sNodeDiscoveryProvider>();

        return dashboard;
    }
}
