// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Headless.UnitOfWork;

namespace Headless.Messaging;

/// <summary>
/// Provides object-typed context for one batch handed to an <see cref="IConsumeBatch{TMessage}"/> consumer.
/// </summary>
/// <remarks>
/// Lane-wide batch middleware reads this base so it applies to every message type. A consumer and per-message-type batch
/// middleware use <see cref="ConsumeBatchContext{TMessage}"/>, the only type that derives from it.
/// </remarks>
public abstract class ConsumeBatchContext
{
    private readonly Lock _lock = new();
    private HashSet<ConsumeContext>? _members;
    private Dictionary<ConsumeContext, ConsumeBatchFailure>? _failures;
    private bool _isSealed;

    // Only ConsumeBatchContext<TMessage> derives from this type: the runtime relies on that to reach the typed messages.
    private protected ConsumeBatchContext() { }

    /// <summary>Gets the messages of the batch, one context per message.</summary>
    public IReadOnlyList<ConsumeContext> Messages => MessageContexts;

    /// <summary>Gets the message type every message of the batch carries.</summary>
    public abstract Type MessageType { get; }

    /// <summary>
    /// Gets the tenant every message of the batch belongs to, or <see langword="null"/> for a batch of messages that
    /// carry no tenant.
    /// </summary>
    /// <remarks>
    /// The host forms batches per tenant, so a batch never mixes tenants, and messages without a tenant form batches of
    /// their own.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// Thrown when attempting to set an empty or whitespace string. Use <see langword="null"/> to indicate no tenant.
    /// </exception>
    public string? TenantId
    {
        get;
        init
        {
            if (value is not null && string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    "TenantId cannot be an empty or whitespace string. Use null to indicate no tenant.",
                    nameof(value)
                );
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets the unit of work the inbox transaction runner enlisted the batch in, or <see langword="null" /> under a
    /// weaker inbox guarantee than Transactional, where the handler runs outside any transaction.
    /// </summary>
    /// <remarks>
    /// On the transactional tier every inbox row of the batch commits in this unit, together with the consumer's own
    /// enlisted writes and its <c>context.UnitOfWork.Outbox.PublishAsync(…)</c> calls, so a rolled-back batch discards all
    /// of them. A consumer that depends on the unit calls <see cref="GetRequiredUnitOfWork"/> instead of checking for
    /// <see langword="null" /> itself.
    /// </remarks>
    public IUnitOfWork? UnitOfWork { get; internal set; }

    /// <summary>The message contexts behind <see cref="Messages"/>.</summary>
    private protected abstract IReadOnlyList<ConsumeContext> MessageContexts { get; }

    /// <summary>
    /// Gets the unit of work the inbox transaction runner enlisted the batch in, and throws when the batch has none.
    /// </summary>
    /// <remarks>
    /// Use it in a consumer whose writes and follow-up messages must commit with the batch's inbox rows:
    /// <c>context.GetRequiredUnitOfWork().Outbox.PublishAsync(…)</c>. A rolled-back batch then discards them, so a retry
    /// does not send duplicates.
    /// </remarks>
    /// <returns>The batch's unit of work.</returns>
    /// <exception cref="InvalidOperationException">
    /// The batch runs outside an inbox transaction: the host's minimum inbox guarantee or its storage provider is weaker
    /// than <c>Transactional</c> (the relational storage's <c>EnableTransactionalInbox</c> is off).
    /// </exception>
#pragma warning disable CA1024 // False positive: it throws when the unit is absent, and a throwing getter would also throw whenever a debugger shows the context.
    public IUnitOfWork GetRequiredUnitOfWork()
#pragma warning restore CA1024
    {
        return UnitOfWork
            ?? throw new InvalidOperationException(
                $"The batch of '{MessageType.Name}' messages has no unit of work: it runs outside an inbox transaction. "
                    + "A unit exists only under the Transactional inbox guarantee; check that "
                    + "MessagingOptions.MinimumInboxGuarantee is Transactional and that the storage provider enforces it "
                    + "(for a relational storage, keep EnableTransactionalInbox on)."
            );
    }

    /// <summary>
    /// Gets the messages the handler failed, each with the reason it failed. Read it only after
    /// <see cref="Seal"/>: until then the handler may still add to it.
    /// </summary>
    internal IReadOnlyDictionary<ConsumeContext, ConsumeBatchFailure> Failures =>
        (IReadOnlyDictionary<ConsumeContext, ConsumeBatchFailure>?)_failures ?? _NoFailures;

    /// <summary>
    /// Ends the handler's turn: once the handler has returned or thrown, a later <c>Fail</c> call throws instead of
    /// changing an outcome the host has already settled.
    /// </summary>
    internal void Seal()
    {
        lock (_lock)
        {
            _isSealed = true;
        }
    }

    /// <summary>Records one member as failed; the typed <c>Fail</c> checks the message type.</summary>
    private protected void FailCore(ConsumeContext message, ConsumeBatchFailure failure)
    {
        Argument.IsNotNull(message);

        // The handler may fail members from parallel work, and a straggler may race the seal; the lock orders both.
        lock (_lock)
        {
            if (_isSealed)
            {
                throw new InvalidOperationException(
                    "The batch is complete: Fail can only be called before the batch handler returns."
                );
            }

            // Contexts are records, so two batches can hold value-equal contexts; membership is by reference so a
            // context from another batch is never mistaken for one of this batch.
            _members ??= new HashSet<ConsumeContext>(MessageContexts, ReferenceEqualityComparer.Instance);

            if (!_members.Contains(message))
            {
                throw new ArgumentException(
                    $"Message '{message.MessageId}' is not one of this batch's messages. Pass a context from "
                        + "context.Messages.",
                    nameof(message)
                );
            }

            _failures ??= [with(ReferenceEqualityComparer.Instance)];

            if (!_failures.TryAdd(message, failure))
            {
                throw new InvalidOperationException(
                    $"Message '{message.MessageId}' is already failed in this batch; fail each message once."
                );
            }
        }
    }

    private static readonly IReadOnlyDictionary<ConsumeContext, ConsumeBatchFailure> _NoFailures =
        new Dictionary<ConsumeContext, ConsumeBatchFailure>();
}

/// <summary>Why a batch handler failed one message.</summary>
/// <param name="Exception">The failure as it is classified, stored, and observed.</param>
/// <param name="Error">The error the handler failed the message with, or <see langword="null"/> for an exception.</param>
internal readonly record struct ConsumeBatchFailure(Exception Exception, Error? Error);

/// <summary>
/// Provides the messages of one batch handed to an <see cref="IConsumeBatch{TMessage}"/> consumer, the unit of work they
/// commit in, and a way to fail one message without failing the rest.
/// </summary>
/// <typeparam name="TMessage">The type of message in the batch.</typeparam>
/// <remarks>
/// <para>
/// A handler that returns <see cref="Result.Success"/> commits the batch: every message it did not fail is consumed. A
/// handler that returns an error or throws rolls the batch back, and every message in it is charged the attempt: the batch retries together while
/// immediate retries remain, and then each message retries alone.
/// </para>
/// <para>
/// No consume context is ambient while the batch runs, because no single message caused it. To keep a follow-up message
/// in one member's trace, set its correlation from that member's <see cref="ConsumeContext.CorrelationId"/>.
/// </para>
/// </remarks>
public sealed class ConsumeBatchContext<TMessage> : ConsumeBatchContext
    where TMessage : class
{
    /// <summary>Gets the messages of the batch, one context per message.</summary>
    /// <exception cref="ArgumentNullException">Thrown when attempting to set <see langword="null"/>.</exception>
    public new required IReadOnlyList<ConsumeContext<TMessage>> Messages
    {
        get;
        init { field = Argument.IsNotNull(value); }
    }

    /// <inheritdoc />
    public override Type MessageType => typeof(TMessage);

    private protected override IReadOnlyList<ConsumeContext> MessageContexts => Messages;

    /// <summary>
    /// Marks one message of the batch as failed with an error, so the others commit. It fails as if a single-message
    /// consumer had returned <paramref name="error"/> for it: <see cref="UnavailableError"/> and
    /// <see cref="RateLimitedError"/> retry by the consumer's failure policy, and any other error is not retried.
    /// </summary>
    /// <remarks>
    /// Writes the handler made for the failed message still commit with the batch, so skip them for a message you fail.
    /// It is safe to call from parallel work inside the handler.
    /// </remarks>
    /// <param name="message">One of the batch's <see cref="Messages"/>, compared by reference.</param>
    /// <param name="error">Why the message failed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="error"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is not one of this batch's <see cref="Messages"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="message"/> is already failed, or the handler has already returned or thrown.
    /// </exception>
    public void Fail(ConsumeContext<TMessage> message, Error error) =>
        FailCore(message, new ConsumeBatchFailure(Argument.IsNotNull(error).ToException(), error));

    /// <summary>
    /// Marks one message of the batch as failed with an exception the handler caught, so the others commit while this one
    /// is retried or ended under the consumer's failure policy as if a single-message consumer had thrown <paramref name="exception"/> for it.
    /// </summary>
    /// <remarks>
    /// Writes the handler made for the failed message still commit with the batch, so skip them for a message you fail.
    /// It is safe to call from parallel work inside the handler.
    /// </remarks>
    /// <param name="message">One of the batch's <see cref="Messages"/>, compared by reference.</param>
    /// <param name="exception">Why the message failed; the failure policy classifies it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> or <paramref name="exception"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is not one of this batch's <see cref="Messages"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="message"/> is already failed, or the handler has already returned or thrown.
    /// </exception>
    public void Fail(ConsumeContext<TMessage> message, Exception exception) =>
        FailCore(message, new ConsumeBatchFailure(Argument.IsNotNull(exception), Error: null));
}
