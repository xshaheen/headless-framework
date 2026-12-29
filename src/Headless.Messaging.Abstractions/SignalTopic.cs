// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// The topic of a message that does not belong to a transaction, such as a hint to drop a cached value or a request
/// someone waits for. <c>IBus</c>, <c>IQueue</c>, and <c>IRequestClient</c> send it on its own.
/// </summary>
/// <remarks>
/// <para>
/// A process that stops between its commit and the send loses the message, and a message sent before a rollback still
/// arrives. <c>unit.Outbox</c> does not take a signal: use a <see cref="CommittedTopic{T}"/> when the message must be sent
/// exactly when the work commits.
/// </para>
/// <para>
/// A signal is not the same as <c>DeliveryMode.Direct</c>. By default the send stores the message in a row of its own, so a
/// crash after the call returns does not lose it. Only <c>Direct</c> skips the storage.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public static class PriceTopics
/// {
///     public static readonly SignalTopic&lt;PricesReloaded&gt; Reloaded = new("prices.reloaded");
/// }
///
/// await bus.PublishAsync(PriceTopics.Reloaded, new PricesReloaded(), cancellationToken);
/// </code>
/// </example>
/// <typeparam name="T">The message type.</typeparam>
/// <param name="name">
/// The logical message name, a constant such as <c>prices.reloaded</c>: at most 200 ASCII letters, digits, dots,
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
public sealed class SignalTopic<T>(string name, bool consumedElsewhere = false) : Topic<T>(name, consumedElsewhere)
    where T : class
{
    internal override TopicCapture Capture => TopicCapture.Signal;
}

/// <summary>Makes a <see cref="SignalTopic{T}"/> whose name exists only at run time.</summary>
public static class SignalTopic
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
    public static SignalTopic<T> FromRuntimeName<T>(string name)
        where T : class
    {
        return new(name);
    }
}
