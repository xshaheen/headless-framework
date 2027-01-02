// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Jobs;
using Headless.MultiTenancy;
using Headless.Notifications.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Notifications;

/// <summary>Registers the Headless notification dispatch layer.</summary>
public static class SetupNotifications
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers notification dispatch (<see cref="INotificationDispatcher"/>, the enlisted
        /// <c>unit.Notifications</c> feature, <see cref="INotificationCallbackProcessor"/>,
        /// <see cref="INotificationAbandonmentSweeper"/>, <see cref="INotificationLedgerInspector"/>, built-in Email,
        /// SMS, and Push channel senders, and the Jobs sweep) with the chosen ledger storage provider.
        /// Exactly one <c>setup.Use…</c> call (<c>UseInMemory</c>, <c>UsePostgreSql</c>, or <c>UseSqlServer</c>) and
        /// exactly one delivery (<c>UseMessagingDelivery</c> or <c>UseJobsDelivery</c>) are required.
        /// </summary>
        /// <param name="configure">Chooses the storage provider and configures options, renderer, policy, senders, and verifiers.</param>
        /// <returns>The service collection, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// Not exactly one storage provider or not exactly one delivery was chosen, more than one delivery-failure
        /// handler was chosen, or notifications were already registered.
        /// </exception>
        public IServiceCollection AddHeadlessNotifications(Action<HeadlessNotificationsSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessNotificationsSetupBuilder(services);
            configure(setup);

            services.GuardSingleStorageProvider(
                setup.Extensions.Count,
                setup.Extensions.Count == 1 ? setup.Extensions[0].GetType().FullName ?? "unknown" : "unknown",
                "Headless.Notifications",
                ["UseInMemory", "UsePostgreSql", "UseSqlServer"],
                static name => new NotificationsProviderRegistration(name)
            );

            if (setup.Deliveries.Count != 1)
            {
                throw new InvalidOperationException(
                    "AddHeadlessNotifications requires exactly one delivery. Call setup.UseMessagingDelivery() or "
                        + $"setup.UseJobsDelivery() once ({setup.Deliveries.Count} were chosen)."
                );
            }

            if (setup.FailureHandlers.Count > 1)
            {
                throw new InvalidOperationException(
                    "AddHeadlessNotifications accepts one delivery-failure handler. setup.UseDeliveryFailureHandler was "
                        + $"called for {string.Join(" and ", setup.FailureHandlers.Select(static x => x.FullName))}. Keep "
                        + "one call, and let that handler do the work of both."
                );
            }

            services.AddOptions<NotificationsOptions, NotificationsOptionsValidator>();
            services.AddOptions<NotificationsStorageOptions>();

            if (setup.StorageConfigurator is not null)
            {
                services.Configure(setup.StorageConfigurator);
            }

            services.AddMetrics();
            services.TryAddSingleton<NotificationsMetrics>();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IGuidGenerator>(_ => new SequentialGuidGenerator(SequentialGuidType.Version7));

            // Keep tenant scoping aligned with Fencing and Idempotency so ICurrentTenant.Change always applies.
            services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
            services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();

            services.TryAddSingleton<NotificationRequestResolver>();
            services.TryAddScoped<INotificationChannelPolicy, DefaultNotificationChannelPolicy>();
            services.TryAddSingleton<NotificationDispatchCore>();
            services.TryAddSingleton<INotificationDispatcher, NotificationDispatcher>();
            services.TryAddSingleton<IUnitOfWorkNotifications, UnitOfWorkNotificationsFeature>();
            services.TryAddSingleton<NotificationFailureQueue>();
            services.TryAddSingleton<NotificationFailureHandlerInvoker>();
            services.TryAddSingleton<NotificationSendExecutor>();
            services.TryAddSingleton<INotificationCallbackProcessor, NotificationCallbackProcessor>();
            services.TryAddSingleton<INotificationAbandonmentSweeper, NotificationAbandonmentSweeper>();
            services.TryAddSingleton<INotificationLedgerInspector, NotificationLedgerInspector>();
            services.TryAddSingleton<INotificationLedgerRetention, NotificationLedgerRetention>();
            services.AddRetentionTarget<NotificationLedgerRetentionTarget>();

            // Built-in channel senders (Email, SMS, Push). Applications can override or add custom channels via
            // AddChannelSender<TSender>(); NotificationSendExecutor lets the last registration per channel win.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INotificationChannelSender, EmailNotificationChannelSender>()
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INotificationChannelSender, SmsNotificationChannelSender>()
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INotificationChannelSender, PushNotificationChannelSender>()
            );

            // The sweep runs through Jobs under either delivery, so this records the jobs of the package's module. AddModule
            // would record everything else the module holds too, and a host that never chose that feature would not start.
            services.ConfigureJobs(static jobs => jobs.AddModule<NotificationsModule>());

            setup.Deliveries[0](services);

            foreach (var registration in setup.Registrations)
            {
                registration(services);
            }

            foreach (var extension in setup.Extensions)
            {
                extension.AddServices(services);
            }

            return services;
        }
    }

    private sealed record NotificationsProviderRegistration(string Provider);
}
