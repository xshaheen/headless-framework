// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// The topic of a message saved with your transaction. Only <c>unit.Outbox</c> takes it, to publish or to enqueue: the
/// message is sent when the unit commits, and never when it rolls back.
/// </summary>
/// <remarks>
/// <c>IBus</c>, <c>IQueue</c>, and <c>IRequestClient</c> do not take a committed topic, because a send there is not part of
/// a transaction. Code without a unit opens one with <c>IUnitOfWorkFactory.RunAsync</c>. Use a
/// <see cref="SignalTopic{T}"/> for a message that does not belong to a transaction.
/// </remarks>
/// <example>
/// <code>
/// public static class OrderTopics
/// {
///     public static readonly CommittedTopic&lt;OrderPlaced&gt; Placed = new("orders.placed");
/// }
///
/// await unit.Outbox.PublishAsync(OrderTopics.Placed, new OrderPlaced(order.Id), cancellationToken);
/// </code>
/// </example>
/// <typeparam name="T">The message type.</typeparam>
/// <param name="name">
/// The logical message name, a constant such as <c>orders.placed</c>: at most 200 ASCII letters, digits, dots,
/// hyphens, and underscores, with no dot at either end and no two dots together.
/// </param>
/// <param name="consumedElsewhere">
/// Whether another host or service consumes the message. It silences the build warning about a topic that no project of
/// the host consumes (<c>HA034</c>).
/// </param>
/// <exception cref="ArgumentException"><paramref name="name"/> breaks the rules.</exception>
/// <exception cref="InvalidOperationException">
/// <typeparamref name="T"/> is an interface, an abstract class, or <see cref="object"/>.
/// </exception>
public sealed class CommittedTopic<T>(string name, bool consumedElsewhere = false) : Topic<T>(name, consumedElsewhere)
    where T : class
{
    internal override TopicCapture Capture => TopicCapture.Committed;
}

/// <summary>Makes a <see cref="CommittedTopic{T}"/> whose name exists only at run time.</summary>
public static class CommittedTopic
{
    /// <summary>
    /// Makes the topic of a name known only at run time, such as one a test or a tenant chooses. Declare every other topic
    /// in a <c>static readonly</c> field.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="name">The logical message name.</param>
    /// <returns>The topic. The build knows nothing about it, so declare its contract on the host that consumes it.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> breaks the rules.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="T"/> is an interface, an abstract class, or <see cref="object"/>.
    /// </exception>
    public static CommittedTopic<T> FromRuntimeName<T>(string name)
        where T : class
    {
        return new(name);
    }
}
