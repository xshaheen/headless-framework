// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Tabular.Imports.InMemory;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>Chooses the in-process (single-instance) tabular import ledger provider.</summary>
[PublicAPI]
public static class SetupTabularImportsInMemory
{
    extension(HeadlessTabularImportsSetupBuilder setup)
    {
        /// <summary>
        /// Stores tabular import runs in process memory using <see cref="Fencing.RowLeaseRules" />. Intended for tests
        /// and single-node local development; not for multi-instance production hosts.
        /// </summary>
        public HeadlessTabularImportsSetupBuilder UseInMemory()
        {
            setup.RegisterExtension(new InMemoryTabularProviderExtension());
            return setup;
        }
    }

    private sealed class InMemoryTabularProviderExtension : ITabularProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddDevelopmentOnlyRule(
                DevelopmentOnlyRules.TabularImportsInMemory,
                "The in-memory import ledger loses every run on restart, and each replica sees only its own. Use a database tabular import storage provider instead."
            );
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ITabularImportStore, InMemoryTabularImportStore>();
        }
    }
}
