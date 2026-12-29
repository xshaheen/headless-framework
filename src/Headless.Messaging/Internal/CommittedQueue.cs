// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

internal sealed class CommittedQueue(MessagePublisher publisher) : ICommittedQueue
{
    public Task<PublishReceipt> EnqueueAsync<T>(
        CommittedTopic<T> topic,
        T message,
        QueueOptions options,
        CancellationToken cancellationToken
    )
        where T : class
    {
        return publisher.PublishAsync(
            MessageLane.Queue,
            topic,
            message,
            // Never the host's default mode: a host that sends directly by default would lose what the topic promises.
            options with
            {
                DeliveryMode = DeliveryMode.Durable,
            },
            unitOfWork: null,
            requireCoordination: false,
            cancellationToken
        );
    }
}
