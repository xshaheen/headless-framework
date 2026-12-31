// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Reliability;

namespace Headless.Messaging;

/// <summary>
/// Describes one subscribed consumer of one message: what the host's consumer clients subscribe to and how a delivery
/// reaches the consumer.
/// </summary>
public sealed class ConsumerExecutorDescriptor
{
    /// <summary>
    /// The class that handles the message: the attribute-declared consumer, or the type that declares a runtime
    /// subscription's delegate.
    /// </summary>
    public required Type ConsumerType { get; init; }

    /// <summary>
    /// The method that handles the message, for diagnostics: <c>ConsumeAsync</c> for an attribute-declared consumer,
    /// <c>RespondAsync</c> for a responder, the delegate's method for a runtime subscription.
    /// </summary>
    public string MethodName { get; init; } = nameof(IConsume<>.ConsumeAsync);

    /// <summary>
    /// The message payload type deliveries are deserialized into, or <see langword="null"/> for an untyped consumer,
    /// whose payload stays as delivered.
    /// </summary>
    public Type? MessageType { get; init; }

    /// <summary>
    /// The typed consume code of <see cref="MessageType"/>, captured where that type was a generic argument. A delivery
    /// runs through it, so a descriptor without one cannot be consumed.
    /// </summary>
    internal ConsumeMessageBinding? MessageBinding { get; init; }

    /// <summary>
    /// Message name for the consumer. Can be set directly or computed from attributes.
    /// </summary>
    public required string MessageName { get; init; }

    /// <summary>
    /// The broker subscription the consumer's client opens: the consumer identity on the Bus lane, the message name on
    /// the Queue lane, and the resolved identity of a runtime subscription.
    /// </summary>
    public required string SubscriptionName { get; init; }

    /// <summary>
    /// Maximum number of messages to process concurrently for this consumer.
    /// </summary>
    public byte Concurrency { get; init; } = 1;

    /// <summary>
    /// The deterministic identity of a runtime subscription's delegate, which routes a delivery to that delegate;
    /// <see langword="null"/> for an attribute-declared consumer.
    /// </summary>
    public string? HandlerId { get; init; }

    /// <summary>The operator-stable identity used to route persisted inbox recovery.</summary>
    public string? ConsumerIdentity { get; init; }

    /// <summary>
    /// The identity that keys this consumer's received rows, circuit breaker, metrics, and the
    /// <see cref="Headers.ConsumerIdentity"/> header: its declared identity, or the subscription name for a runtime
    /// subscription, which declares none.
    /// </summary>
    internal string ResolvedConsumerIdentity =>
        string.IsNullOrWhiteSpace(ConsumerIdentity) ? SubscriptionName : ConsumerIdentity;

    /// <summary>
    /// The circuit breaker key of this consumer's identity on its lane. Cached because every delivery reads it and the
    /// descriptor never changes after registration; the benign publication race writes an equal string.
    /// </summary>
    internal string CircuitBreakerKey => field ??= CircuitBreakerKeys.For(Lane, ResolvedConsumerIdentity);

    /// <summary>The schema version of the message contract used to isolate inbox generations.</summary>
    public string? MessageContractVersion { get; init; }

    /// <summary>Terminal retention captured when this consumer admits a new inbox generation.</summary>
    public TimeSpan InboxRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Delivery intent used to subscribe this consumer.
    /// </summary>
    public required MessageLane Lane { get; init; }

    /// <summary>
    /// Whether this process receives every message of this consumer through a subscription of its own, rather than
    /// competing with other processes. Always <see langword="false"/> on the Queue lane.
    /// </summary>
    public bool EveryInstance { get; init; }

    /// <summary>
    /// The named transport this consumer subscribes on, or <see langword="null"/> for the default transport. Every
    /// descriptor of one consumer identity carries the same value.
    /// </summary>
    internal string? TransportName { get; init; }

    /// <summary>The subscription kind the consumer's client opens.</summary>
    internal Transport.ConsumerSubscriptionKind SubscriptionKind =>
        EveryInstance ? Transport.ConsumerSubscriptionKind.EveryInstance : Transport.ConsumerSubscriptionKind.Competing;

    /// <summary>
    /// The generated dispatch of an attribute-declared consumer, which builds the consumer class and calls the typed
    /// <see cref="IConsume{TMessage}.ConsumeAsync"/>; <see langword="null"/> for a runtime subscription and for a batch
    /// consumer.
    /// </summary>
    internal MessageConsumerDispatch? Dispatch { get; init; }

    /// <summary>
    /// The generated batch dispatch of an attribute-declared <see cref="IConsumeBatch{TMessage}"/> consumer, which builds
    /// the consumer class and calls the typed <see cref="IConsumeBatch{TMessage}.ConsumeAsync"/>; <see langword="null"/>
    /// for a consumer that handles one message at a time.
    /// </summary>
    internal MessageConsumerBatchDispatch? BatchDispatch { get; init; }

    /// <summary>Whether this consumer receives its messages in batches through <see cref="BatchDispatch"/>.</summary>
    internal bool IsBatch => BatchDispatch is not null;

    /// <summary>
    /// The most messages one batch of this consumer holds. Read only for a batch consumer; every descriptor of one
    /// consumer identity carries the same value.
    /// </summary>
    internal int BatchMaxSize { get; init; } = ConsumerTuningBuilder.DefaultBatchMaxSize;

    /// <summary>
    /// The longest a batch of this consumer waits for more messages, measured from its first message. Read only for a
    /// batch consumer; every descriptor of one consumer identity carries the same value.
    /// </summary>
    internal TimeSpan BatchMaxWait { get; init; } = ConsumerTuningBuilder.DefaultBatchMaxWait;

    /// <summary>
    /// The most messages the consumer takes in at once. A batch consumer's <see cref="Concurrency"/> counts batches, so it
    /// can take in more messages than that when tuned to; every other consumer takes in as many as it handles.
    /// </summary>
    internal byte Intake
    {
        get => _intake ?? Concurrency;
        init => _intake = value;
    }

    private readonly byte? _intake;

    /// <summary>
    /// The generated <see cref="IOnSubscriptionEstablished"/> call of an every-instance consumer class that implements
    /// the hook; <see langword="null"/> for any other consumer and for a runtime subscription.
    /// </summary>
    internal SubscriptionEstablishedDispatch? OnSubscriptionEstablished { get; init; }

    /// <summary>
    /// The response type of a consumer that implements <see cref="IRespond{TRequest, TResponse}"/>; <see langword="null"/>
    /// for a consumer that does not answer requests and for a runtime subscription.
    /// </summary>
    internal Type? ResponseType { get; init; }

    /// <summary>Whether this consumer answers requests, so its dispatch records a reply on the delivery's context.</summary>
    internal bool IsResponder => ResponseType is not null;

    /// <summary>Consume middleware types that run for this consumer alone, resolved from the delivery's scope.</summary>
    internal IReadOnlyList<Type> Middleware { get; init; } = [];

    /// <summary>
    /// Batch middleware types tuned onto this batch consumer alone, resolved from each batch's scope; they run innermost,
    /// after the lane-wide and per-message batch middleware.
    /// </summary>
    internal IReadOnlyList<Type> BatchMiddleware { get; init; } = [];

    /// <summary>
    /// The failure policy that decides how a failed delivery to this consumer is retried: the consumer's resolved policy,
    /// the host default for a competing runtime subscription, and <see cref="FailurePolicyDefinition.None"/> for an
    /// every-instance consumer, whose deliveries are never retried. A descriptor built without one gets the framework
    /// default of a competing consumer.
    /// </summary>
    internal FailurePolicyDefinition FailurePolicy { get; init; } = MessagingOptions.FrameworkDefaultFailurePolicy;

    /// <summary>
    /// The rate this consumer's deliveries wait for before they run, or <see langword="null"/> when they are not
    /// throttled. Every descriptor of one consumer identity carries the same instance.
    /// </summary>
    internal ConsumerRateLimit? RateLimit { get; init; }

    /// <summary>
    /// Whether this consumer handles the messages that share a routing affinity key one at a time, in the order this
    /// host admitted them. Every descriptor of one consumer identity carries the same value.
    /// </summary>
    internal bool Sequential { get; init; }

    /// <summary>
    /// What a message that fails for good does to its key. Every descriptor of one consumer identity carries the same
    /// value, and it is <see cref="KeyFailure.Release"/> unless the consumer is <see cref="Sequential"/>.
    /// </summary>
    internal KeyFailure KeyFailure { get; init; }

    /// <summary>
    /// Whether a host that rehearses runs this consumer twice, first rolled back and then committed. Every descriptor of
    /// one consumer identity carries the same value.
    /// </summary>
    internal bool Rehearse { get; init; } = true;
}
