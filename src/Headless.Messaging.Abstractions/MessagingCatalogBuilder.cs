// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Reliability;

namespace Headless.Messaging;

/// <summary>
/// Collects one host's generated topic and consumer declarations while its consumer registry is built. Each generated
/// <see cref="IMessagingModule"/> writes the topics its project declares or references here, and its
/// <see cref="BusConsumerAttribute"/> and <see cref="QueueConsumerAttribute"/> consumers, one entry per consumed message
/// or answered request.
/// </summary>
/// <remarks>
/// Generated code is the only intended caller, which is why the type is hidden from IntelliSense: no fluent call
/// declares a consumer. Every entry remembers the module that added it, so a conflict across modules can name both.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class MessagingCatalogBuilder
{
    /// <summary>
    /// The longest consumer identity a module may declare. Durable inbox storage keys on the identity, so a longer one
    /// cannot be stored.
    /// </summary>
    public const int ConsumerIdentityMaxLength = 200;

    private const string _FrameworkSource = "Headless.Messaging";

    private readonly List<MessagingConsumerDeclaration> _consumers = [];
    private readonly List<MessageTopicDeclaration> _topics = [];
    private string _source = _FrameworkSource;

    internal MessagingCatalogBuilder() { }

    internal IReadOnlyList<MessagingConsumerDeclaration> Consumers => _consumers;

    internal IReadOnlyList<MessageTopicDeclaration> Topics => _topics;

    /// <summary>
    /// Adds one topic, so that the consumers of <typeparamref name="TMessage"/> subscribe to the name its publishers use.
    /// </summary>
    /// <remarks>
    /// Several modules may add the same topic. The host refuses to start when two different topics carry one message type.
    /// A topic alone creates nothing on the broker: a consumer or a message contract does.
    /// </remarks>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="topic">The field that holds the topic.</param>
    /// <param name="declaration">The field's name, which the compiler fills in for conflict messages.</param>
    /// <exception cref="ArgumentNullException"><paramref name="topic"/> is <see langword="null"/>.</exception>
    public void AddTopic<TMessage>(
        Topic<TMessage> topic,
        [CallerArgumentExpression(nameof(topic))] string declaration = ""
    )
        where TMessage : class
    {
        Argument.IsNotNull(topic);

        _topics.Add(
            new MessageTopicDeclaration(
                typeof(TMessage),
                topic.Name,
                topic.Capture,
                declaration.Replace("global::", "", StringComparison.Ordinal)
            )
        );
    }

    /// <summary>Adds one message handled by a <see cref="BusConsumerAttribute"/> consumer.</summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">One message the consumer implements <see cref="IConsume{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="everyInstance">Whether every process receives every message.</param>
    /// <param name="dispatch">The generated dispatch of the consumer class.</param>
    /// <param name="onSubscriptionEstablished">
    /// The generated <see cref="IOnSubscriptionEstablished"/> call of an every-instance consumer class that implements
    /// the hook, or <see langword="null"/> when the class has none.
    /// </param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// The host builds it once per identity when its consumer registry is built.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>, or
    /// an every-instance consumer declares a <paramref name="failurePolicy"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddBusConsumer<TConsumer, TMessage>(
        string identity,
        bool everyInstance,
        MessageConsumerDispatch dispatch,
        SubscriptionEstablishedDispatch? onSubscriptionEstablished = null,
        Func<FailurePolicy>? failurePolicy = null
    )
        where TConsumer : class, IConsume<TMessage>
        where TMessage : class
    {
        _Add(
            typeof(TConsumer),
            MessageTypeHandle.For<TMessage>(),
            MessageLane.Bus,
            identity,
            everyInstance,
            dispatch,
            onSubscriptionEstablished,
            failurePolicy
        );
    }

    /// <summary>
    /// Adds one message handled by a <see cref="BusConsumerAttribute"/> consumer that needs no dispatch of its own: the class
    /// has one public constructor, consumes this message alone, implements no hook, and has nothing to dispose.
    /// </summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">The one message the consumer implements <see cref="IConsume{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="everyInstance">Whether every process receives every message.</param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>, or
    /// an every-instance consumer declares a <paramref name="failurePolicy"/>.
    /// </exception>
    public void AddBusConsumer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer,
        TMessage
    >(string identity, bool everyInstance, Func<FailurePolicy>? failurePolicy = null)
        where TConsumer : class, IConsume<TMessage>
        where TMessage : class
    {
        AddBusConsumer<TConsumer, TMessage>(
            identity,
            everyInstance,
            dispatch: ConsumerDispatch<TConsumer, TMessage>.RunAsync,
            onSubscriptionEstablished: null,
            failurePolicy
        );
    }

    /// <summary>Adds one message handled by a <see cref="QueueConsumerAttribute"/> consumer.</summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">One message the consumer implements <see cref="IConsume{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="dispatch">The generated dispatch of the consumer class.</param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddQueueConsumer<TConsumer, TMessage>(
        string identity,
        MessageConsumerDispatch dispatch,
        Func<FailurePolicy>? failurePolicy = null
    )
        where TConsumer : class, IConsume<TMessage>
        where TMessage : class
    {
        _Add(
            typeof(TConsumer),
            MessageTypeHandle.For<TMessage>(),
            MessageLane.Queue,
            identity,
            everyInstance: false,
            dispatch,
            onSubscriptionEstablished: null,
            failurePolicy
        );
    }

    /// <summary>
    /// Adds one message handled by a <see cref="QueueConsumerAttribute"/> consumer that needs no dispatch of its own: the
    /// class has one public constructor, consumes this message alone, implements no hook, and has nothing to dispose.
    /// </summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">The one message the consumer implements <see cref="IConsume{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>.
    /// </exception>
    public void AddQueueConsumer<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer,
        TMessage
    >(string identity, Func<FailurePolicy>? failurePolicy = null)
        where TConsumer : class, IConsume<TMessage>
        where TMessage : class
    {
        AddQueueConsumer<TConsumer, TMessage>(
            identity,
            dispatch: ConsumerDispatch<TConsumer, TMessage>.RunAsync,
            failurePolicy
        );
    }

    /// <summary>Adds one request answered by a <see cref="QueueConsumerAttribute"/> responder.</summary>
    /// <remarks>
    /// A responder is its request's one Queue consumer. The response type travels with the entry so a host that declares
    /// a responder can check at startup that its transport has a reply channel.
    /// </remarks>
    /// <typeparam name="TConsumer">The responder class.</typeparam>
    /// <typeparam name="TRequest">One request the class implements <see cref="IRespond{TRequest, TResponse}"/> for.</typeparam>
    /// <typeparam name="TResponse">The response type the class answers <typeparamref name="TRequest"/> with.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="dispatch">
    /// The generated dispatch of the responder class, which records the value <c>RespondAsync</c> returned on the
    /// delivery's context.
    /// </param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the responder's attribute declares, or <see langword="null"/> when it declares none.
    /// A request still retries only inline and within its deadline.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddQueueResponder<TConsumer, TRequest, TResponse>(
        string identity,
        MessageConsumerDispatch dispatch,
        Func<FailurePolicy>? failurePolicy = null
    )
        where TConsumer : class, IRespond<TRequest, TResponse>
        where TRequest : class
        where TResponse : class
    {
        _Add(
            typeof(TConsumer),
            MessageTypeHandle.For<TRequest>(),
            MessageLane.Queue,
            identity,
            everyInstance: false,
            dispatch,
            onSubscriptionEstablished: null,
            failurePolicy,
            typeof(TResponse)
        );
    }

    /// <summary>Adds one message handled in batches by a <see cref="BusConsumerAttribute"/> consumer.</summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">One message the consumer implements <see cref="IConsumeBatch{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="everyInstance">Whether every process receives every message.</param>
    /// <param name="dispatch">The generated batch dispatch of the consumer class.</param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>, or
    /// an every-instance consumer declares a <paramref name="failurePolicy"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddBusBatchConsumer<TConsumer, TMessage>(
        string identity,
        bool everyInstance,
        MessageConsumerBatchDispatch dispatch,
        Func<FailurePolicy>? failurePolicy = null
    )
        where TConsumer : class, IConsumeBatch<TMessage>
        where TMessage : class
    {
        Argument.IsNotNull(dispatch);

        _Add(
            typeof(TConsumer),
            MessageTypeHandle.For<TMessage>(),
            MessageLane.Bus,
            identity,
            everyInstance,
            dispatch: null,
            onSubscriptionEstablished: null,
            failurePolicy,
            batchDispatch: dispatch
        );
    }

    /// <summary>Adds one message handled in batches by a <see cref="QueueConsumerAttribute"/> consumer.</summary>
    /// <typeparam name="TConsumer">The consumer class.</typeparam>
    /// <typeparam name="TMessage">One message the consumer implements <see cref="IConsumeBatch{TMessage}"/> for.</typeparam>
    /// <param name="identity">The consumer identity from the attribute.</param>
    /// <param name="dispatch">The generated batch dispatch of the consumer class.</param>
    /// <param name="failurePolicy">
    /// Creates the failure policy the consumer's attribute declares, or <see langword="null"/> when it declares none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="identity"/> is empty or longer than <see cref="ConsumerIdentityMaxLength"/>.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddQueueBatchConsumer<TConsumer, TMessage>(
        string identity,
        MessageConsumerBatchDispatch dispatch,
        Func<FailurePolicy>? failurePolicy = null
    )
        where TConsumer : class, IConsumeBatch<TMessage>
        where TMessage : class
    {
        Argument.IsNotNull(dispatch);

        _Add(
            typeof(TConsumer),
            MessageTypeHandle.For<TMessage>(),
            MessageLane.Queue,
            identity,
            everyInstance: false,
            dispatch: null,
            onSubscriptionEstablished: null,
            failurePolicy,
            batchDispatch: dispatch
        );
    }

    /// <summary>Runs one module's generated registration, attributing its entries to the module.</summary>
    internal void AddModule(Type moduleType, Action<MessagingCatalogBuilder> register)
    {
        _source = moduleType.FullName ?? moduleType.Name;
        try
        {
            register(this);
        }
        finally
        {
            _source = _FrameworkSource;
        }
    }

    private void _Add(
        Type consumerType,
        MessageTypeHandle message,
        MessageLane lane,
        string identity,
        bool everyInstance,
        MessageConsumerDispatch? dispatch,
        SubscriptionEstablishedDispatch? onSubscriptionEstablished,
        Func<FailurePolicy>? failurePolicy,
        Type? responseType = null,
        MessageConsumerBatchDispatch? batchDispatch = null
    )
    {
        // The generator already enforces the full owner.name rule at build time; these checks only keep a hand-written
        // or stale module from reaching durable storage with an identity it cannot hold.
        Argument.IsNotNullOrWhiteSpace(identity);
        Argument.HasMaxLength(identity, ConsumerIdentityMaxLength);
        Argument.IsPortableKey(identity);

        // A batch entry carries its batch dispatch instead; the batch methods check that one.
        if (batchDispatch is null)
        {
            Argument.IsNotNull(dispatch);
        }

        // The generator rejects this at build time; a hand-written module would otherwise declare a policy that never
        // runs, because an every-instance delivery is at most once and never stored for a retry.
        if (everyInstance && failurePolicy is not null)
        {
            throw new ArgumentException(
                $"Module {_source} declares every-instance consumer '{identity}' with a failure policy. An "
                    + "every-instance subscription belongs to one process and delivers at most once, with no retry; "
                    + "remove the failure policy or make the consumer competing.",
                nameof(failurePolicy)
            );
        }

        _consumers.Add(
            new MessagingConsumerDeclaration(
                _source,
                consumerType,
                message,
                lane,
                identity,
                everyInstance,
                dispatch,
                onSubscriptionEstablished,
                failurePolicy,
                responseType
            )
            {
                BatchDispatch = batchDispatch,
            }
        );
    }
}

/// <summary>
/// Runs one attribute-declared consumer for one delivery. The build generates one per consumer class, and leaves it to
/// Messaging for a class that has nothing around its call:
/// it builds the class from the delivery's service scope, switches on the message type of <paramref name="context"/>, and
/// calls the matching <see cref="IConsume{TMessage}.ConsumeAsync"/> with the typed context. For a request the class
/// answers, it calls <see cref="IRespond{TRequest, TResponse}.RespondAsync"/> instead and records the returned value on
/// <paramref name="context"/> as the reply.
/// </summary>
/// <param name="services">The service provider of the delivery's scope.</param>
/// <param name="context">The typed <see cref="ConsumeContext{TMessage}"/> of the delivery.</param>
/// <param name="cancellationToken">Cancelled when the delivery is abandoned.</param>
/// <returns>A <see cref="ValueTask"/> that completes when the consumer has handled the message.</returns>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask MessageConsumerDispatch(
    IServiceProvider services,
    ConsumeContext context,
    CancellationToken cancellationToken
);

/// <summary>
/// Runs one attribute-declared batch consumer for one batch. The build generates one per consumer class
/// that implements <see cref="IConsumeBatch{TMessage}"/>: it builds the class from the batch's service scope, switches on
/// the message type of <paramref name="context"/>, and calls the matching
/// <see cref="IConsumeBatch{TMessage}.ConsumeAsync"/> with the typed batch context.
/// </summary>
/// <param name="services">The service provider of the batch's scope.</param>
/// <param name="context">The typed <see cref="ConsumeBatchContext{TMessage}"/> of the batch.</param>
/// <param name="cancellationToken">Cancelled when the batch is abandoned.</param>
/// <returns>A <see cref="ValueTask"/> that completes when the consumer has handled the batch.</returns>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask MessageConsumerBatchDispatch(
    IServiceProvider services,
    ConsumeBatchContext context,
    CancellationToken cancellationToken
);

/// <summary>
/// Runs <see cref="IOnSubscriptionEstablished.OnSubscriptionEstablishedAsync"/> on one attribute-declared every-instance
/// consumer. The build generates one per consumer class that implements the hook: it builds the class
/// the same way its <see cref="MessageConsumerDispatch"/> does, calls the hook, and releases the instance it created.
/// </summary>
/// <param name="services">The service provider of the hook's scope.</param>
/// <param name="context">Which subscription was established.</param>
/// <param name="cancellationToken">Cancelled when the subscription stops or the hook's time bound expires.</param>
/// <returns>A <see cref="ValueTask"/> that completes when the consumer has resynchronized.</returns>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask SubscriptionEstablishedDispatch(
    IServiceProvider services,
    SubscriptionEstablishedContext context,
    CancellationToken cancellationToken
);

/// <summary>One message handled by one attribute-declared consumer, as a generated module declared it.</summary>
/// <param name="Source">The module that declared it, for conflict messages.</param>
/// <param name="ConsumerType">The consumer class.</param>
/// <param name="Message">The consumed message type, captured where it was a generic argument.</param>
/// <param name="Lane">The lane the consumer's attribute names.</param>
/// <param name="Identity">The consumer identity.</param>
/// <param name="EveryInstance">Whether every process receives every message; always false on the Queue lane.</param>
/// <param name="Dispatch">
/// The generated dispatch that runs the consumer class, or <see langword="null"/> for a batch consumer, which runs
/// through <see cref="BatchDispatch"/> instead.
/// </param>
/// <param name="OnSubscriptionEstablished">The generated subscription hook of the class, when it has one.</param>
/// <param name="FailurePolicyFactory">Creates the failure policy the attribute declares, when it declares one.</param>
/// <param name="ResponseType">
/// The response type of a responder, or <see langword="null"/> for a consumer that does not answer requests.
/// </param>
internal sealed record MessagingConsumerDeclaration(
    string Source,
    Type ConsumerType,
    MessageTypeHandle Message,
    MessageLane Lane,
    string Identity,
    bool EveryInstance,
    MessageConsumerDispatch? Dispatch,
    SubscriptionEstablishedDispatch? OnSubscriptionEstablished,
    Func<FailurePolicy>? FailurePolicyFactory = null,
    Type? ResponseType = null
)
{
    /// <summary>The consumed message type.</summary>
    public Type MessageType => Message.Type;

    /// <summary>
    /// The generated batch dispatch of an <see cref="IConsumeBatch{TMessage}"/> consumer, or <see langword="null"/> for a
    /// consumer that handles one message at a time.
    /// </summary>
    public MessageConsumerBatchDispatch? BatchDispatch { get; init; }
}
