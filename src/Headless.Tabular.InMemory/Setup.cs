// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular.InMemory;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>Chooses the in-process (single-instance) tabular import ledger provider.</summary>
[PublicAPI]
public static class SetupTabularInMemory
{
    extension(HeadlessTabularSetupBuilder setup)
    {
        /// <summary>
        /// Stores tabular import runs in process memory using <see cref="Fencing.RowLeaseRules" />. Intended for tests
        /// and single-node local development; not for multi-instance production hosts.
        /// </summary>
        public HeadlessTabularSetupBuilder UseInMemory()
        {
            setup.RegisterExtension(new InMemoryTabularProviderExtension());
            return setup;
        }
    }

    private sealed class InMemoryTabularProviderExtension : ITabularProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ITabularImportStore, InMemoryTabularImportStore>();
        }
    }
}
