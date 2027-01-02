// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Notifications;

/// <summary>Configures notification dispatch options, storage provider, delivery, policy, recipient and locale resolver, renderer, senders, and verifiers.</summary>
public sealed class HeadlessNotificationsSetupBuilder(IServiceCollection services)
{
    private readonly List<INotificationsProviderOptionsExtension> _extensions = [];
    private readonly List<Action<IServiceCollection>> _registrations = [];
    private readonly List<Action<IServiceCollection>> _deliveries = [];
    private readonly List<Type> _failureHandlers = [];

    /// <summary>Gets the target service collection.</summary>
    public IServiceCollection Services { get; } = Argument.IsNotNull(services);

    internal IReadOnlyList<INotificationsProviderOptionsExtension> Extensions => _extensions;

    internal IReadOnlyList<Action<IServiceCollection>> Registrations => _registrations;

    internal IReadOnlyList<Action<IServiceCollection>> Deliveries => _deliveries;

    internal IReadOnlyList<Type> FailureHandlers => _failureHandlers;

    internal Action<NotificationsStorageOptions>? StorageConfigurator { get; private set; }

    /// <summary>Registers a storage provider extension.</summary>
    public void RegisterExtension(INotificationsProviderOptionsExtension extension)
    {
        Argument.IsNotNull(extension);
        _extensions.Add(extension);
    }

    /// <summary>
    /// Delivers each send through the Headless Messaging queue lane. <c>unit.Notifications</c> writes the message to
    /// the outbox in the caller's transaction. Needs <c>AddHeadlessMessaging</c>, before or after
    /// <c>AddHeadlessNotifications</c>; a host without it fails to start.
    /// </summary>
    public HeadlessNotificationsSetupBuilder UseMessagingDelivery()
    {
        _deliveries.Add(s =>
        {
            s.TryAddSingleton<INotificationDelivery, MessagingNotificationDelivery>();
            s.ConfigureMessaging(static messaging =>
            {
                messaging.Message(NotificationTopics.Dispatch, MessageLanes.Queue, "1");
            });
            GeneratedConsumers.Record<NotificationsModule>(s);

            // Runs after every builder call, so the order of the calls does not matter.
            if (_failureHandlers.Count > 0)
            {
                s.ConfigureMessaging(static messaging =>
                {
                    messaging.Message(NotificationTopics.DeliveryFailure, MessageLanes.Queue, "1");
                });
                GeneratedConsumers.Record<NotificationFailureModule>(s);
            }
        });

        return this;
    }

    /// <summary>
    /// Delivers each send through a Headless job, for an application without a message broker.
    /// <c>unit.Notifications</c> writes the job in the caller's transaction, so the Jobs store must be in the unit's
    /// database. Needs <c>AddHeadlessJobs</c>.
    /// </summary>
    public HeadlessNotificationsSetupBuilder UseJobsDelivery()
    {
        // Setup adds this package's module for the sweep under either delivery, and it already holds this job.
        _deliveries.Add(static s => s.TryAddSingleton<INotificationDelivery, JobsNotificationDelivery>());

        return this;
    }

    /// <summary>
    /// Binds <see cref="NotificationsOptions"/> from the canonical <see cref="NotificationsOptions.SectionPath"/>
    /// (<c>Headless:Notifications</c>) configuration section.
    /// </summary>
    /// <returns>This builder, to allow chaining.</returns>
    public HeadlessNotificationsSetupBuilder ConfigureOptions()
    {
        _registrations.Add(static s =>
            s.AddOptions<NotificationsOptions>().BindSection(NotificationsOptions.SectionPath)
        );

        return this;
    }

    /// <summary>Binds <see cref="NotificationsOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <see langword="null"/>.</exception>
    public HeadlessNotificationsSetupBuilder ConfigureOptions(IConfiguration configuration)
    {
        Argument.IsNotNull(configuration);
        _registrations.Add(s => s.BindOptions<NotificationsOptions>(configuration));

        return this;
    }

    /// <summary>
    /// Configures <see cref="NotificationsOptions"/>. Repeated calls run in call order against the same instance, so a
    /// later call overrides an earlier one.
    /// </summary>
    /// <param name="configure">Delegate that mutates the options.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessNotificationsSetupBuilder ConfigureOptions(Action<NotificationsOptions> configure)
    {
        Argument.IsNotNull(configure);
        _registrations.Add(s => s.Configure(configure));

        return this;
    }

    /// <summary>Configures <see cref="NotificationsOptions"/> with a delegate that can resolve services.</summary>
    /// <param name="configure">Delegate that mutates the options using the service provider.</param>
    /// <returns>This builder, to allow chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessNotificationsSetupBuilder ConfigureOptions(Action<NotificationsOptions, IServiceProvider> configure)
    {
        Argument.IsNotNull(configure);
        _registrations.Add(s =>
            s.AddOptions<NotificationsOptions>().Configure<IServiceProvider>((opts, sp) => configure(opts, sp))
        );

        return this;
    }

    /// <summary>Configures relational storage options such as the schema name.</summary>
    public HeadlessNotificationsSetupBuilder ConfigureStorage(Action<NotificationsStorageOptions> configure)
    {
        Argument.IsNotNull(configure);
        StorageConfigurator += configure;

        return this;
    }

    /// <summary>Registers the send-time <see cref="INotificationRenderer"/> implementation (scoped so it can inject a <c>DbContext</c>).</summary>
    public HeadlessNotificationsSetupBuilder UseRenderer<TRenderer>()
        where TRenderer : class, INotificationRenderer
    {
        _registrations.Add(static s => s.Replace(ServiceDescriptor.Scoped<INotificationRenderer, TRenderer>()));

        return this;
    }

    /// <summary>
    /// Registers the send-time <see cref="INotificationRecipientResolver"/> that looks up a recipient's address
    /// (scoped so it can inject a <c>DbContext</c>). Without one, the renderer supplies the address.
    /// </summary>
    public HeadlessNotificationsSetupBuilder UseRecipientResolver<TResolver>()
        where TResolver : class, INotificationRecipientResolver
    {
        _registrations.Add(static s =>
            s.Replace(ServiceDescriptor.Scoped<INotificationRecipientResolver, TResolver>())
        );

        return this;
    }

    /// <summary>Replaces the default <see cref="INotificationChannelPolicy"/> with a custom policy (scoped).</summary>
    public HeadlessNotificationsSetupBuilder UseChannelPolicy<TPolicy>()
        where TPolicy : class, INotificationChannelPolicy
    {
        _registrations.Add(static s => s.Replace(ServiceDescriptor.Scoped<INotificationChannelPolicy, TPolicy>()));

        return this;
    }

    /// <summary>Registers an <see cref="INotificationPreferenceProvider"/> consumed by the default channel policy (scoped).</summary>
    public HeadlessNotificationsSetupBuilder UsePreferenceProvider<TProvider>()
        where TProvider : class, INotificationPreferenceProvider
    {
        _registrations.Add(static s =>
            s.Replace(ServiceDescriptor.Scoped<INotificationPreferenceProvider, TProvider>())
        );

        return this;
    }

    /// <summary>Registers the shared <see cref="IRecipientLocaleResolver"/> used to resolve recipient language at dispatch time (scoped).</summary>
    public HeadlessNotificationsSetupBuilder UseRecipientLocaleResolver<TResolver>()
        where TResolver : class, IRecipientLocaleResolver
    {
        _registrations.Add(static s => s.Replace(ServiceDescriptor.Scoped<IRecipientLocaleResolver, TResolver>()));

        return this;
    }

    /// <summary>Adds a custom <see cref="INotificationChannelSender"/> for an application-defined or overridden channel (scoped).</summary>
    public HeadlessNotificationsSetupBuilder AddChannelSender<TSender>()
        where TSender : class, INotificationChannelSender
    {
        _registrations.Add(static s =>
            s.TryAddEnumerable(ServiceDescriptor.Scoped<INotificationChannelSender, TSender>())
        );

        return this;
    }

    /// <summary>Registers an <see cref="INotificationWebhookVerifier"/> for a provider and channel (scoped).</summary>
    public HeadlessNotificationsSetupBuilder AddWebhookVerifier<TVerifier>()
        where TVerifier : class, INotificationWebhookVerifier
    {
        _registrations.Add(static s =>
            s.TryAddEnumerable(ServiceDescriptor.Scoped<INotificationWebhookVerifier, TVerifier>())
        );

        return this;
    }

    /// <summary>
    /// Registers the application's one <see cref="INotificationDeliveryFailureHandler"/> (scoped). It is called for a
    /// hard bounce, a complaint, and an unregistered push token, after the ledger recorded the failure. Register it in
    /// every host that runs sends or receives callbacks. Without one, the ledger raises no failure and nothing is queued.
    /// </summary>
    /// <remarks>A second call makes <c>AddHeadlessNotifications</c> throw.</remarks>
    public HeadlessNotificationsSetupBuilder UseDeliveryFailureHandler<THandler>()
        where THandler : class, INotificationDeliveryFailureHandler
    {
        _failureHandlers.Add(typeof(THandler));
        _registrations.Add(static s =>
        {
            s.AddSingleton(new NotificationFailureHandlerRegistration(typeof(THandler)));
            s.Replace(ServiceDescriptor.Scoped<INotificationDeliveryFailureHandler, THandler>());
        });

        return this;
    }

    /// <summary>Registers a composable <see cref="INotificationSendObserver"/>.</summary>
    public HeadlessNotificationsSetupBuilder AddObserver<TObserver>()
        where TObserver : class, INotificationSendObserver
    {
        _registrations.Add(static s =>
            s.TryAddEnumerable(ServiceDescriptor.Singleton<INotificationSendObserver, TObserver>())
        );

        return this;
    }
}

/// <summary>Provider registration extension implemented by notification ledger storage packages.</summary>
public interface INotificationsProviderOptionsExtension
{
    /// <summary>Registers the storage provider's services on <paramref name="services"/>.</summary>
    void AddServices(IServiceCollection services);
}
