// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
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
/// Consumer groups are not provisioned: Kafka creates a group when its first member joins. A subscription an
/// <c>IRuntimeSubscriber</c> adds is not in the topology at all.
/// </remarks>
internal sealed class KafkaTopologyProvisioner(
    IOptions<KafkaMessagingOptions> options,
    Func<AdminClientConfig, IAdminClient>? adminClientFactory = null,
    KafkaTopics.Describer? describeTopics = null
) : ITransportTopologyProvisioner
{
    private readonly KafkaMessagingOptions _options = options.Value;

    private readonly Func<AdminClientConfig, IAdminClient> _adminClientFactory = adminClientFactory
        ?? KafkaTopics.BuildAdminClient;

    private readonly KafkaTopics.Describer _describeTopics = describeTopics ?? KafkaTopics.DescribeSettlingAsync;

    public string Kind => SetupMessagingKafka.TopologyResourceKind;

    public async Task ProvisionAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var names = Topics(topology, _options.HostPrefix).ConvertAll(static topic => topic.Name);

        if (names.Count == 0)
        {
            return;
        }

        // The broker reports a create once its controller commits it and serves the topic a moment later; returning
        // before that would let a consumer that subscribes right after the deploy step read the topic as missing.
        using var admin = _CreateAdminClient();
        await KafkaTopics
            .CreateAsync(admin, names, _options.TopicOptions, _describeTopics, TimeProvider.System, cancellationToken)
            .ConfigureAwait(false);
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

            foreach (var messageName in subscription.MessageNames)
            {
                _Add(topics, KafkaPhysicalAddress.Topic(hostPrefix, messageName), owned: true);
            }
        }

        foreach (var message in topology.Messages)
        {
            if (message.Lane is MessageLane.Queue)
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

    private IAdminClient _CreateAdminClient() => _adminClientFactory(KafkaTopics.BuildAdminConfig(_options));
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
    private const string _DotNetProducerPrefix = "dotnet.producer.";
    private const string _DotNetConsumerPrefix = "dotnet.consumer.";

    /// <summary>
    /// Copies <see cref="KafkaMessagingOptions.MainConfig"/> into a fresh dictionary, stripping client-specific
    /// <c>dotnet.producer.*</c> or <c>dotnet.consumer.*</c> entries that other Confluent.Kafka client constructors reject.
    /// </summary>
    public static Dictionary<string, string> CopyMainConfig(
        KafkaMessagingOptions options,
        bool includeProducerDotNet,
        bool includeConsumerDotNet
    )
    {
        var copy = new Dictionary<string, string>(options.MainConfig.Count, StringComparer.Ordinal);

        foreach (var (key, value) in options.MainConfig)
        {
            if (!includeProducerDotNet && key.StartsWith(_DotNetProducerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!includeConsumerDotNet && key.StartsWith(_DotNetConsumerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            copy[key] = value;
        }

        return copy;
    }

    /// <summary>Returns the effective Kafka bootstrap servers string, honoring <c>MainConfig["bootstrap.servers"]</c>.</summary>
    public static string ResolveBootstrapServers(KafkaMessagingOptions options) =>
        options.MainConfig.TryGetValue("bootstrap.servers", out var bootstrapServers)
        && !string.IsNullOrWhiteSpace(bootstrapServers)
            ? bootstrapServers
            : options.Servers;

    /// <summary>Builds a defensive <see cref="AdminClientConfig"/> that never mutates <see cref="KafkaMessagingOptions.MainConfig"/>.</summary>
    public static AdminClientConfig BuildAdminConfig(KafkaMessagingOptions options)
    {
        var config = new AdminClientConfig(
            CopyMainConfig(options, includeProducerDotNet: false, includeConsumerDotNet: false)
        );
        config.BootstrapServers ??= options.Servers;
        return config;
    }

    public static IAdminClient BuildAdminClient(AdminClientConfig config) => new AdminClientBuilder(config).Build();

    /// <summary>
    /// The longest one create runs, its retries and the wait for the broker to serve the topics included.
    /// <c>resources provision</c> sets no budget by default, and a broker that never finishes a delete (one with
    /// <c>delete.topic.enable=false</c> keeps the mark) would otherwise hold the deploy step forever.
    /// </summary>
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _FirstRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _MaxRetryDelay = TimeSpan.FromSeconds(1);

    private const string _Unanswered = "no answer from the broker";
    private const string _Deleting = "still being deleted";
    private const string _Missing = "missing after the create";
    private const string _NoLeader = "a partition has no leader yet";

    /// <summary>Describes topics in one metadata read; <see cref="DescribeSettlingAsync"/> outside tests.</summary>
    public delegate Task<List<TopicDescription>> Describer(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Creates the topics that do not exist yet; one that already exists counts as created. A name the broker refuses
    /// because it is still deleting a topic of that name is created again once the delete finishes.
    /// </summary>
    /// <exception cref="ResourceProvisioningException">The broker is still deleting a name after <see cref="ReadyTimeout"/>.</exception>
    public static Task CreateAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        KafkaTopicOptions topicOptions,
        CancellationToken cancellationToken
    ) => CreateAsync(admin, names, topicOptions, describe: null, TimeProvider.System, cancellationToken);

    /// <summary>
    /// Creates the topics that do not exist yet, retrying a name the broker is still deleting. With
    /// <paramref name="describe"/>, it then returns only once the broker serves every topic: a describe reports each
    /// partition with a leader, and a topic the describe reports missing is created again. A consumer that subscribes
    /// before the broker serves a topic reads it as missing.
    /// </summary>
    /// <param name="admin">The client that creates the topics.</param>
    /// <param name="names">The topics to create.</param>
    /// <param name="topicOptions">The partitions and replication of a created topic.</param>
    /// <param name="describe">Reads whether the broker serves the topics; <see langword="null"/> to return once created.</param>
    /// <param name="clock">
    /// The clock the retry waits and <see cref="ReadyTimeout"/> run on. The callers pass <see cref="TimeProvider.System"/>:
    /// the waits ride out the broker's own work in real time, so a host whose app clock a test fakes still provisions.
    /// </param>
    /// <param name="cancellationToken">Cancels the create and every wait.</param>
    /// <exception cref="ResourceProvisioningException">A topic is not ready after <see cref="ReadyTimeout"/>.</exception>
    public static async Task CreateAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        KafkaTopicOptions topicOptions,
        Describer? describe,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        using var budget = new CancellationTokenSource(ReadyTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var toCreate = names;
        var delay = _FirstRetryDelay;

        // What each topic still waits for, as last observed, so a timeout names it.
        var waiting = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in names)
        {
            waiting[name] = _Unanswered;
        }

        try
        {
            while (true)
            {
                var pending = new SortedDictionary<string, string>(StringComparer.Ordinal);

                foreach (
                    var name in await _CreateOnceAsync(admin, toCreate, topicOptions, linked.Token)
                        .ConfigureAwait(false)
                )
                {
                    pending[name] = _Deleting;
                }

                if (describe is not null)
                {
                    foreach (var topic in await describe(admin, names, linked.Token).ConfigureAwait(false))
                    {
                        if (IsMissing(topic))
                        {
                            pending.TryAdd(topic.Name, _Missing);
                        }
                        else if (!_IsServed(topic))
                        {
                            pending.TryAdd(topic.Name, _NoLeader);
                        }
                    }
                }

                if (pending.Count == 0)
                {
                    return;
                }

                waiting = pending;

                // A topic that only waits for its leaders exists already; only a refused or vanished name is created
                // again.
                toCreate = [.. waiting.Where(static w => w.Value is not _NoLeader).Select(static w => w.Key)];
                await Task.Delay(delay, clock, linked.Token).ConfigureAwait(false);
                delay = delay * 2 < _MaxRetryDelay ? delay * 2 : _MaxRetryDelay;
            }
        }
        catch (OperationCanceledException e)
            when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var topics = string.Join(", ", waiting.Select(static w => $"'{w.Key}' ({w.Value})"));

            throw new ResourceProvisioningException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Kafka topic {topics} is not ready after {ReadyTimeout.TotalSeconds} seconds."
                )
                    + " Run 'resources provision' again once the broker is reachable and has finished deleting the "
                    + "topic or electing its partition leaders.",
                e
            );
        }
    }

    public static bool OnlyAlreadyExists(CreateTopicsException exception) =>
        exception.Results.TrueForAll(static result =>
            result.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists
        );

    // Returns the names the broker refused because it is still deleting a topic of that name.
    private static async Task<List<string>> _CreateOnceAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        KafkaTopicOptions topicOptions,
        CancellationToken cancellationToken
    )
    {
        if (names.Count == 0)
        {
            return [];
        }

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

            return [];
        }
        catch (CreateTopicsException e) when (OnlyAlreadyExists(e))
        {
            // A topic that exists counts as created, whether this call or an earlier one created it. A name the broker
            // is still deleting does not: its topic disappears once the delete finishes.
            return [.. e.Results.Where(static r => _IsMarkedForDeletion(r.Error)).Select(static r => r.Topic)];
        }
    }

    // A ZooKeeper-mode broker answers a create for a name it is still deleting with TopicAlreadyExists, and says so
    // only in the reason: "Topic '<name>' is marked for deletion."
    private static bool _IsMarkedForDeletion(Error error) =>
        error.Code is ErrorCode.TopicAlreadyExists
        && error.Reason.Contains("marked for deletion", StringComparison.OrdinalIgnoreCase);

    // Served: the broker knows the topic and names a leader for each partition, so a consumer that subscribes now finds
    // it.
    private static bool _IsServed(TopicDescription topic) =>
        topic.Error.Code is ErrorCode.NoError
        && topic.Partitions.Count > 0
        && topic.Partitions.TrueForAll(static partition => partition.Leader is not null);

    /// <summary>
    /// <see cref="DescribeAsync"/>, which also returns a topic whose leader election is still running instead of failing
    /// the call.
    /// </summary>
    public static async Task<List<TopicDescription>> DescribeSettlingAsync(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await DescribeAsync(admin, names, cancellationToken).ConfigureAwait(false);
        }
        catch (DescribeTopicsException e)
            when (e.Results.TopicDescriptions.TrueForAll(static t =>
                    t.Error.Code is ErrorCode.NoError or ErrorCode.UnknownTopicOrPart or ErrorCode.LeaderNotAvailable
                )
            )
        {
            return e.Results.TopicDescriptions;
        }
    }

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
