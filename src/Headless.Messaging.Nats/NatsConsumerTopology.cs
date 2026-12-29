// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.JetStream.Models;

namespace Headless.Messaging.Nats;

/// <summary>
/// The JetStream objects one competing subscription reads: the durables it pulls from, their filters, and their
/// configuration. A consumer client binds them, and the topology provisioner creates and checks them, so both build them
/// the same way.
/// </summary>
/// <param name="name">The consumer identity on the Bus lane, or the message name on the Queue lane.</param>
/// <param name="lane">The lane the subscription reads.</param>
/// <param name="options">The NATS options.</param>
/// <param name="externalSubjects">The contract lanes bound to a foreign subject.</param>
/// <param name="serviceProvider">Resolves the consumer registry and the message metadata, when registered.</param>
internal sealed class NatsConsumerTopology(
    string name,
    MessageLane lane,
    NatsMessagingOptions options,
    NatsExternalSubjects externalSubjects,
    IServiceProvider serviceProvider
)
{
    /// <summary>How long JetStream waits for an acknowledgement before it redelivers, unless a callback changes it.</summary>
    public static readonly TimeSpan DefaultAckWait = TimeSpan.FromSeconds(30);

    /// <summary>Where a new durable starts: a Queue durable reads what waits on the stream, a Bus durable new messages.</summary>
    public static ConsumerConfigDeliverPolicy DeliverPolicy(MessageLane lane) =>
        lane == MessageLane.Queue ? ConsumerConfigDeliverPolicy.All : ConsumerConfigDeliverPolicy.New;

    /// <summary>Returns the external subject binding of a message on this lane, if it has one.</summary>
    public NatsExternalBinding? ExternalBinding(string messageName) => externalSubjects.Find(lane, messageName);

    /// <summary>
    /// Each durable's name key and filter subject. A derived message filters on its own subject (and its shard
    /// wildcard), named after that logical subject; an external binding filters on its foreign filter, named after the
    /// contract because a filter's '*' and '&gt;' are not allowed in a durable name.
    /// </summary>
    public List<(string DurableKey, string Subject)> ConsumerFilters(IEnumerable<string> messageNames)
    {
        var filters = new List<(string DurableKey, string Subject)>();
        var derived = new List<string>();

        foreach (var messageName in messageNames)
        {
            if (ExternalBinding(messageName) is { } external)
            {
                filters.Add((messageName, external.Filter));
            }
            else
            {
                derived.Add(messageName);
            }
        }

        foreach (
            var logicalSubject in NatsConsumerClient.BuildConsumerSubjects(derived, ResolveShardedMessageNames(derived))
        )
        {
            filters.Add((logicalSubject, NatsPhysicalAddress.Subject(options.HostPrefix, lane, logicalSubject)));
        }

        return filters;
    }

    /// <summary>
    /// The durables a competing client pulls from on one stream. On the Bus lane that is one durable for the consumer
    /// identity, filtering on every subject it consumes there, so a single pull loop hands the client the stream's
    /// messages in stream order whatever their type. On the Queue lane every host that consumes a message shares its
    /// durable, and hosts consume different messages of one stream, so each subject keeps a durable of its own.
    /// </summary>
    public List<NatsDurableBinding> ConsumerBindings(IEnumerable<string> messageNames)
    {
        var filters = ConsumerFilters(messageNames);

        if (lane is MessageLane.Bus)
        {
            return
            [
                new NatsDurableBinding(
                    NatsPhysicalAddress.BusDurable(options.HostPrefix, name),
                    NatsDurableBinder.MergeFilters(filters.Select(filter => filter.Subject)),
                    [
                        .. filters
                            .Select(filter =>
                                NatsPhysicalAddress.LegacyBusDurable(options.HostPrefix, name, filter.DurableKey)
                            )
                            .Distinct(StringComparer.Ordinal),
                    ]
                ),
            ];
        }

        return
        [
            .. filters.Select(filter => new NatsDurableBinding(
                NatsPhysicalAddress.QueueDurable(options.HostPrefix, filter.DurableKey),
                [filter.Subject],
                []
            )),
        ];
    }

    /// <summary>
    /// Builds the configuration of one durable: the provider-owned name, filters, start position, and explicit
    /// acknowledgement policy, then <see cref="NatsMessagingOptions.ConsumerOptions"/>, then the consumer's own Tune
    /// settings, which are the most specific and so win.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A callback changed the durable's identity, filters, start, or acknowledgement policy.
    /// </exception>
    public ConsumerConfig BuildConsumerConfig(NatsDurableBinding binding)
    {
        var deliverPolicy = DeliverPolicy(lane);

        var consumerConfig = new ConsumerConfig(binding.Durable)
        {
            DeliverPolicy = deliverPolicy,
            AckPolicy = ConsumerConfigAckPolicy.Explicit,
            AckWait = DefaultAckWait,
        };

        // One filter keeps FilterSubject, which every server release understands; several need 2.10.
        if (binding.Filters.Count == 1)
        {
            consumerConfig.FilterSubject = binding.Filters[0];
        }
        else
        {
            consumerConfig.FilterSubjects = [.. binding.Filters];
        }

        options.ConsumerOptions?.Invoke(consumerConfig);
        ResolveTunedConsumerConfig()?.ApplyTo(consumerConfig);

        if (
            !string.Equals(consumerConfig.Name, binding.Durable, StringComparison.Ordinal)
            || !string.Equals(consumerConfig.DurableName, binding.Durable, StringComparison.Ordinal)
            || !FiltersMatch(consumerConfig, binding.Filters)
            || consumerConfig.DeliverPolicy != deliverPolicy
            || consumerConfig.AckPolicy != ConsumerConfigAckPolicy.Explicit
        )
        {
            throw new InvalidOperationException(
                $"NATS {lane} consumer identity, subject, delivery policy, and acknowledgement policy are provider-owned. "
                    + "ConsumerOptions may configure ack wait, max ack pending, retry, replica, and backoff settings but cannot override lane topology or AckPolicy."
            );
        }

        return consumerConfig;
    }

    /// <summary>Whether <paramref name="config"/> filters on exactly <paramref name="filters"/>, as this provider sets them.</summary>
    public static bool FiltersMatch(ConsumerConfig config, IReadOnlyList<string> filters) =>
        filters.Count == 1
            ? string.Equals(config.FilterSubject, filters[0], StringComparison.Ordinal)
                && config.FilterSubjects is null or { Count: 0 }
            : config.FilterSubject is null
                && config.FilterSubjects is { } subjects
                && subjects.SequenceEqual(filters, StringComparer.Ordinal);

    /// <summary>
    /// Whether a live durable filters on the same subjects as <paramref name="filters"/>, whichever of the two fields the
    /// server echoes them in.
    /// </summary>
    public static bool LiveFiltersMatch(ConsumerConfig live, IReadOnlyList<string> filters)
    {
        var liveFilters =
            live.FilterSubjects is { Count: > 0 } many ? many
            : live.FilterSubject is { Length: > 0 } one ? [one]
            : (ICollection<string>)[];

        return liveFilters.ToHashSet(StringComparer.Ordinal).SetEquals(filters);
    }

    /// <summary>The consumer's own Tune settings, when it declared any.</summary>
    public NatsConsumerConfig? ResolveTunedConsumerConfig() =>
        serviceProvider.GetService<IConsumerRegistry>()?.ResolveConsumerConfig<NatsConsumerConfig>(name, lane);

    /// <summary>
    /// Returns the names whose consumers also filter on the shard wildcard: every name of a consumer tuned as sharded,
    /// or a name whose contract shards its subject.
    /// </summary>
    public HashSet<string> ResolveShardedMessageNames(IEnumerable<string> messageNames)
    {
        // An external binding filters on its own subject, which a shard token never extends.
        var names = messageNames.Where(name => ExternalBinding(name) is null).ToHashSet(StringComparer.Ordinal);

        if (ResolveTunedConsumerConfig()?.IsSharded == true)
        {
            return names;
        }

        // A message whose contract shards its subject publishes to {subject}.{shard}, and NATS delivers nothing to a
        // filter that matches no shard subject, so a consumer of that message filters on the shard wildcard without
        // having to repeat the declaration.
        var metadata = serviceProvider.GetService<IMessageMetadataRegistry>();

        return metadata is null ? [] : ShardedNames(metadata, lane, names);
    }

    /// <summary>Returns the names among <paramref name="names"/> whose contract on <paramref name="lane"/> shards its subject.</summary>
    public static HashSet<string> ShardedNames(
        IMessageMetadataRegistry metadata,
        MessageLane lane,
        IReadOnlySet<string> names
    )
    {
        var sharded = new HashSet<string>(StringComparer.Ordinal);

        foreach (var route in metadata.GetAll())
        {
            if (
                route.Route.Lane == lane
                && names.Contains(route.Route.MessageName)
                && route.ProviderConfigs.Values.OfType<IProviderHeaderContributions>().Any(isSubjectSharded)
            )
            {
                sharded.Add(route.Route.MessageName);
            }
        }

        return sharded;

        static bool isSubjectSharded(IProviderHeaderContributions contributions) =>
            contributions.HeaderContributions.Any(static header =>
                string.Equals(header.HeaderName, NatsMessagingHeaders.SubjectShard, StringComparison.Ordinal)
            );
    }
}
