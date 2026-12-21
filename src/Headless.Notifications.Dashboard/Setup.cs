// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

public static class SetupNotificationsDashboard
{
    extension(HeadlessDashboardSetupBuilder dashboard)
    {
        /// <summary>
        /// Adds the Notifications module to the unified dashboard under <see cref="NotificationsDashboardOptions.ModuleId"/>,
        /// in the Platform product: a read-only view of the notification send ledger across host and tenant scopes,
        /// with per-status counts, filtered keyset paging, and single-send inspection.
        /// </summary>
        /// <remarks>
        /// The module reads the <see cref="INotificationLedgerInspector"/> <c>AddHeadlessNotifications</c> registered
        /// and never dispatches, retries, or modifies a send. A host that adds it without calling
        /// <c>AddHeadlessNotifications</c> fails to start with a message naming that call.
        /// </remarks>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="InvalidOperationException">A module with the id <c>notifications</c> is already added.</exception>
        public HeadlessDashboardSetupBuilder AddNotifications()
        {
            return dashboard.AddNotifications(static _ => { });
        }

        /// <summary>Adds the Notifications module configured by <paramref name="setupAction"/>.</summary>
        /// <param name="setupAction">Configures the module's policies.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">A module with the id <c>notifications</c> is already added.</exception>
        public HeadlessDashboardSetupBuilder AddNotifications(Action<NotificationsDashboardOptions> setupAction)
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure<NotificationsDashboardOptions, NotificationsDashboardOptionsValidator>(
                setupAction
            );

            return _AddNotificationsModule(dashboard);
        }

        /// <summary>Adds the Notifications module configured by <paramref name="setupAction"/>, with the service provider.</summary>
        /// <param name="setupAction">Configures the module's policies.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setupAction"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">A module with the id <c>notifications</c> is already added.</exception>
        public HeadlessDashboardSetupBuilder AddNotifications(
            Action<NotificationsDashboardOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNull(setupAction);

            dashboard.Services.Configure<NotificationsDashboardOptions, NotificationsDashboardOptionsValidator>(
                setupAction
            );

            return _AddNotificationsModule(dashboard);
        }

        /// <summary>
        /// Adds the Notifications module bound from <paramref name="configuration"/>, with the keys <c>ViewPolicy</c>
        /// and <c>OperatePolicy</c>.
        /// </summary>
        /// <param name="configuration">The configuration section to bind.</param>
        /// <returns>The same builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">A module with the id <c>notifications</c> is already added.</exception>
        public HeadlessDashboardSetupBuilder AddNotifications(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            dashboard.Services.Configure<NotificationsDashboardOptions, NotificationsDashboardOptionsValidator>(
                configuration
            );

            return _AddNotificationsModule(dashboard);
        }
    }

    private const string _RequiredBy = "the Notifications dashboard module (AddNotifications)";
    private const string _Remedy =
        "Call services.AddHeadlessNotifications(...) with a storage provider to register the ledger inspector.";

    private static HeadlessDashboardSetupBuilder _AddNotificationsModule(HeadlessDashboardSetupBuilder dashboard)
    {
        var services = dashboard.Services;

        // Every route reads through the inspector; without it nothing could serve a request, so the host fails at
        // start rather than on the first dashboard call.
        services.RequireRegisteredService<INotificationLedgerInspector>(_RequiredBy, _Remedy);

        services.TryAddSingleton(provider => new NotificationsModule(
            _Require<INotificationLedgerInspector>(provider),
            provider.GetRequiredService<ILogger<NotificationsEndpoints>>()
        ));

        return dashboard.AddModule<NotificationsModule, NotificationsDashboardOptions>(
            NotificationsDashboardOptions.ModuleId
        );
    }

    // The shell may build the module while it maps endpoints, before startup validation reports the missing call, so
    // the module names it too.
    private static T _Require<T>(IServiceProvider provider)
        where T : class =>
        provider.GetService<T>()
        ?? throw new InvalidOperationException(
            $"{_RequiredBy} needs the Headless notification ledger inspector. {_Remedy}"
        );
}
