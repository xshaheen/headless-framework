// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

internal sealed class Queue : IQueue
{
    private static readonly IMessageCapabilityGate _DirectConstructionCapabilities = MessagingCapabilityModel.Compose([
        MessagingProviderCapabilities.Transport("Direct", [MessageLane.Queue], supportsIndependentLaneTopology: true),
    ]);

    private readonly MessagePublisher _publisher;

    // The named transport a keyed instance publishes through; null for the default transport.
    private readonly PublishTarget? _target;

    /// <summary>
    /// The DI-registered constructor. This surface is autonomous: it never reads a caller's unit of work, so
    /// it is a singleton that framework singletons can depend on, and an enqueue made while a unit is active
    /// writes a standalone durable row. Callers that want the row inside their unit's transaction enqueue
    /// through the unit-of-work outbox instead.
    /// </summary>
    internal Queue(MessagePublisher publisher, PublishTarget? target = null)
    {
        _publisher = publisher;
        _target = target;
    }

    internal Queue(
        IMessageSerializer serializer,
        IQueueTransport transport,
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
            // default would reject every enqueue; this constructor is the explicit fire-and-forget queue.
            defaultDeliveryMode: DeliveryMode.Direct
        );
    }

    public Task<PublishReceipt> EnqueueAsync<T>(
        SignalTopic<T> topic,
        T? message,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return EnqueueAsync(topic, message, options: null, cancellationToken);
    }

    public Task<PublishReceipt> EnqueueAsync<T>(
        SignalTopic<T> topic,
        T? message,
        QueueOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return _publisher.PublishAsync(
            MessageLane.Queue,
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
