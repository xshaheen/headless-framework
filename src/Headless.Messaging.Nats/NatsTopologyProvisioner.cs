// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Headless.Messaging.Nats;

/// <summary>
/// Provisions the shared JetStream topology: the streams every registered message and subscription lives on, every
/// stream declared with <see cref="NatsStreamCatalog.Own"/>, and the durable consumer each competing subscription pulls
/// from. A Bus durable that replaces the per-message durables of earlier releases takes over where they stopped, and
/// they are removed.
/// </summary>
/// <remarks>
/// Per-process objects stay the running host's: an every-instance subscription reads through core subscriptions and has
/// no durable, the request/reply inbox belongs to the process, and a subscription an <c>IRuntimeSubscriber</c> adds is
/// not in the topology at all, so its client creates its own streams and durable. A stream declared with
/// <see cref="NatsStreamCatalog.Bind"/> is only checked.
/// </remarks>
internal sealed class NatsTopologyProvisioner(
    Func<INatsJSContext> jetStream,
    NatsStreamProvisioner streams,
    NatsMessagingOptions options,
    NatsExternalSubjects externalSubjects,
    IServiceProvider services,
    ILogger? logger = null
) : ITransportTopologyProvisioner
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public string Kind => SetupMessagingNats.TopologyResourceKind;

    public async Task ProvisionAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var plan = Plan(topology);
        var js = jetStream();

        // Streams first: a durable is created on its stream.
        foreach (var stream in plan.Streams)
        {
            await streams.EnsureStreamAsync(js, stream.Lane, stream.Spec, cancellationToken).ConfigureAwait(false);
        }

        foreach (var durable in plan.Durables)
        {
            _ = await NatsDurableBinder
                .BindAsync(js, durable.Stream, durable.Config, durable.Binding.LegacyDurables, _Warn, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // Reads only: one stream listing, then one consumer listing per stream that holds a shared durable.
    public async Task VerifyAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var plan = Plan(topology);
        var js = jetStream();
        var live = await _ListStreamsAsync(js, cancellationToken).ConfigureAwait(false);

        foreach (var stream in plan.Streams)
        {
            streams.CheckStream(stream.Lane, stream.Spec, live.GetValueOrDefault(stream.Spec.Name));
        }

        foreach (var group in plan.Durables.GroupBy(static durable => durable.Stream, StringComparer.Ordinal))
        {
            var consumers = await _ListConsumersAsync(js, group.Key, cancellationToken).ConfigureAwait(false);

            foreach (var durable in group)
            {
                if (!consumers.TryGetValue(durable.Binding.Durable, out var consumer))
                {
                    throw NatsTopologyErrors.Missing("durable consumer", $"{durable.Stream}/{durable.Binding.Durable}");
                }

                NatsDurableBinder.CheckFilters(durable.Stream, consumer.Config, durable.Config);
                NatsDurableBinder.CheckAckPolicy(durable.Stream, consumer.Config, durable.Config);
            }
        }
    }

    // Clears what this host consumes and nothing another service reads: a Queue subject has one shared durable, so its
    // messages are purged from the stream; a Bus stream carries every service's copy, so this host's durable starts over
    // at new messages instead, which releases only the messages it alone still held.
    public async Task PurgeAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var plan = Plan(topology);
        var js = jetStream();

        foreach (var durable in plan.Durables)
        {
            if (durable.Lane is MessageLane.Queue)
            {
                if (!plan.IsOwned(durable.Stream))
                {
                    continue;
                }

                foreach (var filter in durable.Binding.Filters)
                {
                    try
                    {
                        _ = await js.PurgeStreamAsync(
                                durable.Stream,
                                new StreamPurgeRequest { Filter = filter },
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                    catch (NatsJSApiException ex) when (NatsStreamProvisioner.IsStreamNotFound(ex))
                    {
                        throw NatsTopologyErrors.Missing("stream", durable.Stream, ex);
                    }
                }

                continue;
            }

            try
            {
                _ = await js.DeleteConsumerAsync(durable.Stream, durable.Binding.Durable, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (NatsDurableBinder.IsConsumerNotFound(ex))
            {
                throw NatsTopologyErrors.Missing("durable consumer", $"{durable.Stream}/{durable.Binding.Durable}", ex);
            }
            catch (NatsJSApiException ex) when (NatsStreamProvisioner.IsStreamNotFound(ex))
            {
                throw NatsTopologyErrors.Missing("stream", durable.Stream, ex);
            }

            try
            {
                _ = await NatsDurableBinder
                    .BindAsync(
                        js,
                        durable.Stream,
                        durable.Config,
                        durable.Binding.LegacyDurables,
                        _Warn,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (NatsStreamProvisioner.IsStreamNotFound(ex))
            {
                throw NatsTopologyErrors.Missing("stream", durable.Stream, ex);
            }
        }
    }

    // Deletes only this host's durables; deleting one that does not exist succeeds, so a half torn-down topology
    // finishes cleanly. Every stream stays: a stream holds the messages publishers stored for consumers that may not have
    // bound yet, and a publish-only service, another service's durable, or an every-instance reader registers nothing a
    // consumer count can see, so no broker-side check proves the stream is unused. Deleting it is an operator decision.
    public async Task DeleteAsync(MessagingTopology topology, CancellationToken cancellationToken)
    {
        var plan = Plan(topology);
        var js = jetStream();

        foreach (var durable in plan.Durables)
        {
            await _DeleteConsumerAsync(js, durable.Stream, durable.Binding.Durable, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(
        MessagingTopology topology,
        CancellationToken cancellationToken
    )
    {
        var plan = Plan(topology);
        var js = jetStream();
        var live = await _ListStreamsAsync(js, cancellationToken).ConfigureAwait(false);
        var status = new List<KeyValuePair<string, string>>();

        foreach (var stream in plan.Streams)
        {
            status.Add(
                new(
                    stream.Spec.Name,
                    live.TryGetValue(stream.Spec.Name, out var info)
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"{info.State.Messages} messages, {info.State.ConsumerCount} consumers"
                        )
                        : "missing"
                )
            );
        }

        foreach (var group in plan.Durables.GroupBy(static durable => durable.Stream, StringComparer.Ordinal))
        {
            var consumers = live.ContainsKey(group.Key)
                ? await _ListConsumersAsync(js, group.Key, cancellationToken).ConfigureAwait(false)
                : [];

            foreach (var durable in group)
            {
                status.Add(
                    new(
                        $"{durable.Stream}/{durable.Binding.Durable}",
                        consumers.TryGetValue(durable.Binding.Durable, out var consumer)
                            ? string.Create(
                                CultureInfo.InvariantCulture,
                                $"{consumer.NumPending} pending, {consumer.NumAckPending} unacknowledged"
                            )
                            : "missing"
                    )
                );
            }
        }

        return status;
    }

    /// <summary>
    /// The streams and durables <paramref name="topology"/> needs, in a stable order. Each lane's registered and
    /// consumed names resolve together, so a derived stream carries the union of the subjects its names need.
    /// </summary>
    internal NatsTopologyPlan Plan(MessagingTopology topology)
    {
        var names = new Dictionary<MessageLane, (HashSet<string> Names, HashSet<string> Sharded)>();
        var durables = new List<NatsPlannedDurable>();
        var metadata = services.GetService<IMessageMetadataRegistry>();

        foreach (var subscription in topology.Subscriptions)
        {
            var consumer = new NatsConsumerTopology(
                subscription.SubscriptionName,
                subscription.Lane,
                options,
                externalSubjects,
                services
            );
            var sharded = consumer.ResolveShardedMessageNames(subscription.MessageNames);
            var (laneNames, laneSharded) = _Lane(names, subscription.Lane);
            laneNames.UnionWith(subscription.MessageNames);
            laneSharded.UnionWith(sharded);

            // An every-instance subscription reads through core subscriptions, so it needs the stream a publish is
            // stored on and nothing more.
            if (subscription.Kind is ConsumerSubscriptionKind.EveryInstance)
            {
                continue;
            }

            foreach (
                var group in subscription.MessageNames.GroupBy(
                    name => streams.StreamName(subscription.Lane, name),
                    StringComparer.Ordinal
                )
            )
            {
                foreach (var binding in consumer.ConsumerBindings(group))
                {
                    durables.Add(
                        new NatsPlannedDurable(
                            group.Key,
                            subscription.Lane,
                            binding,
                            consumer.BuildConsumerConfig(binding)
                        )
                    );
                }
            }
        }

        foreach (var message in topology.Messages)
        {
            var (laneNames, laneSharded) = _Lane(names, message.Lane);
            laneNames.Add(message.MessageName);

            if (
                metadata is not null
                && externalSubjects.Find(message.Lane, message.MessageName) is null
                && NatsConsumerTopology
                    .ShardedNames(
                        metadata,
                        message.Lane,
                        new HashSet<string>(StringComparer.Ordinal) { message.MessageName }
                    )
                    .Count > 0
            )
            {
                laneSharded.Add(message.MessageName);
            }
        }

        var planned = new SortedDictionary<string, NatsPlannedStream>(StringComparer.Ordinal);

        foreach (var (lane, (laneNames, sharded)) in names.OrderBy(static pair => pair.Key))
        {
            foreach (var spec in streams.ResolveGroups(lane, [.. laneNames.Order(StringComparer.Ordinal)], sharded))
            {
                planned.TryAdd(spec.Name, new NatsPlannedStream(lane, spec));
            }
        }

        foreach (var spec in streams.OwnedDeclaredStreams)
        {
            planned.TryAdd(spec.Name, new NatsPlannedStream(Lane: null, spec));
        }

        return new NatsTopologyPlan(
            [.. planned.Values],
            [
                .. durables
                    .DistinctBy(static d => (d.Stream, d.Binding.Durable))
                    .OrderBy(static d => d.Stream, StringComparer.Ordinal)
                    .ThenBy(static d => d.Binding.Durable, StringComparer.Ordinal),
            ]
        );
    }

    private static (HashSet<string> Names, HashSet<string> Sharded) _Lane(
        Dictionary<MessageLane, (HashSet<string> Names, HashSet<string> Sharded)> names,
        MessageLane lane
    )
    {
        if (!names.TryGetValue(lane, out var entry))
        {
            entry = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            names[lane] = entry;
        }

        return entry;
    }

    private static async Task<Dictionary<string, StreamInfo>> _ListStreamsAsync(
        INatsJSContext js,
        CancellationToken cancellationToken
    )
    {
        var live = new Dictionary<string, StreamInfo>(StringComparer.Ordinal);

        await foreach (var stream in js.ListStreamsAsync(subject: null, cancellationToken).ConfigureAwait(false))
        {
            live[stream.Info.Config.Name!] = stream.Info;
        }

        return live;
    }

    private static async Task<Dictionary<string, ConsumerInfo>> _ListConsumersAsync(
        INatsJSContext js,
        string stream,
        CancellationToken cancellationToken
    )
    {
        var consumers = new Dictionary<string, ConsumerInfo>(StringComparer.Ordinal);

        try
        {
            await foreach (var consumer in js.ListConsumersAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                consumers[consumer.Info.Name] = consumer.Info;
            }
        }
        catch (NatsJSApiException ex) when (NatsStreamProvisioner.IsStreamNotFound(ex))
        {
            throw NatsTopologyErrors.Missing("stream", stream, ex);
        }

        return consumers;
    }

    private static async Task _DeleteConsumerAsync(
        INatsJSContext js,
        string stream,
        string durable,
        CancellationToken cancellationToken
    )
    {
        try
        {
            _ = await js.DeleteConsumerAsync(stream, durable, cancellationToken).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex)
            when (NatsDurableBinder.IsConsumerNotFound(ex) || NatsStreamProvisioner.IsStreamNotFound(ex))
        {
            // Never created, or already deleted.
        }
    }

    private void _Warn(string message) => _logger.LogNatsTopologyWarning(message);
}

/// <summary>The streams and durables one topology needs.</summary>
/// <param name="Streams">Every stream, by name.</param>
/// <param name="Durables">Every shared durable, by stream and name.</param>
internal sealed record NatsTopologyPlan(
    IReadOnlyList<NatsPlannedStream> Streams,
    IReadOnlyList<NatsPlannedDurable> Durables
)
{
    /// <summary>
    /// Whether Headless owns the stream: purge removes messages from it only then, because a stream declared with
    /// <see cref="NatsStreamCatalog.Bind"/> is managed outside the application.
    /// </summary>
    public bool IsOwned(string stream) =>
        Streams.FirstOrDefault(s => string.Equals(s.Spec.Name, stream, StringComparison.Ordinal))?.Spec.Owned == true;
}

/// <summary>One stream a topology needs.</summary>
/// <param name="Lane">The lane of the messages that live on it, or <see langword="null"/> for a declared stream no registered message names.</param>
/// <param name="Spec">The stream.</param>
internal sealed record NatsPlannedStream(MessageLane? Lane, NatsStreamSpec Spec);

/// <summary>One shared durable a competing subscription pulls from.</summary>
/// <param name="Stream">The stream it reads.</param>
/// <param name="Lane">The subscription's lane.</param>
/// <param name="Binding">Its name, filters, and the legacy durables it replaces.</param>
/// <param name="Config">The configuration it is created with.</param>
internal sealed record NatsPlannedDurable(
    string Stream,
    MessageLane Lane,
    NatsDurableBinding Binding,
    ConsumerConfig Config
);

internal static partial class NatsTopologyProvisionerLog
{
    [LoggerMessage(EventId = 18, EventName = "NatsTopologyWarning", Level = LogLevel.Warning, Message = "{Warning}")]
    internal static partial void LogNatsTopologyWarning(this ILogger logger, string warning);
}
