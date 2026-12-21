// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Tabular.Export;
using Headless.Tabular.Pipeline;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>DI registration entry points for Headless tabular format services and the import pipeline.</summary>
[PublicAPI]
public static class SetupHeadlessTabular
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers only the tabular format layer (<see cref="ITabularReader" />, <see cref="ITabularWriter" />, and
        /// <see cref="ITabularExportService" />) without requiring an import-run ledger provider.
        /// </summary>
        public IServiceCollection AddHeadlessTabularFormats(Action<TabularOptions>? configure = null)
        {
            _AddFormatServices(services, configure, configuration: null);
            return services;
        }

        /// <summary>
        /// Registers the tabular format layer (<see cref="ITabularReader" />, <see cref="ITabularWriter" />,
        /// <see cref="ITabularExportService" />) bound from <paramref name="configuration" />.
        /// </summary>
        public IServiceCollection AddHeadlessTabularFormats(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            _AddFormatServices(services, configure: null, configuration);
            return services;
        }

        /// <summary>
        /// Registers the tabular format layer, the preview-then-confirm import pipeline
        /// (<see cref="ITabularImportPipeline" />), the lock-free inspector (<see cref="ITabularImportInspector" />),
        /// the expiry sweeper (<see cref="ITabularImportSweeper" />), the enlisted <c>unit.Tabular</c> checkpointing
        /// feature, and the chosen ledger provider (<c>UseInMemory</c>, <c>UsePostgreSql</c>, or <c>UseSqlServer</c>).
        /// </summary>
        public IServiceCollection AddHeadlessTabular(Action<HeadlessTabularSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessTabularSetupBuilder(services);
            configure(setup);

            services.GuardSingleStorageProvider(
                setup.Extensions.Count,
                setup.Extensions.Count == 1 ? setup.Extensions[0].GetType().FullName ?? "unknown" : "unknown",
                "Headless.Tabular",
                ["UseInMemory", "UsePostgreSql", "UseSqlServer"],
                static name => new TabularProviderRegistration(name)
            );

            _AddFormatServices(services, setup.OptionsConfigurator, setup.OptionsConfiguration);

            services.AddOptions<TabularStorageOptions>();
            if (setup.StorageConfigurator is not null)
            {
                services.Configure(setup.StorageConfigurator);
            }

            services.AddHeadlessHostIdentity();
            services.AddUnitOfWork();

            // Tenant-scoped runs must follow ICurrentTenant.Change even when full tenancy middleware is not configured.
            services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
            services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<TabularRequestResolver>();
            services.TryAddSingleton<TabularImportHandlerRegistry>();
            services.TryAddSingleton<IUnitOfWorkTabular, UnitOfWorkTabularFeature>();
            services.TryAddSingleton<ITabularImportPipeline, TabularImportPipeline>();
            services.TryAddSingleton<ITabularImportInspector, TabularImportInspector>();
            services.TryAddSingleton<ITabularImportSweeper, TabularImportSweeper>();

            // When Jobs owns the recurring sweep, avoid running a duplicate in-process timer by default unless the
            // caller explicitly sets SweepInterval.
            if (!setup.JobsConfirmEnabled)
            {
                services.AddHostedService<TabularImportSweepService>();
            }

            foreach (var extension in setup.Extensions)
            {
                extension.AddServices(services);
            }

            return services;
        }
    }

    private static void _AddFormatServices(
        IServiceCollection services,
        Action<TabularOptions>? configure,
        IConfiguration? configuration
    )
    {
        services.AddOptions<TabularOptions, TabularOptionsValidator>();

        if (configuration is not null)
        {
            services.Configure<TabularOptions>(configuration);
        }

        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddSingleton<ITabularReader, TabularReader>();
        services.TryAddSingleton<ITabularWriter, TabularWriter>();
        services.TryAddSingleton<ITabularExportService, TabularExportService>();
    }

    private sealed record TabularProviderRegistration(string Provider);
}
