// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

internal interface IRuntimeConsumerRegistry
{
    IReadOnlyList<ConsumerExecutorDescriptor> GetDescriptors();

    RuntimeConsumerRegistrationResult Register<TMessage>(
        Topic<TMessage> topic,
        RuntimeConsumeHandler<TMessage> handler,
        RuntimeSubscriptionOptions? options = null
    )
        where TMessage : class;

    bool Unregister(string subscriptionId);

    bool Rollback(string subscriptionId, RuntimeConsumerRegistration? replacedRegistration = null);

    bool TryGetInvoker(
        string messageName,
        string identity,
        string handlerId,
        MessageLane lane,
        [NotNullWhen(true)] out IRuntimeMessageHandlerInvoker? invoker
    );
}

internal interface IRuntimeMessageHandlerInvoker
{
    ValueTask<Result> InvokeAsync(
        object consumeContext,
        IServiceProvider services,
        CancellationToken cancellationToken
    );
}

internal sealed class EmptyRuntimeConsumerRegistry : IRuntimeConsumerRegistry
{
    public static EmptyRuntimeConsumerRegistry Instance { get; } = new();

    public IReadOnlyList<ConsumerExecutorDescriptor> GetDescriptors()
    {
        return [];
    }

    public RuntimeConsumerRegistrationResult Register<TMessage>(
        Topic<TMessage> topic,
        RuntimeConsumeHandler<TMessage> handler,
        RuntimeSubscriptionOptions? options = null
    )
        where TMessage : class
    {
        throw new InvalidOperationException("Runtime consumer registry is not available.");
    }

    public bool Unregister(string subscriptionId)
    {
        return false;
    }

    public bool Rollback(string subscriptionId, RuntimeConsumerRegistration? replacedRegistration = null)
    {
        return false;
    }

    public bool TryGetInvoker(
        string messageName,
        string identity,
        string handlerId,
        MessageLane lane,
        [NotNullWhen(true)] out IRuntimeMessageHandlerInvoker? invoker
    )
    {
        invoker = null;
        return false;
    }
}

internal enum RuntimeConsumerRegistrationStatus
{
    Attached = 0,
    Ignored = 1,
}

internal sealed record RuntimeConsumerRegistrationResult(
    RuntimeConsumerRegistrationStatus Status,
    string? SubscriptionId,
    string MessageName,
    string Identity,
    string HandlerId,
    MessageLane Lane,
    RuntimeConsumerRegistration? ReplacedRegistration = null
);

internal sealed record RuntimeConsumerRegistration(
    string SubscriptionId,
    string MessageName,
    string Identity,
    string HandlerId,
    MessageLane Lane,
    ConsumerExecutorDescriptor Descriptor,
    IRuntimeMessageHandlerInvoker Invoker
);

internal sealed class RuntimeConsumerRegistry(
    IOptions<MessagingOptions> options,
    ILogger<RuntimeConsumerRegistry> logger,
    IMessageCapabilityGate? capabilityGate = null,
    ConsumerRegistry? hostRegistry = null
) : IRuntimeConsumerRegistry
{
    private readonly Lock _lock = new();
    private readonly MessagingOptions _options = options.Value;

    // Lock-free snapshot reads are intentional: writers replace the array under _lock with a
    // new immutable instance, and un-synchronized readers (GetDescriptors, TryGetInvoker) treat
    // the field as an atomically-assigned reference snapshot. ImmutableArray<T> wraps a single
    // T[] reference so the assignment is atomic; visibility is eventually consistent.
    private ImmutableArray<RuntimeConsumerRegistration> _registrations = [];

    // Dispatch-side index over the same snapshot, rebuilt on every (rare) subscribe/unsubscribe so the
    // per-message lookup is a hash hit instead of a scan with a capturing predicate.
    private FrozenDictionary<RuntimeInvokerKey, IRuntimeMessageHandlerInvoker> _invokers = [];

    public IReadOnlyList<ConsumerExecutorDescriptor> GetDescriptors()
    {
        // ReSharper disable once InconsistentlySynchronizedField
        return _registrations.Select(x => x.Descriptor).ToArray();
    }

    public RuntimeConsumerRegistrationResult Register<TMessage>(
        Topic<TMessage> topic,
        RuntimeConsumeHandler<TMessage> handler,
        RuntimeSubscriptionOptions? options = null
    )
        where TMessage : class
    {
        Argument.IsNotNull(topic);
        Argument.IsNotNull(handler);

        const MessageLane lane = MessageLane.Bus;
        var lanePolicy = hostRegistry?.LanePolicy ?? MessageLanePolicy.Empty;
        lanePolicy.EnsureTypeAllowed(typeof(TMessage), lane, "subscribe to");

        var everyInstance = options?.EveryInstance ?? false;

        var method = handler.Method;
        var handlerId = _ResolveHandlerId(method, typeof(TMessage), options?.HandlerId);
        var messageName = _options.ApplyMessageNamePrefix(topic.Name);
        lanePolicy.EnsureMessageNameAllowed(messageName, lane, "subscribe to");
        var identity = string.IsNullOrWhiteSpace(options?.Identity)
            ? MessagingConventions.NormalizeSegment(handlerId)
            : options.Identity;
        Argument.IsNotNullOrWhiteSpace(identity, paramName: nameof(options));
        Argument.HasMaxLength(
            identity,
            ConsumerMetadata.ConsumerIdentityMaxLength,
            $"Runtime subscription identity must be {ConsumerMetadata.ConsumerIdentityMaxLength} characters or fewer.",
            nameof(options)
        );
        Argument.IsPortableKey(identity, paramName: nameof(options));
        if (Headers.HasControlCharacter(identity))
        {
            throw new ArgumentException(
                "Runtime subscription identity cannot contain control characters.",
                nameof(options)
            );
        }

        var concurrency = Argument.IsPositive(options?.Concurrency ?? 1);

        // Checked before the registration exists, so a transport without Bus or every-instance support rejects the
        // subscription before any consumer client, and so any broker object, is created for it.
        capabilityGate?.EnsureDirectSupported(lane);
        if (everyInstance)
        {
            (
                capabilityGate ?? throw new InvalidOperationException("Messaging capabilities are not available.")
            ).EnsureEveryInstanceSupported(identity);
        }

        // ConsumerServiceSelector puts active compiled descriptors before runtime ones and deduplicates on
        // (Lane, MessageName, SubscriptionName, EveryInstance, TransportName). Rejecting a collision with an active
        // compiled consumer on the default transport prevents a dead runtime subscription that can never receive.
        var compiledConflict = hostRegistry
            ?.GetAll()
            .FirstOrDefault(consumer =>
                consumer.Lane == lane
                && consumer.EveryInstance == everyInstance
                && consumer.TransportName is null
                && hostRegistry.ConsumeFilter.Allows(consumer)
                && string.Equals(consumer.MessageName, messageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(consumer.SubscriptionName, identity, StringComparison.Ordinal)
            );

        if (compiledConflict is not null)
        {
            throw new InvalidOperationException(
                $"Runtime subscription collides with an active compiled Bus consumer for messageName='{messageName}', "
                    + $"identity='{identity}', everyInstance={everyInstance}, "
                    + $"compiledConsumer='{compiledConflict.ConsumerType.FullName ?? compiledConflict.ConsumerType.Name}'. "
                    + "Use a distinct identity or remove the compiled consumer."
            );
        }

        var invoker = new RuntimeMessageHandlerInvoker<TMessage>(handler);
        var descriptor = _CreateDescriptor<TMessage>(
            method,
            messageName,
            identity,
            handlerId,
            concurrency,
            lane,
            everyInstance,
            everyInstance ? FailurePolicyDefinition.None : _options.DefaultFailurePolicy
        );

        lock (_lock)
        {
            var existing = _registrations.FirstOrDefault(x =>
                x.Lane == lane
                && string.Equals(x.MessageName, messageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Identity, identity, StringComparison.Ordinal)
            );

            if (existing != null)
            {
                switch (options?.DuplicateBehavior ?? RuntimeSubscriptionDuplicateBehavior.Reject)
                {
                    case RuntimeSubscriptionDuplicateBehavior.Ignore:
                        logger.DuplicateRuntimeSubscriptionIgnored(messageName, identity, handlerId);
                        return new RuntimeConsumerRegistrationResult(
                            Status: RuntimeConsumerRegistrationStatus.Ignored,
                            SubscriptionId: null,
                            MessageName: messageName,
                            Identity: identity,
                            HandlerId: existing.HandlerId,
                            Lane: lane
                        );
                    case RuntimeSubscriptionDuplicateBehavior.Replace:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "Duplicate runtime subscription detected for message name and identity: "
                                + $"messageName='{messageName}', identity='{identity}', existingHandlerId='{existing.HandlerId}', "
                                + $"newHandlerId='{handlerId}'. "
                                + "Set RuntimeSubscriptionOptions.DuplicateBehavior to Ignore or Replace to opt out."
                        );
                }
            }

            var subscriptionId = Guid.NewGuid().ToString("N");
            var registration = new RuntimeConsumerRegistration(
                subscriptionId,
                messageName,
                identity,
                handlerId,
                lane,
                descriptor,
                invoker
            );

            if (existing != null)
            {
                // Swap in one published snapshot so lock-free readers never observe a gap without either handler.
                _PublishSnapshot(_registrations.Replace(existing, registration));
                logger.DuplicateRuntimeSubscriptionReplaced(messageName, identity, existing.HandlerId, handlerId);
            }
            else
            {
                _PublishSnapshot(_registrations.Add(registration));
            }

            return new RuntimeConsumerRegistrationResult(
                RuntimeConsumerRegistrationStatus.Attached,
                subscriptionId,
                messageName,
                identity,
                handlerId,
                lane,
                ReplacedRegistration: existing
            );
        }
    }

    public bool Unregister(string subscriptionId)
    {
        Argument.IsNotNullOrWhiteSpace(subscriptionId);

        lock (_lock)
        {
            var existing = _registrations.FirstOrDefault(x =>
                string.Equals(x.SubscriptionId, subscriptionId, StringComparison.Ordinal)
            );
            if (existing == null)
            {
                return false;
            }

            _PublishSnapshot(_registrations.Remove(existing));
            return true;
        }
    }

    public bool Rollback(string subscriptionId, RuntimeConsumerRegistration? replacedRegistration = null)
    {
        Argument.IsNotNullOrWhiteSpace(subscriptionId);

        lock (_lock)
        {
            var current = _registrations.FirstOrDefault(x =>
                string.Equals(x.SubscriptionId, subscriptionId, StringComparison.Ordinal)
            );
            if (current is null)
            {
                return false;
            }

            _PublishSnapshot(
                replacedRegistration is not null
                    ? _registrations.Replace(current, replacedRegistration)
                    : _registrations.Remove(current)
            );
            return true;
        }
    }

    public bool TryGetInvoker(
        string messageName,
        string identity,
        string handlerId,
        MessageLane lane,
        [NotNullWhen(true)] out IRuntimeMessageHandlerInvoker? invoker
    )
    {
        // ReSharper disable once InconsistentlySynchronizedField
        if (_invokers.TryGetValue(new RuntimeInvokerKey(lane, messageName, identity, handlerId), out var registered))
        {
            invoker = registered;
            return true;
        }

        invoker = null;
        return false;
    }

    /// <summary>
    /// Publishes a new registration snapshot and its dispatch index. Called under <c>_lock</c>; the two
    /// fields are independent atomic reference writes because no reader needs them mutually consistent.
    /// </summary>
    private void _PublishSnapshot(ImmutableArray<RuntimeConsumerRegistration> registrations)
    {
        // Registration identity is unique on (lane, message name, identity) — see the duplicate check in
        // Register — so adding the handler id to the key cannot collide.
        _invokers = registrations.ToFrozenDictionary(
            static registration => new RuntimeInvokerKey(
                registration.Lane,
                registration.MessageName,
                registration.Identity,
                registration.HandlerId
            ),
            static registration => registration.Invoker,
            RuntimeInvokerKeyComparer.Instance
        );
        _registrations = registrations;
    }

    private static string _ResolveHandlerId(
        TypeInfo? declaringType,
        string methodName,
        Type messageType,
        string? explicitHandlerId
    )
    {
        if (!string.IsNullOrWhiteSpace(explicitHandlerId))
        {
            return explicitHandlerId;
        }

        if (declaringType == null || _RequiresExplicitHandlerId(declaringType.AsType(), methodName))
        {
            throw new InvalidOperationException(
                "Runtime subscriptions require a deterministic handler identity. "
                    + "Use a named method or provide RuntimeSubscriptionOptions.HandlerId explicitly."
            );
        }

        return MessagingConventions.GetDefaultRuntimeHandlerId(declaringType.AsType(), methodName, messageType);
    }

    private static string _ResolveHandlerId(MethodInfo method, Type messageType, string? explicitHandlerId)
    {
        return _ResolveHandlerId(method.DeclaringType?.GetTypeInfo(), method.Name, messageType, explicitHandlerId);
    }

    private static bool _RequiresExplicitHandlerId(Type declaringType, string methodName)
    {
        return declaringType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
            || declaringType.Name.Contains('<', StringComparison.Ordinal)
            || methodName.Contains('<', StringComparison.Ordinal);
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor<TMessage>(
        MethodInfo method,
        string messageName,
        string identity,
        string handlerId,
        byte concurrency,
        MessageLane lane,
        bool everyInstance,
        FailurePolicyDefinition failurePolicy
    )
        where TMessage : class
    {
        return new ConsumerExecutorDescriptor
        {
            ConsumerType = method.DeclaringType ?? typeof(RuntimeConsumerRegistry),
            MethodName = method.Name,
            MessageType = typeof(TMessage),
            MessageBinding = ConsumeMessageBinding.For<TMessage>(),
            MessageName = messageName,
            SubscriptionName = identity,
            Concurrency = concurrency,
            HandlerId = handlerId,
            Lane = lane,
            EveryInstance = everyInstance,
            FailurePolicy = failurePolicy,
        };
    }

    /// <summary>Dispatch-index key; mirrors the comparer semantics the linear scan used to apply inline.</summary>
    private readonly record struct RuntimeInvokerKey(
        MessageLane Lane,
        string MessageName,
        string Identity,
        string HandlerId
    );

    private sealed class RuntimeInvokerKeyComparer : IEqualityComparer<RuntimeInvokerKey>
    {
        public static readonly RuntimeInvokerKeyComparer Instance = new();

        public bool Equals(RuntimeInvokerKey x, RuntimeInvokerKey y)
        {
            return x.Lane == y.Lane
                && string.Equals(x.MessageName, y.MessageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Identity, y.Identity, StringComparison.Ordinal)
                && string.Equals(x.HandlerId, y.HandlerId, StringComparison.Ordinal);
        }

        public int GetHashCode(RuntimeInvokerKey obj)
        {
            return HashCode.Combine(
                obj.Lane,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.MessageName),
                StringComparer.Ordinal.GetHashCode(obj.Identity),
                StringComparer.Ordinal.GetHashCode(obj.HandlerId)
            );
        }
    }

    private sealed class RuntimeMessageHandlerInvoker<TMessage>(RuntimeConsumeHandler<TMessage> handler)
        : IRuntimeMessageHandlerInvoker
        where TMessage : class
    {
        public ValueTask<Result> InvokeAsync(
            object consumeContext,
            IServiceProvider services,
            CancellationToken cancellationToken
        )
        {
            return handler((ConsumeContext<TMessage>)consumeContext, services, cancellationToken);
        }
    }
}

internal static partial class RuntimeConsumerRegistryLog
{
    [LoggerMessage(
        EventId = 3102,
        Level = LogLevel.Information,
        Message = "Ignoring duplicate runtime subscription for messageName {MessageName}, identity {Identity}, handler {HandlerId}."
    )]
    internal static partial void DuplicateRuntimeSubscriptionIgnored(
        this ILogger logger,
        string messageName,
        string identity,
        string handlerId
    );

    [LoggerMessage(
        EventId = 3103,
        Level = LogLevel.Warning,
        Message = "Replacing runtime subscription for messageName {MessageName}, identity {Identity}. Previous handler {ExistingHandlerId}, new handler {HandlerId}."
    )]
    internal static partial void DuplicateRuntimeSubscriptionReplaced(
        this ILogger logger,
        string messageName,
        string identity,
        string existingHandlerId,
        string handlerId
    );
}
