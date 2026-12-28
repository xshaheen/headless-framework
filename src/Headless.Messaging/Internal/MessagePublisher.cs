// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transactions;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Messaging.Internal;

internal sealed class MessagePublisher(
    IMessageSerializer serializer,
    Func<MessageLane, ITransport> defaultTransportResolver,
    IMessagePublishRequestFactory publishRequestFactory,
    IPublishMiddlewarePipeline publishPipeline,
    TimeProvider timeProvider,
    IMessageCapabilityGate defaultCapabilities,
    Func<IDeliveryCoordinationResolver?> coordinationResolver,
    Func<OutboxMessageWriter?> outboxWriterResolver,
    MessagingTelemetry? telemetry = null,
    TimeSpan? transportPublishTimeout = null,
    DeliveryMode defaultDeliveryMode = DeliveryMode.Durable,
    IEnumerable<MessageRegistration>? registrations = null,
    ILogger? logger = null,
    Func<string, PublishTarget?>? namedTargetResolver = null,
    TimeProvider? backoffClock = null,
    IMessageClaimCheck? claimCheck = null
)
{
    private const string _ReplayPreventedReason =
        "A message published through unit.Outbox joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    // The publish timeout rides out an unresponsive broker, so it runs on the back-off clock, never the app clock a
    // test may hold still; a publisher built outside the container has no back-off registration and keeps real time.
    private readonly TimeProvider _backoffClock = backoffClock ?? TimeProvider.System;
    private readonly MessagingTelemetry _telemetry = telemetry ?? MessagingTelemetry.Default;
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeSpan _transportPublishTimeout = transportPublishTimeout ?? TimeSpan.FromSeconds(10);

    // Frozen at construction from the message contracts only: consumer registrations never carry a policy, and several
    // of them can share a (type, lane) key, so indexing every registration would collide while adding nothing.
    private readonly FrozenDictionary<(Type MessageType, MessageLane Lane), DeliveryMode> _deliveryPolicies = (
        registrations ?? []
    )
        .Where(static registration => registration.DeliveryMode is not null)
        .ToFrozenDictionary(
            static registration => (registration.MessageType, registration.Lane),
            static registration => registration.DeliveryMode!.Value
        );

    internal Task<PublishReceipt> PublishAsync<T>(
        MessageLane lane,
        Topic<T> topic,
        T? content,
        MessageOptions? options,
        IUnitOfWork? unitOfWork,
        bool requireCoordination,
        CancellationToken cancellationToken,
        PublishTarget? target = null
    )
        where T : class
    {
        Argument.IsNotNull(topic);
        topic.EnsureCarries(content);

        return _PublishAsync(
            lane,
            topic.Name,
            content,
            options,
            unitOfWork,
            requireCoordination,
            request: null,
            batch: null,
            target,
            cancellationToken
        );
    }

    /// <summary>
    /// Publishes a consumer's response on the Bus lane under the callback name its message carried. The name comes from
    /// another service at run time, so no topic can state it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="callbackName"/> breaks the message name rules.</exception>
    internal Task<PublishReceipt> PublishCallbackAsync(
        string callbackName,
        object? content,
        MessageOptions options,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        MessagingOptions.ValidateMessageName(callbackName);

        return _PublishAsync(
            MessageLane.Bus,
            callbackName,
            content,
            options,
            unitOfWork,
            requireCoordination: unitOfWork is not null,
            request: null,
            batch: null,
            target: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Publishes one message of an <see cref="OutboxStoreBatch" /> run on that batch's unit, under the committed topic this
    /// host knows for its type.
    /// </summary>
    internal Task<PublishReceipt> PublishBatchedAsync<T>(
        T? content,
        MessageOptions? options,
        IUnitOfWork unitOfWork,
        OutboxStoreBatch batch,
        CancellationToken cancellationToken
    )
        where T : class
    {
        return _PublishAsync(
            MessageLane.Bus,
            publishRequestFactory.ResolveCommittedName(typeof(T)),
            content,
            options,
            unitOfWork,
            requireCoordination: true,
            request: null,
            batch,
            target: null,
            cancellationToken
        );
    }

    /// <summary>
    /// Sends a request on the Queue lane through the normal Queue publish middleware. It is always sent directly, so the
    /// call's options, the contract's delivery policy, and the host default cannot route it through the outbox. The
    /// request's protocol headers and message id are stamped by the factory from <paramref name="request"/>, after
    /// middleware ran, and <see cref="RequestStamp.OnPrepared"/> receives the final envelope's tenant before the
    /// transport send.
    /// </summary>
    /// <returns>
    /// The receipt of the sent request, or an empty receipt when publish middleware suppressed it.
    /// </returns>
    internal Task<PublishReceipt> PublishRequestAsync<T>(
        SignalTopic<T> topic,
        T content,
        QueueOptions options,
        RequestStamp request,
        CancellationToken cancellationToken
    )
        where T : class
    {
        return _PublishAsync(
            MessageLane.Queue,
            topic.Name,
            content,
            options,
            unitOfWork: null,
            requireCoordination: false,
            request,
            batch: null,
            target: null,
            cancellationToken
        );
    }

    private async Task<PublishReceipt> _PublishAsync<T>(
        MessageLane lane,
        string messageName,
        T? content,
        MessageOptions? options,
        IUnitOfWork? unitOfWork,
        bool requireCoordination,
        RequestStamp? request,
        OutboxStoreBatch? batch,
        PublishTarget? target,
        CancellationToken cancellationToken
    )
        where T : class
    {
        // A keyed IBus or IQueue names its transport; a unit-of-work publish names it through its options.
        target ??= options is OutboxOptions { TransportName: { } transportName } ? _ResolveNamed(transportName) : null;
        var capabilities = target?.Capabilities ?? defaultCapabilities;
        var coordination = _ResolveCoordination(unitOfWork);
        var declaredMessageType = options?.MessageType?.Type ?? typeof(T);
        // Checked before the delivery decision, the batch flush, and publish middleware, so a type or a name this host
        // forbids on the lane fails with no side effects.
        publishRequestFactory.EnsureLaneAllowed(declaredMessageType, messageName, lane, options);
        // An enlisted publish has no mode to resolve: durable capture is the mechanism it enlists through, so
        // the mode is Durable by construction and none of the three autonomous inputs may reach this path. A
        // type pinned Direct would otherwise turn every coordinated publish of that type into a refusal.
        //
        // Otherwise precedence is per call, then the policy registered for the declared type on this lane, then
        // the host default. The declared type (not the runtime content type) is the key so a callback response
        // that names its MessageType resolves the same policy the registration declared.
        // A request is always Direct: a durable request adds outbox latency and can run the command after its caller
        // has stopped waiting.
        var requestedMode =
            request is not null ? DeliveryMode.Direct
            : requireCoordination ? DeliveryMode.Durable
            : MessageOptionsDelivery.GetDeliveryMode(options)
                ?? (
                    _deliveryPolicies.TryGetValue((declaredMessageType, lane), out var typePolicy)
                        ? typePolicy
                        : defaultDeliveryMode
                );
        // Storage support is a resolver input, not a pipeline probe: the outbox writer is registered unconditionally
        // and throws when storage is missing, so a durable request on a storage-less host is refused here first.
        var decision = DeliveryDecisionResolver.Resolve(
            lane,
            requestedMode,
            requireCoordination,
            options?.Delay,
            coordination,
            timeProvider.GetUtcNow(),
            scheduledAt: options?.ScheduledAt,
            storageSupported: capabilities.Supports(lane, MessagingProviderRole.Storage),
            messageName: declaredMessageType.Name
        );

        if (decision.Path is DeliveryPath.Direct)
        {
            capabilities.EnsureDirectSupported(lane);
        }
        else
        {
            // PublishAt, not Delay: an absolute schedule is equally a scheduled send, and gating on Delay
            // alone would let an absolute instant past a provider that cannot schedule.
            capabilities.EnsureOutboxSupported(lane, scheduled: decision.PublishAt is not null);
        }

        // A batched run holds a row only for a publish no middleware wraps, or only framework middleware that rewrites
        // the options before the inner publish and still runs here, so the held row carries what it stamped. Any other
        // publish first writes the rows held so far, before its middleware runs, so its middleware sees only its own
        // store, as without a batch, and the rows still land in publish order.
        var holdIn = batch;
        if (
            batch is not null
            && !await _CanHoldAsync(messageName, content, lane, options, decision).ConfigureAwait(false)
        )
        {
            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
            holdIn = null;
        }

        PublishReceipt receipt = default;
        await publishPipeline
            .ExecuteAsync(
                messageName,
                content,
                lane,
                options,
                decision,
                innerPublish: async (middlewareOptions, ct) =>
                {
                    var prepared =
                        request is not null
                            ? publishRequestFactory.CreateRequest(
                                content,
                                declaredMessageType,
                                messageName,
                                middlewareOptions,
                                request
                            )
                        : decision.PublishAt is { } publishAt
                            ? publishRequestFactory.Create(
                                content,
                                declaredMessageType,
                                messageName,
                                middlewareOptions,
                                // An absolute schedule has no relative delay.
                                decision.Delay,
                                publishAt,
                                lane,
                                target?.Capabilities
                            )
                        : publishRequestFactory.Create(
                            content,
                            declaredMessageType,
                            messageName,
                            middlewareOptions,
                            lane: lane,
                            capabilityGate: target?.Capabilities
                        );

                    if (decision.Path is DeliveryPath.Direct)
                    {
                        DeliveryMetadata.Stamp(prepared.Message.Headers, decision);
                        if (request is not null)
                        {
                            prepared.Message.Headers.TryGetValue(Headers.TenantId, out var tenantId);
                            request.OnPrepared(tenantId);
                        }

                        // Resolved here, not above, so this block captures one value less on every publish.
                        var transport = (target?.TransportResolver ?? defaultTransportResolver)(lane);
                        var sent = await DirectPublisherCore
                            .SendAsync(
                                prepared.Message,
                                prepared.Lane,
                                serializer,
                                transport.BrokerAddress,
                                transport.SendAsync,
                                _telemetry,
                                _transportPublishTimeout,
                                timeProvider,
                                _backoffClock,
                                prepared.ClaimCheckThreshold is null
                                    ? null
                                    : async (serialized, token) =>
                                        (
                                            await ClaimCheckEnvelope
                                                .ClaimAsync(
                                                    claimCheck,
                                                    prepared.ClaimCheckThreshold,
                                                    prepared.Message,
                                                    prepared.MessageName,
                                                    prepared.Lane,
                                                    notBefore: null,
                                                    serialized,
                                                    token
                                                )
                                                .ConfigureAwait(false)
                                        ).Transport,
                                ct
                            )
                            .ConfigureAwait(false);

                        // A Direct send has no stored row to carry the reason, so the drop is made visible here the
                        // same way the relay's is.
                        if (!sent)
                        {
                            _telemetry.Metrics.RecordSendExpired(lane);
                            if (_logger.IsEnabled(LogLevel.Information))
                            {
                                _logger.DirectSendDeliverByExceeded(
                                    LogSanitizer.Sanitize(prepared.Message.Headers[Headers.MessageId]),
                                    LogSanitizer.Sanitize(prepared.MessageName)
                                );
                            }
                        }

                        receipt = new PublishReceipt(prepared.Message.Headers[Headers.MessageId], StorageId: null);
                        return;
                    }

                    var writer = outboxWriterResolver()
                        ?? throw new InvalidOperationException(
                            "Durable delivery requires a configured messaging storage provider."
                        );
                    if (
                        decision.Path is DeliveryPath.DurableEnlisted
                        && options?.IsRetainedForTransactionReplay is not true
                        && decision.Coordination.UnitOfWork!.Resource is { IsOwned: false }
                    )
                    {
                        // Replay re-runs the block that owns the unit. In owned mode (a RunAsync block) that
                        // block is the caller's, and it re-runs this publish with everything else, so the unit
                        // stays replayable. In observed mode someone else owns the commit edge — the EF save
                        // pipeline enlisting its own save — and replays it without re-running the domain-event
                        // handlers that published, so a row written here would be lost with the rolled-back
                        // attempt: mark before attempting storage. The save pipeline's own integration events are
                        // exempt because it re-publishes them on a replayed attempt. The one owned-mode case a
                        // replay cannot re-run — a handler publishing during the block's own SaveChanges, whose
                        // success clears the events — is the pipeline's to mark, since only it sees that drain.
                        decision.Coordination.UnitOfWork.PreventRetry(_ReplayPreventedReason);
                    }

                    var storageId = await writer
                        .WriteAsync(prepared, decision, holdIn, target?.TransportName, ct)
                        .ConfigureAwait(false);
                    receipt = new PublishReceipt(prepared.Message.Headers[Headers.MessageId], storageId);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        // Middleware may suppress publication before the request and its identity exist.
        return receipt;
    }

    // The default transport by its reserved name resolves to no target, so the row stores no name and reads as the
    // default one, the same as a publish that named none.
    private PublishTarget? _ResolveNamed(string transportName)
    {
        if (MessagingSetupBuilder.IsDefaultTransport(transportName))
        {
            return null;
        }

        return namedTargetResolver?.Invoke(transportName)
            ?? throw new MessagingConfigurationException(
                $"No transport named '{transportName}' is registered on this host. Register it with "
                    + $"setup.AddTransport(\"{transportName}\")."
            );
    }

    private async ValueTask<bool> _CanHoldAsync<T>(
        string messageName,
        T? content,
        MessageLane lane,
        MessageOptions? options,
        DeliveryDecision decision
    )
        where T : class
    {
        return decision.Path is DeliveryPath.DurableEnlisted
            && !await publishPipeline
                .HasBatchUnsafeMiddlewareAsync(messageName, content, lane, options, decision)
                .ConfigureAwait(false);
    }

    private DeliveryCoordination _ResolveCoordination(IUnitOfWork? unitOfWork)
    {
        if (unitOfWork is null)
        {
            return DeliveryCoordination.None;
        }

        var resolver = coordinationResolver();

        if (resolver is not null)
        {
            // The storage decides: the in-memory storage joins a resource-less unit through its buffer, the
            // relational storages join only a same-database relational resource.
            return resolver.Resolve(unitOfWork);
        }

        // A storage with no resolver can join nothing. A resource-less unit then behaves like no unit at all
        // rather than as an incompatible one, so Optional still writes a standalone durable row.
        return unitOfWork.Resource is null
            ? DeliveryCoordination.None
            : DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
    }
}

/// <summary>The transport one publish goes through when it is not the publisher's default one.</summary>
/// <param name="TransportName">The named transport's name, stored with a durable row.</param>
/// <param name="TransportResolver">The transport that sends a Direct publish on each lane.</param>
/// <param name="Capabilities">What the named transport supports, which every publish through it is checked against.</param>
internal sealed record PublishTarget(
    string TransportName,
    Func<MessageLane, ITransport> TransportResolver,
    IMessageCapabilityGate Capabilities
)
{
    public static PublishTarget For(MessagingTransport transport) =>
        new(transport.Name!, transport.GetTransport, transport.Capabilities);
}
