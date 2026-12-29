// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard.K8s;

/// <summary>Registers Kubernetes-based node discovery on the Headless dashboard.</summary>
// ReSharper disable once InconsistentNaming
public static class SetupK8sDiscovery
{
    extension(HeadlessDashboardSetupBuilder dashboard)
    {
        /// <summary>
        /// Enables Kubernetes-based node discovery for the Headless dashboard, binding <see cref="K8sDiscoveryOptions"/>
        /// from the <see cref="K8sDiscoveryOptions.SectionPath"/> (<c>Headless:Dashboard:K8s</c>) configuration section
        /// when <see cref="IConfiguration"/> is registered, or using defaults. It does not read
        /// <see cref="K8sDiscoveryOptions.K8sClientConfig"/> from that section.
        /// </summary>
        /// <returns>The same builder for chaining.</returns>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery()
        {
            dashboard
                .Services.AddOptions<K8sDiscoveryOptions>()
                .Configure<IServiceProvider>(
                    static (options, serviceProvider) =>
                    {
                        var configuration = serviceProvider.GetService<IConfiguration>();
                        if (configuration is null)
                        {
                            return;
                        }

                        // Bind the JSON-bindable properties explicitly rather than through ConfigurationBinder,
                        // which reads K8sClientConfig's getter and triggers ambient kubeconfig loading.
                        _BindSection(
                            options,
                            configuration.GetSection(K8sDiscoveryOptions.SectionPath),
                            K8sDiscoveryOptions.SectionPath
                        );
                    }
                )
                .TrackConfigurationSection(K8sDiscoveryOptions.SectionPath);

            return _AddK8sDiscovery(dashboard);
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
        /// It does not read <see cref="K8sDiscoveryOptions.K8sClientConfig"/> from that section.
        /// </summary>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessDashboardSetupBuilder UseK8sDiscovery(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            var sectionPath = (configuration as IConfigurationSection)?.Path;
            var pathPrefix = string.IsNullOrEmpty(sectionPath) ? K8sDiscoveryOptions.SectionPath : sectionPath;

            dashboard
                .Services.AddOptions<K8sDiscoveryOptions>()
                .Configure(options => _BindSection(options, configuration, pathPrefix))
                .TrackConfigurationSection(configuration);

            return _AddK8sDiscovery(dashboard);
        }
    }

    private static void _BindSection(K8sDiscoveryOptions options, IConfiguration section, string sectionPath)
    {
        if (section[nameof(K8sDiscoveryOptions.Scheme)] is { } scheme)
        {
            options.Scheme = scheme;
        }

        if (section[nameof(K8sDiscoveryOptions.ShowOnlyExplicitVisibleNodes)] is { } showOnly)
        {
            if (!bool.TryParse(showOnly, out var parsed))
            {
                throw new InvalidOperationException(
                    $"Configuration value '{showOnly}' at '{sectionPath}:{nameof(K8sDiscoveryOptions.ShowOnlyExplicitVisibleNodes)}' is not a valid boolean."
                );
            }

            options.ShowOnlyExplicitVisibleNodes = parsed;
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
