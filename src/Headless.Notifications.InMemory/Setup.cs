// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Notifications.InMemory;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Notifications;

/// <summary>Chooses the in-process in-memory send-ledger provider for Headless notifications.</summary>
[PublicAPI]
public static class SetupNotificationsInMemory
{
    extension(HeadlessNotificationsSetupBuilder setup)
    {
        /// <summary>
        /// Stores notification send-ledger rows in memory for one process, using <see cref="TimeProvider"/> and
        /// <c>RowLeaseRules</c> for parity with relational providers. Intended for local development and tests only.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        public HeadlessNotificationsSetupBuilder UseInMemory()
        {
            Argument.IsNotNull(setup);
            setup.RegisterExtension(InMemoryExtension.Instance);

            return setup;
        }
    }

    private sealed class InMemoryExtension : INotificationsProviderOptionsExtension
    {
        public static InMemoryExtension Instance { get; } = new();

        public void AddServices(IServiceCollection services)
        {
            services.AddDevelopmentOnlyRule(
                DevelopmentOnlyRules.NotificationsInMemory,
                "The in-memory notification ledger loses its rows on restart, and each replica deduplicates only its own sends. Use a database notification storage provider instead."
            );
            services.AddUnitOfWork();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<INotificationLedgerStore, InMemoryNotificationLedgerStore>();
        }
    }
}
