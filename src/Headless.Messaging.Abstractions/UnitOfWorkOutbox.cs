// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Messaging;

/// <summary>
/// One unit-of-work handle bound to the messaging outbox feature, returned by <c>unit.Outbox</c>. Publishing
/// through it writes the durable row inside that unit's transaction, so a rollback discards the message.
/// </summary>
/// <remarks>
/// <para>
/// It takes a <see cref="CommittedTopic{T}"/>. A <see cref="SignalTopic{T}"/> does not compile here, because a signal never
/// joins a transaction.
/// </para>
/// <para>
/// One binding per unit, created on the first read of <c>unit.Outbox</c> and kept as unit-local state; it owns
/// nothing to dispose. The handle's liveness is checked when a publish runs, so a binding retained past the
/// unit's completion throws on its next publish.
/// </para>
/// </remarks>
public sealed class UnitOfWorkOutbox
{
    private readonly IUnitOfWorkOutbox _outbox;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkOutbox(IUnitOfWorkOutbox outbox, IUnitOfWork unitOfWork)
    {
        _outbox = outbox;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Publishes a broadcast (bus lane) message inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null" />.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt with the resolved message identity and the durable row handle.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is of a type derived from <typeparamref name="T"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound handle can no longer carry work, or the storage cannot join the unit.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public Task<PublishReceipt> PublishAsync<T>(
        CommittedTopic<T> topic,
        T? message,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return PublishAsync(topic, message, options: null, cancellationToken);
    }

    /// <summary>Publishes a broadcast (bus lane) message inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null" />.</param>
    /// <param name="options">Optional overrides for correlation, headers, and delivery delay.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt with the resolved message identity and the durable row handle.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is of a type derived from <typeparamref name="T"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound handle can no longer carry work, or the storage cannot join the unit.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public Task<PublishReceipt> PublishAsync<T>(
        CommittedTopic<T> topic,
        T? message,
        OutboxOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return _outbox.PublishAsync(_unitOfWork, topic, message, options, cancellationToken);
    }

    /// <summary>Enqueues a point-to-point (queue lane) message inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null" />.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt with the resolved message identity and the durable row handle.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is of a type derived from <typeparamref name="T"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound handle can no longer carry work, or the storage cannot join the unit.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public Task<PublishReceipt> EnqueueAsync<T>(
        CommittedTopic<T> topic,
        T? message,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return EnqueueAsync(topic, message, options: null, cancellationToken);
    }

    /// <summary>Enqueues a point-to-point (queue lane) message inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="topic">The topic of the message, which names it.</param>
    /// <param name="message">The message payload. Can be <see langword="null" />.</param>
    /// <param name="options">Optional overrides for correlation, headers, and delivery delay.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A receipt with the resolved message identity and the durable row handle.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is of a type derived from <typeparamref name="T"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound handle can no longer carry work, or the storage cannot join the unit.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public Task<PublishReceipt> EnqueueAsync<T>(
        CommittedTopic<T> topic,
        T? message,
        OutboxOptions? options,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        return _outbox.EnqueueAsync(_unitOfWork, topic, message, options, cancellationToken);
    }

    /// <summary>Opens a store batch on the bound unit.</summary>
    /// <exception cref="InvalidOperationException">The registered outbox is not the one messaging provides.</exception>
    internal IOutboxStoreBatch BeginStoreBatch()
    {
        return _outbox is IUnitOfWorkOutboxBatching batching
            ? batching.BeginStoreBatch(_unitOfWork)
            : throw new InvalidOperationException(
                $"{_outbox.GetType().FullName ?? _outbox.GetType().Name} cannot store integration events. Use the outbox that AddHeadlessMessaging registers."
            );
    }
}
