// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Messaging.Kafka;

/// <summary>
/// Configuration options for the Apache Kafka messaging transport.
/// </summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(CustomHeadersBuilder)])]
public sealed class KafkaMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for Apache Kafka messaging options (<c>Headless:Messaging:Kafka</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Kafka";

    /// <summary>
    /// Raw librdkafka configuration key/value pairs that are merged into the producer and
    /// consumer configuration before connecting. Topic-level parameters use the
    /// <c>default.topic.config</c> sub-key.
    /// See <see href="https://github.com/edenhill/librdkafka/blob/master/CONFIGURATION.md"/> for the
    /// full parameter reference.
    /// </summary>
    /// <remarks>
    /// The producer enables <c>enable.idempotence</c> unless this sets it, or sets <c>acks</c> other than
    /// <c>all</c>, more than five in-flight requests, zero retries, or a non-FIFO <c>queuing.strategy</c>, which
    /// librdkafka cannot combine with idempotence (under either name librdkafka accepts for each setting). The
    /// consumer uses <c>cooperative-sticky</c> assignment unless this sets <c>partition.assignment.strategy</c>. The
    /// producer and the consumer leave <c>allow.auto.create.topics</c> off unless this sets it, so neither a publish
    /// nor a subscribe creates a shared topic.
    /// The transport owns offset commits, so <c>enable.auto.commit</c> and <c>enable.auto.offset.store</c> are
    /// always overridden; <c>auto.commit.interval.ms</c> still sets how often stored offsets reach the broker.
    /// </remarks>
    public Dictionary<string, string> MainConfig { get; } = [with(StringComparer.Ordinal)];

    /// <summary>
    /// The host isolation prefix (<c>Headless:Prefix</c>) every topic and consumer group starts with, or empty for none.
    /// Set after every configuration step, never by the application.
    /// </summary>
    internal string HostPrefix { get; set; } = "";

    /// <summary>
    /// The <c>bootstrap.servers</c> value — a comma-separated list of broker <c>host</c> or
    /// <c>host:port</c> addresses used to establish the initial connection to the cluster.
    /// </summary>
    public required string Servers { get; set; }

    /// <summary>
    /// Optional callback that adds extra headers to an inbound message from native Kafka metadata.
    /// Use this to surface partition, offset, topic, or timestamp information as framework message headers.
    /// </summary>
    public Func<
        ConsumeResult<string, byte[]>,
        IServiceProvider,
        List<KeyValuePair<string, string>>
    >? CustomHeadersBuilder { get; set; }

    /// <summary>
    /// The most times one consumer hands a record to the core when the transport itself fails it: a
    /// <see cref="CustomHeadersBuilder"/> that throws, or a message callback that throws without settling the record.
    /// Once a record has failed this many times its offset is committed as a handled record's is, and a consume error
    /// naming the topic, partition, offset, and delivery count is logged; no handler runs. <see langword="null"/>
    /// redelivers without limit. Must be greater than <c>0</c> when set. Defaults to <c>10</c>.
    /// </summary>
    /// <remarks>
    /// Kafka keeps no delivery count, so the consumer counts failures per offset in memory: a rebalance that moves the
    /// partition, a restart, or a rebuilt consumer starts the count again. A delivery the core rejects, such as one
    /// whose inbox write failed or one refused while the consumer's circuit is open, is not counted, because a record
    /// past the budget is skipped for good. Each counted redelivery waits about one second, doubling up to 30 seconds,
    /// during which only the record's partition stops fetching, so a budget of <c>10</c> runs out after about two and a
    /// half minutes. The committed record stays readable in the topic until retention deletes it.
    /// </remarks>
    public int? MaxDeliveryCount { get; set; } = 10;

    /// <summary>
    /// The set of Kafka error codes that trigger a consume retry, expressed as the integer values of
    /// Confluent's <c>Confluent.Kafka.ErrorCode</c> enum. Exposing <see langword="int"/> instead of the native enum
    /// keeps configuring retries free of a compile-time <c>Confluent.Kafka</c> dependency. The defaults
    /// include transient errors such as leader elections, rebalances, and network timeouts.
    /// See <see href="https://docs.confluent.io/platform/current/clients/librdkafka/html/rdkafkacpp_8h.html#a4c6b7af48c215724c323c60ea4080dbf"/>
    /// for the enum members and their numeric codes.
    /// </summary>
    public List<int> RetriableErrorCodes { get; } = [.. DefaultRetriableErrorCodes];

    /// <summary>
    /// The partitions and replication of the topics <c>resources provision</c> creates, and of the topics a subscription
    /// added at run time creates. A topic that already exists keeps its own.
    /// </summary>
    public KafkaTopicOptions TopicOptions { get; set; } = new();

    /// <summary>
    /// Returns the default set of retriable Kafka error codes as the integer values of the
    /// <c>Confluent.Kafka.ErrorCode</c> enum members.
    /// </summary>
    public static IReadOnlyList<int> DefaultRetriableErrorCodes { get; } =
    [
        (int)ErrorCode.GroupLoadInProgress,
        (int)ErrorCode.Local_Retry,
        (int)ErrorCode.Local_TimedOut,
        (int)ErrorCode.RequestTimedOut,
        (int)ErrorCode.LeaderNotAvailable,
        (int)ErrorCode.NotLeaderForPartition,
        (int)ErrorCode.RebalanceInProgress,
        (int)ErrorCode.NotCoordinatorForGroup,
        (int)ErrorCode.NetworkException,
        (int)ErrorCode.GroupCoordinatorNotAvailable,
    ];
}

/// <summary>The settings of the Kafka topics the transport creates.</summary>
public sealed class KafkaTopicOptions
{
    /// <summary>
    /// The number of partitions of a created topic. <c>-1</c> (default) delegates
    /// the decision to the broker's configured default.
    /// </summary>
    public short NumPartitions { get; set; } = -1;

    /// <summary>
    /// The replication factor of a created topic. <c>-1</c> (default) delegates
    /// the decision to the broker's configured default.
    /// </summary>
    public short ReplicationFactor { get; set; } = -1;
}

internal sealed class KafkaMessagingOptionsValidator : AbstractValidator<KafkaMessagingOptions>
{
    public KafkaMessagingOptionsValidator()
    {
        RuleFor(x => x.Servers).NotEmpty();
        RuleFor(x => x.MaxDeliveryCount).GreaterThan(0).When(x => x.MaxDeliveryCount.HasValue);
        RuleFor(x => x.TopicOptions).NotNull();
        When(
            x => x.TopicOptions is not null,
            () =>
            {
                RuleFor(x => x.TopicOptions.NumPartitions)
                    .Must(static value => value is -1 or > 0)
                    .WithMessage("TopicOptions.NumPartitions must be -1 (broker default) or greater than 0.");
                RuleFor(x => x.TopicOptions.ReplicationFactor)
                    .Must(static value => value is -1 or > 0)
                    .WithMessage("TopicOptions.ReplicationFactor must be -1 (broker default) or greater than 0.");
            }
        );
    }
}
