// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging.Transport;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Kafka;

/// <summary>
/// Provisions the shared Kafka topology: one topic per message a competing Queue subscription consumes, and one per
/// registered Queue-lane message, created with <see cref="KafkaMessagingOptions.TopicOptions"/>.
/// </summary>
/// <remarks>
/// Consumer groups are not provisioned: Kafka creates a group when its first member joins. A wildcard subscription
/// matches topics its publishers' deployments create, so it adds none, and a subscription an <c>IRuntimeSubscriber</c>
/// adds is not in the topology at all.
/// </remarks>
internal sealed class KafkaTopologyProvisioner(
    IOptions<KafkaMessagingOptions> options,
    Func<AdminClientConfig, IAdminClient>? adminClientFactory = null
) : ITransportTopologyProvisioner
{
    private readonly KafkaMessagingOptions _options = options.Value;

    private readonly Func<AdminClientConfig, IAdminClient> _adminClientFactory =
        adminClientFactory ?? KafkaTopics.BuildAdminClient;

    public string Kind => SetupMessagingKafka.TopologyResourceKind;

    public async Task ProvisionAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var names = Topics(topology, _options.HostPrefix).ConvertAll(static topic => topic.Name);

        if (names.Count == 0)
        {
            return;
        }

        using var admin = _CreateAdminClient();
        await KafkaTopics.CreateAsync(admin, names, _options.TopicOptions, cancellationToken).ConfigureAwait(false);
    }

    // One metadata read for every topic: DescribeTopics sends a single Metadata request that never asks the broker to
    // auto-create what it names, so the check cannot create the topology it checks.
    public async Task VerifyAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var names = Topics(topology, _options.HostPrefix).ConvertAll(static topic => topic.Name);

        if (names.Count == 0)
        {
            return;
        }

        using var admin = _CreateAdminClient();
        var descriptions = await KafkaTopics.DescribeAsync(admin, names, cancellationToken).ConfigureAwait(false);
        KafkaTopics.RequireExisting(descriptions);
    }

    // Kafka keeps a topic and moves its log start past every record up to the high watermark, so consumers resume at
    // the end. A topic with cleanup.policy=compact only refuses it, and the operation fails naming the topic.
    public async Task PurgeAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var names = _OwnedTopics(topology);

        if (names.Count == 0)
        {
            return;
        }

        using var admin = _CreateAdminClient();
        var descriptions = await KafkaTopics.DescribeAsync(admin, names, cancellationToken).ConfigureAwait(false);
        KafkaTopics.RequireExisting(descriptions);

        var partitions = descriptions
            .SelectMany(static topic =>
                topic.Partitions.Select(partition => new TopicPartitionOffset(
                    topic.Name,
                    new Partition(partition.Partition),
                    Offset.End
                ))
            )
            .ToList();

        if (partitions.Count > 0)
        {
            await admin.DeleteRecordsAsync(partitions).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Deletes only the topics this host consumes; deleting one that does not exist succeeds, so a half torn-down
    // topology finishes cleanly. A topic this host only publishes to belongs to the consuming service. The consumer
    // groups stay: Kafka removes an empty group on its own once its committed offsets expire.
    public async Task DeleteAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var names = _OwnedTopics(topology);

        if (names.Count == 0)
        {
            return;
        }

        using var admin = _CreateAdminClient();

        try
        {
            await admin.DeleteTopicsAsync(names).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DeleteTopicsException e)
            when (e.Results.TrueForAll(static r => r.Error.Code is ErrorCode.NoError or ErrorCode.UnknownTopicOrPart))
        {
            // Every topic is gone, whether this call or an earlier one deleted it.
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(
        MessagingTopology topology,
        CancellationToken cancellationToken
    )
    {
        var names = Topics(topology, _options.HostPrefix).ConvertAll(static topic => topic.Name);

        if (names.Count == 0)
        {
            return [];
        }

        using var admin = _CreateAdminClient();
        var descriptions = await KafkaTopics.DescribeAsync(admin, names, cancellationToken).ConfigureAwait(false);

        return
        [
            .. descriptions.Select(static topic => new KeyValuePair<string, string>(
                topic.Name,
                KafkaTopics.IsMissing(topic) ? "missing" : $"{topic.Partitions.Count} partitions"
            )),
        ];
    }

    /// <summary>
    /// The shared topics, in a stable order: one per concrete message a competing Queue subscription consumes, and one
    /// per registered Queue-lane message, which a publisher may send to before any consumer runs. A topic is
    /// <see cref="KafkaTopologyTopic.Owned"/> only when this host consumes it; a topic it only publishes to belongs to
    /// the consuming service.
    /// </summary>
    internal static List<KafkaTopologyTopic> Topics(MessagingTopology topology, string hostPrefix = "")
    {
        var topics = new SortedDictionary<string, KafkaTopologyTopic>(StringComparer.Ordinal);

        foreach (var subscription in topology.Subscriptions)
        {
            // Kafka carries only the Queue lane, and startup rejects a Bus or every-instance consumer before any
            // operation runs; skipping them keeps the deploy step from creating topics no consumer reads.
            if (
                subscription.Kind is ConsumerSubscriptionKind.EveryInstance
                || subscription.Lane is not MessageLane.Queue
            )
            {
                continue;
            }

            foreach (var messageName in subscription.MessageNames.Where(static name => !KafkaTopics.IsWildcard(name)))
            {
                _Add(topics, KafkaPhysicalAddress.Topic(hostPrefix, messageName), owned: true);
            }
        }

        foreach (var message in topology.Messages)
        {
            if (message.Lane is MessageLane.Queue && !KafkaTopics.IsWildcard(message.MessageName))
            {
                _Add(topics, KafkaPhysicalAddress.Topic(hostPrefix, message.MessageName), owned: false);
            }
        }

        return [.. topics.Values];
    }

    private static void _Add(SortedDictionary<string, KafkaTopologyTopic> topics, string name, bool owned)
    {
        if (!topics.TryGetValue(name, out var topic))
        {
            topic = new KafkaTopologyTopic(name);
            topics[name] = topic;
        }

        topic.Owned |= owned;
    }

    private List<string> _OwnedTopics(MessagingTopology topology) =>
        [
            .. Topics(topology, _options.HostPrefix)
                .Where(static topic => topic.Owned)
                .Select(static topic => topic.Name),
        ];

    private IAdminClient _CreateAdminClient() =>
        _adminClientFactory(new AdminClientConfig(_options.MainConfig) { BootstrapServers = _options.Servers });
}

/// <summary>One shared topic the topology needs.</summary>
internal sealed record KafkaTopologyTopic(string Name)
{
    /// <summary>
    /// Whether this host consumes the topic. Purge and delete act only on owned topics; a topic this host only
    /// publishes to is provisioned and checked, never purged or deleted.
    /// </summary>
    public bool Owned { get; set; }
}

/// <summary>The topic operations <c>resources provision</c> and a runtime subscription share.</summary>
internal static class KafkaTopics
{
    /// <summary>Returns whether a message name is a wildcard, which subscribes by pattern instead of naming a topic.</summary>
    public static bool IsWildcard(string messageName) =>
        messageName.Contains('*', StringComparison.Ordinal) || messageName.Contains('#', StringComparison.Ordinal);

    public static IAdminClient BuildAdminClient(AdminClientConfig config) => new AdminClientBuilder(config).Build();

    /// <summary>Creates the topics that do not exist yet; one that already exists counts as created.</summary>
    public static async Task CreateAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        KafkaTopicOptions topicOptions,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await admin
                .CreateTopicsAsync(
                    names.Select(name => new TopicSpecification
                    {
                        Name = name,
                        NumPartitions = topicOptions.NumPartitions,
                        ReplicationFactor = topicOptions.ReplicationFactor,
                    })
                )
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CreateTopicsException e) when (OnlyAlreadyExists(e))
        {
            // Every topic exists, whether this call or an earlier one created it.
        }
    }

    public static bool OnlyAlreadyExists(CreateTopicsException exception) =>
        exception.Results.TrueForAll(static result =>
            result.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists
        );

    /// <summary>
    /// Describes <paramref name="names"/> in one metadata read. A topic the broker does not know comes back with
    /// <see cref="ErrorCode.UnknownTopicOrPart"/> instead of failing the call; any other error is thrown.
    /// </summary>
    public static async Task<List<TopicDescription>> DescribeAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var result = await admin
                .DescribeTopicsAsync(TopicCollection.OfTopicNames(names))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            return result.TopicDescriptions;
        }
        catch (DescribeTopicsException e)
            when (e.Results.TopicDescriptions.TrueForAll(static t => t.Error.Code is ErrorCode.NoError || IsMissing(t)))
        {
            return e.Results.TopicDescriptions;
        }
    }

    public static bool IsMissing(TopicDescription topic) => topic.Error.Code is ErrorCode.UnknownTopicOrPart;

    /// <summary>Fails naming every missing topic and <c>resources provision</c>.</summary>
    /// <exception cref="ResourceProvisioningException">A topic does not exist.</exception>
    public static void RequireExisting(IEnumerable<TopicDescription> descriptions)
    {
        var missing = descriptions.Where(IsMissing).Select(static topic => $"'{topic.Name}'").ToList();

        if (missing.Count > 0)
        {
            throw MissingTopic(string.Join(", ", missing));
        }
    }

    /// <summary>Builds the failure for missing topics, naming the deploy step that creates them.</summary>
    public static ResourceProvisioningException MissingTopic(
        string topics,
        string? reason = null,
        Exception? innerException = null
    ) =>
        new(
            $"Kafka topic {topics} does not exist{(reason is null ? "" : $" ({reason})")}. Run 'resources provision' "
                + "(dotnet <app>.dll resources provision) in the deployment, or call AddDeployStepsOnStartup() in "
                + "development.",
            innerException
        );
}
