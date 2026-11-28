// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

[UsedImplicitly]
public sealed class KafkaFixture : HeadlessKafkaFixture
{
    public async ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        CancellationToken cancellationToken,
        string? destination = null,
        string? group = null,
        bool createReplacement = true,
        Action<KafkaMessagingOptions>? configure = null,
        byte concurrency = 2
    )
    {
        destination ??= $"conf-{Guid.NewGuid():N}";
        group ??= $"group-{Guid.NewGuid():N}";

        var services = new ServiceCollection().BuildServiceProvider();
        var options = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = ConnectionString,
                TopicOptions = { NumPartitions = 1, ReplicationFactor = 1 },
            }
        );
        configure?.Invoke(options.Value);

        // The topic is the deployment's, so the session creates it the way 'resources provision' does, on the broker
        // the session uses: a fault test points Servers at its own broker or at a proxy in front of it.
        await CreateTopicAsync(
            KafkaPhysicalAddress.Topic(options.Value.HostPrefix, destination),
            options.Value,
            cancellationToken
        );

#pragma warning disable CA2000 // Ownership transfers to the returned conformance session or the catch cleanup path.
        var producers = new KafkaProducerProvider(NullLogger<KafkaProducerProvider>.Instance, options);
        var producer = new KafkaTransport(NullLogger<KafkaTransport>.Instance, producers);
        var consumer = new KafkaConsumerClient(group, concurrency, options, services);
#pragma warning restore CA2000

        try
        {
            var topics = await consumer.FetchMessageNamesAsync([destination], cancellationToken);
            await consumer.SubscribeAsync(topics, cancellationToken);

            return new TransportConsumerConformanceSession(
                destination,
                producer,
                consumer,
                TimeSpan.FromSeconds(3),
                async () =>
                {
                    producers.Dispose();
                    await services.DisposeAsync();
                },
                listeningTimeout: TimeSpan.FromSeconds(1),
                createReplacementSession: createReplacement
                    ? replacementToken =>
                        CreateConformanceSessionAsync(
                            replacementToken,
                            destination,
                            group,
                            createReplacement: false,
                            configure,
                            concurrency
                        )
                    : null
            );
        }
        catch
        {
            await consumer.DisposeAsync();
            producers.Dispose();
            await services.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates a topic on the options' <see cref="KafkaMessagingOptions.Servers"/> with their
    /// <see cref="KafkaMessagingOptions.TopicOptions"/>, as a deploy step would.
    /// </summary>
    public static async Task CreateTopicAsync(
        string topic,
        KafkaMessagingOptions options,
        CancellationToken cancellationToken
    )
    {
        using var admin = KafkaTopics.BuildAdminClient(new AdminClientConfig { BootstrapServers = options.Servers });
        await KafkaTopics.CreateAsync(admin, [topic], options.TopicOptions, cancellationToken);
    }
}

[CollectionDefinition("Kafka", DisableParallelization = true)]
public sealed class KafkaCollection : ICollectionFixture<KafkaFixture>;
