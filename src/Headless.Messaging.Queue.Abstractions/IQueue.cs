// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Enqueues point-to-point (work-queue) messages through the configured delivery mode.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="IQueue"/> contract is point-to-point intent: exactly one competing worker
/// receives each enqueued message. The <c>DeliveryMode</c> on <see cref="QueueOptions"/> selects durable or
/// direct delivery without changing the Queue lane; an unset value inherits the per-type policy, then the
/// host default (<c>Durable</c>). An enqueue through this interface is autonomous: it never joins the
/// caller's active unit of work, whichever scope resolved the publisher.
/// </para>
/// <para>
/// It takes a <see cref="SignalTopic{T}"/>. A signal is not the same as <c>Direct</c>: it is stored in a row of its own by
/// default, and only <c>DeliveryMode.Direct</c> skips the storage. A <see cref="CommittedTopic{T}"/> does not compile here,
/// because its message commits with your transaction: write it with <c>unit.Outbox</c>.
/// </para>
/// <para>
/// Inside a consumer this means an enqueue is not part of the inbox transaction: it is sent (or stored as its own
/// row) immediately, survives a rolled-back attempt, and is enqueued again when the attempt is retried. To make
/// the outgoing message commit atomically with the inbox row, declare its topic as a <see cref="CommittedTopic{T}"/> and
/// publish through the attempt's unit instead:
/// <c>context.GetRequiredUnitOfWork().Outbox.PublishAsync(…)</c> or
/// <c>context.GetRequiredUnitOfWork().Outbox.EnqueueAsync(…)</c>.
/// </para>
/// <para>
/// Delayed delivery is durable and cannot be combined with <c>Direct</c> delivery.
/// </para>
/// <para>
/// At least one <see cref="IQueueTransport"/> must be registered in DI for direct queue publishing.
/// Consumer-side intent mismatches are caught at host startup; publisher-only mismatches surface
/// when the publisher is resolved.
/// </para>
/// </remarks>
public interface IQueue
{
    /// <summary>
    /// Enqueues a message to the configured queue transport under its topic's name.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null"/>.</param>
    /// <param name="options">Optional enqueue overrides for delivery, correlation, delay, and custom headers.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt with the resolved message identity and durable row handle, or an empty receipt when middleware suppresses publication.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="message"/> is of a type derived from <typeparamref name="T"/>, when
    /// <see cref="MessageOptions.TenantId"/> is set to an empty or whitespace value, or when both
    /// <see cref="MessageOptions.Delay"/> and <see cref="MessageOptions.ScheduledAt"/> are set.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="MessageOptions.MessageId"/> exceeds <see cref="MessageOptions.MessageIdMaxLength"/>
    /// or <see cref="MessageOptions.TenantId"/> exceeds <see cref="MessageOptions.TenantIdMaxLength"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="MessageOptions.Headers"/> contains a reserved messaging header
    /// (use <see cref="MessageOptions"/> overrides instead), when a raw <see cref="Headers.TenantId"/>
    /// header is supplied without setting <see cref="MessageOptions.TenantId"/>, or when both are
    /// supplied with disagreeing values, when any outbound header name/value contains control
    /// characters, or when <see cref="DeliveryMode.Direct"/> delivery specifies
    /// <see cref="MessageOptions.Delay"/> or <see cref="MessageOptions.ScheduledAt"/>.
    /// </exception>
    /// <exception cref="Exception">
    /// Thrown as <c>MessagingConfigurationException</c> (declared in <c>Headless.Messaging</c>) when the
    /// target lane has no storage contribution for durable delivery.
    /// </exception>
    Task<PublishReceipt> EnqueueAsync<T>(
        SignalTopic<T> topic,
        T? message,
        QueueOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class;

    /// <summary>Publishes a message using the configured contract and the inherited delivery mode, which defaults to <see cref="DeliveryMode.Durable"/>.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt for transport acceptance or durable capture, or an empty receipt when middleware suppresses publication. This does not imply consumer completion.</returns>
    /// <exception cref="Exception">
    /// Thrown as <c>MessagingConfigurationException</c> (declared in <c>Headless.Messaging</c>) when the
    /// target lane has no storage contribution for durable delivery.
    /// </exception>
    Task<PublishReceipt> EnqueueAsync<T>(
        SignalTopic<T> topic,
        T? message,
        CancellationToken cancellationToken = default
    )
        where T : class;
}
