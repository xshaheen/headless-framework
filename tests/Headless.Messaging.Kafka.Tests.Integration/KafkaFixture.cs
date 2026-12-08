// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

[UsedImplicitly]
public sealed class KafkaFixture : HeadlessKafkaFixture
{
    public ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        CancellationToken cancellationToken,
        string? destination = null,
        string? group = null,
        bool createReplacement = true,
        Action<KafkaMessagingOptions>? configure = null,
        byte concurrency = 2
    )
    {
        return CreateConformanceSessionAsync(
            ConnectionString,
            cancellationToken,
            destination,
            group,
            createReplacement,
            configure,
            concurrency
        );
    }

    /// <summary>
    /// Opens a session on the broker at <paramref name="servers"/>. A suite whose every broker is its own calls this
    /// without an instance of the fixture, so it runs outside the fixture's collection.
    /// </summary>
    public static async ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        string servers,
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
            new KafkaMessagingOptions { Servers = servers, TopicOptions = { NumPartitions = 1, ReplicationFactor = 1 } }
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
                            servers,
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
    /// <see cref="KafkaMessagingOptions.TopicOptions"/>, as a deploy step would, and returns once the broker serves it.
    /// </summary>
    public static async Task CreateTopicAsync(
        string topic,
        KafkaMessagingOptions options,
        CancellationToken cancellationToken
    )
    {
        using var admin = KafkaTopics.BuildAdminClient(new AdminClientConfig { BootstrapServers = options.Servers });
        await KafkaTopics.CreateAsync(admin, [topic], options.TopicOptions, cancellationToken);

        // The create returns once the controller commits it; the broker serves the topic's metadata a moment later. A
        // topic deleted and created again under the same name is the case that shows it: a consumer that subscribes in
        // that gap reads the topic as missing and ends listening, or keeps rebalancing while the metadata settles.
        await Eventually.UntilAsync(
            async token => (await KafkaTopics.DescribeAsync(admin, [topic], token))[0],
            static description =>
                description.Error.Code is ErrorCode.NoError
                && description.Partitions.Count > 0
                && description.Partitions.TrueForAll(static partition => partition.Leader is not null),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100),
            cancellationToken: cancellationToken
        );
    }
}

/// <summary>
/// Every suite that uses the collection's Kafka broker. Each instance of <see cref="KafkaFixture"/> starts a broker of
/// its own, so the suites stay in this one collection, where they share that broker and run one at a time: a second
/// collection on the fixture would start a second broker. The collection runs beside
/// <see cref="KafkaConnectivityCollection"/>, whose tests never reach this broker.
/// </summary>
[CollectionDefinition("Kafka")]
public sealed class KafkaCollection : ICollectionFixture<KafkaFixture>;
