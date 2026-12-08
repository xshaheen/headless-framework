// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Defines a consumer that handles messages of type <typeparamref name="TMessage"/> in batches. Implement it instead of
/// <see cref="IConsume{TMessage}"/> when the handler writes once per batch, such as a projection or a bulk insert.
/// </summary>
/// <typeparam name="TMessage">The type of message to consume. Must be a reference type.</typeparam>
/// <remarks>
/// <para>
/// <strong>When to use:</strong>
/// <list type="bullet">
/// <item><description>High-volume messages whose handling costs one round trip each when consumed one at a time</description></item>
/// <item><description>Writes that a database or API accepts in bulk</description></item>
/// </list>
/// </para>
/// <para>
/// Each batch is one handler call over messages of one tenant, committed together on the transactional inbox tier.
/// Return normally to commit it; call <see cref="ConsumeBatchContext{TMessage}.Fail"/> for a message that must not
/// commit with the rest. Throw only when the whole batch must roll back. Per-message consume middleware does not run for
/// a batch consumer; batch middleware runs once around the handler instead.
/// </para>
/// <para>
/// <strong>Example:</strong>
/// <code>
/// public sealed class OrderProjection(AppDb db) : IConsumeBatch&lt;OrderPlaced&gt;
/// {
///     public async ValueTask ConsumeAsync(
///         ConsumeBatchContext&lt;OrderPlaced&gt; context,
///         CancellationToken cancellationToken
///     )
///     {
///         foreach (var message in context.Messages)
///         {
///             if (!message.Message.IsValid)
///             {
///                 context.Fail(message, new InvalidOrderException(message.Message.OrderId));
///                 continue;
///             }
///
///             db.Orders.Add(OrderRow.From(message.Message));
///         }
///
///         await db.SaveChangesAsync(cancellationToken);
///     }
/// }
/// </code>
/// </para>
/// </remarks>
[PublicAPI]
public interface IConsumeBatch<TMessage>
    where TMessage : class
{
    /// <summary>Consumes and processes one batch of messages.</summary>
    /// <param name="context">The batch context containing the messages, their unit of work, and their tenant.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous operation.</returns>
    ValueTask ConsumeAsync(ConsumeBatchContext<TMessage> context, CancellationToken cancellationToken);
}
