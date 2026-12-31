// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Reliability;

namespace Headless.Messaging;

/// <summary>Contains metadata about a registered message consumer.</summary>
/// <param name="MessageType">The type of message this consumer handles.</param>
/// <param name="ConsumerType">The type of the consumer implementation.</param>
/// <param name="MessageName">The message name to subscribe to.</param>
/// <param name="Concurrency">The maximum number of messages to process concurrently.</param>
/// <param name="Lane">The delivery lane used to subscribe this consumer.</param>
/// <param name="ConsumerIdentity">The consumer identity its attribute declares, which keys durable inbox state.</param>
/// <param name="MessageContractVersion">The schema version of the message contract.</param>
/// <remarks>
/// A consumer declared with <see cref="BusConsumerAttribute"/> or <see cref="QueueConsumerAttribute"/> has one entry per
/// message it consumes.
/// </remarks>
public sealed record ConsumerMetadata(
    Type MessageType,
    Type ConsumerType,
    string MessageName,
    byte Concurrency,
    MessageLane Lane,
    string ConsumerIdentity,
    string MessageContractVersion
)
{
    /// <summary>Maximum supported consumer identity length for durable inbox storage.</summary>
    public const int ConsumerIdentityMaxLength = MessagingCatalogBuilder.ConsumerIdentityMaxLength;

    private static readonly IReadOnlyDictionary<Type, object> _EmptyProviderConfigs = new Dictionary<Type, object>();

    /// <summary>
    /// The broker subscription this consumer's client opens: its identity on the Bus lane, so one client binds every
    /// message the identity covers, and its message name on the Queue lane, which has one consumer per message.
    /// </summary>
    public string SubscriptionName => Lane == MessageLane.Bus ? ConsumerIdentity : MessageName;

    /// <summary>
    /// The circuit breaker overrides <c>Tune</c> or configuration gave this consumer. Applied to the
    /// <see cref="ConsumerCircuitBreakerRegistry"/> when the consumer registry is built.
    /// </summary>
    internal ConsumerCircuitBreakerOptions? CircuitBreakerOverride { get; init; }

    /// <summary>Provider-specific consumer configuration that <c>Tune</c> gave this consumer.</summary>
    internal IReadOnlyDictionary<Type, object> ProviderConfigs { get; init; } = _EmptyProviderConfigs;

    /// <summary>Terminal retention captured into each newly admitted inbox generation.</summary>
    public TimeSpan InboxRetention { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Whether this consumer receives every Bus message in every process, as its <see cref="BusConsumerAttribute"/>
    /// declares. Always <see langword="false"/> on the Queue lane.
    /// </summary>
    public bool EveryInstance { get; init; }

    /// <summary>
    /// The response type of a consumer that implements <see cref="IRespond{TRequest, TResponse}"/>, or
    /// <see langword="null"/> for a consumer that does not respond to requests.
    /// </summary>
    internal Type? ResponseType { get; init; }

    /// <summary>
    /// Whether this consumer responds to requests. A host with a responder needs a transport with a reply channel.
    /// </summary>
    internal bool IsResponder => ResponseType is not null;

    /// <summary>
    /// The typed consume code of <see cref="MessageType"/>, captured where the generated module named the type as a
    /// generic argument; a delivery to this consumer runs through it.
    /// </summary>
    internal ConsumeMessageBinding? MessageBinding { get; init; }

    /// <summary>
    /// The generated dispatch that runs the consumer class, or <see langword="null"/> for a batch consumer, which runs
    /// through <see cref="BatchDispatch"/>.
    /// </summary>
    internal MessageConsumerDispatch? Dispatch { get; init; }

    /// <summary>
    /// The generated batch dispatch of an <see cref="IConsumeBatch{TMessage}"/> consumer, or <see langword="null"/> for a
    /// consumer that handles one message at a time.
    /// </summary>
    internal MessageConsumerBatchDispatch? BatchDispatch { get; init; }

    /// <summary>Whether this consumer implements <see cref="IConsumeBatch{TMessage}"/> and receives messages in batches.</summary>
    internal bool IsBatch => BatchDispatch is not null;

    /// <summary>
    /// The most messages one batch holds, from <c>Tune</c> or <c>Headless:Messaging:Consumers:{identity}:Batch:MaxSize</c>
    /// configuration. Read only for a batch consumer.
    /// </summary>
    internal int BatchMaxSize { get; init; } = ConsumerTuningBuilder.DefaultBatchMaxSize;

    /// <summary>
    /// How long the first message of a batch waits for more before the batch is handed over, from <c>Tune</c> or
    /// <c>Headless:Messaging:Consumers:{identity}:Batch:MaxWait</c> configuration. Read only for a batch consumer.
    /// </summary>
    internal TimeSpan BatchMaxWait { get; init; } = ConsumerTuningBuilder.DefaultBatchMaxWait;

    /// <summary>
    /// The most messages a batch consumer takes in at once, from <c>Tune</c> or
    /// <c>Headless:Messaging:Consumers:{identity}:Batch:Intake</c> configuration; <see langword="null"/> takes in as many
    /// as <see cref="Concurrency"/>. Set only on a batch consumer.
    /// </summary>
    internal byte? BatchIntake { get; init; }

    /// <summary>The most messages this consumer takes in at once.</summary>
    internal byte Intake => BatchIntake ?? Concurrency;

    /// <summary>
    /// Batch middleware types that <c>Tune</c> attached to this batch consumer alone, in the order they run inside the
    /// lane-wide and per-message batch middleware.
    /// </summary>
    internal IReadOnlyList<Type> BatchMiddleware { get; init; } = [];

    /// <summary>
    /// The generated <see cref="IOnSubscriptionEstablished"/> call of an every-instance consumer class that implements
    /// the hook, or <see langword="null"/>.
    /// </summary>
    internal SubscriptionEstablishedDispatch? OnSubscriptionEstablished { get; init; }

    /// <summary>The generated module that declared the consumer, or <see langword="null"/> outside modules.</summary>
    internal string? DeclaringModule { get; init; }

    /// <summary>
    /// Consume middleware types that <c>Tune</c> attached to this consumer alone, in the order they run inside the global
    /// and per-message middleware.
    /// </summary>
    internal IReadOnlyList<Type> Middleware { get; init; } = [];

    /// <summary>
    /// The failure policy this consumer runs under, resolved when the consumer registry is built: the <c>Tune</c> policy,
    /// else the declared one, else the host default, with <c>Headless:Messaging:Consumers:{identity}:FailurePolicy</c>
    /// configuration applied over it. Every entry of one identity shares one instance. <see langword="null"/> for an
    /// every-instance consumer, which never retries.
    /// </summary>
    public FailurePolicyDefinition? FailurePolicy { get; init; }

    /// <summary>
    /// The rate <c>Tune</c> or <c>Headless:Messaging:Consumers:{identity}:RateLimit</c> configuration gave this consumer,
    /// or <see langword="null"/> when its deliveries are not throttled.
    /// </summary>
    internal ConsumerRateLimit? RateLimit { get; init; }

    /// <summary>
    /// Whether <c>Tune</c> or <c>Headless:Messaging:Consumers:{identity}:Sequential</c> configuration made this consumer
    /// handle the messages that share a routing affinity key one at a time.
    /// </summary>
    public bool Sequential { get; init; }

    /// <summary>
    /// What a message of this sequential consumer does to its key once it fails for good, from <c>Tune</c> or
    /// <c>Headless:Messaging:Consumers:{identity}:KeyFailure</c> configuration.
    /// </summary>
    public KeyFailure KeyFailure { get; init; }

    /// <summary>
    /// Whether this consumer takes part in the <c>Development</c> and <c>Test</c> rehearsal.
    /// <see langword="false"/> when <c>Tune</c> or <c>Headless:Messaging:Consumers:{identity}:Rehearse</c> configuration
    /// opted it out.
    /// </summary>
    public bool Rehearse { get; init; } = true;

    /// <summary>
    /// The named transport <c>Tune</c> or <c>Headless:Messaging:Consumers:{identity}:Transport</c> configuration bound
    /// this consumer to, or <see langword="null"/> when it subscribes on the default transport.
    /// </summary>
    public string? TransportName { get; init; }
}
