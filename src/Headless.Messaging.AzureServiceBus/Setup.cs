// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.AzureServiceBus;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Messaging;

/// <summary>
/// Extension members that register Azure Service Bus as the message transport.
/// </summary>
/// <remarks>
/// Both a bus (topic/subscription fan-out) and a queue (point-to-point) transport are registered.
/// The shared topics, subscriptions, subscription filter rules, and queues are the deployment's:
/// <c>resources provision</c> creates them through the Azure Service Bus administration API, and a starting host only
/// checks them, holding readiness until they exist. An every-instance consumer still creates and deletes its own subscription, so
/// its credentials need Manage rights.
/// </remarks>
public static class SetupMessagingAzureServiceBus
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the Azure Service Bus topology (topics, subscriptions with their
    /// rules, and queues), which <c>resources provision -k</c> selects and a provisioner that needs the topology selects
    /// in its <c>DependsOn</c>.
    /// </summary>
    public const string TopologyResourceKind = "AzureServiceBus";

    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Registers Azure Service Bus as the message transport, binding and validating
        /// <see cref="AzureServiceBusMessagingOptions"/> from the
        /// <see cref="AzureServiceBusMessagingOptions.SectionPath"/> (<c>Headless:Messaging:AzureServiceBus</c>)
        /// configuration section.
        /// </summary>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        public MessagingSetupBuilder UseAzureServiceBus()
        {
            return _RegisterAzureServiceBus(setup, static services =>
                services.Configure<AzureServiceBusMessagingOptions, AzureServiceBusMessagingOptionsValidator>(
                    AzureServiceBusMessagingOptions.SectionPath
                )
            );
        }

        /// <summary>
        /// Registers Azure Service Bus as the message transport using a shared-access-signature
        /// namespace connection string.
        /// </summary>
        /// <param name="connectionString">
        /// The Service Bus namespace connection string. Must not contain entity-specific path
        /// information (use <see cref="AzureServiceBusMessagingOptions.TopicPath"/> instead).
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseAzureServiceBus(string connectionString)
        {
            Argument.IsNotNull(connectionString);

            return setup.UseAzureServiceBus(opt => opt.ConnectionString = connectionString);
        }

        /// <summary>
        /// Registers Azure Service Bus as the message transport, binding and validating
        /// <see cref="AzureServiceBusMessagingOptions"/> from configuration.
        /// </summary>
        /// <param name="config">Configuration section containing <see cref="AzureServiceBusMessagingOptions"/> values.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseAzureServiceBus(IConfiguration config)
        {
            Argument.IsNotNull(config);

            return _RegisterAzureServiceBus(setup, services =>
                services.Configure<AzureServiceBusMessagingOptions, AzureServiceBusMessagingOptionsValidator>(config)
            );
        }

        /// <summary>
        /// Registers Azure Service Bus as the message transport with full programmatic configuration.
        /// </summary>
        /// <param name="configure">A delegate that configures <see cref="AzureServiceBusMessagingOptions"/>.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseAzureServiceBus(Action<AzureServiceBusMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);

            return _RegisterAzureServiceBus(setup, services =>
                services.Configure<AzureServiceBusMessagingOptions, AzureServiceBusMessagingOptionsValidator>(configure)
            );
        }

        /// <summary>
        /// Registers Azure Service Bus as the message transport, configuring
        /// <see cref="AzureServiceBusMessagingOptions"/> with access to the resolved service provider.
        /// </summary>
        /// <param name="configure">
        /// A delegate that configures <see cref="AzureServiceBusMessagingOptions"/> using the service provider
        /// (for example to resolve a <c>TokenCredential</c> or secrets from DI).
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseAzureServiceBus(
            Action<AzureServiceBusMessagingOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            return _RegisterAzureServiceBus(setup, services =>
                services.Configure<AzureServiceBusMessagingOptions, AzureServiceBusMessagingOptionsValidator>(configure)
            );
        }
    }

    private static MessagingSetupBuilder _RegisterAzureServiceBus(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(new AzureServiceBusMessagingOptionsExtension(configureOptions));

        return setup;
    }

    private sealed class AzureServiceBusMessagingOptionsExtension(Action<IServiceCollection> configureOptions)
        : IMessagesOptionsExtension
    {
        private static IEnumerable<MessageMetadata> _GetAffinityRoutes(IServiceProvider sp)
        {
            var routes = sp.GetRequiredService<IMessageMetadataRegistry>().GetAll();
            var options = sp.GetRequiredService<IOptions<AzureServiceBusMessagingOptions>>().Value;
            return routes.Where(route =>
            {
                if (options.EnableSessions)
                {
                    return true;
                }

                if (route.Route.Lane != MessageLane.Bus)
                {
                    return false;
                }

                var topicPath = options
                    .CustomProducers.FirstOrDefault(producer =>
                        string.Equals(producer.MessageTypeName, route.Route.MessageName, StringComparison.Ordinal)
                    )
                    ?.TopicPath
                    ?? options.TopicPath;

                return AzureServiceBusTopologyProvisioner.RequiresSessions(options, topicPath);
            });
        }

        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageQueueMarkerService("Azure Service Bus"));
            services.AddMessagingProviderCapabilities(sp =>
                MessagingProviderCapabilities.Transport(
                    "Azure Service Bus",
                    [MessageLane.Bus, MessageLane.Queue],
                    supportsIndependentLaneTopology: true,
                    routingAffinityRoutes: _GetAffinityRoutes(sp)
                        .Select(static metadata => new MessagingRoutingAffinityRoute(
                            metadata.Route.Lane,
                            metadata.Route.MessageName,
                            AzureServiceBusRoutingAffinity.Mapping
                        ))
                        .ToArray(),
                    // Each process creates and deletes a subscription of its own through the administration API.
                    supportsEveryInstance: true
                )
            );

            configureOptions(services);

            // Environments that share one namespace keep their topics and queues apart.
            services.ApplyHeadlessPrefix<AzureServiceBusMessagingOptions>(
                static (options, prefix) => options.ApplyHostPrefix(prefix)
            );

            services.AddSingleton<IConsumerClientFactory, AzureServiceBusConsumerClientFactory>();
            services.AddSingleton<IAzureServiceBusClientPool, AzureServiceBusClientPool>();
            services.AddSingleton<AzureServiceBusTransport>();
            services.AddSingleton<AzureServiceBusQueueTransport>();
            services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<AzureServiceBusTransport>());
            services.AddSingleton<IQueueTransport>(sp => sp.GetRequiredService<AzureServiceBusQueueTransport>());

            // The shared topology is the deployment's: resources provision creates it, and the transport only checks it.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<ITransportTopologyProvisioner, AzureServiceBusTopologyProvisioner>()
            );
        }
    }
}
