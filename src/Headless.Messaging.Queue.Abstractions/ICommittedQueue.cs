// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Stores a <see cref="CommittedTopic{T}"/>'s message in a durable row of its own, for a framework feature whose caller may
/// or may not hold a unit of work.
/// </summary>
/// <remarks>
/// Internal on purpose. Such a feature commits its own row before it enqueues, so without a unit the message never
/// announces work that was rolled back. Application code gets the same promise from a unit, with <c>unit.Outbox</c>.
/// </remarks>
internal interface ICommittedQueue
{
    /// <summary>Enqueues one message durably, outside any unit of work.</summary>
    Task<PublishReceipt> EnqueueAsync<T>(
        CommittedTopic<T> topic,
        T message,
        QueueOptions options,
        CancellationToken cancellationToken
    )
        where T : class;
}
