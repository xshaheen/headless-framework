// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Messaging.Internal;
using Headless.Messaging.Nats;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream;

namespace Headless.Messaging;

/// <summary>
/// Extension members that register NATS JetStream as the message transport.
/// </summary>
/// <remarks>
/// Both a bus (subject fan-out) and a queue (point-to-point) transport are registered using the
/// same underlying NATS JetStream infrastructure. A connection pool sized by
/// <see cref="NatsMessagingOptions.ConnectionPoolSize"/> is registered as a singleton.
/// <para/>
/// On startup, shard symmetry is validated: every consumer that receives a message type configured
/// with <c>SubjectShard(...)</c> must also declare <c>.UseNats(c => c.Sharded())</c>. An omission
/// throws <see cref="InvalidOperationException"/> at DI build time to prevent silent message loss.
/// <para/>
/// Request/reply is supported on core NATS, outside JetStream: a requesting process receives replies on a subject of
/// its own under the reserved <c>headless.reply.</c> prefix, which no provisioned stream captures.
/// <para/>
/// The <c>messaging-nats</c> readiness health check is contributed too; it reads the JetStream account info over a
/// pooled connection and fails when JetStream refuses the request or does not answer within 5 seconds.
/// </remarks>
public static class SetupMessagingNats
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the NATS JetStream topology (streams and shared durable
    /// consumers), which <c>resources provision -k</c> selects and a provisioner that needs the topology selects in its
    /// <c>DependsOn</c>.
    /// </summary>
    public const string TopologyResourceKind = "NatsJetStream";

    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Registers NATS JetStream as the message transport, binding and validating
        /// <see cref="NatsMessagingOptions"/> from the <see cref="NatsMessagingOptions.SectionPath"/>
        /// (<c>Headless:Messaging:Nats</c>) configuration section when <see cref="IConfiguration"/> is registered.
        /// </summary>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        public MessagingSetupBuilder UseNats()
        {
            return _RegisterNats(setup, static services =>
                services
                    .AddOptions<NatsMessagingOptions, NatsMessagingOptionsValidator>()
                    .Configure<IServiceProvider>(
                        static (options, serviceProvider) =>
                            serviceProvider
                                .GetService<IConfiguration>()
                                ?.GetSection(NatsMessagingOptions.SectionPath)
                                .Bind(options)
                    )
                    .TrackConfigurationSection(NatsMessagingOptions.SectionPath)
            );
        }

        /// <summary>
        /// Registers NATS JetStream as the message transport, optionally overriding the server URL.
        /// </summary>
        /// <param name="bootstrapServers">
        /// A NATS server URL or comma-separated list of URLs. When <see langword="null"/>, the
        /// default from <see cref="NatsMessagingOptions.Servers"/> (<c>nats://127.0.0.1:4222</c>) is used.
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        public MessagingSetupBuilder UseNats(string? bootstrapServers = null)
        {
            return setup.UseNats(opt =>
            {
                if (bootstrapServers != null)
                {
                    opt.Servers = bootstrapServers;
                }
            });
        }

        /// <summary>
        /// Registers NATS JetStream as the message transport, binding and validating
        /// <see cref="NatsMessagingOptions"/> from configuration.
        /// </summary>
        /// <param name="config">Configuration section containing <see cref="NatsMessagingOptions"/> values.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseNats(IConfiguration config)
        {
            Argument.IsNotNull(config);

            return _RegisterNats(setup, services =>
                services.Configure<NatsMessagingOptions, NatsMessagingOptionsValidator>(config)
            );
        }

        /// <summary>
        /// Registers NATS JetStream as the message transport with full programmatic configuration.
        /// </summary>
        /// <param name="configure">A delegate that configures <see cref="NatsMessagingOptions"/>.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseNats(Action<NatsMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);

            return _RegisterNats(setup, services =>
                services.Configure<NatsMessagingOptions, NatsMessagingOptionsValidator>(configure)
            );
        }

        /// <summary>
        /// Registers NATS JetStream as the message transport, configuring <see cref="NatsMessagingOptions"/>
        /// with access to the resolved service provider.
        /// </summary>
        /// <param name="configure">
        /// A delegate that configures <see cref="NatsMessagingOptions"/> using the service provider
        /// (for example to resolve secrets or connection settings from DI).
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseNats(Action<NatsMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            return _RegisterNats(setup, services =>
                services.Configure<NatsMessagingOptions, NatsMessagingOptionsValidator>(configure)
            );
        }
    }

    private static MessagingSetupBuilder _RegisterNats(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(new NatsMessagingOptionsExtension(configureOptions));

        return setup;
    }

    private sealed class NatsMessagingOptionsExtension(Action<IServiceCollection> configureOptions)
        : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageQueueMarkerService("NATS JetStream"));
            services.AddMessagingProviderCapabilities(
                MessagingProviderCapabilities.Transport(
                    "NATS JetStream",
                    [MessageLane.Bus, MessageLane.Queue],
                    supportsIndependentLaneTopology: true,
                    supportsEveryInstance: true,
                    supportsRequestReply: true
                )
            );

            configureOptions(services);

            // Environments that share one NATS server keep their subjects, streams, and durables apart.
            services.ApplyHeadlessPrefix<NatsMessagingOptions>(
                static (options, prefix) => options.ApplyHostPrefix(prefix)
            );

            // Validated when first resolved: the transports and consumer clients depend on it, so an invalid external
            // subject fails before broker I/O.
            services.AddSingleton(sp =>
            {
                var options = sp.GetRequiredService<IOptions<NatsMessagingOptions>>().Value;

                return NatsExternalSubjects.Create(
                    sp.GetService<IMessageMetadataRegistry>()?.GetAll() ?? [],
                    options.Streams,
                    options.HostPrefix
                );
            });

            // Public, so code outside Headless subscribes to the subjects this host publishes to without rebuilding them.
            services.AddSingleton(sp => new NatsSubjectResolver(
                sp.GetRequiredService<IOptions<NatsMessagingOptions>>().Value.HostPrefix,
                sp.GetRequiredService<NatsExternalSubjects>(),
                sp.GetService<IMessageMetadataRegistry>()
            ));

            services.AddSingleton(sp => new NatsStreamProvisioner(
                sp.GetRequiredService<IOptions<NatsMessagingOptions>>(),
                externalSubjects: sp.GetRequiredService<NatsExternalSubjects>()
            ));

            // The streams and shared durables are a deploy step (resources provision); a host only checks them.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<ITransportTopologyProvisioner, NatsTopologyProvisioner>(sp =>
                {
                    var pool = sp.GetRequiredService<INatsConnectionPool>();

                    return new NatsTopologyProvisioner(
                        () => new NatsJSContext(pool.GetConnection()),
                        sp.GetRequiredService<NatsStreamProvisioner>(),
                        sp.GetRequiredService<IOptions<NatsMessagingOptions>>().Value,
                        sp.GetRequiredService<NatsExternalSubjects>(),
                        sp,
                        sp.GetRequiredService<ILogger<NatsTopologyProvisioner>>()
                    );
                })
            );
            services.AddSingleton<IBusTransport>(sp => new NatsTransport(
                sp.GetRequiredService<ILogger<NatsTransport>>(),
                sp.GetRequiredService<INatsConnectionPool>(),
                sp.GetRequiredService<NatsStreamProvisioner>(),
                MessageLane.Bus,
                sp.GetRequiredService<NatsExternalSubjects>()
            ));
            services.AddSingleton<IQueueTransport>(sp => new NatsTransport(
                sp.GetRequiredService<ILogger<NatsTransport>>(),
                sp.GetRequiredService<INatsConnectionPool>(),
                sp.GetRequiredService<NatsStreamProvisioner>(),
                MessageLane.Queue,
                sp.GetRequiredService<NatsExternalSubjects>()
            ));
            services.AddSingleton<IReplyTransport, NatsReplyTransport>();
            services.AddSingleton<IConsumerClientFactory, NatsConsumerClientFactory>();
            services.AddSingleton<INatsConnectionPool, NatsConnectionPool>();
            services.AddHeadlessHealthCheck(
                "messaging-nats",
                static async (provider, cancellationToken) =>
                    // A PING succeeds on a server or account without JetStream, which this transport cannot run on.
                    await provider
                        .GetRequiredService<INatsConnectionPool>()
                        .GetJetStreamContext()
                        .GetAccountInfoAsync(cancellationToken)
                        .ConfigureAwait(false),
                HeadlessHealthCheckTags.Messaging
            );

            // A request on a connection that lost the server waits for the client's reconnect, which never ends while the
            // server is down, so without a limit the health request hangs until the caller gives up. A package default,
            // so configuration and an application's ConfigureHeadlessHealthCheck call override it.
            services.ConfigureHeadlessHealthCheckDefault("messaging-nats", static options =>
                options.Timeout = TimeSpan.FromSeconds(5)
            );
        }
    }
}
