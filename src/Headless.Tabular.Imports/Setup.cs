// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Tabular.Export;
using Headless.Tabular.Pipeline;
using Headless.Tabular.Storage;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>DI registration entry points for the stateful Headless tabular import pipeline and multi-part blob exports.</summary>
[PublicAPI]
public static class SetupHeadlessTabularImports
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the underlying tabular format layer (<c>AddHeadlessTabular</c>), the preview-then-confirm import
        /// pipeline (<see cref="ITabularImportPipeline" />), multi-part blob export (<see cref="ITabularBlobExportService" />),
        /// the lock-free inspector (<see cref="ITabularImportInspector" />), the expiry sweeper
        /// (<see cref="ITabularImportSweeper" />), the enlisted <c>unit.Tabular</c> checkpointing feature, and the
        /// chosen ledger provider (<c>UseInMemory</c>, <c>UsePostgreSql</c>, or <c>UseSqlServer</c>).
        /// </summary>
        public IServiceCollection AddHeadlessTabularImports(Action<HeadlessTabularImportsSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessTabularImportsSetupBuilder(services);
            configure(setup);

            services.GuardSingleStorageProvider(
                setup.Extensions.Count,
                setup.Extensions.Count == 1 ? setup.Extensions[0].GetType().FullName ?? "unknown" : "unknown",
                "Headless.Tabular.Imports",
                ["UseInMemory", "UsePostgreSql", "UseSqlServer"],
                static name => new TabularImportsProviderRegistration(name)
            );

            services.AddHeadlessTabular(setup.FormatOptionsConfigurator);

            services.AddOptions<TabularImportsOptions, TabularImportsOptionsValidator>();
            if (setup.OptionsConfiguration is not null)
            {
                services.BindOptions<TabularImportsOptions>(setup.OptionsConfiguration);
            }

            if (setup.OptionsConfigurator is not null)
            {
                services.Configure(setup.OptionsConfigurator);
            }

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
            services.TryAddSingleton<ITabularBlobExportService, TabularBlobExportService>();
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

    private sealed record TabularImportsProviderRegistration(string Provider);
}
