// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

internal sealed class Bus : IBus
{
    private static readonly IMessageCapabilityGate _DirectConstructionCapabilities = MessagingCapabilityModel.Compose([
        MessagingProviderCapabilities.Transport("Direct", [MessageLane.Bus], supportsIndependentLaneTopology: true),
    ]);

    private readonly MessagePublisher _publisher;

    // The named transport a keyed instance publishes through; null for the default transport.
    private readonly PublishTarget? _target;

    /// <summary>
    /// The DI-registered constructor. This surface is autonomous: it never reads a caller's unit of work, so
    /// it is a singleton that framework singletons can depend on, and a publish made while a unit is active
    /// writes a standalone durable row. Callers that want the row inside their unit's transaction publish
    /// through the unit-of-work outbox instead.
    /// </summary>
    internal Bus(MessagePublisher publisher, PublishTarget? target = null)
    {
        _publisher = publisher;
        _target = target;
    }

    internal Bus(
        IMessageSerializer serializer,
        IBusTransport transport,
        IMessagePublishRequestFactory publishRequestFactory,
        IPublishMiddlewarePipeline publishPipeline,
        TimeProvider timeProvider,
        MessagingTelemetry? telemetry = null
    )
    {
        _publisher = new MessagePublisher(
            serializer,
            _ => transport,
            publishRequestFactory,
            publishPipeline,
            timeProvider,
            _DirectConstructionCapabilities,
            static () => null,
            static () => null,
            telemetry,
            // Direct construction carries a transport-only capability model and no storage, so the durable host
            // default would reject every publish; this constructor is the explicit fire-and-forget bus.
            defaultDeliveryMode: DeliveryMode.Direct
        );
    }

    public Task<PublishReceipt> PublishAsync<T>(
        SignalTopic<T> topic,
        T? message,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return PublishAsync(topic, message, options: null, cancellationToken);
    }

    public Task<PublishReceipt> PublishAsync<T>(
        SignalTopic<T> topic,
        T? message,
        PublishOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return _publisher.PublishAsync(
            MessageLane.Bus,
            topic,
            message,
            options,
            unitOfWork: null,
            requireCoordination: false,
            cancellationToken,
            _target
        );
    }
}
