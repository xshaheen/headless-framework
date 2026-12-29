// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Headless.Messaging;

/// <summary>
/// Extension members that register Redis as the message transport.
/// </summary>
/// <remarks>
/// Redis Streams provide durable, at-least-once Bus and Queue delivery. Lane-qualified stream keys
/// isolate the same logical contract name, while Bus subscriber groups and Queue replicas use Redis
/// consumer groups for fan-out and competition.
/// <para/>
/// Request/reply is supported on Redis pub/sub: a requesting process receives replies on a literal channel of its own
/// under the reserved <c>headless.reply.</c> prefix, and a reply creates no key.
/// </remarks>
public static class SetupMessagingRedis
{
    /// <summary>
    /// The <see cref="IResourceProvisioner.Kind" /> of the Redis Streams topology (the streams and their consumer
    /// groups), which <c>resources provision -k</c> selects and a provisioner that needs the topology selects in its
    /// <c>DependsOn</c>.
    /// </summary>
    public const string TopologyResourceKind = "RedisStreams";

    extension(MessagingSetupBuilder setup)
    {
        /// <summary>
        /// Registers Redis Streams as the Bus and Queue transport, binding <see cref="RedisMessagingOptions"/> from
        /// the <see cref="RedisMessagingOptions.SectionPath"/> (<c>Headless:Messaging:Redis</c>) configuration section
        /// when <see cref="IConfiguration"/> is registered, and sharing the <see cref="IConnectionMultiplexer"/>
        /// registered in the service collection (or falling back to localhost at the default Redis port).
        /// </summary>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        public MessagingSetupBuilder UseRedis()
        {
            return _RegisterRedis(setup, static services =>
                services
                    .AddOptions<RedisMessagingOptions, RedisMessagingOptionsValidator>()
                    .Configure<IServiceProvider>(
                        static (options, serviceProvider) =>
                            serviceProvider
                                .GetService<IConfiguration>()
                                ?.GetSection(RedisMessagingOptions.SectionPath)
                                .Bind(options)
                    )
                    .TrackConfigurationSection(RedisMessagingOptions.SectionPath)
            );
        }

        /// <summary>
        /// Registers Redis Streams as the Bus and Queue transport on a connection of its own, opened from a
        /// StackExchange.Redis comma-delimited configuration string.
        /// </summary>
        /// <param name="connection">
        /// A StackExchange.Redis <c>ConfigurationOptions</c> configuration string
        /// (for example <c>"localhost:6379,abortConnect=false"</c>).
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        public MessagingSetupBuilder UseRedis(string connection)
        {
            return setup.UseRedis(opt => opt.Configuration = ConfigurationOptions.Parse(connection));
        }

        /// <summary>
        /// Registers Redis Streams as the Bus and Queue transport, binding and validating
        /// <see cref="RedisMessagingOptions"/> from configuration.
        /// </summary>
        /// <param name="config">Configuration section containing <see cref="RedisMessagingOptions"/> values.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseRedis(IConfiguration config)
        {
            Argument.IsNotNull(config);

            return _RegisterRedis(setup, services =>
                services.Configure<RedisMessagingOptions, RedisMessagingOptionsValidator>(config)
            );
        }

        /// <summary>
        /// Registers Redis Streams as the Bus and Queue transport with full programmatic configuration.
        /// </summary>
        /// <param name="configure">A delegate that configures <see cref="RedisMessagingOptions"/>.</param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseRedis(Action<RedisMessagingOptions> configure)
        {
            Argument.IsNotNull(configure);

            return _RegisterRedis(setup, services =>
                services.Configure<RedisMessagingOptions, RedisMessagingOptionsValidator>(configure)
            );
        }

        /// <summary>
        /// Registers Redis Streams as the Bus and Queue transport, configuring <see cref="RedisMessagingOptions"/>
        /// with access to the resolved service provider.
        /// </summary>
        /// <param name="configure">
        /// A delegate that configures <see cref="RedisMessagingOptions"/> using the service provider
        /// (for example to resolve secrets or connection settings from DI).
        /// </param>
        /// <returns>The same <paramref name="setup"/> builder for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null"/>.</exception>
        public MessagingSetupBuilder UseRedis(Action<RedisMessagingOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            return _RegisterRedis(setup, services =>
                services.Configure<RedisMessagingOptions, RedisMessagingOptionsValidator>(configure)
            );
        }
    }

    private static MessagingSetupBuilder _RegisterRedis(
        MessagingSetupBuilder setup,
        Action<IServiceCollection> configureOptions
    )
    {
        setup.RegisterExtension(new RedisMessagingOptionsExtension(configureOptions));

        return setup;
    }

    private sealed class RedisMessagingOptionsExtension(Action<IServiceCollection> configureOptions)
        : IMessagesOptionsExtension
    {
        private readonly Action<IServiceCollection> _configureOptions = Argument.IsNotNull(configureOptions);

        public void AddServices(IServiceCollection services)
        {
            services.TryAddSingleton(new MessageQueueMarkerService("Redis"));
            services.AddMessagingProviderCapabilities(
                MessagingProviderCapabilities.Transport(
                    "Redis",
                    [MessageLane.Bus, MessageLane.Queue],
                    supportsIndependentLaneTopology: true,
                    supportsEveryInstance: true,
                    supportsRequestReply: true
                )
            );
            // Poll waits and retry back-offs run on the keyed backoff clock (real time by default), and XADD MINID
            // trimming always uses real UTC time so a frozen or shifted app TimeProvider never stalls reads or trims
            // live entries.
            services.AddSingleton<IRedisStreamManager>(static sp => new RedisStreamManager(
                sp.GetRequiredService<IRedisConnectionPool>(),
                sp.GetRequiredService<IOptions<RedisMessagingOptions>>(),
                sp.GetRequiredService<ILogger<RedisStreamManager>>(),
                sp.GetKeyedService<TimeProvider>(MessagingOptions.BackoffClockServiceKey) ?? TimeProvider.System,
                TimeProvider.System
            ));
            // Consumer names carry the host name, so processes on one machine read a group apart once each sets its
            // own HostIdentityOptions.HostName. TryAdd inside, so the host's own call keeps its options.
            services.AddHeadlessHostIdentity();
            services.AddSingleton<IConsumerClientFactory, RedisConsumerClientFactory>();
            services.AddSingleton<RedisBusTransport>();
            services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<RedisBusTransport>());
            services.AddSingleton<IQueueTransport, RedisTransport>();
            services.AddSingleton<IReplyTransport, RedisReplyTransport>();
            services.AddSingleton<IRedisConnectionPool, RedisConnectionPool>();

            // The consumer groups are the deployment's: resources provision creates them, and the transport only reads
            // them.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<ITransportTopologyProvisioner, RedisTopologyProvisioner>()
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    IPostConfigureOptions<RedisMessagingOptions>,
                    RedisMessagingOptionsPostConfigure
                >()
            );
            _configureOptions(services);

            // Environments that share one Redis server keep their streams, and so their consumer groups, apart.
            services.ApplyHeadlessPrefix<RedisMessagingOptions>(
                static (options, prefix) => options.HostPrefix = prefix
            );
        }
    }

    private sealed class RedisMessagingOptionsPostConfigure(IServiceProvider services)
        : IPostConfigureOptions<RedisMessagingOptions>
    {
        public void PostConfigure(string? name, RedisMessagingOptions options)
        {
            // An app that registers a multiplexer for its other Redis packages shares it with messaging, so the host
            // keeps one set of sockets per Redis server. Its own connection settings opt out.
            if (options is { Configuration: null, ConnectionMultiplexer: null })
            {
                options.ConnectionMultiplexer = services.GetService<IConnectionMultiplexer>();
            }

            if (options.ConnectionMultiplexer is not null)
            {
                return;
            }

            options.Configuration ??= new ConfigurationOptions();

            if (options.Configuration.EndPoints.Count == 0)
            {
                options.Configuration.EndPoints.Add(IPAddress.Loopback, 0);
                options.Configuration.SetDefaultPorts();
            }
        }
    }
}
