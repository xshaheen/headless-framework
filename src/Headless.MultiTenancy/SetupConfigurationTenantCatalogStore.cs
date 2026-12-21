// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.MultiTenancy;

/// <summary>Provides the <c>UseConfiguration</c> extension member trio on <see cref="HeadlessTenancyCatalogSetupBuilder"/>.</summary>
[PublicAPI]
public static class SetupConfigurationTenantCatalogStore
{
    extension(HeadlessTenancyCatalogSetupBuilder setup)
    {
        /// <summary>
        /// Configures the configuration-backed tenant store, binding <see cref="ConfigurationTenantStoreOptions"/>
        /// from the canonical <see cref="ConfigurationTenantStoreOptions.SectionPath"/> (<c>Headless:MultiTenancy</c>)
        /// configuration section once at startup. Reload requires a process restart — there is no change-token
        /// re-binding.
        /// </summary>
        /// <returns>The same <see cref="HeadlessTenancyCatalogSetupBuilder"/> to allow chaining.</returns>
        public HeadlessTenancyCatalogSetupBuilder UseConfiguration()
        {
            Argument.IsNotNull(setup);

            setup.RegisterExtension(
                new ConfigurationTenantStoreOptionsExtension(ConfigurationTenantStoreOptions.SectionPath)
            );

            return setup;
        }

        /// <summary>
        /// Configures the configuration-backed tenant store, binding <see cref="ConfigurationTenantStoreOptions"/>
        /// from <paramref name="configuration"/> once at startup (for example the <c>Headless:MultiTenancy</c> section
        /// containing the <c>Tenants</c> array). Reload requires a process restart — there is no change-token
        /// re-binding.
        /// </summary>
        /// <param name="configuration">The configuration to bind.</param>
        /// <returns>The same <see cref="HeadlessTenancyCatalogSetupBuilder"/> to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        public HeadlessTenancyCatalogSetupBuilder UseConfiguration(IConfiguration configuration)
        {
            Argument.IsNotNull(setup);
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new ConfigurationTenantStoreOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures the configuration-backed tenant store, applying <paramref name="configure"/> to the seed options.</summary>
        /// <param name="configure">Delegate that adds seed <see cref="ConfigurationTenantSeed"/> entries.</param>
        /// <returns>The same <see cref="HeadlessTenancyCatalogSetupBuilder"/> to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessTenancyCatalogSetupBuilder UseConfiguration(Action<ConfigurationTenantStoreOptions> configure)
        {
            Argument.IsNotNull(setup);
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new ConfigurationTenantStoreOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Configures the configuration-backed tenant store, applying <paramref name="configure"/> to the seed
        /// options with access to the <see cref="IServiceProvider"/>.
        /// </summary>
        /// <param name="configure">Delegate that configures <see cref="ConfigurationTenantStoreOptions"/> with service resolution.</param>
        /// <returns>The same <see cref="HeadlessTenancyCatalogSetupBuilder"/> to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public HeadlessTenancyCatalogSetupBuilder UseConfiguration(
            Action<ConfigurationTenantStoreOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(setup);
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new ConfigurationTenantStoreOptionsExtension(configure));

            return setup;
        }
    }

    /// <summary>
    /// <see cref="ITenantCatalogStorageOptionsExtension"/> that registers the configuration-backed store and
    /// its eagerly validated (<c>ValidateOnStart</c>) seed options.
    /// </summary>
    private sealed class ConfigurationTenantStoreOptionsExtension : ITenantCatalogStorageOptionsExtension
    {
        private readonly string? _sectionPath;
        private readonly IConfiguration? _configuration;
        private readonly Action<ConfigurationTenantStoreOptions>? _configure;
        private readonly Action<ConfigurationTenantStoreOptions, IServiceProvider>? _configureWithServices;

        public ConfigurationTenantStoreOptionsExtension(string sectionPath)
        {
            _sectionPath = sectionPath;
        }

        public ConfigurationTenantStoreOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public ConfigurationTenantStoreOptionsExtension(Action<ConfigurationTenantStoreOptions> configure)
        {
            _configure = configure;
        }

        public ConfigurationTenantStoreOptionsExtension(
            Action<ConfigurationTenantStoreOptions, IServiceProvider> configure
        )
        {
            _configureWithServices = configure;
        }

        public void AddServices(IServiceCollection services)
        {
            if (_sectionPath is not null)
            {
                services.Configure<ConfigurationTenantStoreOptions, ConfigurationTenantStoreOptionsValidator>(
                    _sectionPath
                );
            }
            else if (_configuration is not null)
            {
                services.Configure<ConfigurationTenantStoreOptions, ConfigurationTenantStoreOptionsValidator>(
                    _configuration
                );
            }
            else if (_configure is not null)
            {
                services.Configure<ConfigurationTenantStoreOptions, ConfigurationTenantStoreOptionsValidator>(
                    _configure
                );
            }
            else
            {
                services.Configure<ConfigurationTenantStoreOptions, ConfigurationTenantStoreOptionsValidator>(
                    _configureWithServices
                );
            }

            // Singleton: the store is an immutable snapshot bound once from IOptions<T> at construction
            // — matching InMemoryTenantStore; unlike a future EF-backed store, which would need
            // Scoped to match its DbContext.
            services.TryAddSingleton<ConfigurationTenantStore>();
            services.TryAddSingleton<ITenantStore>(sp => sp.GetRequiredService<ConfigurationTenantStore>());
            services.TryAddSingleton<ITenantDirectory>(sp => sp.GetRequiredService<ConfigurationTenantStore>());
        }
    }
}
