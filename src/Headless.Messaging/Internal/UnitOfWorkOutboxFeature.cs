// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Transactions;
using Headless.UnitOfWork;

namespace Headless.Messaging.Internal;

/// <summary>
/// The enlisted publish surface behind <c>unit.Outbox</c>: every call runs the publisher with the caller's own
/// handle and coordination required, so the durable row joins that unit's transaction or the call throws.
/// </summary>
/// <remarks>
/// A singleton resolved from the unit's scope, so it holds no handle of its own: the caller's handle arrives as
/// an argument, and the outbox writer's first registration on it is what refuses a handle that can no longer
/// carry work — before any storage effect.
/// </remarks>
internal sealed class UnitOfWorkOutboxFeature(MessagePublisher publisher) : IUnitOfWorkOutbox, IUnitOfWorkOutboxBatching
{
    public IOutboxStoreBatch BeginStoreBatch(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return new OutboxStoreBatch(publisher, unitOfWork);
    }

    public Task<PublishReceipt> PublishAsync<T>(
        IUnitOfWork unitOfWork,
        CommittedTopic<T> topic,
        T? message,
        OutboxOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        Argument.IsNotNull(unitOfWork);

        return publisher.PublishAsync(
            MessageLane.Bus,
            topic,
            message,
            options,
            unitOfWork,
            requireCoordination: true,
            cancellationToken
        );
    }

    public Task<PublishReceipt> EnqueueAsync<T>(
        IUnitOfWork unitOfWork,
        CommittedTopic<T> topic,
        T? message,
        OutboxOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        Argument.IsNotNull(unitOfWork);

        return publisher.PublishAsync(
            MessageLane.Queue,
            topic,
            message,
            options,
            unitOfWork,
            requireCoordination: true,
            cancellationToken
        );
    }
}
