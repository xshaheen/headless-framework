// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Reliability;

namespace Headless.Messaging;

/// <summary>
/// One message route the consumer registry folds when it is built: either an active lane of a
/// <c>Message&lt;T&gt;(name, lanes, version)</c> contract, which declares the route's settings, or one generated consumer,
/// which joins the route of its message. Neither is registered in the container; the frozen registry holds the
/// contract routes as <see cref="ConsumerRegistry.DeclaredRoutes"/>.
/// </summary>
internal sealed record MessageRegistration(
    Type MessageType,
    MessageLane Lane,
    string? MessageName,
    Func<object, string?>? CorrelationSelector,
    IReadOnlyDictionary<Type, object> ProviderConfigs,
    IReadOnlyList<MessageConsumerRegistration> Consumers,
    string ContractVersion = MessageOptions.InitialContractVersion,
    bool RequiresRoutingAffinity = false,
    // Only a contract pins a policy; a consumer registration leaves it null so a publish falls through to the host
    // default.
    DeliveryMode? DeliveryMode = null,
    // False for consumer registrations. They carry no message-level settings, so they join the contract that declares
    // the message.
    bool DeclaresMessage = true,
    // Only a contract accepts deliveries without the envelope headers; a consumer registration never opts a route in.
    bool RawPayload = false,
    Func<object, string?>? RoutingAffinityKeySelector = null,
    // Only a contract sets a default delivery deadline; a consumer registration leaves it null.
    TimeSpan? DeliverWithin = null,
    // Set only for optional framework announcements whose routes are skipped when the default transport lacks the lane.
    bool IsOptional = false
)
{
    /// <summary>
    /// A registration that contributes one consumer and declares no message-level settings, so it can join the
    /// contract that does declare the message.
    /// </summary>
    internal static MessageRegistration ConsumerOnly(
        Type messageType,
        MessageLane lane,
        string? messageName,
        MessageConsumerRegistration consumer,
        string contractVersion
    ) =>
        new(
            messageType,
            lane,
            messageName,
            CorrelationSelector: null,
            ProviderConfigs: new Dictionary<Type, object>(),
            Consumers: [consumer],
            ContractVersion: contractVersion,
            DeclaresMessage: false
        );
}

/// <summary>One attribute-declared consumer of one message, as its generated module declared it.</summary>
/// <param name="ConsumerType">The consumer class.</param>
/// <param name="Lane">The lane its attribute names.</param>
/// <param name="ConsumerIdentity">The consumer identity from its attribute.</param>
/// <param name="Dispatch">
/// The generated dispatch that runs the consumer class, or <see langword="null"/> for a batch consumer, which runs
/// through <see cref="BatchDispatch"/> instead.
/// </param>
internal sealed record MessageConsumerRegistration(
    Type ConsumerType,
    MessageLane Lane,
    string ConsumerIdentity,
    MessageConsumerDispatch? Dispatch
)
{
    /// <summary>
    /// The generated batch dispatch of an <see cref="IConsumeBatch{TMessage}"/> consumer, or <see langword="null"/> for a
    /// consumer that handles one message at a time.
    /// </summary>
    public MessageConsumerBatchDispatch? BatchDispatch { get; init; }

    /// <summary>
    /// The typed consume code of the consumed message, captured where the generated module named the type as a generic
    /// argument.
    /// </summary>
    public ConsumeMessageBinding? MessageBinding { get; init; }

    /// <summary>Whether every process receives every message; only a Bus consumer sets it.</summary>
    public bool EveryInstance { get; init; }

    /// <summary>The generated module that declared the consumer, for conflict messages.</summary>
    public string? DeclaringModule { get; init; }

    /// <summary>The generated subscription hook of an every-instance consumer class, when it has one.</summary>
    public SubscriptionEstablishedDispatch? OnSubscriptionEstablished { get; init; }

    /// <summary>The response type of a responder; <see langword="null"/> for a consumer that does not answer requests.</summary>
    public Type? ResponseType { get; init; }

    /// <summary>Creates the failure policy the consumer's attribute declares, when it declares one.</summary>
    public Func<FailurePolicy>? FailurePolicyFactory { get; init; }
}
