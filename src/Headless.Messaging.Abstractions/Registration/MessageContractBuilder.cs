// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Messaging.Transport;

namespace Headless.Messaging;

/// <summary>
/// Collects one <c>Message(topic, …)</c> declaration until its contribution completes, then freezes it into an immutable
/// <see cref="MessageContract"/>.
/// </summary>
internal abstract class MessageContractBuilder
{
    private bool _completed;

    public abstract MessageContract Build();

    public MessageContract Complete()
    {
        _completed = true;
        return Build();
    }

    // The chained calls land after Message(topic, …) returns, so the declaration is only read once its contribution callback
    // ends. A builder kept past that point would change nothing, so the late call fails instead of being lost.
    protected void EnsureNotCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException(
                "A message contract can only be configured inside the ConfigureMessaging callback that declared it."
            );
        }
    }
}

/// <summary>
/// Configures one message contract declared with <c>Message(topic, lanes, version)</c>.
/// </summary>
/// <remarks>
/// The topic names the message. The contract declares its schema version and allowed <see cref="MessageLanes"/>. Settings
/// that only make sense for one lane's route are chained with <see cref="OnBus"/> and <see cref="OnQueue"/>, and they
/// touch only that route when it is active on the host. The message type itself needs no attribute and no reference to
/// Headless.
/// </remarks>
/// <typeparam name="TMessage">The message type the contract describes.</typeparam>
public interface IMessageContractBuilder<TMessage>
    where TMessage : class
{
    /// <summary>Derives a correlation identifier from the outgoing payload on every active lane.</summary>
    /// <param name="selector">Reads the correlation identifier from the message.</param>
    /// <returns>This builder, for chaining.</returns>
    IMessageContractBuilder<TMessage> CorrelateBy(Func<TMessage, string?> selector);

    /// <summary>
    /// Derives a routing affinity key from the outgoing payload on every active lane, stamped as
    /// <see cref="Headers.RoutingAffinityKey" /> whenever the publish call does not pass an explicit
    /// <see cref="MessageOptions.RoutingAffinityKey" />.
    /// </summary>
    /// <remarks>
    /// A <see langword="null" /> or whitespace return omits the header. Pair with
    /// <see cref="IBusContractBuilder{TMessage}.RequireRoutingAffinity" /> or
    /// <see cref="IQueueContractBuilder{TMessage}.RequireRoutingAffinity" /> when startup must verify native broker
    /// affinity, or with a consumer tuned <c>Sequential()</c> to handle one key's messages in order.
    /// </remarks>
    /// <param name="selector">Reads the routing affinity key from the message.</param>
    /// <returns>This builder, for chaining.</returns>
    IMessageContractBuilder<TMessage> RouteBy(Func<TMessage, string?> selector);

    /// <summary>
    /// Sets the default delivery deadline of the message on every active lane: a publish, enqueue, or outbox write that
    /// passes no <see cref="MessageOptions.DeliverWithin" /> behaves as if it passed <paramref name="deliverWithin" />.
    /// </summary>
    /// <remarks>
    /// A per-call <see cref="MessageOptions.DeliverWithin" /> overrides the default, shorter or longer. The deadline
    /// counts from the publish call, so a <c>Delay</c> or <c>ScheduledAt</c> due at or after it throws at publish; pass
    /// a longer per-call value for such a message. A request ignores the default and keeps its own reply deadline.
    /// </remarks>
    /// <param name="deliverWithin">How long after the publish call the message may still be delivered.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="deliverWithin" /> is zero or negative.</exception>
    IMessageContractBuilder<TMessage> DeliverWithin(TimeSpan deliverWithin);

    /// <summary>Configures settings of the message's Bus route only.</summary>
    /// <param name="configure">Changes the Bus route settings.</param>
    /// <returns>This builder, for chaining.</returns>
    IMessageContractBuilder<TMessage> OnBus(Action<IBusContractBuilder<TMessage>> configure);

    /// <summary>Configures settings of the message's Queue route only.</summary>
    /// <param name="configure">Changes the Queue route settings.</param>
    /// <returns>This builder, for chaining.</returns>
    IMessageContractBuilder<TMessage> OnQueue(Action<IQueueContractBuilder<TMessage>> configure);
}

/// <summary>Configures the Bus route of one message contract.</summary>
/// <typeparam name="TMessage">The message type the contract describes.</typeparam>
public interface IBusContractBuilder<TMessage>
    where TMessage : class
{
    /// <summary>Requires a locally supported native affinity mapping for the Bus route at startup.</summary>
    /// <returns>This builder, for chaining.</returns>
    IBusContractBuilder<TMessage> RequireRoutingAffinity();

    /// <summary>
    /// Pins the delivery mode for autonomous Bus publishes of this message, overriding the host
    /// <c>MessagingOptions.DefaultDeliveryMode</c>. A per-call <c>PublishOptions.DeliveryMode</c> still
    /// overrides it, and an enlisted publish is always durable.
    /// </summary>
    /// <param name="mode">The delivery mode.</param>
    /// <returns>This builder, for chaining.</returns>
    IBusContractBuilder<TMessage> WithDeliveryMode(DeliveryMode mode);

    /// <summary>
    /// Accepts deliveries of this message that arrive without the Headless envelope headers, such as JSON a non-.NET
    /// producer published with its broker's own client. The address the delivery arrived on names the contract, the
    /// message identifier is derived from the broker's own metadata so a redelivery is still deduplicated, and the body
    /// reaches the serializer unchanged. A delivery that carries the envelope headers takes the normal path.
    /// </summary>
    /// <returns>This builder, for chaining.</returns>
    IBusContractBuilder<TMessage> RawPayload();
}

/// <summary>Configures the Queue route of one message contract.</summary>
/// <typeparam name="TMessage">The message type the contract describes.</typeparam>
public interface IQueueContractBuilder<TMessage>
    where TMessage : class
{
    /// <summary>Requires a locally supported native affinity mapping for the Queue route at startup.</summary>
    /// <returns>This builder, for chaining.</returns>
    IQueueContractBuilder<TMessage> RequireRoutingAffinity();

    /// <summary>
    /// Pins the delivery mode for autonomous Queue enqueues of this message, overriding the host
    /// <c>MessagingOptions.DefaultDeliveryMode</c>. A per-call <c>QueueOptions.DeliveryMode</c> still
    /// overrides it, and an enlisted enqueue is always durable.
    /// </summary>
    /// <param name="mode">The delivery mode.</param>
    /// <returns>This builder, for chaining.</returns>
    IQueueContractBuilder<TMessage> WithDeliveryMode(DeliveryMode mode);

    /// <summary>
    /// Accepts deliveries of this message that arrive without the Headless envelope headers, such as JSON a non-.NET
    /// producer published with its broker's own client. The address the delivery arrived on names the contract, the
    /// message identifier is derived from the broker's own metadata so a redelivery is still deduplicated, and the body
    /// reaches the serializer unchanged. A delivery that carries the envelope headers takes the normal path.
    /// </summary>
    /// <returns>This builder, for chaining.</returns>
    IQueueContractBuilder<TMessage> RawPayload();
}

internal sealed class MessageContractBuilder<TMessage> : MessageContractBuilder, IMessageContractBuilder<TMessage>
    where TMessage : class
{
    private readonly Topic<TMessage> _topic;
    private readonly MessageLanes _lanes;
    private readonly string _version;
    private readonly bool _isOptional;
    private readonly LaneBuilder _bus;
    private readonly LaneBuilder _queue;
    private Func<TMessage, string?>? _correlationSelector;
    private Func<TMessage, string?>? _routingAffinityKeySelector;
    private TimeSpan? _deliverWithin;

    public MessageContractBuilder(Topic<TMessage> topic, MessageLanes lanes, string version, bool isOptional = false)
    {
        _topic = Argument.IsNotNull(topic);
        Argument.IsInEnum(lanes);
        _lanes = lanes;
        _version = MessageContractRules.ValidateContractVersion(version);
        _isOptional = isOptional;
        _bus = new LaneBuilder(this);
        _queue = new LaneBuilder(this);
    }

    public IMessageContractBuilder<TMessage> CorrelateBy(Func<TMessage, string?> selector)
    {
        Argument.IsNotNull(selector);
        EnsureNotCompleted();
        _correlationSelector = selector;
        return this;
    }

    public IMessageContractBuilder<TMessage> RouteBy(Func<TMessage, string?> selector)
    {
        Argument.IsNotNull(selector);
        EnsureNotCompleted();
        _routingAffinityKeySelector = selector;
        return this;
    }

    public IMessageContractBuilder<TMessage> DeliverWithin(TimeSpan deliverWithin)
    {
        Argument.IsPositive(
            deliverWithin,
            "DeliverWithin must be a positive period; the message is dropped once it passes."
        );
        EnsureNotCompleted();
        _deliverWithin = deliverWithin;
        return this;
    }

    public IMessageContractBuilder<TMessage> OnBus(Action<IBusContractBuilder<TMessage>> configure)
    {
        Argument.IsNotNull(configure);
        EnsureNotCompleted();
        configure(_bus);
        return this;
    }

    public IMessageContractBuilder<TMessage> OnQueue(Action<IQueueContractBuilder<TMessage>> configure)
    {
        Argument.IsNotNull(configure);
        EnsureNotCompleted();
        configure(_queue);
        return this;
    }

    public override MessageContract Build()
    {
        var correlationSelector = _correlationSelector;
        var routingAffinityKeySelector = _routingAffinityKeySelector;

        return new MessageContract(
            typeof(TMessage),
            _topic.Name,
            _topic.Capture,
            _lanes,
            _version,
            correlationSelector,
            correlationSelector is null ? null : message => correlationSelector((TMessage)message),
            _bus.Build(),
            _queue.Build(),
            routingAffinityKeySelector,
            routingAffinityKeySelector is null ? null : message => routingAffinityKeySelector((TMessage)message),
            _deliverWithin,
            _isOptional
        );
    }

    /// <summary>
    /// Collects one lane's route settings. Each lane has its own instance, so a provider extension written against a
    /// lane's builder reaches only that lane's route.
    /// </summary>
    private sealed class LaneBuilder(MessageContractBuilder<TMessage> owner)
        : IBusContractBuilder<TMessage>,
            IQueueContractBuilder<TMessage>,
            IMessageProviderConfigBuilder<TMessage>
    {
        private readonly ProviderConfigBag _providerConfigs = new();
        private bool _requiresRoutingAffinity;
        private DeliveryMode? _deliveryMode;
        private bool _rawPayload;

        IBusContractBuilder<TMessage> IBusContractBuilder<TMessage>.RequireRoutingAffinity()
        {
            _RequireRoutingAffinity();
            return this;
        }

        IBusContractBuilder<TMessage> IBusContractBuilder<TMessage>.WithDeliveryMode(DeliveryMode mode)
        {
            _SetDeliveryMode(mode);
            return this;
        }

        IBusContractBuilder<TMessage> IBusContractBuilder<TMessage>.RawPayload()
        {
            _SetRawPayload();
            return this;
        }

        IQueueContractBuilder<TMessage> IQueueContractBuilder<TMessage>.RawPayload()
        {
            _SetRawPayload();
            return this;
        }

        IQueueContractBuilder<TMessage> IQueueContractBuilder<TMessage>.RequireRoutingAffinity()
        {
            _RequireRoutingAffinity();
            return this;
        }

        IQueueContractBuilder<TMessage> IQueueContractBuilder<TMessage>.WithDeliveryMode(DeliveryMode mode)
        {
            _SetDeliveryMode(mode);
            return this;
        }

        void IMessageProviderConfigBuilder<TMessage>.SetMessageProviderConfig(object config)
        {
            owner.EnsureNotCompleted();
            _providerConfigs.Set(config);
        }

        public MessageContractLaneSettings Build() =>
            new(_requiresRoutingAffinity, _deliveryMode, _providerConfigs.Build(), _rawPayload);

        private void _RequireRoutingAffinity()
        {
            owner.EnsureNotCompleted();
            _requiresRoutingAffinity = true;
        }

        private void _SetRawPayload()
        {
            owner.EnsureNotCompleted();
            _rawPayload = true;
        }

        private void _SetDeliveryMode(DeliveryMode mode)
        {
            Argument.IsInEnum(mode);
            owner.EnsureNotCompleted();
            _deliveryMode = mode;
        }
    }
}

/// <summary>Settings that apply to one lane's route of a message contract.</summary>
/// <param name="RequiresRoutingAffinity">Whether startup requires a native affinity mapping for the route.</param>
/// <param name="DeliveryMode">The pinned delivery mode, or <see langword="null"/> for the host default.</param>
/// <param name="ProviderConfigs">Provider settings for the route, such as a partition key, keyed by config type.</param>
/// <param name="RawPayload">Whether the route accepts deliveries without the Headless envelope headers.</param>
internal sealed record MessageContractLaneSettings(
    bool RequiresRoutingAffinity,
    DeliveryMode? DeliveryMode,
    IReadOnlyDictionary<Type, object> ProviderConfigs,
    bool RawPayload = false
)
{
    // Provider configs compare by value: the provider config types define equality over the selectors they hold, so two
    // declarations from one shared contract method match and two different selectors conflict.
    public bool Equals(MessageContractLaneSettings? other)
    {
        return other is not null
            && RequiresRoutingAffinity == other.RequiresRoutingAffinity
            && DeliveryMode == other.DeliveryMode
            && RawPayload == other.RawPayload
            && ProviderConfigs.Count == other.ProviderConfigs.Count
            && ProviderConfigs.All(pair =>
                other.ProviderConfigs.TryGetValue(pair.Key, out var value) && Equals(pair.Value, value)
            );
    }

    public override int GetHashCode() =>
        HashCode.Combine(RequiresRoutingAffinity, DeliveryMode, RawPayload, ProviderConfigs.Count);

    public string Describe()
    {
        if (!RequiresRoutingAffinity && DeliveryMode is null && !RawPayload && ProviderConfigs.Count == 0)
        {
            return "defaults";
        }

        return string.Join(
            ", ",
            new[]
            {
                RequiresRoutingAffinity ? "routing affinity required" : null,
                DeliveryMode is { } mode ? $"delivery mode {mode}" : null,
                RawPayload ? "raw payload" : null,
                ProviderConfigs.Count == 0
                    ? null
                    : "provider settings "
                        + string.Join(
                            ", ",
                            ProviderConfigs.Keys.Select(static type => type.Name).Order(StringComparer.Ordinal)
                        ),
            }.Where(static part => part is not null)
        );
    }
}

/// <summary>
/// One frozen <c>Message(topic, lanes, version)</c> declaration, recorded in the service collection as each
/// contribution completes. Two declarations for one type merge only when they are identical, including their declared
/// <see cref="MessageLanes"/>.
/// </summary>
/// <param name="MessageType">The message type.</param>
/// <param name="Name">The logical message name the allowed lanes resolve the type to.</param>
/// <param name="Capture">Whether the topic's message commits with the caller's transaction.</param>
/// <param name="Lanes">The lane or lanes the contract allows.</param>
/// <param name="Version">The contract schema version.</param>
/// <param name="DeclaredCorrelationSelector">
/// The selector as declared, kept for comparison: two declarations match only when they pass the same delegate, which is
/// the case when both come from one shared declaration method.
/// </param>
/// <param name="CorrelationSelector">The selector adapted to the untyped publish pipeline.</param>
/// <param name="Bus">Settings of the Bus route.</param>
/// <param name="Queue">Settings of the Queue route.</param>
/// <param name="DeliverWithin">The default delivery deadline on active lanes, or <see langword="null"/> for none.</param>
/// <param name="IsOptional">
/// Whether the contract's route may be skipped when the host's default transport does not carry its lane. Set only by
/// first-party optional framework announcements; an explicit declaration for the same type clears it when folded.
/// </param>
internal sealed record MessageContract(
    Type MessageType,
    string Name,
    TopicCapture Capture,
    MessageLanes Lanes,
    string Version,
    Delegate? DeclaredCorrelationSelector,
    Func<object, string?>? CorrelationSelector,
    MessageContractLaneSettings Bus,
    MessageContractLaneSettings Queue,
    Delegate? DeclaredRoutingAffinityKeySelector = null,
    Func<object, string?>? RoutingAffinityKeySelector = null,
    TimeSpan? DeliverWithin = null,
    bool IsOptional = false
) : MessageDeclaration(MessageType)
{
    /// <summary>Whether two declarations describe the same contract and may merge.</summary>
    public bool IsSameDeclarationAs(MessageContract other)
    {
        return MessageType == other.MessageType
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && Capture == other.Capture
            && Lanes == other.Lanes
            && string.Equals(Version, other.Version, StringComparison.Ordinal)
            && Equals(DeclaredCorrelationSelector, other.DeclaredCorrelationSelector)
            && Equals(DeclaredRoutingAffinityKeySelector, other.DeclaredRoutingAffinityKeySelector)
            && DeliverWithin == other.DeliverWithin
            && Bus.Equals(other.Bus)
            && Queue.Equals(other.Queue);
    }

    /// <summary>Renders the declaration the way it was written, so a conflict message shows both sides.</summary>
    public string Describe()
    {
        return $"Message({MessageTopicDeclaration.Describe(MessageType, Name, Capture)}, MessageLanes.{Lanes}, \"{Version}\") "
            + $"[correlation {(DeclaredCorrelationSelector is null ? "none" : "set")}; "
            + $"route {(DeclaredRoutingAffinityKeySelector is null ? "none" : "set")}; "
            + $"deliver within {(DeliverWithin is { } deliverWithin ? deliverWithin.ToString("c", CultureInfo.InvariantCulture) : "none")}; "
            + $"Bus: {Bus.Describe()}; Queue: {Queue.Describe()}]";
    }
}

/// <summary>
/// Restricts one declared message type to a single <see cref="MessageLane"/> on the current host, recorded in the
/// service collection alongside <see cref="MessageContract"/> declarations and folded when the host's consumer
/// registry freezes.
/// </summary>
internal sealed record MessageLaneRestrictionDeclaration : MessageDeclaration
{
    public MessageLaneRestrictionDeclaration(Type messageType, MessageLane allowedLane)
        : base(Argument.IsNotNull(messageType))
    {
        AllowedLane = Argument.IsInEnum(allowedLane);
    }

    public MessageLane AllowedLane { get; }
}
